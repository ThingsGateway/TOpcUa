using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>独立BCL原始TLS客户端验证TouchSocket WebApi分派、HTTP拒绝、编码协商和显式OpenAPI文档。</summary>
public sealed class WebApiServerTests
{
    /// <summary>原始请求的准确关联身份，不能与客户端自动递增句柄混淆。</summary>
    private const uint RequestHandle = 61;

    /// <summary>规范全部服务路径独立于生成目录逐条验证；非发现或创建服务仍经过原会话认证。</summary>
    [TestCase("/read", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/write", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/historyread", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/historyupdate", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/call", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/browse", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/browsenext", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/translate", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/registernodes", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/unregisternodes", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/findservers", UaStatusCodes.Good)]
    [TestCase("/getendpoints", UaStatusCodes.Good)]
    [TestCase("/createsession", UaStatusCodes.Good)]
    [TestCase("/activatesession", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/closesession", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/cancel", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/createmonitoreditems", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/modifymonitoreditems", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/setmonitoringmode", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/settriggering", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/deletemonitoreditems", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/createsubscription", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/modifysubscription", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/setpublishingmode", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/publish", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/republish", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/transfersubscriptions", UaStatusCodes.BadSessionIdInvalid)]
    [TestCase("/deletesubscriptions", UaStatusCodes.BadSessionIdInvalid)]
    public async Task EveryRouteAcceptsBareJsonAndPreservesTheOriginalServiceResult(string path, uint expectedStatus)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi);
        var response = await ExchangeAsync(fixture, "POST", "/ua/api" + path.ToUpperInvariant(),
            "{\"RequestHeader\":{\"RequestHandle\":" + RequestHandle.ToString(CultureInfo.InvariantCulture) + "}}", budget.Token);
        Assert.That(response.Header, Does.StartWith("HTTP/1.1 200"));
        Assert.That(response.Header, Does.Contain("Content-Type: application/json; encoding=compact").IgnoreCase);
        using var body = JsonDocument.Parse(response.Body);
        Assert.That(body.RootElement.TryGetProperty("UaTypeId", out _), Is.False);
        var header = body.RootElement.GetProperty("ResponseHeader");
        Assert.That(header.GetProperty("RequestHandle").GetUInt32(), Is.EqualTo(RequestHandle));
        var status = header.TryGetProperty("ServiceResult", out var result) ? result.GetProperty("Code").GetUInt32() : UaStatusCodes.Good;
        Assert.That(status, Is.EqualTo(expectedStatus));
        Assert.That(fixture.Posts, Is.EqualTo(1));
    }

    /// <summary>错误目标、方法和媒体只发送未完成的正文声明，宿主必须先拒绝并正常关闭，合法后继仍可发现。</summary>
    [TestCase("prefix", 404)]
    [TestCase("query", 404)]
    [TestCase("unknown", 404)]
    [TestCase("trailing", 404)]
    [TestCase("message", 404)]
    [TestCase("method", 405)]
    [TestCase("media", 415)]
    public async Task InvalidHttpMetadataIsRejectedWithoutWaitingForTheDeclaredBody(string invalid, int status)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi);
        var target = invalid switch
        {
            "prefix" => "/ua/apiextra/write",
            "query" => "/ua/api/write?tenant=other",
            "unknown" => "/ua/api/unknown",
            "trailing" => "/ua/api/write/",
            "message" => "/ua/api",
            _ => "/ua/api/write"
        };
        await using (var wire = new HttpsWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.Certificate, budget.Token);
            await wire.SendAsync((invalid == "method" ? "PUT" : "POST") + " " + target + " HTTP/1.1\r\nHost: "
                + fixture.Endpoint.Authority + "\r\nContent-Type: " + (invalid == "media" ? UaHttpsServerTransport.JsonContentType : UaWebApiCatalog.ContentType)
                + "\r\nContent-Length: 1000\r\n\r\n", budget.Token);
            var response = await wire.ReadResponseAsync(budget.Token);
            Assert.That(response.Header, Does.StartWith("HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture)));
            Assert.That(response.Header, Does.Contain("Connection: close").IgnoreCase);
            Assert.That(response.Body, Is.Empty);
            Assert.That(await wire.Stream.ReadAsync(new byte[1], budget.Token), Is.Zero);
        }
        using var http = fixture.CreateClient(mapping: UaHttpServiceMapping.WebApi);
        await using var client = new UaHttpsTransport(fixture.Endpoint, http, Options(fixture));
        Assert.That((await client.GetEndpointsAsync(new(), budget.Token)).Endpoints!.Single().TransportProfileUri, Is.EqualTo(UaWebApiCatalog.ProfileUri));
    }

    /// <summary>非法正文使用真实激活会话尝试写入，HTTP400必须阻止副作用；同一会话的后继读写保持有效。</summary>
    [TestCase("type")]
    [TestCase("duplicate-root")]
    [TestCase("duplicate-field")]
    [TestCase("truncated")]
    [TestCase("trailing")]
    [TestCase("null")]
    [TestCase("array")]
    [TestCase("variant")]
    public async Task MalformedBareBodiesCannotChangeTheAddressSpaceOrRetireTheSession(string invalid)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi);
        using var http = fixture.CreateClient(mapping: UaHttpServiceMapping.WebApi);
        await using var client = new UaHttpsClient(fixture.Endpoint, http, new() { Transport = Options(fixture) });
        await client.OpenSessionAsync(budget.Token);
        var header = "\"RequestHeader\":{\"AuthenticationToken\":\"" + client.AuthenticationToken + "\",\"RequestHandle\":"
            + RequestHandle.ToString(CultureInfo.InvariantCulture) + "}";
        var attribute = "\"AttributeId\":" + UaAttributeIds.Value.ToString(CultureInfo.InvariantCulture);
        var type = "\"UaType\":" + ((byte)UaBuiltInType.Int32).ToString(CultureInfo.InvariantCulture) + ",";
        var body = "{" + header + ",\"NodesToWrite\":[{\"NodeId\":\"" + HttpsTouchSocketClientFixture.ValueId + "\","
            + attribute + ",\"Value\":{" + type + "\"Value\":78}}]}";
        body = invalid switch
        {
            "type" => "{\"UaTypeId\":\"i=" + UaDataTypeIds.BrowseRequest + "\"," + body[1..],
            "duplicate-root" => "{" + header + "," + body[1..],
            "duplicate-field" => body.Replace(attribute, attribute + "," + attribute, StringComparison.Ordinal),
            "truncated" => body[..^1],
            "trailing" => body + "{}",
            "null" => "null",
            "array" => "[]",
            _ => body.Replace(type, "", StringComparison.Ordinal)
        };
        var response = await ExchangeAsync(fixture, "POST", "/ua/api/write", body, budget.Token);
        Assert.That(response.Header, Does.StartWith("HTTP/1.1 400"));
        Assert.That(response.Body, Is.Empty);
        var read = new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value } }
        };
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(19));
        var accepted = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue
        { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(92)) } }
        }, budget.Token);
        Assert.That(accepted.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(92));
        await client.CloseSessionAsync(budget.Token);
    }

    /// <summary>Accept显式偏好优先；缺省沿Content-Type，未知或省略编码使用Compact，嵌套枚举和默认字段与模式一致。</summary>
    [TestCase("none", "application/json", null, false)]
    [TestCase("content", "application/json; encoding=verbose", null, true)]
    [TestCase("fallback", "application/json; encoding=verbose", "application/json", true)]
    [TestCase("unrelated", "application/json; encoding=verbose", "text/plain", true)]
    [TestCase("accept", "application/json", "application/json; encoding=verbose", true)]
    [TestCase("override", "application/json; encoding=verbose", "application/json; encoding=compact", false)]
    [TestCase("unknown", "application/json", "application/json; encoding=unknown", false)]
    [TestCase("unknown-override", "application/json; encoding=verbose", "application/json; encoding=unknown", false)]
    [TestCase("quoted", "application/json", "application/json; encoding=\"VeRbOsE\"", true)]
    public async Task EncodingNegotiationPreservesBareBodiesAndNestedEnumSemantics(string scenario, string media, string? accept, bool verbose)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi);
        var response = await ExchangeAsync(fixture, "POST", "/ua/api/getendpoints", "{\"RequestHeader\":{\"RequestHandle\":"
            + RequestHandle.ToString(CultureInfo.InvariantCulture) + "}}", budget.Token, media, accept);
        Assert.That(response.Header, Does.StartWith("HTTP/1.1 200"), scenario);
        Assert.That(response.Header, Does.Contain("encoding=" + (verbose ? "verbose" : "compact")), scenario);
        using var body = JsonDocument.Parse(response.Body);
        Assert.That(body.RootElement.TryGetProperty("UaTypeId", out _), Is.False);
        var endpoint = body.RootElement.GetProperty("Endpoints")[0];
        Assert.That(endpoint.GetProperty("TransportProfileUri").GetString(), Is.EqualTo(UaWebApiCatalog.ProfileUri));
        Assert.That(endpoint.GetProperty("SecurityMode").ValueKind, Is.EqualTo(verbose ? JsonValueKind.String : JsonValueKind.Number));
        Assert.That(body.RootElement.GetProperty("ResponseHeader").TryGetProperty("ServiceResult", out _), Is.EqualTo(verbose));
    }

    /// <summary>OpenAPI仅显式启用时可GET；固定文档逐条声明28个真实服务，服务地址相对文档位置解析。</summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task OpenApiDocumentRequiresOptInAndDescribesAllStandardRoutes(bool enabled, bool schemas)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi, openApi: enabled, openApiSchemas: schemas);
        var response = await ExchangeAsync(fixture, "GET", "/ua/api/openapi.json", "", budget.Token);
        if (!enabled)
        {
            Assert.That(response.Header, Does.StartWith("HTTP/1.1 405"));
            Assert.That(response.Body, Is.Empty);
            return;
        }
        Assert.That(response.Header, Does.StartWith("HTTP/1.1 200"));
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        Assert.That(root.GetProperty("openapi").GetString(), Is.EqualTo("3.0.3"));
        Assert.That(new Uri(new(fixture.Endpoint.AbsoluteUri + "/openapi.json"), root.GetProperty("servers")[0].GetProperty("url").GetString()!),
            Is.EqualTo(new Uri(fixture.Endpoint.AbsoluteUri + "/")));
        var paths = root.GetProperty("paths");
        Assert.That(paths.EnumerateObject().Count(), Is.EqualTo(28));
        foreach (var route in UaWebApiCatalog.Routes)
        {
            var operation = paths.GetProperty(route.Path).GetProperty("post");
            Assert.That(operation.GetProperty("operationId").GetString(), Is.EqualTo(route.OperationId));
            var schema = operation.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
            Assert.That(schema.GetProperty(schemas ? "$ref" : "type").GetString(),
                Is.EqualTo(schemas ? "#/components/schemas/" + route.OperationId + "Request" : "object"));
        }
        Assert.That(root.TryGetProperty("components", out _), Is.EqualTo(schemas));
        Assert.That(paths.TryGetProperty("/addnodes", out _), Is.False);
        Assert.That(paths.TryGetProperty("/translatebrowsepathstonodeids", out _), Is.False);
    }

    /// <summary>请求及响应分帧完全由测试BCL连接核对，ASCII正文避免测试编码器替产品做任何类型转换。</summary>
    private static async Task<(string Header, byte[] Body)> ExchangeAsync(HttpsTouchSocketClientFixture fixture, string method, string target,
        string body, CancellationToken token, string media = "application/json", string? accept = null)
    {
        await using var wire = new HttpsWireConnection();
        await wire.ConnectAsync(fixture.Endpoint, fixture.Certificate, token);
        await wire.SendAsync(method + " " + target + " HTTP/1.1\r\nHost: " + fixture.Endpoint.Authority + "\r\nContent-Type: " + media
            + "\r\nContent-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n"
            + (accept == null ? "" : "Accept: " + accept + "\r\n") + "\r\n" + body, token);
        return await wire.ReadResponseAsync(token);
    }

    /// <summary>客户端与服务端使用相同确定命名空间，传输媒体和映射保持显式。</summary>
    private static UaHttpsTransportOptions Options(HttpsTouchSocketClientFixture fixture) => new()
    { MessageEncoding = UaServiceMessageEncoding.Json, ServiceMapping = UaHttpServiceMapping.WebApi, JsonContext = fixture.Server.AddressSpace.TextEncodingContext };
}
