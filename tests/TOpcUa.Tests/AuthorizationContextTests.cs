using System;
using System.Linq;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 按实际节点访问验证角色交集、动态撤权、声明所有权及安全模式，不以属性赋值冒充权限测试。
/// </summary>
public sealed class AuthorizationContextTests
{
    /// <summary>
    /// 自定义角色与标准隐式角色保持不同身份，避免跨角色求交误放行。
    /// </summary>
    private static readonly UaNodeId Reader = new("reader", 1), Writer = new("writer", 1), Session = new("authorization-session");

    /// <summary>
    /// 重复条目先合并，同角色两层相交后才合并持有角色，其他角色不能补齐被拒绝的同一位。
    /// </summary>
    [Test]
    public void PermissionsIntersectWithinEachRoleBeforeCombiningRoles()
    {
        var space = new UaAddressSpace("urn:authorization-context");
        var node = Variable(space, new UaNodeOptions
        {
            RolePermissions = new[] { Grant(Reader, PermissionType.Read), Grant(Reader, PermissionType.Browse), Grant(Writer, PermissionType.Write) },
            UserRolePermissions = new[] { Grant(Reader, PermissionType.Read | PermissionType.Write), Grant(Writer, PermissionType.Read) }
        });
        var context = Context(space, new UaAuthorizationOptions { ResolveRoles = _ => new[] { Reader, Writer, Reader } });
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(node, PermissionType.Write), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.Check(node, PermissionType.Browse), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.Check(node, PermissionType.Read | PermissionType.Write), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var permissions = context.UserPermissions(node).Select(value => (RolePermissionType)UaMessageEncoding.DecodeExtension(value)!).ToArray();
        Assert.That(permissions.Select(value => value.RoleId), Is.EqualTo(new[] { UaNodeIds.WellKnownRoleAuthenticatedUser, Reader, Writer }));
        Assert.That(permissions.Select(value => value.Permissions), Is.EqualTo(new[] { default(PermissionType), PermissionType.Read, default }));
    }

    /// <summary>
    /// 角色上限本身合法，最后一个角色的实际权限不能因提前截断或边界误判而丢失。
    /// </summary>
    [Test]
    public void MaximumAllowedRolesIncludeTheLastEffectiveRole()
    {
        var space = new UaAddressSpace("urn:maximum-roles");
        var node = Variable(space, new UaNodeOptions { RolePermissions = new[] { Grant(Reader, PermissionType.Read) } });
        var roles = Enumerable.Range(0, UaRolePermissions.MaximumRoles).Select(index => new UaNodeId("role-" + index, 1)).ToArray();
        roles[^1] = Reader;
        var context = Context(space, new UaAuthorizationOptions { ResolveRoles = _ => roles });
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(node, PermissionType.Write), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>
    /// 默认、显式空表和显式非空表分别遵循回退或覆盖规则，标准命名空间不继承应用默认。
    /// </summary>
    [TestCase("missing")]
    [TestCase("empty")]
    [TestCase("override")]
    public void DefaultsAreScopedAndEmptyDeclarationsFallBack(string declaration)
    {
        var space = new UaAddressSpace("urn:authorization-defaults");
        var options = new UaNodeOptions
        {
            RolePermissions = declaration == "missing" ? null : declaration == "empty"
            ? Array.Empty<RolePermissionType>() : new[] { Grant(Reader, PermissionType.Read) }
        };
        var node = Variable(space, options);
        var context = Context(space, new UaAuthorizationOptions
        {
            ResolveRoles = _ => new[] { Reader },
            DefaultRolePermissions = new[] { Grant(Writer, PermissionType.Read) }
        });
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(declaration == "override" ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied));
        var standard = new UaNode(new UaNodeId("standard-namespace"), NodeClass.Variable, new UaQualifiedName(0, "Standard"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(7)));
        space.AddNode(standard);
        Assert.That(context.Check(standard, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 匿名不自动取得已认证角色，用户名和证书主体都取得AuthenticatedUser，附加角色仍由宿主明确授予。
    /// </summary>
    [TestCase(UserTokenType.Anonymous, UaStatusCodes.BadUserAccessDenied)]
    [TestCase(UserTokenType.UserName, UaStatusCodes.Good)]
    [TestCase(UserTokenType.Certificate, UaStatusCodes.Good)]
    public void ImplicitRolesFollowTheProvenTokenType(UserTokenType token, uint expected)
    {
        var space = new UaAddressSpace("urn:implicit-roles");
        var node = Variable(space, new UaNodeOptions { RolePermissions = new[] { Grant(UaNodeIds.WellKnownRoleAuthenticatedUser, PermissionType.Read) } });
        Assert.That(Context(space, new UaAuthorizationOptions(), token: token).Check(node, PermissionType.Read), Is.EqualTo(expected));
    }

    /// <summary>
    /// 动态provider每次访问重新求值，撤权、失败、非法输出和恢复均在同一节点上产生可观察结果。
    /// </summary>
    [TestCase("empty")]
    [TestCase("exception")]
    [TestCase("null-role")]
    [TestCase("too-many")]
    public void RoleResolutionRevokesAndRecoversWithoutAnUnboundedCache(string failure)
    {
        var space = new UaAddressSpace("urn:dynamic-roles");
        var node = Variable(space, new UaNodeOptions { RolePermissions = new[] { Grant(Reader, PermissionType.Read) } });
        var allowed = true;
        var context = Context(space, new UaAuthorizationOptions
        {
            ResolveRoles = _ => allowed ? new[] { Reader } : failure switch
            {
                "empty" => Array.Empty<UaNodeId>(),
                "exception" => throw new InvalidOperationException("The role source is unavailable."),
                "null-role" => new[] { default(UaNodeId) },
                _ => Enumerable.Repeat(Reader, UaRolePermissions.MaximumRoles + 1).ToArray()
            }
        });
        Assert.That(node.ReadAuthorized(UaAttributeIds.Value, context).Value!.Value.GetInt32(), Is.EqualTo(42));
        allowed = false;
        var denied = node.ReadAuthorized(UaAttributeIds.Value, context);
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Value, Is.Null);
        allowed = true;
        Assert.That(node.ReadAuthorized(UaAttributeIds.Value, context).Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 签名与加密限制独立于角色位，浏览仅在明确设置适用位时受相同通道模式限制。
    /// </summary>
    [TestCase(AccessRestrictionType.SigningRequired, MessageSecurityMode.None, UaStatusCodes.BadSecurityModeInsufficient)]
    [TestCase(AccessRestrictionType.SigningRequired, MessageSecurityMode.Sign, UaStatusCodes.Good)]
    [TestCase(AccessRestrictionType.EncryptionRequired, MessageSecurityMode.Sign, UaStatusCodes.BadSecurityModeInsufficient)]
    [TestCase(AccessRestrictionType.EncryptionRequired, MessageSecurityMode.SignAndEncrypt, UaStatusCodes.Good)]
    public void SecurityRestrictionsApplyBeforeDataAccess(AccessRestrictionType restriction, MessageSecurityMode mode, uint expected)
    {
        var space = new UaAddressSpace("urn:restricted-access");
        var node = Variable(space, new UaNodeOptions { AccessRestrictions = restriction });
        var context = Context(space, new UaAuthorizationOptions(), mode);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(expected));
        Assert.That(context.Check(node, PermissionType.Browse), Is.EqualTo(UaStatusCodes.Good));
        var browse = Variable(space, new UaNodeOptions { AccessRestrictions = restriction | AccessRestrictionType.ApplyRestrictionsToBrowse }, "BrowseRestricted");
        Assert.That(context.Check(browse, PermissionType.Browse), Is.EqualTo(expected));
    }

    /// <summary>
    /// 会话缺失、凭据到期与旧激活退休均在访问前拒绝，订阅独立寿命不会绕过相同凭据期限。
    /// </summary>
    [Test]
    public void SessionExpiryAndRetirementHaveIndependentLifetimes()
    {
        var space = new UaAddressSpace("urn:authorization-lifetime");
        var node = Variable(space, new UaNodeOptions { AccessRestrictions = AccessRestrictionType.SessionRequired });
        var clock = new HandshakeClock();
        var missing = new UaAuthorizationContext(space, null, new UaAuthenticatedUser(UserTokenType.Anonymous, "anonymous", null, default),
            MessageSecurityMode.None, clock);
        Assert.That(missing.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        var context = new UaAuthorizationContext(space, null, new UaAuthenticatedUser(UserTokenType.UserName, "operator", null, Session),
            MessageSecurityMode.None, clock, clock.GetUtcNow().UtcDateTime.AddSeconds(1));
        var subscription = context.ForSubscription();
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        context.Retire();
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(subscription.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(subscription.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(subscription.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
    }

    /// <summary>
    /// 类型及其声明属性的可见操作忽略角色和访问限制，普通实例仍受原本的权限约束。
    /// </summary>
    [Test]
    public void TypeMetadataRemainsVisibleWithoutExposingInstanceValues()
    {
        var space = new UaAddressSpace("urn:type-permissions");
        var denied = new UaNodeOptions { RolePermissions = new[] { Grant(Writer, PermissionType.Write) } };
        var type = new UaNode(new UaNodeId("Type", 1), NodeClass.ObjectType, new UaQualifiedName(1, "Type"), default, options: denied);
        space.AddNode(type);
        var declaration = Variable(space, denied, "Declaration");
        space.AddReference(type.NodeId, UaNodeIds.HasProperty, declaration.NodeId);
        var instance = Variable(space, denied, "Instance");
        var restricted = new UaNode(new UaNodeId("RestrictedType", 1), NodeClass.DataType, new UaQualifiedName(1, "RestrictedType"), default,
            options: denied with { AccessRestrictions = AccessRestrictionType.EncryptionRequired });
        space.AddNode(restricted);
        var context = Context(space, new UaAuthorizationOptions { ResolveRoles = _ => new[] { Reader } });
        Assert.That(context.Check(type, PermissionType.Browse), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(declaration, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(instance, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.Check(restricted, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(restricted, PermissionType.ReadRolePermissions), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(restricted, PermissionType.Browse | PermissionType.Read | PermissionType.ReadRolePermissions), Is.EqualTo(UaStatusCodes.Good));
        var unavailable = Context(space, new UaAuthorizationOptions { ResolveRoles = _ => throw new InvalidOperationException("The role provider is unavailable.") });
        Assert.That(unavailable.Check(type, PermissionType.Browse), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(unavailable.Check(declaration, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(unavailable.Check(type, PermissionType.ReadRolePermissions), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(unavailable.Check(instance, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>
    /// 四种类型及声明的可见性豁免不能替代方法、事件或写权限；安全限制也继续保护这些副作用。
    /// </summary>
    [TestCase(NodeClass.ObjectType)]
    [TestCase(NodeClass.VariableType)]
    [TestCase(NodeClass.DataType)]
    [TestCase(NodeClass.ReferenceType)]
    public void TypeVisibilityDoesNotAuthorizeSideEffects(NodeClass nodeClass)
    {
        var space = new UaAddressSpace("urn:type-visibility");
        var node = new UaNode(new UaNodeId("RestrictedType", 1), nodeClass, new UaQualifiedName(1, "RestrictedType"), default,
            options: new UaNodeOptions
            {
                RolePermissions = new[] { Grant(Writer, UaRolePermissions.All) },
                AccessRestrictions = AccessRestrictionType.EncryptionRequired | AccessRestrictionType.SessionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse
            });
        space.AddNode(node);
        var noSession = new UaAuthorizationContext(space, new UaAuthorizationPolicy(new UaAuthorizationOptions()),
            new UaAuthenticatedUser(UserTokenType.Anonymous, "urn:client", "urn:client", default), MessageSecurityMode.None, TimeProvider.System);
        var authorizedChannel = Context(space, new UaAuthorizationOptions { ResolveRoles = _ => new[] { Reader } }, MessageSecurityMode.SignAndEncrypt);
        foreach (var visible in new[] { PermissionType.Read, PermissionType.Browse, PermissionType.ReadRolePermissions })
            Assert.That(noSession.Check(node, visible), Is.EqualTo(UaStatusCodes.Good));
        foreach (var action in new[] { PermissionType.Write, PermissionType.Call, PermissionType.ReceiveEvents, PermissionType.ReadHistory,
            PermissionType.Read | PermissionType.Write, PermissionType.ReadRolePermissions | PermissionType.WriteRolePermissions })
        {
            Assert.That(noSession.Check(node, action), Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
            Assert.That(authorizedChannel.Check(node, action), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
    }

    /// <summary>
    /// 当前用户能力不能超过角色位，普通属性写、权限表写和归档开关写分别使用对应权限。
    /// </summary>
    [Test]
    public void UserCapabilityAttributesAreNarrowedByTheirSpecificPermissions()
    {
        var space = new UaAddressSpace("urn:user-capabilities");
        const AttributeWriteMask writeMask = AttributeWriteMask.DisplayName | AttributeWriteMask.RolePermissions | AttributeWriteMask.Historizing;
        var node = Variable(space, new UaNodeOptions
        {
            RolePermissions = new[] { Grant(Reader, PermissionType.Browse | PermissionType.Read | PermissionType.ReadHistory | PermissionType.WriteRolePermissions) },
            AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite,
            WriteMask = (uint)writeMask,
            UserWriteMask = (uint)writeMask
        });
        var context = Context(space, new UaAuthorizationOptions { ResolveRoles = _ => new[] { Reader } });
        Assert.That(node.ReadAuthorized(UaAttributeIds.UserAccessLevel, context).Value!.Value.GetByte(),
            Is.EqualTo((byte)(AccessLevelType.CurrentRead | AccessLevelType.HistoryRead)));
        Assert.That(node.ReadAuthorized(UaAttributeIds.UserWriteMask, context).Value!.Value.GetUInt32(), Is.EqualTo((uint)AttributeWriteMask.RolePermissions));
        Assert.That(node.ReadAuthorized(UaAttributeIds.RolePermissions, context).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 安装后的表不借用宿主DTO或属性响应，外部修改不能授予新的写权限或损坏下次读取。
    /// </summary>
    [Test]
    public void PermissionDeclarationsOwnTheirInputsAndEncodedResponses()
    {
        var space = new UaAddressSpace("urn:permission-ownership");
        var grants = new[] { Grant(Reader, PermissionType.Read | PermissionType.ReadRolePermissions) };
        var node = Variable(space, new UaNodeOptions { RolePermissions = grants });
        var context = Context(space, new UaAuthorizationOptions { ResolveRoles = _ => new[] { Reader } });
        grants[0].Permissions = UaRolePermissions.All;
        grants[0].RoleId = Writer;
        var encoded = (UaExtensionObject[])node.ReadAuthorized(UaAttributeIds.RolePermissions, context).Value!.Value.Value!;
        encoded[0].Body![0] ^= byte.MaxValue;
        var fresh = (UaExtensionObject[])node.ReadAuthorized(UaAttributeIds.RolePermissions, context).Value!.Value.Value!;
        var declared = (RolePermissionType)UaMessageEncoding.DecodeExtension(fresh[0])!;
        Assert.That(declared.RoleId, Is.EqualTo(Reader));
        Assert.That(declared.Permissions, Is.EqualTo(PermissionType.Read | PermissionType.ReadRolePermissions));
        Assert.That(context.Check(node, PermissionType.Write), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>
    /// 非法角色、保留权限位和保留访问位不能安装成看似合法的节点。
    /// </summary>
    [TestCase("null-role")]
    [TestCase("permission-bits")]
    [TestCase("restriction-bits")]
    public void InvalidPermissionDeclarationsAreRejected(string partition)
    {
        var options = partition == "restriction-bits" ? new UaNodeOptions { AccessRestrictions = (AccessRestrictionType)ushort.MaxValue }
            : new UaNodeOptions
            {
                RolePermissions = new[] { Grant(partition == "null-role" ? default : Reader,
                partition == "permission-bits" ? (PermissionType)uint.MaxValue : PermissionType.Read) }
            };
        var failure = Assert.Throws<UaException>(() => Variable(new UaAddressSpace("urn:invalid-permissions"), options));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeAttributesInvalid));
    }

    /// <summary>
    /// 直接安装真实变量，以数据访问状态而不是内部权限表字段验证授权。
    /// </summary>
    private static UaNode Variable(UaAddressSpace space, UaNodeOptions options, string name = "Value")
    {
        var node = new UaNode(new UaNodeId(name, 1), NodeClass.Variable, new UaQualifiedName(1, name), new UaLocalizedText(name),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true, options: options);
        space.AddNode(node);
        return node;
    }

    /// <summary>
    /// 将测试用户、连接安全模式和授权策略组合成会话上下文。
    /// </summary>
    private static UaAuthorizationContext Context(UaAddressSpace space, UaAuthorizationOptions options,
        MessageSecurityMode mode = MessageSecurityMode.None, UserTokenType token = UserTokenType.UserName)
        => new(space, new UaAuthorizationPolicy(options), new UaAuthenticatedUser(token, "operator", "urn:client", Session), mode, TimeProvider.System);

    /// <summary>
    /// 标准角色权限DTO只负责用例声明，节点构造必须取得独占编译快照。
    /// </summary>
    private static RolePermissionType Grant(UaNodeId role, PermissionType permissions) => new() { RoleId = role, Permissions = permissions };
}
