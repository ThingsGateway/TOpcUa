using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>HTTPS的Sign端点保留准确UA模式，TLS仍加密消息且应用/用户证明及原叶绑定完整执行。</summary>
public sealed class HttpsSignTests
{
    /// <summary>九条经典策略交叉三种身份，全部经过真实服务入口并保持准确Sign广告。</summary>
    public static IEnumerable<TestCaseData> ClassicIdentities => Cases(false);

    /// <summary>十条增强策略交叉三种身份，不支持整个应用密码计划的平台明确记录拒绝行。</summary>
    public static IEnumerable<TestCaseData> EnhancedIdentities => Cases(true);

    /// <summary>借用已定义的十九条策略身份，只改变本批Sign与用户组合的唯一报告名称。</summary>
    private static IEnumerable<TestCaseData> Cases(bool enhanced)
    {
        foreach (var item in HttpsCertificateUserTests.Policies)
        {
            var uri = (string)item.Arguments[0]!;
            var policy = UaSecurityPolicy.Resolve(uri);
            if (policy.AuthenticatedEncryption != enhanced) continue;
            foreach (var type in new[] { UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.Certificate })
                yield return new TestCaseData(uri, type).SetName("HttpsSign_" + uri[(uri.LastIndexOf('#') + 1)..] + "_" + type
                    + (policy.IsSupported ? string.Empty : "_PlatformRejection"));
        }
    }

    /// <summary>经典RSA/ECC三身份在Sign广告下完成原会话并发再激活、实际写读及关闭，不降为None或改广告模式。</summary>
    [TestCaseSource(nameof(ClassicIdentities))]
    public async Task ClassicSignPreservesTheOriginalSessionAndAllUserProofs(string uri, UserTokenType type)
    {
        using var pki = new SecurityHandshakeFixture();
        var policy = UaSecurityPolicy.Resolve(uri);
        using var application = policy is UaEccSecurityPolicy eccClient ? pki.Certificates.CreateEllipticApplication(eccClient.Curve, SecurityHandshakeFixture.ClientUri)
            : new X509Certificate2(pki.ClientCertificate);
        using var remote = policy is UaEccSecurityPolicy eccServer ? pki.Certificates.CreateEllipticApplication(eccServer.Curve, SecurityHandshakeFixture.ServerUri)
            : new X509Certificate2(pki.ServerCertificate);
        using var user = policy is UaEccSecurityPolicy eccUser ? pki.Certificates.CreateEllipticApplication(eccUser.Curve, uri: null)
            : pki.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
        var accounts = 0;
        await using var fixture = new HttpsServerFixture(new(SecurityHandshakeFixture.ServerUri, pki.Clock)
        {
            Security = new()
            {
                ApplicationCertificate = remote,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(remote, pki.Certificates.Issuer),
                CertificateValidator = pki.Validator,
                SecurityPolicyUri = uri,
                SecurityMode = MessageSecurityMode.Sign
            },
            UserNameValidator = (name, secret) => name == "operator" && secret.SequenceEqual("sign-password"u8),
            UserCertificateAuthentication = new()
            {
                CertificateValidator = new(new()
                {
                    TrustedCertificates = new[] { pki.Certificates.Root },
                    IssuerCertificates = new[] { pki.Certificates.Issuer },
                    CheckRevocation = false,
                    TimeProvider = pki.Clock
                }),
                Validator = certificate => { accounts++; return certificate.RawDataMemory.Span.SequenceEqual(user.RawDataMemory.Span); }
            }
        })
        { TlsClientCertificate = application };
        await fixture.StartAsync(new() { RequireClientCertificate = true }, HttpsEnhancedFixture.Endpoint.AbsoluteUri);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Transport = new() { TimeProvider = pki.Clock },
            Security = new()
            {
                ApplicationCertificate = application,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(application, pki.Certificates.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(remote, pki.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = pki.Validator,
                SecurityPolicyUri = uri,
                SecurityMode = MessageSecurityMode.Sign
            },
            UserIdentity = type == UserTokenType.UserName ? new() { UserName = "operator", PasswordUtf8 = "sign-password"u8.ToArray() } : null,
            CertificateIdentity = type == UserTokenType.Certificate ? new() { Certificate = user } : null
        });
        await ExerciseAsync(client, fixture);
        Assert.That(accounts, Is.EqualTo(type == UserTokenType.Certificate ? 3 : 0));
    }

    /// <summary>增强Sign保留真实TLS双叶绑定、独立应用叶和三种用户证明，原Token和捕获句柄连续使用。</summary>
    [TestCaseSource(nameof(EnhancedIdentities))]
    public async Task EnhancedSignPreservesTlsBindingAndOriginalSessionTraffic(string uri, UserTokenType type)
    {
        await using var fixture = new HttpsEnhancedFixture(uri, MessageSecurityMode.Sign);
        using var http = fixture.Server.CreateClient();
        if (!fixture.Policy.IsSupported)
        {
            Assert.That(Assert.Throws<UaException>(() => new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(type)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            return;
        }
        await fixture.StartAsync();
        Assert.That(fixture.ValidateTls(), Is.True);
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(type));
        await ExerciseAsync(client, fixture.Server);
    }

    /// <summary>实际端点模式参与角色匹配，错误模式拒绝；准确Sign或SignAndEncrypt规则可立即授权原会话。</summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task EndpointRolesRequireTheExactAdvertisedMode(MessageSecurityMode mode)
    {
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.RSA_DH_AesGcm, mode);
        var server = fixture.Server.Server;
        var role = server.Roles.AddRole("ExactHttpsMode");
        var endpoint = new EndpointType
        {
            EndpointUrl = HttpsEnhancedFixture.Endpoint.AbsoluteUri,
            SecurityMode = mode == MessageSecurityMode.Sign ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.Sign,
            SecurityPolicyUri = fixture.Policy.Uri,
            TransportProfileUri = UaHttpsServerTransport.TransportProfileUri
        };
        server.Roles.Configure(role, new()
        {
            Identities = new[] { new IdentityMappingRuleType
            { CriteriaType = IdentityCriteriaType.Application, Criteria = SecurityHandshakeFixture.ClientUri } },
            Endpoints = new[] { endpoint },
            EndpointsExclude = false
        });
        var protectedId = new UaNodeId("HttpsExactMode", 1);
        server.AddressSpace.AddNode(new(protectedId, NodeClass.Variable, new(1, "Protected"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(97)), options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } } }));
        await fixture.StartAsync(); fixture.ValidateTls();
        using var http = fixture.Server.CreateClient();
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options());
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken;
        var read = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = protectedId, AttributeId = UaAttributeIds.Value } } };
        Assert.That((await client.ReadAsync(read, fixture.Server.Budget.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.Roles.RemoveEndpoint(role, endpoint);
        endpoint.SecurityMode = mode;
        server.Roles.AddEndpoint(role, endpoint);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, fixture.Server.Budget.Token)), Is.EqualTo(97));
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>即使策略和叶完全相同，客户端也不能把不同UA模式视为相同端点，失败不得发送用户身份。</summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task MismatchedModeCannotSendSessionCredentials(MessageSecurityMode serverMode)
    {
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.RSA_DH_AesGcm, serverMode);
        await fixture.StartAsync(); fixture.ValidateTls();
        var probe = new HttpsSessionProbe(fixture.Server);
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        var options = fixture.Options(UserTokenType.UserName);
        await using var wrong = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(UserTokenType.UserName,
            serverMode == MessageSecurityMode.Sign ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.Sign));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await wrong.OpenSessionAsync(fixture.Server.Budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>(), Is.Empty);
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty);
        await using var valid = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, options);
        await valid.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(HttpsClientTests.Value(await valid.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>准确检查广告、原身份、三轮挑战和真实写读；旧捕获句柄不能在关闭后发起业务。</summary>
    private static async Task ExerciseAsync(UaHttpsClient client, HttpsServerFixture fixture)
    {
        Assert.That((await client.GetEndpointsAsync(new(), fixture.Budget.Token)).Endpoints!.Single().SecurityMode, Is.EqualTo(MessageSecurityMode.Sign));
        await client.OpenSessionAsync(fixture.Budget.Token);
        var original = client.AuthenticationToken; var session = client.SessionId; var captured = client.CaptureSession();
        await Task.WhenAll(client.ReactivateSessionAsync(fixture.Budget.Token).AsTask(), client.ReactivateSessionAsync(fixture.Budget.Token).AsTask());
        Assert.That(client.AuthenticationToken, Is.EqualTo(original)); Assert.That(client.SessionId, Is.EqualTo(session));
        Assert.That((await captured.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(98)) } }
        }, fixture.Budget.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)), Is.EqualTo(98));
        await client.CloseSessionAsync(fixture.Budget.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }
}
