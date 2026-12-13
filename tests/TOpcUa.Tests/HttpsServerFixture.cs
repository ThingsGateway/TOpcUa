using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>通过正式HTTPS服务入口编解码真实Binary消息，模拟HTTP适配不代表真实TLS证据。</summary>
internal sealed class HttpsServerFixture : IAsyncDisposable
{
    /// <summary>业务数据使用字符串NodeId，标准数据类型和属性均引用生成目录。</summary>
    internal static readonly UaNodeId ValueId = new("HttpsValue", 1);

    /// <summary>本夹具唯一发布地址，同时覆盖原始查询参数保持。</summary>
    internal const string EndpointUrl = "https://localhost:48443/ua/binary?tenant=server";

    /// <summary>请求句柄按实际调用生成，特定并发测试可以显式提供重复目标句柄。</summary>
    private int _handle;

    /// <summary>夹具的完整预算只影响本例，不改变进程或机器时钟。</summary>
    internal CancellationTokenSource Budget { get; } = new(TimeSpan.FromSeconds(20));

    /// <summary>业务运行时与逻辑Session的唯一所有者。</summary>
    internal UaServer Server { get; }

    /// <summary>经正式服务器启动流程发布的HTTPS入口。</summary>
    internal UaHttpsServerTransport Transport { get; private set; } = null!;

    /// <summary>模拟传输边界明确设置的TLS客户端叶；真实TLS来源另外由TouchSocket网络测试证明。</summary>
    internal X509Certificate2? TlsClientCertificate { get; set; }

    /// <summary>真实读写数据源用以确认拒绝路径没有副作用且后继仍可用。</summary>
    internal UaNode Value { get; }

    /// <summary>接受每例独占的服务器及时间来源，直接调用正式地址空间模型接口。</summary>
    internal HttpsServerFixture(UaServer? server = null)
    {
        Server = server ?? new();
        Value = new UaNode(ValueId, NodeClass.Variable, new(1, "Value"), new("Value"), UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(10)), writable: true);
        Server.AddressSpace.AddNode(Value);
    }

    /// <summary>启动模型、授权和Session运行时，HTTP网络监听由实际宿主测试另行覆盖。</summary>
    internal async Task StartAsync(UaHttpsServerTransportOptions? options = null, string endpointUrl = EndpointUrl)
        => Transport = await Server.CreateHttpsTransportAsync(endpointUrl, options, Budget.Token);

    /// <summary>以完整线上消息通过服务入口交换，所有响应必须精确回显原句柄且没有尾随字节。</summary>
    internal async Task<IUaServiceResponse> ExchangeAsync(IUaServiceRequest request, UaNodeId session = default)
    {
        request.RequestHeader ??= new();
        request.RequestHeader.AuthenticationToken = session;
        if (request.RequestHeader.RequestHandle == 0) request.RequestHeader.RequestHandle = checked((uint)Interlocked.Increment(ref _handle));
        var bytes = UaMessageEncoding.EncodeMessage(request);
        using var input = new MemoryStream(bytes);
        byte[]? result = null;
        await Transport.ProcessAsync(input, bytes.Length, null, (body, _) => { result = body.ToArray(); return ValueTask.CompletedTask; }, Budget.Token);
        var response = Decode(result!);
        Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(request.RequestHeader.RequestHandle));
        return response;
    }

    /// <summary>建立并激活一个可跨独立HTTP请求使用的Session，匿名与用户名使用实际生成的扩展编码。</summary>
    internal async Task<UaNodeId> OpenAsync(IUaEncodable? identity = null, double timeout = 60000)
    {
        var created = (CreateSessionResponse)await ExchangeAsync(new CreateSessionRequest
        {
            ClientDescription = new() { ApplicationUri = "urn:https:test:client" },
            RequestedSessionTimeout = timeout
        });
        var active = await ExchangeAsync(new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(identity ?? new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, created.AuthenticationToken);
        Assert.That(active.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        return created.AuthenticationToken;
    }

    /// <summary>读取实际业务值，不以会话目录或内部字段替代外部结果断言。</summary>
    internal static ReadRequest ReadValue() => new()
    {
        RequestHeader = new(),
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
    };

    /// <summary>响应按标准编码身份解码，并要求完整消费正文。</summary>
    internal static IUaServiceResponse Decode(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        var id = reader.ReadNodeId();
        Assert.That(id.NamespaceIndex, Is.Zero);
        var response = UaProtocolCodec.Decode(id.NumericIdentifier, ref reader) as IUaServiceResponse
            ?? throw new InvalidDataException("The HTTPS server did not return a known service response.");
        reader.EnsureEnd();
        return response;
    }

    /// <summary>可控HTTP处理器保留正式头部校验和UA运行时，真实TLS由TouchSocket网络测试单独证明。</summary>
    internal HttpsTestClient CreateClient()
        => new(new HttpsBinaryHandler(SendAsync)) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>模拟网络只转换HTTP模型，不模拟UA服务；直接借用原输入流且复制最终响应供HttpClient消费。</summary>
    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
    {
        var endpoint = new UaHttpsEndpoint(Transport);
        var request = new TouchSocket.Http.HttpRequest
        {
            URL = Uri.UnescapeDataString(message.RequestUri!.PathAndQuery),
            Method = new(message.Method.Method),
            ContentType = message.Content!.Headers.ContentType!.ToString()
        };
        if (message.Content.Headers.ContentLength is { } length) request.ContentLength = length;
        else request.IsChunk = true;
        if (message.Content.Headers.TryGetValues(UaHttpsServerTransport.SecurityPolicyHeader, out var policies))
            foreach (var policy in policies) request.Headers.Add(UaHttpsServerTransport.SecurityPolicyHeader, policy);
        var status = endpoint.ValidateRequest(request);
        byte[] output = Array.Empty<byte>();
        if (status == HttpStatusCode.OK)
        {
            var input = await message.Content.ReadAsStreamAsync(token);
            var policy = request.Headers.Get(UaHttpsServerTransport.SecurityPolicyHeader);
            await Transport.ProcessAsync(input, message.Content.Headers.ContentLength, policy.Count == 0 ? null : policy[0],
                (body, _) => { output = body.ToArray(); return ValueTask.CompletedTask; },
                TlsClientCertificate?.RawDataMemory ?? ReadOnlyMemory<byte>.Empty, token);
        }
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(output), RequestMessage = message };
        if (status == HttpStatusCode.OK) response.Content.Headers.ContentType = new(Transport.MediaType);
        return response;
    }

    /// <summary>先排空服务器全部HTTP业务，再释放本夹具预算，不触及宿主或其它测试的资源。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await Server.DisposeAsync(); }
        finally { Budget.Dispose(); }
    }
}
