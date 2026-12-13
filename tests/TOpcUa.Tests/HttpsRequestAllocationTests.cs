using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>固定正式HTTPS请求验证基础分配预算，重复请求后原Session继续可用。</summary>
[NonParallelizable]
public sealed class HttpsRequestAllocationTests
{
    /// <summary>三种映射经过完整解码、会话校验和响应消费，不把省略协议处理当作低分配。</summary>
    /// <remarks>Debug 为未优化构建预留每次请求 2048 字节，Release 继续使用各映射的原预算。</remarks>
    [TestCase(UaServiceMessageEncoding.Binary, false, 2750)]
    [TestCase(UaServiceMessageEncoding.Json, false, 3100)]
    [TestCase(UaServiceMessageEncoding.Json, true, 3050)]
    public Task RepeatedRequestStaysWithinBudget(UaServiceMessageEncoding encoding, bool webApi, int budget)
    {
#if DEBUG
        budget += 2048;
#endif
        using (ExecutionContext.SuppressFlow()) return Task.Run(() => Measure(encoding, webApi, budget));
    }

    /// <summary>独立任务保持与控制台探针相同的空执行上下文，避免把NUnit的异步局部状态传播成本混入请求预算。</summary>
    private static async Task Measure(UaServiceMessageEncoding encoding, bool webApi, int budget)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new()
        {
            MessageEncoding = encoding,
            ServiceMapping = webApi ? UaHttpServiceMapping.WebApi : UaHttpServiceMapping.Message
        }, endpointUrl: "https://localhost:48443/ua/allocation");
        var created = (CreateSessionResponse)await Exchange(fixture, new CreateSessionRequest
        {
            RequestHeader = new() { RequestHandle = 1 },
            ClientDescription = new() { ApplicationUri = "urn:https-allocation-test" },
            RequestedSessionTimeout = 60000
        }, UaDataTypeIds.CreateSessionRequest, UaDataTypeIds.CreateSessionResponse, encoding, webApi);
        var activated = await Exchange(fixture, new ActivateSessionRequest
        {
            RequestHeader = new() { RequestHandle = 2, AuthenticationToken = created.AuthenticationToken },
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, UaDataTypeIds.ActivateSessionRequest, UaDataTypeIds.ActivateSessionResponse, encoding, webApi);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var request = HttpsServerFixture.ReadValue();
        request.RequestHeader = new() { RequestHandle = 3, AuthenticationToken = created.AuthenticationToken };
        request.TimestampsToReturn = TimestampsToReturn.Neither;
        var bytes = Encode(fixture, request, encoding, webApi);
        using var input = new MemoryStream(bytes, false);
        var count = 0;
        Func<ReadOnlyMemory<byte>, System.Threading.CancellationToken, ValueTask> accept = (body, _) =>
        {
            var response = (ReadResponse)Decode(fixture, body, UaDataTypeIds.ReadResponse, encoding, webApi);
            if (response.ResponseHeader.RequestHandle != 3 || response.ResponseHeader.ServiceResult != UaStatusCodes.Good
                || response.Results?.Length != 1 || response.Results[0].StatusCode != UaStatusCodes.Good
                || response.Results[0].Value?.GetInt32() != 10)
                throw new InvalidOperationException("The HTTPS response changed.");
            count++;
            return ValueTask.CompletedTask;
        };
        for (var index = 0; index < 30; index++)
        {
            input.Position = 0;
            await fixture.Transport.ProcessAsync(input, bytes.Length, null, accept, ReadOnlyMemory<byte>.Empty,
                fixture.Budget.Token, requestDataTypeId: webApi ? UaDataTypeIds.ReadRequest : 0);
        }
        var before = GC.GetTotalAllocatedBytes(true);
        for (var index = 0; index < 100; index++)
        {
            input.Position = 0;
            await fixture.Transport.ProcessAsync(input, bytes.Length, null, accept, ReadOnlyMemory<byte>.Empty,
                fixture.Budget.Token, requestDataTypeId: webApi ? UaDataTypeIds.ReadRequest : 0);
        }
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.That(count, Is.EqualTo(130));
        Assert.That(allocated / 100, Is.LessThan(budget));
    }

    /// <summary>会话准备在分配窗口外，响应独占副本不跨越服务借用期。</summary>
    private static async Task<IUaServiceResponse> Exchange(HttpsServerFixture fixture, IUaServiceRequest request,
        uint requestType, uint responseType, UaServiceMessageEncoding encoding, bool webApi)
    {
        var bytes = Encode(fixture, request, encoding, webApi);
        using var input = new MemoryStream(bytes, false);
        byte[]? output = null;
        await fixture.Transport.ProcessAsync(input, bytes.Length, null,
            (body, _) => { output = body.ToArray(); return ValueTask.CompletedTask; }, ReadOnlyMemory<byte>.Empty,
            fixture.Budget.Token, requestDataTypeId: webApi ? requestType : 0);
        return Decode(fixture, output!, responseType, encoding, webApi);
    }

    /// <summary>请求使用各映射真实信封，WebApi通过路由提供服务类型。</summary>
    private static byte[] Encode(HttpsServerFixture fixture, IUaServiceRequest request, UaServiceMessageEncoding encoding, bool webApi)
        => encoding == UaServiceMessageEncoding.Binary ? UaMessageEncoding.EncodeMessage(request)
            : UaJsonEncoding.EncodeRequest(request, request.RequestHeader, fixture.Server.AddressSpace.TextEncodingContext,
                options: webApi ? UaWebApiCatalog.JsonOptions : null, includeTypeId: !webApi);

    /// <summary>按响应编码解码完整正文，返回服务响应供调用方检查值。</summary>
    private static IUaServiceResponse Decode(HttpsServerFixture fixture, ReadOnlyMemory<byte> body, uint type,
        UaServiceMessageEncoding encoding, bool webApi)
    {
        if (encoding == UaServiceMessageEncoding.Json) return (IUaServiceResponse)(webApi
            ? UaJsonEncoding.DecodeMessage(body.Span, new UaNodeId(type), fixture.Server.AddressSpace.TextEncodingContext)
            : UaJsonEncoding.DecodeMessage(body.Span, fixture.Server.AddressSpace.TextEncodingContext));
        var reader = new UaBinaryReader(body.Span);
        var id = reader.ReadNodeId();
        var value = UaProtocolCodec.Decode(id.NumericIdentifier, ref reader) as IUaServiceResponse
            ?? throw new InvalidOperationException("Unknown HTTPS response.");
        reader.EnsureEnd();
        return value;
    }
}
