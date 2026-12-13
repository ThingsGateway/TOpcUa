using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>Compact JSON通过正式HTTPS适配复用原会话和地址空间，错误消息不能提交业务或混入Binary身份。</summary>
public sealed class HttpsJsonServerTests
{
    /// <summary>匿名和用户名均保留原Session及捕获句柄，源生成JSON再激活、真实读写、关闭和后继隔离完整贯通。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task JsonSessionsPreserveIdentityHeadersAndCapturedLifetimes(bool username)
    {
        var accounts = 0;
        await using var fixture = new HttpsServerFixture(new()
        {
            UserNameValidator = (name, password) =>
            { accounts++; return name == "operator" && password.SequenceEqual("json-password"u8); }
        });
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json });
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, Options(fixture) with
        { UserIdentity = username ? new() { UserName = "operator", PasswordUtf8 = "json-password"u8.ToArray() } : null });
        var endpoints = (await client.GetEndpointsAsync(new() { ProfileUris = new[] { UaHttpsServerTransport.JsonTransportProfileUri } }, fixture.Budget.Token)).Endpoints!;
        Assert.That(endpoints, Has.Length.EqualTo(1));
        Assert.That((endpoints[0].TransportProfileUri, endpoints[0].SecurityMode, endpoints[0].SecurityPolicyUri),
            Is.EqualTo(("http://opcfoundation.org/UA-Profile/Transport/https-uajson", MessageSecurityMode.None, UaSecurityPolicies.None)));
        Assert.That((await client.GetEndpointsAsync(new() { ProfileUris = new[] { UaHttpsServerTransport.TransportProfileUri } }, fixture.Budget.Token)).Endpoints, Is.Empty);
        await client.OpenSessionAsync(fixture.Budget.Token);
        var token = client.AuthenticationToken; var session = client.SessionId; var captured = client.CaptureSession();
        await Task.WhenAll(client.ReactivateSessionAsync(fixture.Budget.Token).AsTask(), client.ReactivateSessionAsync(fixture.Budget.Token).AsTask());
        Assert.That(client.AuthenticationToken, Is.EqualTo(token)); Assert.That(client.SessionId, Is.EqualTo(session));
        Assert.That(accounts, Is.EqualTo(username ? 3 : 0));
        var request = HttpsServerFixture.ReadValue();
        var original = new RequestHeader { AuthenticationToken = new("unrelated", 1), RequestHandle = uint.MaxValue };
        request.RequestHeader = original;
        var values = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => captured.ReadAsync(request, fixture.Budget.Token).AsTask()));
        Assert.That(values.Select(HttpsClientTests.Value), Is.All.EqualTo(10));
        Assert.That(values.Select(value => value.ResponseHeader.RequestHandle).Distinct().Count(), Is.EqualTo(8));
        Assert.That(request.RequestHeader, Is.SameAs(original)); Assert.That(original.RequestHandle, Is.EqualTo(uint.MaxValue));
        Assert.That(original.AuthenticationToken, Is.EqualTo(new UaNodeId("unrelated", 1)));
        Assert.That((await captured.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(73)) } }
        }, fixture.Budget.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(request, fixture.Budget.Token)), Is.EqualTo(73));
        await client.CloseSessionAsync(fixture.Budget.Token);
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.Not.EqualTo(token));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(request, fixture.Budget.Token)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(request, fixture.Budget.Token)), Is.EqualTo(73));
    }

    /// <summary>None/JSON保留独立RSA和增强ECC用户签名，拒绝的账户不消费挑战且原Token可重新证明恢复。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.ECC_nistP384_AesGcm)]
    public async Task IndependentCertificateUsersKeepTheirOriginalJsonSession(string policy)
    {
        await using var fixture = new HttpsCertificateUserFixture(policy);
        await fixture.Server.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json, UserCertificateSecurityPolicyUri = policy },
            HttpsCertificateUserFixture.Endpoint.AbsoluteUri);
        using var http = fixture.Server.CreateClient();
        var options = fixture.Options();
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, options with
        { Transport = options.Transport with { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = fixture.Server.Server.AddressSpace.TextEncodingContext } });
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var token = client.AuthenticationToken;
        fixture.AcceptUser = false;
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await client.ReactivateSessionAsync(fixture.Server.Budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        fixture.AcceptUser = true;
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(token)); Assert.That(fixture.UserCalls, Is.EqualTo(3));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
        await client.CloseSessionAsync(fixture.Server.Budget.Token);
    }

    /// <summary>地址空间新URI会更新后续JSON目录；读取标准NamespaceArray后新文本快照可沿原Token继续访问新节点。</summary>
    [Test]
    public async Task NamespaceSnapshotsRefreshWithoutRecreatingTheServerSession()
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json });
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, Options(fixture));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var originalToken = client.AuthenticationToken;
        var old = fixture.Server.AddressSpace.TextEncodingContext;
        var ns = fixture.Server.AddressSpace.RegisterNamespace("urn:json:added");
        var id = new UaNodeId("Added", ns);
        fixture.Server.AddressSpace.AddNode(new(id, NodeClass.Variable, new(ns, "Added"), default, UaNodeIds.NodeId,
            new(new UaVariant(UaBuiltInType.NodeId, id))));
        var directory = await client.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray,
            AttributeId = UaAttributeIds.Value } }
        }, fixture.Budget.Token);
        var uris = (string[])directory.Results!.Single().Value!.Value.Value!;
        Assert.That(uris[ns], Is.EqualTo("urn:json:added")); Assert.That(old.NamespaceUris, Does.Not.Contain("urn:json:added"));
        await using var refreshed = new UaHttpsTransport(new(HttpsServerFixture.EndpointUrl), http, new()
        {
            MessageEncoding = UaServiceMessageEncoding.Json,
            JsonContext = new(uris),
            AuthenticationToken = originalToken
        });
        var response = await refreshed.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } }, fixture.Budget.Token);
        Assert.That(response.Results!.Single().Value!.Value.Value, Is.EqualTo(id));
        Assert.That(client.AuthenticationToken, Is.EqualTo(originalToken));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>完整解码失败时不允许首个Write提前提交；仅无歧义有效公共头能回显关联，原Session和后继仍可用。</summary>
    [TestCase("field", 41u)]
    [TestCase("duplicate-handle", 0u)]
    [TestCase("duplicate-header", 0u)]
    [TestCase("tail", 0u)]
    public async Task InvalidWriteCannotPartiallyCommitAndOnlyUnambiguousHandlesAreEchoed(string invalid, uint expectedHandle)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json });
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, Options(fixture));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var write = new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(999)) }, new WriteValue { NodeId = HttpsServerFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(998)) } }
        };
        var body = Encoding.UTF8.GetString(UaJsonEncoding.EncodeRequest(write, new() { RequestHandle = 41, AuthenticationToken = client.AuthenticationToken },
            fixture.Server.AddressSpace.TextEncodingContext));
        body = invalid switch
        {
            "field" => body.Replace("998", "\"bad-int32\"", StringComparison.Ordinal),
            "duplicate-handle" => body.Replace("\"RequestHandle\":41", "\"RequestHandle\":41,\"RequestHandle\":42", StringComparison.Ordinal),
            "duplicate-header" => body[..^1] + ",\"RequestHeader\":{\"RequestHandle\":42}}",
            _ => body + "{}"
        };
        var fault = await RawAsync(fixture, Encoding.UTF8.GetBytes(body));
        Assert.That(fault, Is.TypeOf<ServiceFault>()); Assert.That(fault.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(fault.ResponseHeader.RequestHandle, Is.EqualTo(expectedHandle));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>JSON不可混用Binary媒体、未知应用策略或UASC；拒绝后同一入口仍可正常发现及建立会话。</summary>
    [TestCase("binary-media")]
    [TestCase("plain-json")]
    [TestCase("policy")]
    [TestCase("open")]
    [TestCase("close")]
    public async Task EncodingAndSecurityAdmissionCannotDowngradeTheEndpoint(string invalid)
    {
        await using var fixture = new HttpsServerFixture();
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json });
        using var http = fixture.CreateClient();
        if (invalid is "binary-media" or "plain-json")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, HttpsServerFixture.EndpointUrl)
            { Content = new ByteArrayContent(UaJsonEncoding.EncodeMessage(new GetEndpointsRequest())) };
            request.Content.Headers.ContentType = new(invalid == "binary-media" ? "application/octet-stream" : "application/json");
            using var response = await http.SendAsync(request, fixture.Budget.Token);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        }
        else
        {
            IUaServiceRequest request = invalid == "policy" ? new CreateSessionRequest() : invalid == "open" ? new OpenSecureChannelRequest() : new CloseSecureChannelRequest();
            var fault = await RawAsync(fixture, UaJsonEncoding.EncodeRequest(request, new() { RequestHandle = 47 }),
                invalid == "policy" ? UaSecurityPolicies.Basic256Sha256 : null);
            Assert.That(fault.ResponseHeader.RequestHandle, Is.EqualTo(47));
            Assert.That(fault.ResponseHeader.ServiceResult, Is.EqualTo(invalid == "policy" ? UaStatusCodes.BadSecurityPolicyRejected : UaStatusCodes.BadServiceUnsupported));
        }
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, Options(fixture));
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>JSON模式不能把应用Sign配置悄悄降为None；服务器构造拒绝不消费正常启动机会。</summary>
    [Test]
    public async Task JsonApplicationSecurityRejectionLeavesTheRuntimeAvailable()
    {
        await using var fixture = new HttpsServerFixture();
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await fixture.StartAsync(new()
        { MessageEncoding = UaServiceMessageEncoding.Json, RequireClientCertificate = true })))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        await fixture.StartAsync(new() { MessageEncoding = UaServiceMessageEncoding.Json });
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(new(HttpsServerFixture.EndpointUrl), http, Options(fixture));
        await client.OpenSessionAsync(fixture.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>从同一服务器实际目录固定JSON配置，测试没有把不同命名空间当作同一节点。</summary>
    internal static UaHttpsClientOptions Options(HttpsServerFixture fixture) => new()
    {
        Transport = new() { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = fixture.Server.AddressSpace.TextEncodingContext }
    };

    /// <summary>通过正式有界入口提交独立JSON载荷，故障本身也必须使用JSON信封和完整响应头。</summary>
    private static async Task<IUaServiceResponse> RawAsync(HttpsServerFixture fixture, byte[] body, string? policy = null)
    {
        using var input = new MemoryStream(body);
        byte[]? output = null;
        await fixture.Transport.ProcessAsync(input, body.Length, policy, (result, _) => { output = result.ToArray(); return ValueTask.CompletedTask; }, fixture.Budget.Token);
        return (IUaServiceResponse)UaJsonEncoding.DecodeMessage(output!, fixture.Server.AddressSpace.TextEncodingContext);
    }
}
