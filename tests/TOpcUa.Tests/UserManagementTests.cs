using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>从标准方法、真实密码证明和授权结果核对独立用户目录，不把节点存在当成功能完成。</summary>
public sealed class UserManagementTests
{
    /// <summary>只用于隔离测试账户的初始与后继密码，不配置任何生产默认账户。</summary>
    internal const string InitialPassword = "Initial123!", NextPassword = "Changed456!";
    /// <summary>测试降低工作因子但仍处于正式实现允许范围，完整算法由独立向量检查。</summary>
    internal static UaUserManagementOptions Options() => new() { PasswordIterations = UaUserCredential.MinimumIterations };

    /// <summary>默认不启用用户管理；显式安装全部模型只发布一次，默认账户不自动要求改密。</summary>
    [Test]
    public async Task ExplicitEnableInstallsCompleteStandardModelAndDoesNotRequirePasswordChangeByDefault()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var version = space.ModelVersion;
        Assert.That(server.UserManagement, Is.Null); Assert.That(space.TryGetNode(UaUserManagementIds.InstanceId, out _), Is.False);
        var users = server.EnableUserManagement(Options()); Assert.That(space.ModelVersion, Is.EqualTo(version + 1));
        users.AddUser("normal", InitialPassword); Assert.That(users.GetUsers().Single().UserConfiguration, Is.EqualTo(default(UserConfigurationMask)));
        Assert.That(Proof(users, "normal").IsRestricted, Is.False);
        Assert.That(space.IsSubtypeOf(UaUserManagementIds.TypeId, UaNodeIds.BaseObjectType), Is.True);
        foreach (var descriptor in UaUserManagementDeclarations.Fields)
        {
            var field = NamespaceMetadataTests.Field(space, UaUserManagementIds.InstanceId, descriptor.Name);
            Assert.That(field.DataType, Is.EqualTo(descriptor.DataType)); Assert.That(field.ValueRank, Is.EqualTo(descriptor.Rank));
            Assert.That(field.Write(new(UaVariant.FromInt32(1)), DateTime.UtcNow), Is.Not.EqualTo(UaStatusCodes.Good));
            var declaration = NamespaceMetadataTests.Field(space, UaUserManagementIds.TypeId, descriptor.Name);
            Assert.That(space.Browse(new()
            {
                NodeId = declaration.NodeId,
                ReferenceTypeId = UaNodeIds.HasModellingRule,
                BrowseDirection = BrowseDirection.Forward
            }).Single().NodeId.NodeId,
                Is.EqualTo(descriptor.Optional ? UaNodeIds.ModellingRuleOptional : UaNodeIds.ModellingRuleMandatory));
        }
        foreach (var method in UaUserManagementDeclarations.Methods)
        {
            var input = NamespaceMetadataTests.Field(space, method.InstanceId, "InputArguments").Read(UaAttributeIds.Value).Value!.Value;
            var decoded = ((UaExtensionObject[])input.Value!).Select(item => (Argument)UaMessageEncoding.DecodeExtension(item)!).ToArray();
            Assert.That(decoded.Select(item => (item.Name, item.DataType, item.ValueRank)), Is.EqualTo(method.Inputs.Select(item => (item.Name, item.DataType, item.ValueRank))));
            var declaration = await space.CallAsync(new()
            {
                ObjectId = UaUserManagementIds.TypeId,
                MethodId = method.DeclarationId,
                InputArguments = new UaVariant[method.Inputs.Length]
            });
            Assert.That(declaration.StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
            Assert.That(space.TryGetNode(method.TypeId, out var methodType), Is.True); Assert.That(methodType!.Method, Is.Null);
        }
        Assert.Throws<InvalidOperationException>(() => server.EnableUserManagement());
        users.GetUsers()[0].UserName = "mutated"; Assert.That(users.GetUsers().Single().UserName, Is.EqualTo("normal"));
    }

    /// <summary>四个标准方法具有真实副作用和准确失败；Modify的false选择位不验证占位值。</summary>
    [Test]
    public async Task StandardMethodsChangeCredentialsAndMetadataAtomicallyAndHonorModifySelectors()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(Options());
        var added = await Call(server, null, UaUserManagementIds.AddUserInstanceId, S("operator"), S(InitialPassword), UaVariant.FromUInt32(0), S("original"));
        Assert.That(added.StatusCode, Is.EqualTo(UaStatusCodes.Good)); var proof = Proof(users, "operator"); var account = proof.Record!.Account;
        var ignored = await Call(server, null, UaUserManagementIds.ModifyUserInstanceId, S("operator"), UaVariant.FromBoolean(false), S("short"),
            UaVariant.FromBoolean(false), UaVariant.FromUInt32(uint.MaxValue), UaVariant.FromBoolean(false), S(new string('x', 5000)));
        Assert.That(ignored.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(users.GetUsers().Single().Description, Is.EqualTo("original"));
        Assert.That(Proof(users, "operator").Record!.Account, Is.SameAs(account));
        users.ModifyUser("operator", true, NextPassword, true, UserConfigurationMask.NoDelete, true, "updated");
        Assert.That(new UaUserSessionIdentity(users).Validate("operator", "Initial123!"u8), Is.False);
        Assert.That(Proof(users, "operator", NextPassword).Record!.Account, Is.SameAs(account));
        Assert.That(users.GetUsers().Single().Description, Is.EqualTo("updated")); Assert.That(proof.Check(), Is.EqualTo(UaStatusCodes.Good));
        Failure(() => users.RemoveUser("operator"), UaStatusCodes.BadNotSupported);
        users.ModifyUser("operator", false, null, true, default, false, null);
        Assert.That((await Call(server, null, UaUserManagementIds.RemoveUserInstanceId, S("operator"))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(users.GetUsers(), Is.Empty); Assert.That(proof.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        users.AddUser("operator", InitialPassword); Assert.That(Proof(users, "operator").Record!.Account, Is.Not.SameAs(account));
        Assert.That(proof.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>首次改密仅保留匿名，宿主和目录的附加角色均被丢弃；改密成功后原上下文仍需重新激活。</summary>
    [Test]
    public async Task ExplicitMustChangePasswordDropsAllAdditionalRolesUntilReactivation()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(Options());
        users.AddUser("restricted", InitialPassword, UserConfigurationMask.MustChangePassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("restricted")); var calls = 0;
        var proof = Proof(users, "restricted"); var context = Context(server, proof, () => calls++);
        Assert.That(context.Check(UaUserManagementIds.AddUserInstanceId, PermissionType.Call), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.CheckDiagnostics(default, true), Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(calls, Is.Zero);
        Assert.That((await Call(server, context, UaUserManagementIds.ChangePasswordInstanceId, S("incorrect"), S(NextPassword))).StatusCode,
            Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That((await Call(server, context, UaUserManagementIds.ChangePasswordInstanceId, S(InitialPassword), S(InitialPassword))).StatusCode,
            Is.EqualTo(UaStatusCodes.BadAlreadyExists));
        Assert.That((await Call(server, context, UaUserManagementIds.ChangePasswordInstanceId, S(InitialPassword), S(NextPassword))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(users.GetUsers().Single().UserConfiguration, Is.EqualTo(default(UserConfigurationMask))); Assert.That(proof.IsRestricted, Is.True);
        Assert.That(context.Check(UaUserManagementIds.AddUserInstanceId, PermissionType.Call), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var reactivated = Context(server, Proof(users, "restricted", NextPassword));
        Assert.That(reactivated.Check(UaUserManagementIds.AddUserInstanceId, PermissionType.Call), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(new UaUserSessionIdentity(users).Validate("restricted", "Initial123!"u8), Is.False);
    }

    /// <summary>自身删除/禁用和禁止自助改密都保留原状态；未验证用户名与同Subject证书不能冒充该用户。</summary>
    [Test]
    public async Task SelfMutationsAndUnprovenPasswordChangesReturnExactStatusesWithoutChangingTheAccount()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(Options()); users.AddUser("admin", InitialPassword);
        var identity = Proof(users, "admin"); var admin = Context(server, identity);
        Assert.That((await Call(server, admin, UaUserManagementIds.RemoveUserInstanceId, S("admin"))).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidSelfReference));
        Assert.That((await Call(server, admin, UaUserManagementIds.ModifyUserInstanceId, S("admin"), UaVariant.FromBoolean(false), S(null),
            UaVariant.FromBoolean(true), UaVariant.FromUInt32((uint)UserConfigurationMask.Disabled), UaVariant.FromBoolean(false), S(null))).StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidSelfReference));
        users.ModifyUser("admin", false, null, true, UserConfigurationMask.NoChangeByUser, false, null);
        Assert.That((await Call(server, admin, UaUserManagementIds.ChangePasswordInstanceId, S(InitialPassword), S(NextPassword))).StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        users.ModifyUser("admin", false, null, true, default, false, null);
        foreach (var type in new[] { UserTokenType.Anonymous, UserTokenType.Certificate, UserTokenType.UserName })
        {
            var forged = new UaAuthorizationContext(server.AddressSpace, null, new(type, "admin", "urn:test", new("unproven", 1)), MessageSecurityMode.SignAndEncrypt, server.TimeProvider);
            Assert.That((await Call(server, forged, UaUserManagementIds.ChangePasswordInstanceId, S(InitialPassword), S(NextPassword))).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
        Assert.That(Proof(users, "admin").Check(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(users.GetUsers().Single().UserConfiguration, Is.EqualTo(default(UserConfigurationMask)));
    }

    /// <summary>禁用与重新启用不会恢复旧账户证明，密码重置中的在途激活也不能冒充新凭据版本。</summary>
    [Test]
    public async Task DisabledReenabledAndRecreatedAccountsCannotReactivateOldProofs()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(Options()); users.AddUser("operator", InitialPassword);
        var old = Proof(users, "operator"); users.ModifyUser("operator", true, NextPassword, false, default, false, null); var commits = 0;
        Failure(() => users.CommitActivation(old, () => commits++), UaStatusCodes.BadIdentityTokenInvalid); Assert.That(commits, Is.Zero);
        var fresh = Proof(users, "operator", NextPassword); users.CommitActivation(fresh, () => commits++); Assert.That(commits, Is.EqualTo(1));
        users.ModifyUser("operator", false, null, true, UserConfigurationMask.Disabled, false, null);
        Assert.That(fresh.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed)); Assert.That(new UaUserSessionIdentity(users).Validate("operator", "Changed456!"u8), Is.False);
        users.ModifyUser("operator", false, null, true, default, false, null);
        Assert.That(Proof(users, "operator", NextPassword).Check(), Is.EqualTo(UaStatusCodes.Good)); Assert.That(fresh.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        users.RemoveUser("operator"); users.AddUser("operator", InitialPassword);
        Assert.That(old.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed)); Assert.That(fresh.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>已激活后才设置的改密要求同样收窄权限；改密不能恢复原上下文的角色，匿名根禁止修改模型。</summary>
    [Test]
    public async Task PasswordChangeRequiredAfterActivationStaysRestrictedUntilANewActivation()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(Options()); users.AddUser("operator", InitialPassword);
        var proof = Proof(users, "operator"); var context = Context(server, proof);
        Assert.That(context.Check(UaUserManagementIds.AddUserInstanceId, PermissionType.Call), Is.EqualTo(UaStatusCodes.Good));
        users.ModifyUser("operator", false, null, true, UserConfigurationMask.MustChangePassword, false, null);
        Assert.That(context.Check(UaUserManagementIds.AddUserInstanceId, PermissionType.Call), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That((await Call(server, context, UaUserManagementIds.ChangePasswordInstanceId, S(InitialPassword), S(NextPassword))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(UaUserManagementIds.AddUserInstanceId, PermissionType.Call), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(Context(server, Proof(users, "operator", NextPassword)).Check(UaUserManagementIds.AddUserInstanceId, PermissionType.Call), Is.EqualTo(UaStatusCodes.Good));
        var anonymous = new UaAuthorizationContext(server.AddressSpace, null, new(UserTokenType.Anonymous, null, "urn:anonymous", new("anon", 1)), MessageSecurityMode.None, server.TimeProvider);
        Assert.That(anonymous.Check(UaUserManagementIds.InstanceId, PermissionType.AddNode), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(anonymous.Check(UaUserManagementIds.InstanceId, PermissionType.Browse), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>通过用户名和密码认证后返回会话身份，并清除本次使用的密码字节。</summary>
    internal static UaUserSessionIdentity Proof(UaUserManager users, string name, string password = InitialPassword)
    {
        var identity = new UaUserSessionIdentity(users); var bytes = UaUserCredential.Utf8.GetBytes(password);
        try { Assert.That(identity.Validate(name, bytes), Is.True); return identity; }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }
    /// <summary>正式授权回调用于模拟可信管理员授予及可控提交交错。</summary>
    internal static UaAuthorizationContext Context(UaServer server, UaUserSessionIdentity identity, Action? check = null, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt)
        => new(server.AddressSpace, new UaAuthorizationPolicy(new() { ResolveRoles = _ => { check?.Invoke(); return new[] { UaRoleIds.SecurityAdmin }; } }),
            new(UserTokenType.UserName, identity.Record!.Credential.UserName, "urn:user-management", new("user-management-session", 1)), mode, server.TimeProvider, managedUser: identity);
    /// <summary>直接服务调用仍使用真实参数验证、权限、对象绑定和提交复核。</summary>
    internal static ValueTask<CallMethodResult> Call(UaServer server, UaAuthorizationContext? context, UaNodeId method, params UaVariant[] inputs)
        => server.AddressSpace.CallAuthorizedAsync(new() { ObjectId = UaUserManagementIds.InstanceId, MethodId = method, InputArguments = inputs }, context, default);
    /// <summary>保留可空UA String，与空Variant或字符串化的对象分离。</summary>
    internal static UaVariant S(string? value) => new(UaBuiltInType.String, value);
    /// <summary>断言真实协议错误，不用任意异常代替状态正确性。</summary>
    internal static void Failure(Action action, uint status) => Assert.That(Assert.Throws<UaException>(action)!.StatusCode, Is.EqualTo(status));
}
