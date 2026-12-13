using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>管理提交复查认证、取消、节点所有权及重入，失败必须保留实际凭据并允许合法后继。</summary>
public sealed class UserManagementTransactionTests
{
    /// <summary>准入后和凭据准备后分别复核，认证退役、取消与模型替换都不能提交旧候选。</summary>
    [TestCase("retire")]
    [TestCase("cancel")]
    [TestCase("replace")]
    [TestCase("reenter")]
    public async Task CommitBoundaryFailuresPreserveTheCredentialAndAllowASuccessor(string fault)
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(UserManagementTests.Options()); users.AddUser("admin", UserManagementTests.InitialPassword);
        var checks = 0; using var cancellation = new CancellationTokenSource(); UaAuthorizationContext? authorization = null;
        var identity = UserManagementTests.Proof(users, "admin");
        authorization = UserManagementTests.Context(server, identity, () =>
        {
            if (++checks != 3) return;
            if (fault == "retire") authorization!.Retire();
            else if (fault == "cancel") cancellation.Cancel();
            else if (fault == "replace")
            {
                Assert.That(server.AddressSpace.DeleteReference(new()
                {
                    SourceNodeId = UaUserManagementIds.InstanceId,
                    ReferenceTypeId = UaNodeIds.HasProperty,
                    IsForward = true,
                    TargetNodeId = new(UaUserManagementIds.PasswordLengthInstanceId),
                    DeleteBidirectional = true
                }), Is.EqualTo(UaStatusCodes.Good));
            }
            else users.AddUser("reentrant", UserManagementTests.InitialPassword);
        });
        var request = new CallMethodRequest
        {
            ObjectId = UaUserManagementIds.InstanceId,
            MethodId = UaUserManagementIds.AddUserInstanceId,
            InputArguments = new[] { UserManagementTests.S("created"), UserManagementTests.S(UserManagementTests.InitialPassword), UaVariant.FromUInt32(0), UserManagementTests.S(null) }
        };
        if (fault == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(async () => await server.AddressSpace.CallAuthorizedAsync(request, authorization, cancellation.Token));
        else
        {
            var expected = fault == "retire" ? UaStatusCodes.BadSessionClosed : fault == "replace" ? UaStatusCodes.BadNodeIdUnknown : UaStatusCodes.BadUserAccessDenied;
            Assert.That((await server.AddressSpace.CallAuthorizedAsync(request, authorization, cancellation.Token)).StatusCode, Is.EqualTo(expected));
        }
        Assert.That(checks, Is.GreaterThanOrEqualTo(3)); Assert.That(users.GetUsers().Select(item => item.UserName), Is.EqualTo(new[] { "admin" }));
        Assert.That(UserManagementTests.Proof(users, "admin").Check(), Is.EqualTo(UaStatusCodes.Good));
        if (fault == "replace")
        {
            UserManagementTests.Failure(() => users.AddUser("later", UserManagementTests.InitialPassword), UaStatusCodes.BadNodeIdUnknown);
            Assert.That(users.GetUsers(), Has.Length.EqualTo(1));
            server.AddressSpace.AddReference(UaUserManagementIds.InstanceId, UaNodeIds.HasProperty, UaUserManagementIds.PasswordLengthInstanceId);
        }
        Assert.That((await server.AddressSpace.CallAuthorizedAsync(request, UserManagementTests.Context(server, UserManagementTests.Proof(users, "admin")), default)).StatusCode,
            Is.EqualTo(UaStatusCodes.Good)); Assert.That(users.GetUsers().Select(item => item.UserName), Is.EqualTo(new[] { "admin", "created" }));
    }

    /// <summary>模型安装碰撞保持完整原图，namespace0的普通删除保护仍生效，全新服务器可正常启用。</summary>
    [Test]
    public async Task InstallationCollisionPreservesNamespaceZeroProtectionAndDoesNotPublishPartialModel()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        var conflict = new UaNode(UaUserManagementIds.AddUserInstanceId, NodeClass.Object, new(1, "External"), default); space.AddNode(conflict); var version = space.ModelVersion;
        UserManagementTests.Failure(() => server.EnableUserManagement(UserManagementTests.Options()), UaStatusCodes.BadNodeIdExists);
        Assert.That(server.UserManagement, Is.Null); Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.TryGetNode(UaUserManagementIds.TypeId, out _), Is.False); Assert.That(space.TryGetNode(conflict.NodeId, out var retained), Is.True); Assert.That(retained, Is.SameAs(conflict));
        Assert.That(space.DeleteNode(new() { NodeId = conflict.NodeId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.BadNoDeleteRights));
        await using var successor = new UaServer(); var users = successor.EnableUserManagement(UserManagementTests.Options());
        users.AddUser("normal", UserManagementTests.InitialPassword); Assert.That(UserManagementTests.Proof(users, "normal").Check(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>共享配置根的编号不足以证明模型兼容；任一结构冲突都不发布管理器或改变原图。</summary>
    [TestCase("type-class", UaStatusCodes.BadNodeIdExists)]
    [TestCase("type-name", UaStatusCodes.BadNodeIdExists)]
    [TestCase("type-abstract", UaStatusCodes.BadNodeIdExists)]
    [TestCase("type-parent", UaStatusCodes.BadNodeIdUnknown)]
    [TestCase("object-class", UaStatusCodes.BadNodeIdExists)]
    [TestCase("object-name", UaStatusCodes.BadNodeIdExists)]
    [TestCase("object-type", UaStatusCodes.BadNodeIdExists)]
    [TestCase("object-parent", UaStatusCodes.BadNodeIdUnknown)]
    public async Task IncompatibleSharedConfigurationRootsPreserveTheOriginalModel(string fault, uint status)
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        var type = new UaNode(UaUserManagementIds.ConfigurationTypeId, fault == "type-class" ? NodeClass.Object : NodeClass.ObjectType,
            new(0, fault == "type-name" ? "UnrelatedType" : "ServerConfigurationType"), default, options: new() { IsAbstract = fault == "type-abstract" });
        space.AddNode(type);
        if (fault != "type-parent" && fault != "type-class") space.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, type.NodeId);
        UaNode? instance = null;
        if (fault.StartsWith("object-", StringComparison.Ordinal))
        {
            instance = new(UaUserManagementIds.ConfigurationId, fault == "object-class" ? NodeClass.Variable : NodeClass.Object,
                new(0, fault == "object-name" ? "UnrelatedObject" : "ServerConfiguration"), default,
                dataType: fault == "object-class" ? UaNodeIds.Int32 : default,
                typeDefinition: fault == "object-type" ? UaNodeIds.BaseObjectType : fault == "object-class" ? UaNodeIds.BaseDataVariableType : type.NodeId);
            space.AddNode(instance);
            if (fault != "object-parent") space.AddReference(UaNodeIds.Server, UaNodeIds.HasComponent, instance.NodeId);
        }
        var version = space.ModelVersion;
        UserManagementTests.Failure(() => server.EnableUserManagement(UserManagementTests.Options()), status);
        Assert.That(server.UserManagement, Is.Null); Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.TryGetNode(UaUserManagementIds.TypeId, out _), Is.False);
        Assert.That(space.TryGetNode(type.NodeId, out var retainedType), Is.True); Assert.That(retainedType, Is.SameAs(type));
        if (instance != null) { Assert.That(space.TryGetNode(instance.NodeId, out var retainedInstance), Is.True); Assert.That(retainedInstance, Is.SameAs(instance)); }
    }

    /// <summary>有效标准根保持原实例，父引用退役后凭据不能变更，原关系恢复后正常后继可提交。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SharedConfigurationRootsRetainTheirIdentityAndRequiredRelations(bool reuseInstance)
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        var type = new UaNode(UaUserManagementIds.ConfigurationTypeId, NodeClass.ObjectType, new(0, "ServerConfigurationType"), default);
        space.AddNode(type); space.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, type.NodeId);
        UaNode? instance = null;
        if (reuseInstance)
        {
            instance = new(UaUserManagementIds.ConfigurationId, NodeClass.Object, new(0, "ServerConfiguration"), default, typeDefinition: type.NodeId);
            space.AddNode(instance); space.AddReference(UaNodeIds.Server, UaNodeIds.HasComponent, instance.NodeId);
        }
        var users = server.EnableUserManagement(UserManagementTests.Options()); users.AddUser("original", UserManagementTests.InitialPassword);
        Assert.That(space.TryGetNode(type.NodeId, out var retainedType), Is.True); Assert.That(retainedType, Is.SameAs(type));
        if (instance != null) { Assert.That(space.TryGetNode(instance.NodeId, out var retainedInstance), Is.True); Assert.That(retainedInstance, Is.SameAs(instance)); }
        var parent = reuseInstance ? UaNodeIds.Server : UaNodeIds.BaseObjectType;
        var reference = reuseInstance ? UaNodeIds.HasComponent : UaNodeIds.HasSubtype;
        var child = reuseInstance ? UaUserManagementIds.ConfigurationId : type.NodeId;
        Assert.That(space.DeleteReference(new() { SourceNodeId = parent, ReferenceTypeId = reference, IsForward = true, TargetNodeId = new(child), DeleteBidirectional = true }), Is.EqualTo(UaStatusCodes.Good));
        UserManagementTests.Failure(() => users.AddUser("late", UserManagementTests.InitialPassword), UaStatusCodes.BadNodeIdUnknown);
        Assert.That(users.GetUsers().Select(user => user.UserName), Is.EqualTo(new[] { "original" }));
        space.AddReference(parent, reference, child); users.AddUser("late", UserManagementTests.InitialPassword);
        Assert.That(UserManagementTests.Proof(users, "late").Check(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>同步停止在授权回调重入时可见，旧变更不会落盘；停止后的认证和管理均被拒绝。</summary>
    [Test]
    public async Task ReentrantStopRejectsPreparedMutationAndEveryOldIdentityImmediately()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(UserManagementTests.Options()); users.AddUser("admin", UserManagementTests.InitialPassword);
        var checks = 0; var identity = UserManagementTests.Proof(users, "admin");
        var context = UserManagementTests.Context(server, identity, () => { if (++checks == 3) users.Stop(); });
        var result = await UserManagementTests.Call(server, context, UaUserManagementIds.AddUserInstanceId,
            UserManagementTests.S("late"), UserManagementTests.S(UserManagementTests.InitialPassword), UaVariant.FromUInt32(0), UserManagementTests.S(null));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed)); Assert.That(identity.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(new UaUserSessionIdentity(users).Validate("admin", "Initial123!"u8), Is.False);
        Assert.Throws<ObjectDisposedException>(() => users.AddUser("later", UserManagementTests.InitialPassword));
    }

    /// <summary>角色回调中禁用实际账户后，类型可见性豁免也不能越过已经失效的会话证明。</summary>
    [Test]
    public async Task AccountRevokedDuringAuthorizationCannotUseTypeVisibilityExemption()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(UserManagementTests.Options());
        var type = new UaNode(new("Revoked.Type", 1), NodeClass.ObjectType, new(1, "RevokedType"), default,
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = UaRoleIds.Observer, Permissions = PermissionType.Read } } });
        server.AddressSpace.AddNode(type); server.AddressSpace.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, type.NodeId);
        users.AddUser("operator", UserManagementTests.InitialPassword); var proof = UserManagementTests.Proof(users, "operator"); var revoked = false;
        var context = new UaAuthorizationContext(server.AddressSpace, new UaAuthorizationPolicy(new()
        {
            ResolveRoles = _ =>
        {
            if (!revoked) { revoked = true; users.ModifyUser("operator", false, null, true, UserConfigurationMask.Disabled, false, null); }
            return new[] { UaRoleIds.SecurityAdmin };
        }
        }), new(UserTokenType.UserName, "operator", "urn:revoked", new("revoked", 1)), MessageSecurityMode.SignAndEncrypt, server.TimeProvider, managedUser: proof);
        Assert.That(context.Check(type.NodeId, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(revoked, Is.True); Assert.That(proof.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        users.ModifyUser("operator", false, null, true, default, false, null);
        Assert.That(context.Check(type.NodeId, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(UserManagementTests.Context(server, UserManagementTests.Proof(users, "operator")).Check(type.NodeId, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }
}
