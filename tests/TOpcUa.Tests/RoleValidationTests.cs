using System;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>损坏配置的每个语义分区必须准确拒绝并保持旧快照，恶意原文不进入用例显示名。</summary>
public sealed class RoleValidationTests
{
    /// <summary>每个分区改变一项独立规则、端点或数组不变量，合法后继更新证明失败未破坏目录。</summary>
    [TestCase("unknown-kind", UaStatusCodes.BadInvalidArgument)]
    [TestCase("username-empty", UaStatusCodes.BadInvalidArgument)]
    [TestCase("role-empty", UaStatusCodes.BadInvalidArgument)]
    [TestCase("group-empty", UaStatusCodes.BadInvalidArgument)]
    [TestCase("application-relative", UaStatusCodes.BadInvalidArgument)]
    [TestCase("anonymous-text", UaStatusCodes.BadInvalidArgument)]
    [TestCase("authenticated-text", UaStatusCodes.BadInvalidArgument)]
    [TestCase("trusted-text", UaStatusCodes.BadInvalidArgument)]
    [TestCase("hex-lowercase", UaStatusCodes.BadInvalidArgument)]
    [TestCase("hex-spaces", UaStatusCodes.BadInvalidArgument)]
    [TestCase("hex-odd", UaStatusCodes.BadInvalidArgument)]
    [TestCase("subject-unknown", UaStatusCodes.BadInvalidArgument)]
    [TestCase("subject-unterminated", UaStatusCodes.BadInvalidArgument)]
    [TestCase("subject-tail", UaStatusCodes.BadInvalidArgument)]
    [TestCase("subject-empty-segment", UaStatusCodes.BadInvalidArgument)]
    [TestCase("endpoint-empty", UaStatusCodes.BadInvalidArgument)]
    [TestCase("endpoint-mode", UaStatusCodes.BadInvalidArgument)]
    [TestCase("endpoint-relative", UaStatusCodes.BadInvalidArgument)]
    [TestCase("application-case-duplicate", UaStatusCodes.BadAlreadyExists)]
    [TestCase("identity-duplicate", UaStatusCodes.BadAlreadyExists)]
    [TestCase("endpoint-duplicate", UaStatusCodes.BadAlreadyExists)]
    [TestCase("identity-null", UaStatusCodes.BadInvalidArgument)]
    [TestCase("endpoint-null", UaStatusCodes.BadInvalidArgument)]
    [TestCase("application-null", UaStatusCodes.BadInvalidArgument)]
    [TestCase("array-null", UaStatusCodes.BadInvalidArgument)]
    [TestCase("unicode-surrogate", UaStatusCodes.BadInvalidArgument)]
    [TestCase("control-character", UaStatusCodes.BadInvalidArgument)]
    public async Task InvalidPartitionsCannotReplaceThePreviouslyPublishedConfiguration(string partition, uint expected)
    {
        await using var server = new UaServer(); var id = server.Roles.AddRole("Validation"); server.Roles.AddIdentity(id, RoleManagementTests.Rule("original"));
        var configuration = partition switch
        {
            "unknown-kind" => WithRule((IdentityCriteriaType)int.MaxValue, "x"),
            "username-empty" => WithRule(IdentityCriteriaType.UserName, string.Empty),
            "role-empty" => WithRule(IdentityCriteriaType.Role, string.Empty),
            "group-empty" => WithRule(IdentityCriteriaType.GroupId, string.Empty),
            "application-relative" => WithRule(IdentityCriteriaType.Application, "relative"),
            "anonymous-text" => WithRule(IdentityCriteriaType.Anonymous, "x"),
            "authenticated-text" => WithRule(IdentityCriteriaType.AuthenticatedUser, "x"),
            "trusted-text" => WithRule(IdentityCriteriaType.TrustedApplication, "x"),
            "hex-lowercase" => WithRule(IdentityCriteriaType.Thumbprint, "aa"),
            "hex-spaces" => WithRule(IdentityCriteriaType.Thumbprint, "AA BB"),
            "hex-odd" => WithRule(IdentityCriteriaType.Thumbprint, "A"),
            "subject-unknown" => WithRule(IdentityCriteriaType.X509Subject, "Unknown=\"x\""),
            "subject-unterminated" => WithRule(IdentityCriteriaType.X509Subject, "CN=\"x"),
            "subject-tail" => WithRule(IdentityCriteriaType.X509Subject, "CN=\"x\"tail"),
            "subject-empty-segment" => WithRule(IdentityCriteriaType.X509Subject, "CN=\"x\"/"),
            "endpoint-empty" => new() { Endpoints = new[] { new EndpointType() } },
            "endpoint-mode" => new() { Endpoints = new[] { new EndpointType { SecurityMode = (MessageSecurityMode)int.MaxValue } } },
            "endpoint-relative" => new() { Endpoints = new[] { new EndpointType { EndpointUrl = "relative" } } },
            "application-case-duplicate" => new() { Applications = new[] { "urn:app", "urn:app" } },
            "identity-duplicate" => new() { Identities = new[] { RoleManagementTests.Rule("same"), RoleManagementTests.Rule("same") } },
            "endpoint-duplicate" => new() { Endpoints = new[] { new EndpointType { SecurityMode = MessageSecurityMode.None }, new EndpointType { SecurityMode = MessageSecurityMode.None, EndpointUrl = string.Empty } } },
            "identity-null" => new() { Identities = new IdentityMappingRuleType[] { null! } },
            "endpoint-null" => new() { Endpoints = new EndpointType[] { null! } },
            "application-null" => new() { Applications = new string[] { null! } },
            "array-null" => new() { Identities = null! },
            "unicode-surrogate" => WithRule(IdentityCriteriaType.UserName, "\ud800"),
            _ => WithRule(IdentityCriteriaType.UserName, "user\u0000")
        };
        var version = server.AddressSpace.ModelVersion; RoleManagementTests.Failure(() => server.Roles.Configure(id, configuration), expected);
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version)); Assert.That(server.Roles.TryGet(id, out var original), Is.True);
        Assert.That(original!.Configuration.Identities, Has.Length.EqualTo(1)); Assert.That(original.Configuration.Identities[0].Criteria, Is.EqualTo("original"));
        server.Roles.Configure(id, WithRule(IdentityCriteriaType.UserName, "recovered"));
        Assert.That(server.Roles.TryGet(id, out var recovered), Is.True); Assert.That(recovered!.Configuration.Identities[0].Criteria, Is.EqualTo("recovered"));
    }

    /// <summary>UTF8字节预算在准确边界区分多字节文本，超限不会消耗名称或丢失旧映射。</summary>
    [Test]
    public async Task TextBudgetsCountStrictUtf8BytesAndPreserveTheExactBoundary()
    {
        await using var server = new UaServer { RoleOptions = new() { MaximumTextBytes = 4 } }; var id = server.Roles.AddRole("R");
        server.Roles.AddIdentity(id, RoleManagementTests.Rule("aéx"));
        RoleManagementTests.Failure(() => server.Roles.AddIdentity(id, RoleManagementTests.Rule("aéxy")), UaStatusCodes.BadEncodingLimitsExceeded);
        RoleManagementTests.Failure(() => server.Roles.AddRole("你好"), UaStatusCodes.BadEncodingLimitsExceeded);
        RoleManagementTests.Failure(() => server.Roles.AddRole("\ud800"), UaStatusCodes.BadInvalidArgument);
        Assert.That(server.Roles.TryGet(id, out var role), Is.True); Assert.That(role!.Configuration.Identities[0].Criteria, Is.EqualTo("aéx"));
        var unicode = server.Roles.AddRole("你"); Assert.That(server.Roles.TryGet(unicode, out var created), Is.True); Assert.That(created!.BrowseName.Name, Is.EqualTo("你"));
    }

    /// <summary>全局角色容量、必需映射容量及文本上界在真正操作前验证，失败配置不新增角色。</summary>
    [TestCase("roles-low")]
    [TestCase("roles-high")]
    [TestCase("mappings-low")]
    [TestCase("mappings-high")]
    [TestCase("text-low")]
    [TestCase("text-high")]
    public async Task InvalidOptionsAreRejectedBeforeCreatingAnyCustomRole(string partition)
    {
        var options = partition switch
        {
            "roles-low" => new UaRoleOptions { MaximumRoles = 8 },
            "roles-high" => new() { MaximumRoles = 1025 },
            "mappings-low" => new() { MaximumMappings = 3 },
            "mappings-high" => new() { MaximumMappings = 65537 },
            "text-low" => new() { MaximumTextBytes = 0 },
            _ => new() { MaximumTextBytes = 1024 * 1024 + 1 }
        };
        await using var server = new UaServer { RoleOptions = options }; var before = server.AddressSpace.ModelVersion;
        Assert.Throws<ArgumentOutOfRangeException>(() => server.Roles.AddRole("NoPartial"));
        Assert.That(server.Roles.GetRoles(), Has.Length.EqualTo(9)); Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(before));
    }

    /// <summary>单规则配置隔离每个输入分区，不让默认空列表提前遮蔽目标验证。</summary>
    private static UaRoleConfiguration WithRule(IdentityCriteriaType type, string criteria) => new() { Identities = new[] { new IdentityMappingRuleType { CriteriaType = type, Criteria = criteria } } };
}
