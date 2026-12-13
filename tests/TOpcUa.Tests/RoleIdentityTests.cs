using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>从现有认证上下文观察九种规则、通道限制、动态claims、缓存换代及同角色权限求交。</summary>
public sealed class RoleIdentityTests
{
    /// <summary>每条数据只改变一个身份分区，实际角色通过受限变量的Read权限体现。</summary>
    [TestCase(IdentityCriteriaType.Anonymous, UserTokenType.Anonymous, true)]
    [TestCase(IdentityCriteriaType.Anonymous, UserTokenType.UserName, false)]
    [TestCase(IdentityCriteriaType.AuthenticatedUser, UserTokenType.Anonymous, false)]
    [TestCase(IdentityCriteriaType.AuthenticatedUser, UserTokenType.UserName, true)]
    [TestCase(IdentityCriteriaType.AuthenticatedUser, UserTokenType.Certificate, true)]
    [TestCase(IdentityCriteriaType.UserName, UserTokenType.UserName, true)]
    [TestCase(IdentityCriteriaType.UserName, UserTokenType.Anonymous, false)]
    [TestCase(IdentityCriteriaType.UserName, UserTokenType.Certificate, false)]
    public async Task TokenKindsCannotImpersonateAnotherIdentityCriterion(IdentityCriteriaType kind, UserTokenType tokenType, bool expected)
    {
        await using var server = new UaServer(); var role = server.Roles.AddRole("Selected");
        server.Roles.AddIdentity(role, new() { CriteriaType = kind, Criteria = kind == IdentityCriteriaType.UserName ? "reader" : string.Empty });
        var variable = Variable(server.AddressSpace, role); var context = Context(server, tokenType);
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(expected ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied));
        if (kind == IdentityCriteriaType.UserName)
        {
            Assert.That(Context(server, tokenType, subject: "Reader").Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Assert.That(Context(server, tokenType, subject: "reader/other").Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
    }

    /// <summary>应用身份规则要求验证过的签名通道，None会话自述相同URI也不能授予。</summary>
    [TestCase(IdentityCriteriaType.Application, MessageSecurityMode.None, false, false)]
    [TestCase(IdentityCriteriaType.Application, MessageSecurityMode.Sign, false, false)]
    [TestCase(IdentityCriteriaType.Application, MessageSecurityMode.Sign, true, true)]
    [TestCase(IdentityCriteriaType.Application, MessageSecurityMode.SignAndEncrypt, true, true)]
    [TestCase(IdentityCriteriaType.TrustedApplication, MessageSecurityMode.None, true, false)]
    [TestCase(IdentityCriteriaType.TrustedApplication, MessageSecurityMode.Sign, true, true)]
    public async Task ApplicationCriteriaUseTheProvenChannelAndExactApplicationUri(IdentityCriteriaType kind, MessageSecurityMode mode, bool trusted, bool expected)
    {
        await using var server = new UaServer(); var role = server.Roles.AddRole("Application");
        server.Roles.AddIdentity(role, new() { CriteriaType = kind, Criteria = kind == IdentityCriteriaType.Application ? "urn:proven" : string.Empty });
        var variable = Variable(server.AddressSpace, role); var identity = Identity(mode, trusted, "urn:proven");
        var context = Context(server, UserTokenType.Anonymous, identity);
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(expected ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied));
        if (kind == IdentityCriteriaType.Application)
        {
            Assert.That(Context(server, UserTokenType.Anonymous, Identity(mode, trusted, "urn:other")).Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Assert.That(Context(server, UserTokenType.UserName, identity).Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Assert.That(Context(server, UserTokenType.Certificate, identity).Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
    }

    /// <summary>空列表不筛选，非空应用筛选先要求真实签名，包含/排除两方向与现有上下文同步生效。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ApplicationListsAndTheirExcludeFlagImmediatelyChangeExistingAccess(bool exclude)
    {
        await using var server = new UaServer(); var role = server.Roles.AddRole("Applications"); var variable = Variable(server.AddressSpace, role);
        var context = Context(server, UserTokenType.UserName, Identity(MessageSecurityMode.Sign, true, "urn:proven"));
        var unsigned = Context(server, UserTokenType.UserName, Identity(MessageSecurityMode.None, false, "urn:proven"));
        var configuration = new UaRoleConfiguration { Identities = new[] { RoleManagementTests.Rule("reader") }, ApplicationsExclude = exclude };
        server.Roles.Configure(role, configuration); Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.Roles.Configure(role, configuration with { Applications = new[] { "urn:proven" } });
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(exclude ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.Good));
        Assert.That(unsigned.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.Roles.Configure(role, configuration with { Applications = new[] { "urn:other" } });
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(exclude ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied));
        server.Roles.Configure(role, configuration); Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>端点每个默认字段只在匹配时作通配，存储等价精确区分窄规则和宽规则。</summary>
    [TestCase("url")]
    [TestCase("mode")]
    [TestCase("policy")]
    [TestCase("transport")]
    public async Task EndpointWildcardsAndExactStorageEqualityHaveDifferentContracts(string field)
    {
        await using var server = new UaServer(); var role = server.Roles.AddRole("Endpoints"); var variable = Variable(server.AddressSpace, role);
        var identity = Identity(MessageSecurityMode.Sign, true, "urn:proven"); var context = Context(server, UserTokenType.UserName, identity);
        var endpoint = field switch
        {
            "url" => new EndpointType { EndpointUrl = identity.Endpoint.EndpointUrl },
            "mode" => new() { SecurityMode = MessageSecurityMode.Sign },
            "policy" => new() { SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 },
            _ => new() { TransportProfileUri = UaEndpointSelector.TcpBinaryTransportProfile }
        };
        var configuration = new UaRoleConfiguration { Identities = new[] { RoleManagementTests.Rule("reader") }, Endpoints = new[] { endpoint }, EndpointsExclude = false };
        server.Roles.Configure(role, configuration); Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.Roles.Configure(role, configuration with { EndpointsExclude = true }); Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var mismatched = field switch
        {
            "url" => new EndpointType { EndpointUrl = "opc.tcp://other:4840" },
            "mode" => new() { SecurityMode = MessageSecurityMode.SignAndEncrypt },
            "policy" => new() { SecurityPolicyUri = UaSecurityPolicies.None },
            _ => new() { TransportProfileUri = "urn:other:transport" }
        };
        server.Roles.Configure(role, configuration with { Endpoints = new[] { mismatched } }); Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var wider = new EndpointType { SecurityMode = MessageSecurityMode.Sign }; var narrower = new EndpointType { SecurityMode = MessageSecurityMode.Sign, SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 };
        server.Roles.Configure(role, configuration with { Endpoints = new[] { wider, narrower } });
        server.Roles.RemoveEndpoint(role, wider); Assert.That(server.Roles.TryGet(role, out var remaining), Is.True);
        Assert.That(remaining!.Configuration.Endpoints, Has.Length.EqualTo(1)); Assert.That(remaining.Configuration.Endpoints[0].SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.Basic256Sha256));
    }

    /// <summary>claims按当前受信提供方裁决，带签发者规则要求iss和角色同时命中，已有上下文不缓存撤权。</summary>
    [TestCase(IdentityCriteriaType.Role)]
    [TestCase(IdentityCriteriaType.GroupId)]
    public async Task ClaimsAreDynamicCaseSensitiveAndCannotBeInferredFromTheSubject(IdentityCriteriaType kind)
    {
        UaRoleClaims? claims = null;
        await using var server = new UaServer { RoleOptions = new() { ResolveClaims = _ => claims } };
        var role = server.Roles.AddRole("Claims"); var variable = Variable(server.AddressSpace, role); var context = Context(server, UserTokenType.UserName);
        server.Roles.AddIdentity(role, new() { CriteriaType = kind, Criteria = kind == IdentityCriteriaType.Role ? "urn:issuer/reader" : "group" });
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        claims = new() { Issuer = "urn:issuer", Roles = new[] { "reader" }, Groups = new[] { "group" } };
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        claims = kind == IdentityCriteriaType.Role ? claims with { Issuer = "urn:other" } : claims with { Groups = new[] { "Group" } };
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        if (kind == IdentityCriteriaType.Role)
        {
            server.Roles.Configure(role, new() { Identities = new[] { new IdentityMappingRuleType { CriteriaType = kind, Criteria = "reader" } } });
            Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        }
        claims = null; Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>CustomConfiguration必须显式启用并经宿主裁决，空规则列表不会自动变成通配身份。</summary>
    [Test]
    public async Task EmptyCustomConfigurationRequiresAnExplicitCurrentHostGrant()
    {
        var granted = false;
        await using var server = new UaServer { RoleOptions = new() { ResolveCustomRole = (user, _) => granted && user.Subject == "reader" } };
        var role = server.Roles.AddRole("Custom"); var variable = Variable(server.AddressSpace, role); var context = Context(server, UserTokenType.UserName);
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        granted = true; Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.Roles.Configure(role, new() { CustomConfiguration = true }); Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        granted = false; Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        granted = true; Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>同一授权及其已有订阅上下文在规则换代后立即撤权、恢复，并在原角色根被替代时停用旧许可。</summary>
    [Test]
    public async Task ExistingAuthorizationAndSubscriptionCachesFollowRuleAndModelGenerations()
    {
        await using var server = new UaServer(); var role = server.Roles.AddRole("Changing"); var variable = Variable(server.AddressSpace, role);
        var context = Context(server, UserTokenType.UserName); var subscription = context.ForSubscription();
        server.Roles.AddIdentity(role, RoleManagementTests.Rule("reader"));
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good)); Assert.That(subscription.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.Roles.RemoveIdentity(role, RoleManagementTests.Rule("reader"));
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(subscription.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.Roles.AddIdentity(role, RoleManagementTests.Rule("reader")); Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.AddressSpace.ApplyUpdate(new(new[] { new UaNode(role, NodeClass.Object, new(1, "External"), default) }, new[] { role }));
        Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(subscription.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>坏claims或异常不能回退为匿名许可，之后恢复合法身份时同一上下文可以继续访问。</summary>
    [TestCase("throws")]
    [TestCase("too-many")]
    [TestCase("null-role")]
    [TestCase("bad-unicode")]
    public async Task InvalidClaimsFailClosedAndRecoverWithoutReactivation(string fault)
    {
        var broken = false;
        await using var server = new UaServer
        {
            RoleOptions = new()
            {
                MaximumMappings = 4,
                ResolveClaims = _ => !broken ? new() { Roles = new[] { "reader" } }
            : fault switch
            {
                "throws" => throw new InvalidOperationException("Claims unavailable."),
                "too-many" => new() { Groups = new string[5] },
                "null-role" => new() { Roles = new string[] { null! } },
                _ => new() { Roles = new[] { "\ud800" } }
            }
            }
        };
        var role = server.Roles.AddRole("ClaimsFailure"); server.Roles.Configure(UaNodeIds.WellKnownRoleObserver, new());
        var variable = Variable(server.AddressSpace, role, anonymous: true);
        var context = Context(server, UserTokenType.Anonymous); Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        broken = true; Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        broken = false; Assert.That(context.Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>证书与CA条件只使用验证器最终选中的真实链，原始Subject文本和用户名无法冒充该证明。</summary>
    [TestCase(IdentityCriteriaType.Thumbprint, "leaf")]
    [TestCase(IdentityCriteriaType.Thumbprint, "issuer")]
    [TestCase(IdentityCriteriaType.Thumbprint, "root")]
    [TestCase(IdentityCriteriaType.X509Subject, "leaf")]
    [TestCase(IdentityCriteriaType.X509Subject, "issuer")]
    [TestCase(IdentityCriteriaType.X509Subject, "root")]
    public async Task UserCertificateAndIssuerRulesUseOnlyFullyValidatedChainIdentities(IdentityCriteriaType kind, string source)
    {
        using var fixture = new SecurityHandshakeFixture();
        using var user = fixture.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
        var validator = new UaCertificateValidator(new()
        {
            TrustedCertificates = new[] { fixture.Certificates.Root },
            IssuerCertificates = new[] { fixture.Certificates.Issuer },
            RevocationLists = new ReadOnlyMemory<byte>[] { CertificateFixture.CreateCrl(fixture.Certificates.Root), CertificateFixture.CreateCrl(fixture.Certificates.Issuer) },
            TimeProvider = fixture.Clock
        });
        var proven = new List<UaRoleCertificateIdentity>(); validator.ValidateUserCertificate(user, UaSecurityPolicies.Basic256Sha256,
            certificate => proven.Add(new(certificate.Thumbprint, UaRoleSessionIdentity.Subject(certificate))));
        Assert.That(proven, Has.Count.EqualTo(3)); var expected = source == "leaf" ? user : source == "issuer" ? fixture.Certificates.Issuer : fixture.Certificates.Root;
        var criterion = kind == IdentityCriteriaType.Thumbprint ? expected.Thumbprint : UaRoleSessionIdentity.Subject(expected);
        await using var server = new UaServer(); var role = server.Roles.AddRole("Certificates"); server.Roles.AddIdentity(role, new() { CriteriaType = kind, Criteria = criterion });
        var variable = Variable(server.AddressSpace, role); var endpoint = Identity(MessageSecurityMode.Sign, true, "urn:proven").Endpoint;
        var identity = new UaRoleSessionIdentity(endpoint, true, "urn:proven", proven.ToArray());
        Assert.That(Context(server, UserTokenType.Certificate, identity).Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Context(server, UserTokenType.UserName, identity, criterion).Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(Context(server, UserTokenType.Certificate).Check(variable, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>受限变量与角色没有隐式关系，只有当前角色解析结果可以授予读权限。</summary>
    internal static UaNode Variable(UaAddressSpace space, UaNodeId role, bool anonymous = false)
    {
        var permissions = new List<RolePermissionType> { new() { RoleId = role, Permissions = PermissionType.Read | PermissionType.Browse } };
        if (anonymous) permissions.Add(new() { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = PermissionType.Read });
        var variable = new UaNode(new(Guid.NewGuid(), 1), NodeClass.Variable, new(1, "Protected"), default, UaNodeIds.Int32, new(UaVariant.FromInt32(42)),
            options: new() { RolePermissions = permissions.ToArray() }); space.AddNode(variable); return variable;
    }
    /// <summary>为给定令牌类型、主体和端点身份建立角色匹配上下文。</summary>
    internal static UaAuthorizationContext Context(UaServer server, UserTokenType type, UaRoleSessionIdentity? identity = null, string subject = "reader")
        => new(server.AddressSpace, null, new(type, subject, "urn:proven", new UaNodeId("roles/session", 1)), identity?.Endpoint.SecurityMode ?? MessageSecurityMode.None,
            server.TimeProvider, roleIdentity: identity);
    /// <summary>固定监听信息用于单元匹配；真正认证证明的来源另由TCP用例验证。</summary>
    private static UaRoleSessionIdentity Identity(MessageSecurityMode mode, bool trusted, string application)
        => new(new()
        {
            EndpointUrl = "opc.tcp://localhost:4840/roles",
            SecurityMode = mode,
            SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
            TransportProfileUri = UaEndpointSelector.TcpBinaryTransportProfile
        }, trusted, application);
}
