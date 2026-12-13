using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>HTTPS逻辑通道、Session隔离及Binary请求边界，不依赖TCP握手或反射修改生产状态。</summary>
public sealed class HttpsServerTests
{
    /// <summary>TLS提供传输加密和签名限制，但自述ApplicationUri不能变成已验证应用身份或授予应用角色。</summary>
    [TestCase(IdentityCriteriaType.Application, TestName = "HttpsServer_ClaimedApplicationHasNoTrust")]
    [TestCase(IdentityCriteriaType.TrustedApplication, TestName = "HttpsServer_TlsDoesNotProveClientApplication")]
    public async Task TlsProtectsValuesWithoutGrantingApplicationRoles(IdentityCriteriaType criteria)
    {
        await using var fixture = new HttpsServerFixture();
        var role = fixture.Server.Roles.AddRole("HttpsApplication");
        fixture.Server.Roles.AddIdentity(role, new()
        {
            CriteriaType = criteria,
            Criteria = criteria == IdentityCriteriaType.Application ? "urn:https:test:client" : string.Empty
        });
        var restrictedId = new UaNodeId("HttpsApplicationValue", 1);
        var protectedId = new UaNodeId("HttpsTlsValue", 1);
        fixture.Server.AddressSpace.AddNode(new UaNode(restrictedId, NodeClass.Variable, new(1, "ApplicationValue"), default,
            UaNodeIds.Int32, new(UaVariant.FromInt32(42)), options: new()
            {
                RolePermissions = new[] {
                new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } }
            }));
        fixture.Server.AddressSpace.AddNode(new UaNode(protectedId, NodeClass.Variable, new(1, "TlsValue"), default,
            UaNodeIds.Int32, new(UaVariant.FromInt32(27)), options: new()
            {
                AccessRestrictions = AccessRestrictionType.SigningRequired
                | AccessRestrictionType.EncryptionRequired | AccessRestrictionType.SessionRequired
            }));
        await fixture.StartAsync();
        var session = await fixture.OpenAsync();
        var request = new ReadRequest
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = restrictedId, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = protectedId, AttributeId = UaAttributeIds.Value } }
        };
        var denied = (ReadResponse)await fixture.ExchangeAsync(request, session);
        Assert.That(denied.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Results[0].Value, Is.Null);
        Assert.That(denied.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(denied.Results[1].Value!.Value.GetInt32(), Is.EqualTo(27));
        fixture.Server.Roles.AddIdentity(role, new() { CriteriaType = IdentityCriteriaType.Anonymous, Criteria = string.Empty });
        var allowed = (ReadResponse)await fixture.ExchangeAsync(request, session);
        Assert.That(allowed.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(allowed.Results![0].Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>Session协商只能收紧入口的字段及数组上限，超限响应转故障后同一Session仍能读取正常业务值。</summary>
    [TestCase("field", TestName = "HttpsServer_ResponseFieldBudgetPreserved")]
    [TestCase("array", TestName = "HttpsServer_ResponseArrayBudgetPreserved")]
    [TestCase("session", TestName = "HttpsServer_SessionResponseBudgetTightened")]
    public async Task ResponseBudgetsSurviveSessionNegotiationAndRejectOnlyTheOversizedResponse(string budget)
    {
        await using var fixture = new HttpsServerFixture();
        var largeId = new UaNodeId("HttpsLargeResponse", 1);
        var array = budget == "array";
        var value = array ? new UaVariant(UaBuiltInType.Int32, new int[65], true)
            : new UaVariant(UaBuiltInType.String, new string('x', budget == "field" ? 513 : 5000));
        fixture.Server.AddressSpace.AddNode(new UaNode(largeId, NodeClass.Variable, new(1, "Large"), default,
            array ? UaNodeIds.Int32 : UaNodeIds.String, new(value), valueRank: array ? UaValueRanks.OneDimension : UaValueRanks.Scalar));
        await fixture.StartAsync(new() { Limits = new(8192, budget == "session" ? 8192 : 512, 64, 20) });
        var created = (CreateSessionResponse)await fixture.ExchangeAsync(new CreateSessionRequest { MaxResponseMessageSize = 4096 });
        Assert.That(created.MaxRequestMessageSize, Is.EqualTo(8192));
        await fixture.ExchangeAsync(new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(
            new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, created.AuthenticationToken);
        var rejected = await fixture.ExchangeAsync(new ReadRequest
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = largeId, AttributeId = UaAttributeIds.Value } }
        }, created.AuthenticationToken);
        Assert.That(rejected, Is.TypeOf<ServiceFault>());
        Assert.That(rejected.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        var successor = (ReadResponse)await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), created.AuthenticationToken);
        Assert.That(successor.Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>发现精确公布HTTPS映射、原地址和实际可执行身份，Profile过滤不会泄漏TCP广告。</summary>
    [Test]
    public async Task DiscoveryPublishesOnlyTheActualHttpsEndpoint()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var discovered = (GetEndpointsResponse)await fixture.ExchangeAsync(new GetEndpointsRequest());
        var endpoint = discovered.Endpoints!.Single();
        Assert.That(endpoint.EndpointUrl, Is.EqualTo(HttpsServerFixture.EndpointUrl));
        Assert.That(endpoint.TransportProfileUri, Is.EqualTo(UaHttpsServerTransport.TransportProfileUri));
        Assert.That(endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.None));
        Assert.That(endpoint.UserIdentityTokens!.Select(token => token.TokenType), Is.EqualTo(new[] { UserTokenType.Anonymous }));
        var tcp = (GetEndpointsResponse)await fixture.ExchangeAsync(new GetEndpointsRequest { ProfileUris = new[] { UaEndpointSelector.TcpBinaryTransportProfile } });
        Assert.That(tcp.Endpoints, Is.Empty);
        var found = (FindServersResponse)await fixture.ExchangeAsync(new FindServersRequest());
        Assert.That(found.Servers!.Single().DiscoveryUrls, Is.EqualTo(new[] { HttpsServerFixture.EndpointUrl }));
        var absent = (FindServersResponse)await fixture.ExchangeAsync(new FindServersRequest { ServerUris = new[] { "urn:absent" } });
        Assert.That(absent.Servers, Is.Empty);
    }

    /// <summary>两个Session并发且跨独立HTTP请求读写；关闭一个Session立即废弃其令牌而不影响另一个。</summary>
    [Test]
    public async Task MultipleSessionsSurviveRequestsAndCloseIndependently()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var first = await fixture.OpenAsync();
        var second = await fixture.OpenAsync();
        Assert.That(first, Is.Not.EqualTo(second));
        var reads = await Task.WhenAll(Enumerable.Range(0, 16).Select(index => fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), index % 2 == 0 ? first : second)));
        Assert.That(reads.Cast<ReadResponse>().Select(response => response.Results!.Single().Value!.Value.GetInt32()), Is.All.EqualTo(10));
        var written = (WriteResponse)await fixture.ExchangeAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(27)) } }
        }, first);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await fixture.ExchangeAsync(new CloseSessionRequest { DeleteSubscriptions = true }, first)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), first)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        var followup = (ReadResponse)await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), second);
        Assert.That(followup.Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(27));
    }

    /// <summary>未激活Session拒绝读；错误激活不改变旧身份，未激活关闭释放容量并允许创建后继。</summary>
    [Test]
    public async Task UnactivatedAndInvalidIdentitiesDoNotGrantAccess()
    {
        await using var fixture = new HttpsServerFixture(new() { MaximumSessions = 1 });
        await fixture.StartAsync();
        var created = (CreateSessionResponse)await fixture.ExchangeAsync(new CreateSessionRequest());
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), created.AuthenticationToken)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        var invalid = await fixture.ExchangeAsync(new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "wrong" })
        }, created.AuthenticationToken);
        Assert.That(invalid.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That((await fixture.ExchangeAsync(new CreateSessionRequest())).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadTooManySessions));
        Assert.That((await fixture.ExchangeAsync(new CloseSessionRequest(), created.AuthenticationToken)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var next = await fixture.OpenAsync();
        Assert.That(next, Is.Not.EqualTo(created.AuthenticationToken));
    }

    /// <summary>TLS用户名使用显式None令牌；错误密码、算法及PolicyId拒绝后仍能激活合法后继。</summary>
    [TestCase("password", TestName = "HttpsServer_UserWrongPassword")]
    [TestCase("algorithm", TestName = "HttpsServer_UserUnexpectedEncryption")]
    [TestCase("policy", TestName = "HttpsServer_UserWrongPolicy")]
    [TestCase("size", TestName = "HttpsServer_UserPasswordOverBudget")]
    public async Task UserNameRequiresThePublishedPolicyAndValidCredentials(string fault)
    {
        var validations = 0;
        await using var fixture = new HttpsServerFixture(new()
        {
            UserNameValidator = (name, password) =>
        { Interlocked.Increment(ref validations); return name == "operator" && password.SequenceEqual("correct"u8); }
        });
        await fixture.StartAsync(new() { AllowAnonymous = false });
        var discovered = (GetEndpointsResponse)await fixture.ExchangeAsync(new GetEndpointsRequest());
        Assert.That(discovered.Endpoints!.Single().UserIdentityTokens!.Select(token => token.TokenType), Is.EqualTo(new[] { UserTokenType.UserName }));
        var created = (CreateSessionResponse)await fixture.ExchangeAsync(new CreateSessionRequest());
        var user = new UserNameIdentityToken
        {
            PolicyId = fault == "policy" ? "other" : "username",
            UserName = "operator",
            Password = fault == "size" ? new byte[UaUserNameToken.MaximumPasswordLength + 1] : (fault == "password" ? "wrong"u8.ToArray() : "correct"u8.ToArray()),
            EncryptionAlgorithm = fault == "algorithm" ? UaSecurityPolicies.Basic256Sha256 : null
        };
        var rejected = await fixture.ExchangeAsync(new ActivateSessionRequest { UserIdentityToken = UaMessageEncoding.EncodeExtension(user) }, created.AuthenticationToken);
        Assert.That(rejected.ResponseHeader.ServiceResult, Is.EqualTo(fault == "password" ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(validations, Is.EqualTo(fault == "password" ? 1 : 0));
        var anonymous = await fixture.ExchangeAsync(new ActivateSessionRequest { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }) }, created.AuthenticationToken);
        Assert.That(anonymous.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        var accepted = await fixture.ExchangeAsync(new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new UserNameIdentityToken
            { PolicyId = "username", UserName = "operator", Password = "correct"u8.ToArray() })
        }, created.AuthenticationToken);
        Assert.That(accepted.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), created.AuthenticationToken)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>另一服务器不能凭相同地址和猜测ApplicationUri接受原Session令牌。</summary>
    [Test]
    public async Task AuthenticationTokensAreBoundToTheOwningServer()
    {
        await using var first = new HttpsServerFixture();
        await using var second = new HttpsServerFixture();
        await first.StartAsync();
        await second.StartAsync();
        var token = await first.OpenAsync();
        Assert.That((await second.ExchangeAsync(HttpsServerFixture.ReadValue(), token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        var activation = await second.ExchangeAsync(new ActivateSessionRequest { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }) }, token);
        Assert.That(activation.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That((await first.ExchangeAsync(HttpsServerFixture.ReadValue(), token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>到期前一刻、精确边界及后续分别返回合法值、首次关闭和失效令牌，创建后继重新获得容量。</summary>
    [Test]
    public async Task SessionExpirationUsesTheSharedMonotonicClock()
    {
        var clock = new HandshakeClock();
        await using var fixture = new HttpsServerFixture(new(timeProvider: clock) { MaximumSessions = 1 });
        await fixture.StartAsync();
        var token = await fixture.OpenAsync(timeout: 1000);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That((await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(await fixture.OpenAsync(), Is.Not.EqualTo(token));
    }

    /// <summary>客户端传输与ASP.NET入口组合使用源生成模型建立Session，不需要HEL或OpenSecureChannel。</summary>
    [Test]
    public async Task HttpClientCanCreateActivateReadAndCloseThroughTheEndpoint()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsTransport(new(HttpsServerFixture.EndpointUrl), http);
        var created = await client.CreateSessionAsync(new CreateSessionRequest { RequestedSessionTimeout = 60000 }, fixture.Budget.Token);
        await client.ActivateSessionAsync(new ActivateSessionRequest
        {
            RequestHeader = new() { AuthenticationToken = created.AuthenticationToken },
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, fixture.Budget.Token);
        var read = HttpsServerFixture.ReadValue();
        read.RequestHeader.AuthenticationToken = created.AuthenticationToken;
        Assert.That((await client.ReadAsync(read, fixture.Budget.Token)).Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(10));
        await client.CloseSessionAsync(new CloseSessionRequest { RequestHeader = new() { AuthenticationToken = created.AuthenticationToken } }, fixture.Budget.Token);
        var closed = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(read, fixture.Budget.Token));
        Assert.That(closed!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
    }

    /// <summary>未知安全头只允许无Session发现；UASC服务在HTTPS中明确拒绝，合法后继仍可发现。</summary>
    [TestCase("policy", TestName = "HttpsServer_UnknownSecurityPolicy")]
    [TestCase("open", TestName = "HttpsServer_OpenSecureChannelRejected")]
    [TestCase("close", TestName = "HttpsServer_CloseSecureChannelRejected")]
    public async Task UnsupportedChannelOperationsDoNotCreateRuntimeState(string operation)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        IUaServiceRequest request = operation == "policy" ? new CreateSessionRequest() : operation == "open" ? new OpenSecureChannelRequest() : new CloseSecureChannelRequest();
        request.RequestHeader = new() { RequestHandle = 23 };
        var response = await RawAsync(fixture, UaMessageEncoding.EncodeMessage(request), UaSecurityPolicies.Basic256Sha256);
        Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(23));
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(operation == "policy" ? UaStatusCodes.BadSecurityPolicyRejected : UaStatusCodes.BadServiceUnsupported));
        var discovery = await RawAsync(fixture, UaMessageEncoding.EncodeMessage(new GetEndpointsRequest()), UaSecurityPolicies.Basic256Sha256);
        Assert.That(discovery, Is.TypeOf<GetEndpointsResponse>());
    }

    /// <summary>非法类型、完整头后的截断和尾随字节精确拒绝并回显句柄，不将失败消息交给业务服务。</summary>
    [TestCase("trailing", TestName = "HttpsServer_TrailingBytes")]
    [TestCase("truncated", TestName = "HttpsServer_TruncatedService")]
    [TestCase("response", TestName = "HttpsServer_ResponseUsedAsRequest")]
    public async Task MalformedBinaryPreservesTheAvailableRequestHandle(string fault)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var request = new CreateSessionRequest { RequestHeader = new() { RequestHandle = 41 } };
        var bytes = UaMessageEncoding.EncodeMessage(request);
        bytes = fault == "trailing" ? bytes.Concat(new byte[] { 1 }).ToArray() : fault == "truncated" ? bytes[..^1]
            : UaMessageEncoding.EncodeMessage(new ReadResponse { ResponseHeader = new() { RequestHandle = 41 } });
        var response = await RawAsync(fixture, bytes);
        Assert.That(response, Is.TypeOf<ServiceFault>());
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(fault == "response" ? UaStatusCodes.BadServiceUnsupported : UaStatusCodes.BadDecodingError));
        if (fault != "response") Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(41));
        Assert.That(await fixture.ExchangeAsync(new GetEndpointsRequest()), Is.TypeOf<GetEndpointsResponse>());
    }

    /// <summary>已知和未知长度的消息预算覆盖前一字节、精确边界及超出，且输入流和响应借用内存所有权保持明确。</summary>
    [TestCase(false, -1, TestName = "HttpsServer_DeclaredBudgetBefore")]
    [TestCase(false, 0, TestName = "HttpsServer_DeclaredBudgetExact")]
    [TestCase(false, 1, TestName = "HttpsServer_DeclaredBudgetAfter")]
    [TestCase(true, -1, TestName = "HttpsServer_StreamBudgetBefore")]
    [TestCase(true, 0, TestName = "HttpsServer_StreamBudgetExact")]
    [TestCase(true, 1, TestName = "HttpsServer_StreamBudgetAfter")]
    public async Task RequestBudgetsAreEnforcedWithoutOwningTheHostStream(bool unknown, int delta)
    {
        const int maximum = 8192;
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { Limits = new(maximum, maximum) });
        var request = new GetEndpointsRequest { RequestHeader = new() { RequestHandle = 61 } };
        var baseLength = UaMessageEncoding.EncodeMessage(request).Length;
        request.RequestHeader.AdditionalHeader = new(new UaNodeId("padding", 1), 1, Array.Empty<byte>());
        var envelope = UaMessageEncoding.EncodeMessage(request).Length;
        Assert.That(envelope, Is.GreaterThan(baseLength));
        request.RequestHeader.AdditionalHeader = request.RequestHeader.AdditionalHeader with { Body = new byte[maximum + delta - envelope] };
        var bytes = UaMessageEncoding.EncodeMessage(request);
        Assert.That(bytes.Length, Is.EqualTo(maximum + delta));
        using var stream = new HttpsBinaryStream(bytes, 113);
        byte[]? response = null;
        ReadOnlyMemory<byte> borrowed = default;
        await fixture.Transport.ProcessAsync(stream, unknown ? null : bytes.Length, null, (body, _) =>
        { borrowed = body; response = body.ToArray(); return ValueTask.CompletedTask; }, fixture.Budget.Token);
        Assert.That(stream.Disposed, Is.False);
        Assert.That(borrowed.ToArray(), Is.All.Zero);
        Assert.That(stream.Targets.All(memory => memory.Span.IndexOfAnyExcept((byte)0) < 0), Is.True);
        var decoded = HttpsServerFixture.Decode(response!);
        Assert.That(decoded.ResponseHeader.ServiceResult, Is.EqualTo(delta > 0 ? UaStatusCodes.BadRequestTooLarge : UaStatusCodes.Good));
        if (!unknown && delta > 0) Assert.That(stream.Reads, Is.Zero);
    }

    /// <summary>长整型长度在读取前拒绝，错误长度声明不能截取一条合法消息后静默成功。</summary>
    [TestCase(long.MaxValue, TestName = "HttpsServer_ContentLengthBeyondInt32")]
    [TestCase(0L, TestName = "HttpsServer_ContentLengthShort")]
    [TestCase(1000L, TestName = "HttpsServer_ContentLengthLong")]
    public async Task DeclaredLengthsCannotBypassTheActualBody(long declared)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        using var stream = new HttpsBinaryStream(UaMessageEncoding.EncodeMessage(new GetEndpointsRequest()));
        byte[]? response = null;
        await fixture.Transport.ProcessAsync(stream, declared, null, (body, _) => { response = body.ToArray(); return ValueTask.CompletedTask; }, fixture.Budget.Token);
        Assert.That(HttpsServerFixture.Decode(response!).ResponseHeader.ServiceResult, Is.EqualTo(declared == long.MaxValue ? UaStatusCodes.BadRequestTooLarge : UaStatusCodes.BadDecodingError));
        if (declared == long.MaxValue) Assert.That(stream.Reads, Is.Zero);
    }

    /// <summary>协议前置拒绝发生在正文读取之前，路径和查询必须同时匹配，不通过自动重定向补救。</summary>
    [TestCase("method", HttpStatusCode.MethodNotAllowed, TestName = "HttpsEndpoint_RejectGet")]
    [TestCase("path", HttpStatusCode.NotFound, TestName = "HttpsEndpoint_RejectWrongPath")]
    [TestCase("query", HttpStatusCode.NotFound, TestName = "HttpsEndpoint_RejectWrongQuery")]
    [TestCase("media", HttpStatusCode.UnsupportedMediaType, TestName = "HttpsEndpoint_RejectJson")]
    [TestCase("policies", HttpStatusCode.BadRequest, TestName = "HttpsEndpoint_RejectMultiplePolicies")]
    [TestCase("lengths", HttpStatusCode.BadRequest, TestName = "HttpsEndpoint_RejectMultipleLengths")]
    [TestCase("framing", HttpStatusCode.BadRequest, TestName = "HttpsEndpoint_RejectConflictingFraming")]
    public async Task EndpointValidationRejectsBeforeReadingTheBody(string fault, HttpStatusCode expected)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync();
        var request = new TouchSocket.Http.HttpRequest
        {
            Method = fault == "method" ? TouchSocket.Http.HttpMethod.Get : TouchSocket.Http.HttpMethod.Post,
            URL = (fault == "path" ? "/other" : "/ua/binary") + (fault == "query" ? "?tenant=wrong" : "?tenant=server"),
            ContentType = fault == "media" ? "application/json" : UaHttpsServerTransport.ContentType
        };
        if (fault == "policies")
        {
            request.Headers.Add(UaHttpsServerTransport.SecurityPolicyHeader, UaSecurityPolicies.None);
            request.Headers.Add(UaHttpsServerTransport.SecurityPolicyHeader, UaSecurityPolicies.Basic256Sha256);
        }
        if (fault is "lengths" or "framing") request.ContentLength = 10;
        if (fault == "lengths") request.Headers.Add(TouchSocket.Http.HttpHeaders.ContentLength, "10");
        if (fault == "framing") request.IsChunk = true;
        Assert.That(new UaHttpsEndpoint(fixture.Transport).ValidateRequest(request), Is.EqualTo(expected));
    }

    /// <summary>原始Binary输入只在测试边界复制响应，不直接调用业务处理器。</summary>
    private static async Task<IUaServiceResponse> RawAsync(HttpsServerFixture fixture, byte[] bytes, string? policy = null)
    {
        using var input = new MemoryStream(bytes);
        byte[]? result = null;
        await fixture.Transport.ProcessAsync(input, bytes.Length, policy, (body, _) => { result = body.ToArray(); return ValueTask.CompletedTask; }, fixture.Budget.Token);
        return HttpsServerFixture.Decode(result!);
    }
}
