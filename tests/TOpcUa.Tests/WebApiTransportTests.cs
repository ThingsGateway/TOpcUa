using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>独立原始TLS对端核对标准WebApi路由、无信封正文、响应类型、关联和单次发送合同。</summary>
public sealed class WebApiTransportTests
{
    /// <summary>用规范服务清单独立定义每条预期路径和响应身份，避免从被测目录生成预期结果。</summary>
    private static IEnumerable<TestCaseData> Routes()
    {
        yield return Route("/read", new ReadRequest(), UaBinaryEncodingIds.ReadResponse);
        yield return Route("/write", new WriteRequest(), UaBinaryEncodingIds.WriteResponse);
        yield return Route("/historyread", new HistoryReadRequest(), UaBinaryEncodingIds.HistoryReadResponse);
        yield return Route("/historyupdate", new HistoryUpdateRequest(), UaBinaryEncodingIds.HistoryUpdateResponse);
        yield return Route("/call", new CallRequest(), UaBinaryEncodingIds.CallResponse);
        yield return Route("/browse", new BrowseRequest(), UaBinaryEncodingIds.BrowseResponse);
        yield return Route("/browsenext", new BrowseNextRequest(), UaBinaryEncodingIds.BrowseNextResponse);
        yield return Route("/translate", new TranslateBrowsePathsToNodeIdsRequest(), UaBinaryEncodingIds.TranslateBrowsePathsToNodeIdsResponse);
        yield return Route("/registernodes", new RegisterNodesRequest(), UaBinaryEncodingIds.RegisterNodesResponse);
        yield return Route("/unregisternodes", new UnregisterNodesRequest(), UaBinaryEncodingIds.UnregisterNodesResponse);
        yield return Route("/findservers", new FindServersRequest(), UaBinaryEncodingIds.FindServersResponse);
        yield return Route("/getendpoints", new GetEndpointsRequest(), UaBinaryEncodingIds.GetEndpointsResponse);
        yield return Route("/createsession", new CreateSessionRequest(), UaBinaryEncodingIds.CreateSessionResponse);
        yield return Route("/activatesession", new ActivateSessionRequest(), UaBinaryEncodingIds.ActivateSessionResponse);
        yield return Route("/closesession", new CloseSessionRequest(), UaBinaryEncodingIds.CloseSessionResponse);
        yield return Route("/cancel", new CancelRequest(), UaBinaryEncodingIds.CancelResponse);
        yield return Route("/createmonitoreditems", new CreateMonitoredItemsRequest(), UaBinaryEncodingIds.CreateMonitoredItemsResponse);
        yield return Route("/modifymonitoreditems", new ModifyMonitoredItemsRequest(), UaBinaryEncodingIds.ModifyMonitoredItemsResponse);
        yield return Route("/setmonitoringmode", new SetMonitoringModeRequest(), UaBinaryEncodingIds.SetMonitoringModeResponse);
        yield return Route("/settriggering", new SetTriggeringRequest(), UaBinaryEncodingIds.SetTriggeringResponse);
        yield return Route("/deletemonitoreditems", new DeleteMonitoredItemsRequest(), UaBinaryEncodingIds.DeleteMonitoredItemsResponse);
        yield return Route("/createsubscription", new CreateSubscriptionRequest(), UaBinaryEncodingIds.CreateSubscriptionResponse);
        yield return Route("/modifysubscription", new ModifySubscriptionRequest(), UaBinaryEncodingIds.ModifySubscriptionResponse);
        yield return Route("/setpublishingmode", new SetPublishingModeRequest(), UaBinaryEncodingIds.SetPublishingModeResponse);
        yield return Route("/publish", new PublishRequest(), UaBinaryEncodingIds.PublishResponse);
        yield return Route("/republish", new RepublishRequest(), UaBinaryEncodingIds.RepublishResponse);
        yield return Route("/transfersubscriptions", new TransferSubscriptionsRequest(), UaBinaryEncodingIds.TransferSubscriptionsResponse);
        yield return Route("/deletesubscriptions", new DeleteSubscriptionsRequest(), UaBinaryEncodingIds.DeleteSubscriptionsResponse);
    }

    /// <summary>参数身份显式使用标准操作名称，完整请求模型只作为数据而不参与不稳定的对象格式化。</summary>
    private static TestCaseData Route(string path, IUaServiceRequest request, uint responseEncoding)
        => new TestCaseData(path, request, responseEncoding).SetName("WebApiWire_" + request.GetType().Name);

    /// <summary>全部28服务通过正式TouchSocket客户端发送，独立JSON对端提供无信封响应而不借用产品codec。</summary>
    [TestCaseSource(nameof(Routes))]
    public async Task EveryStandardRouteSendsBareJsonAndDecodesItsConcreteResponse(string path, IUaServiceRequest request, uint responseEncoding)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var sent = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            Assert.That(sequence, Is.EqualTo(1));
            var wire = await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            Assert.That(wire.Header, Does.StartWith("POST /ua/api" + path + " HTTP/1.1\r\n"));
            Assert.That(wire.Header, Does.Contain("Content-Type: application/json\r\n"));
            using var document = JsonDocument.Parse(wire.Body);
            var root = document.RootElement;
            Assert.That(root.TryGetProperty("UaTypeId", out _), Is.False);
            Assert.That(root.TryGetProperty("UaBody", out _), Is.False);
            var handle = root.GetProperty("RequestHeader").GetProperty("RequestHandle").GetUInt32();
            Assert.That(handle, Is.Not.Zero.And.Not.EqualTo(uint.MaxValue));
            Interlocked.Increment(ref sent);
            var body = "{\"ResponseHeader\":{\"RequestHandle\":" + handle.ToString(CultureInfo.InvariantCulture) + "}}";
            await HttpsScriptedPeer.WriteAsync(stream, Response(body), token);
        });
        var endpoint = new Uri(peer.Endpoint, "/ua/api/");
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(endpoint, new()
        { TrustedRoot = certificates.Root, ServiceMapping = UaHttpServiceMapping.WebApi })));
        await using var transport = new UaHttpsTransport(endpoint, http, Options(certificates));
        var original = new RequestHeader { RequestHandle = uint.MaxValue };
        request.RequestHeader = original;
        var decoded = await transport.InvokeAsync<IUaServiceResponse>(request,
            static (ref UaBinaryReader _) => throw new InvalidOperationException("The JSON path must use its generated response model."),
            static response => response, budget.Token);
        Assert.That(decoded.BinaryEncodingId, Is.EqualTo(responseEncoding));
        Assert.That(request.RequestHeader, Is.SameAs(original));
        Assert.That(original.RequestHandle, Is.EqualTo(uint.MaxValue));
        Assert.That(Volatile.Read(ref sent), Is.EqualTo(1));
        Assert.That(peer.Accepted, Is.EqualTo(1));
    }

    /// <summary>规范未映射的NodeManagement、Query和注册服务在建连前失败，不把裸JSON偷偷转发给消息入口。</summary>
    [TestCase("nodes")]
    [TestCase("query")]
    [TestCase("register")]
    [TestCase("network")]
    public async Task UnmappedServicesAreRejectedBeforeConnectingAndDiscoveryStillWorks(string service)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi);
        using var http = fixture.CreateClient(mapping: UaHttpServiceMapping.WebApi);
        await using var transport = new UaHttpsTransport(fixture.Endpoint, http, Options(fixture));
        IUaServiceRequest request = service switch
        {
            "nodes" => new AddNodesRequest(),
            "query" => new QueryFirstRequest(),
            "register" => new RegisterServer2Request(),
            _ => new FindServersOnNetworkRequest()
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.InvokeAsync<IUaServiceResponse>(request,
            static (ref UaBinaryReader _) => throw new InvalidOperationException("An unmapped service must not decode a response."), budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadServiceUnsupported));
        Assert.That(fixture.Posts, Is.Zero);
        var discovered = await transport.GetEndpointsAsync(new(), budget.Token);
        Assert.That(discovered.Endpoints!.Single().TransportProfileUri, Is.EqualTo(UaWebApiCatalog.ProfileUri));
        Assert.That(fixture.Posts, Is.EqualTo(1));
    }

    /// <summary>错误关联、冲突根类型及服务状态各自保留准确失败；后继请求不重放旧正文且池容量恢复。</summary>
    [TestCase("handle", UaStatusCodes.BadDecodingError)]
    [TestCase("type", UaStatusCodes.BadTypeMismatch)]
    [TestCase("fault", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("trailing", UaStatusCodes.BadDecodingError)]
    public async Task BareResponsesValidateIdentityAndErrorsWithoutReplay(string invalid, uint expectedStatus)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var certificates = new HttpsTouchSocketClientFixture();
        var posts = 0;
        await using var peer = new HttpsScriptedPeer(certificates.Certificate, async (stream, sequence, token) =>
        {
            var wire = await HttpsScriptedPeer.ReadRequestAsync(stream, token);
            using var request = JsonDocument.Parse(wire.Body);
            var handle = request.RootElement.GetProperty("RequestHeader").GetProperty("RequestHandle").GetUInt32();
            Interlocked.Increment(ref posts);
            var identity = sequence == 1 && invalid == "type" ? "\"UaTypeId\":\"i=" + UaDataTypeIds.BrowseResponse + "\"," : "";
            var status = sequence == 1 && invalid == "fault" ? ",\"ServiceResult\":{\"Code\":"
                + UaStatusCodes.BadSessionIdInvalid.ToString(CultureInfo.InvariantCulture) + "}" : "";
            var body = "{" + identity + "\"ResponseHeader\":{\"RequestHandle\":"
                + (sequence == 1 && invalid == "handle" ? handle + 1 : handle).ToString(CultureInfo.InvariantCulture)
                + status + "},\"Results\":[{\"UaType\":" + (byte)UaBuiltInType.Int32 + ",\"Value\":47}]}"
                + (sequence == 1 && invalid == "trailing" ? "{}" : "");
            await HttpsScriptedPeer.WriteAsync(stream, Response(body), token);
        });
        var endpoint = new Uri(peer.Endpoint, "/ua/api");
        using var http = new HttpsTestClient(new HttpsPoolMessageHandler(new UaHttpsConnectionPool(endpoint, new()
        { TrustedRoot = certificates.Root, ServiceMapping = UaHttpServiceMapping.WebApi })));
        await using var transport = new UaHttpsTransport(endpoint, http, Options(certificates));
        var read = new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value } }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(read, budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(expectedStatus));
        Assert.That(Volatile.Read(ref posts), Is.EqualTo(1));
        Assert.That(HttpsClientTests.Value(await transport.ReadAsync(read, budget.Token)), Is.EqualTo(47));
        Assert.That(Volatile.Read(ref posts), Is.EqualTo(2));
        Assert.That(peer.Accepted, Is.EqualTo(2));
    }

    /// <summary>固定服务根只允许同源准确路由，拒绝相似前缀、查询和其它主机时不得建立TLS连接。</summary>
    [TestCase("prefix")]
    [TestCase("query")]
    [TestCase("unknown")]
    [TestCase("host")]
    public async Task HandlerRejectsDifferentRouteBoundariesBeforeAnyNetwork(string invalid)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi);
        using var http = fixture.CreateClient(mapping: UaHttpServiceMapping.WebApi);
        var target = invalid == "host" ? new UriBuilder(fixture.Endpoint) { Host = "unrelated.example.test", Path = "/ua/api/read" }.Uri
            : new Uri(fixture.Endpoint.AbsoluteUri + (invalid == "prefix" ? "extra/read" : invalid == "query" ? "/read?tenant=other" : "/unknown"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await http.SendAsync(target, "{}"u8.ToArray(),
            "application/json; encoding=compact", cancellationToken: budget.Token));
        Assert.That(fixture.Posts, Is.Zero);
        await using var transport = new UaHttpsTransport(fixture.Endpoint, http, Options(fixture));
        Assert.That((await transport.GetEndpointsAsync(new(), budget.Token)).Endpoints!.Single().EndpointUrl, Is.EqualTo(fixture.Endpoint.AbsoluteUri));
    }

    /// <summary>标准HTTP成功响应由独立文本构造，UTF8正文限定ASCII以便字节长度与字符长度相等。</summary>
    private static string Response(string body) => "HTTP/1.1 200 OK\r\nContent-Type: application/json; encoding=compact\r\nContent-Length: "
        + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n" + body;

    /// <summary>真实命名空间上下文只来自本例服务器，不对不认识的URI进行隐式登记。</summary>
    private static UaHttpsTransportOptions Options(HttpsTouchSocketClientFixture fixture) => new()
    { MessageEncoding = UaServiceMessageEncoding.Json, ServiceMapping = UaHttpServiceMapping.WebApi, JsonContext = fixture.Server.AddressSpace.TextEncodingContext };
}
