using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实 TouchSocket WSS、独立 TLS PKI 和原 UASC 应用身份共同验证正式入口。</summary>
internal sealed class WebSocketFixture : IAsyncDisposable
{
    /// <summary>数值节点由所有线上读写用例共用，拒绝后仍能检查原业务值。</summary>
    internal static readonly UaNodeId ValueId = new("WebSocket.Value", 1);

    /// <summary>大字符串迫使 UASC 分块，验证 WS 消息边界不改变生成服务正文。</summary>
    internal static readonly UaNodeId TextId = new("WebSocket.Text", 1);

    /// <summary>原始业务值独立于编解码结果。</summary>
    internal const int InitialValue = 41;

    /// <summary>UASC 使用独立固定时钟和双应用链，TLS 使用当前有效的另一根。</summary>
    private readonly SecurityHandshakeFixture _security = new();

    /// <summary>每个成功或失败的客户端都由夹具拥有并最终排空。</summary>
    private readonly List<UaClient> _clients = new();

    /// <summary>JSON 托管客户端同样由夹具完整释放，不与 UACP 连接共享物理所有权。</summary>
    private readonly List<UaWebSocketJsonClient> _jsonClients = new();

    /// <summary>固定 JSON 子协议决定真实客户端映射，不能靠响应体临时猜测。</summary>
    private string _jsonProtocol = UaWebSocketProfiles.UaJsonSubProtocol;

    /// <summary>所有网络和同步设施使用同一个硬期限。</summary>
    private readonly CancellationTokenSource _budget = new(TimeSpan.FromSeconds(35));

    /// <summary>实际业务安全模式不依赖待测请求字段。</summary>
    private readonly MessageSecurityMode _mode;

    /// <summary>UASC 策略同时固定到客户端和服务器。</summary>
    private readonly string _policy;

    /// <summary>只属于本例的当前 TLS 根。</summary>
    internal X509Certificate2 Root { get; }

    /// <summary>原生 Windows TLS 使用非临时私钥句柄，晚于宿主停止释放。</summary>
    internal X509Certificate2 TlsCertificate { get; }

    /// <summary>实际 TouchSocket HTTPS 宿主仍执行正式 HTTP 头检查及原生 WS 升级。</summary>
    internal HttpsTlsHost Host { get; }

    /// <summary>生产服务器拥有同一个地址空间、授权和逻辑 Session。</summary>
    internal UaServer Server { get; }

    /// <summary>系统分配端口后才初始化固定 WSS 入口。</summary>
    internal UaWebSocketEndpoint Entry { get; private set; } = null!;

    /// <summary>JSON 用例选择独立消息入口，不能同时启动 UACP 和 JSON 两个逻辑监听。</summary>
    internal UaWebSocketJsonEndpoint? JsonEntry { get; private set; }

    /// <summary>完整 WSS 地址保留路径和查询。</summary>
    internal Uri Endpoint { get; private set; } = null!;

    /// <summary>测试不能脱离本例期限等待网络结果。</summary>
    internal CancellationToken Token => _budget.Token;

    /// <summary>创建独立的当前 TLS 身份和可选 UASC 身份，不修改系统证书存储。</summary>
    internal WebSocketFixture(MessageSecurityMode mode = MessageSecurityMode.None, string policy = UaSecurityPolicies.Basic256Sha256,
        TimeProvider? timeProvider = null, int maximumChunkLength = UaTcpHeader.DefaultMaximumChunkLength)
    {
        _mode = mode; _policy = policy;
        var now = DateTimeOffset.UtcNow;
        Root = CertificateFixture.CreateAuthority(null, "CN=WebSocket TLS Root", notBefore: now.AddMinutes(-1), notAfter: now.AddDays(2));
        using var ephemeral = _security.Certificates.CreateApplication(SecurityHandshakeFixture.ServerUri, "localhost", issuer: Root,
            notBefore: now.AddMinutes(-1), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        try { TlsCertificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { pfx.AsSpan().Clear(); }
        Server = new(SecurityHandshakeFixture.ServerUri, timeProvider ?? _security.Clock)
        {
            Security = mode == MessageSecurityMode.None ? null : _security.ServerOptions(mode, policyUri: policy),
            MaximumChunkLength = maximumChunkLength
        };
        Server.AddressSpace.AddNode(new(ValueId, NodeClass.Variable, new(1, "Value"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(InitialValue)), writable: true));
        Server.AddressSpace.AddNode(new(TextId, NodeClass.Variable, new(1, "Text"), default, UaNodeIds.String,
            new(new(UaBuiltInType.String, new string('中', 80000))), writable: true));
        Host = new(TlsCertificate);
        Host.Run((session, context) => Entry.OnHttpRequest(session, new(context)));
    }

    /// <summary>先绑定实际 TLS 端口再创建 WSS 核心，未发请求前不需要猜测监听端口。</summary>
    internal async Task StartAsync(string scheme = "wss", UaWebSocketEndpointOptions? options = null)
    {
        await Host.StartAsync(Token);
        Endpoint = new UriBuilder(Host.Address) { Scheme = scheme, Path = "/ua/socket", Query = "tenant=fixture" }.Uri;
        Entry = await UaWebSocketEndpoint.CreateAsync(Server, Endpoint.AbsoluteUri, options, Token);
    }

    /// <summary>使用实际原生宿主启动独立 JSON 逻辑入口，保留精确路径、查询和所选 profile。</summary>
    internal async Task StartJsonAsync(string scheme = "wss", UaWebSocketJsonEndpointOptions? options = null)
    {
        options ??= new(); _jsonProtocol = options.SubProtocol;
        Host.Run((session, context) => JsonEntry!.OnHttpRequest(session, new(context)));
        await Host.StartAsync(Token);
        Endpoint = new UriBuilder(Host.Address) { Scheme = scheme, Path = "/ua/json", Query = "tenant=fixture" }.Uri;
        JsonEntry = await UaWebSocketJsonEndpoint.CreateAsync(Server, Endpoint.AbsoluteUri, options, cancellationToken: Token);
    }

    /// <summary>真实服务始终使用固定 JSON 目录；请求期限不借用用于证书验证的固定时钟。</summary>
    internal UaHttpsTransportOptions JsonOptions => new()
    {
        MessageEncoding = UaServiceMessageEncoding.Json,
        JsonContext = Server.AddressSpace.TextEncodingContext
    };

    /// <summary>正式 JSON 客户端通过唯一原生承载建立会话，可显式配置用户名和升级 bearer。</summary>
    internal UaWebSocketJsonClient CreateJsonClient(UaHttpsClientOptions? options = null, string? bearerToken = null)
    {
        var client = new UaWebSocketJsonClient(Endpoint.AbsoluteUri, options ?? new() { Transport = JsonOptions },
            new() { TrustedRoot = Root }, _jsonProtocol, bearerToken);
        _jsonClients.Add(client); return client;
    }

    /// <summary>正式客户端唯一网络实现是 TouchSocket，自定义选项用于证明 TLS 拒绝分支。</summary>
    internal async ValueTask<UaClient> ConnectAsync(UaWebSocketClientOptions? options = null, Uri? endpoint = null)
    {
        var client = CreateClient();
        await client.ConnectWebSocketAsync((endpoint ?? Endpoint).AbsoluteUri, options ?? new() { TrustedRoot = Root }, Token);
        return client;
    }

    /// <summary>普通拨号和反向接纳共用同一应用身份、验证时钟及释放所有权，创建时不联网。</summary>
    internal UaClient CreateClient(TimeProvider? timeProvider = null)
    {
        var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = timeProvider ?? _security.Clock,
            Security = _mode == MessageSecurityMode.None ? null : _security.ClientOptions(_mode, _policy)
        };
        _clients.Add(client);
        return client;
    }

    /// <summary>独立 BCL 对端只用于验证帧边界；真实产品双方始终用 TouchSocket。</summary>
    internal async Task<ClientWebSocket> ConnectIndependentAsync(string protocol = UaWebSocketProfiles.UacpSubProtocol)
    {
        var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(protocol);
        socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate != null
            && certificate.GetRawCertData().AsSpan().SequenceEqual(TlsCertificate.RawDataMemory.Span);
        try
        {
            await socket.ConnectAsync(new UriBuilder(Endpoint) { Scheme = "wss" }.Uri, Token);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    /// <summary>所有读取通过真实服务请求，不能用服务器内存值代替线上结果。</summary>
    internal static ReadRequest Read(UaNodeId? id = null) => new()
    {
        NodesToRead = new[] { new ReadValueId
        { NodeId = id ?? ValueId, AttributeId = UaAttributeIds.Value } }
    };

    /// <summary>逐项校验结果及类型，服务故障或空结果不能伪装成默认值。</summary>
    internal static int Value(ReadResponse response)
    {
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results?.Length != 1
            || response.Results[0].StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("The WebSocket read did not return one Good value.");
        return response.Results.Single().Value!.Value.GetInt32();
    }

    /// <summary>先排空客户端和入口，再停止业务与原生宿主，最后释放两个不同用途的 PKI。</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var client in _clients) await client.DisposeAsync();
            foreach (var client in _jsonClients) await client.DisposeAsync();
        }
        finally
        {
            try
            {
                if (Entry != null) await Entry.DisposeAsync();
                if (JsonEntry != null) await JsonEntry.DisposeAsync();
            }
            finally
            {
                try { await Server.DisposeAsync(); }
                finally
                {
                    try { await Host.DisposeAsync(); }
                    finally { TlsCertificate.Dispose(); Root.Dispose(); _security.Dispose(); _budget.Dispose(); }
                }
            }
        }
    }
}
