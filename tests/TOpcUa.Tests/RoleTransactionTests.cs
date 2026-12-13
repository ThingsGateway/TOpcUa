using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>真实管理入口在准备与提交边界复核原认证和目录，取消或重入变化不得产生迟到副作用。</summary>
public sealed class RoleTransactionTests
{
    /// <summary>认证回调发生在首次准入和事务复核两处，后者退役原认证时必须保留旧配置与完整原图。</summary>
    [TestCase("add-role")]
    [TestCase("remove-role")]
    [TestCase("mapping")]
    [TestCase("flag")]
    public async Task OriginalAuthorizationRetiredDuringCommitCannotMutateTheRole(string operation)
    {
        await using var server = new UaServer(); var role = server.Roles.AddRole("Existing"); var checks = 0;
        server.Roles.AddIdentity(role, RoleManagementTests.Rule("original")); UaAuthorizationContext? context = null;
        context = Context(server, () => { if (++checks == 2) context!.Retire(); });
        var before = server.AddressSpace.ModelVersion;
        Assert.That(await Invoke(server, context, role, operation, default), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(checks, Is.EqualTo(2)); RequireOriginal(server, role); Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(before));
        var successor = Context(server, static () => { });
        Assert.That(await Invoke(server, successor, role, operation, default), Is.EqualTo(UaStatusCodes.Good));
        RequireCommitted(server, role, operation);
    }

    /// <summary>完整候选已经准备后才取消令牌，模型事务仍不能发布目录或节点；相同请求后继可成功。</summary>
    [TestCase("add-role")]
    [TestCase("remove-role")]
    [TestCase("mapping")]
    public async Task CancellationAtTheCommitBoundaryPreservesStateAndAllowsASuccessor(string operation)
    {
        using var cancellation = new CancellationTokenSource(); await using var server = new UaServer(); var role = server.Roles.AddRole("Existing");
        server.Roles.AddIdentity(role, RoleManagementTests.Rule("original")); var checks = 0;
        var context = Context(server, () => { if (++checks == 2) cancellation.Cancel(); }); var version = server.AddressSpace.ModelVersion;
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await Invoke(server, context, role, operation, cancellation.Token));
        Assert.That(checks, Is.EqualTo(2)); RequireOriginal(server, role); Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        Assert.That(await Invoke(server, Context(server, static () => { }), role, operation, default), Is.EqualTo(UaStatusCodes.Good)); RequireCommitted(server, role, operation);
    }

    /// <summary>宿主回调在复核时发布另一配置，旧候选不能覆盖它或丢失其更改，明确错误后正常请求仍可提交。</summary>
    [TestCase("add-role")]
    [TestCase("remove-role")]
    [TestCase("mapping")]
    [TestCase("flag")]
    public async Task AReentrantDirectoryChangeRejectsTheOlderCandidateWithoutLosingTheWinner(string operation)
    {
        await using var server = new UaServer(); var role = server.Roles.AddRole("Existing"); var checks = 0;
        server.Roles.AddIdentity(role, RoleManagementTests.Rule("original"));
        var context = Context(server, () => { if (++checks == 2) server.Roles.AddApplication(role, "urn:winner"); });
        Assert.That(await Invoke(server, context, role, operation, default), Is.EqualTo(UaStatusCodes.BadInvalidState));
        RequireOriginal(server, role); Assert.That(server.Roles.TryGet(role, out var after), Is.True); Assert.That(after!.Configuration.Applications, Is.EqualTo(new[] { "urn:winner" }));
        Assert.That(await Invoke(server, Context(server, static () => { }), role, operation, default), Is.EqualTo(UaStatusCodes.Good)); RequireCommitted(server, role, operation);
    }

    /// <summary>同角色并发合法增删以目录事务发布，不丢失成功操作；冲突必须准确拒绝且后继仍能读取全部成功映射。</summary>
    [Test]
    public async Task ConcurrentManagementKeepsEverySuccessfulMappingAndRejectsOnlyExactConflicts()
    {
        await using var server = new UaServer(); var role = server.Roles.AddRole("Concurrent");
        await Task.WhenAll(Enumerable.Range(0, 24).Select(index => Task.Run(() => server.Roles.AddIdentity(role, RoleManagementTests.Rule("user-" + index)))));
        Assert.That(server.Roles.TryGet(role, out var complete), Is.True); Assert.That(complete!.Configuration.Identities.Select(item => item.Criteria),
            Is.EquivalentTo(Enumerable.Range(0, 24).Select(index => "user-" + index)));
        await Task.WhenAll(Enumerable.Range(0, 24).Select(index => Task.Run(() => server.Roles.RemoveIdentity(role, RoleManagementTests.Rule("user-" + index)))));
        Assert.That(server.Roles.TryGet(role, out var empty), Is.True); Assert.That(empty!.Configuration.Identities, Is.Empty);
        server.Roles.AddIdentity(role, RoleManagementTests.Rule("recovered")); Assert.That(server.Roles.TryGet(role, out var recovered), Is.True);
        Assert.That(recovered!.Configuration.Identities.Single().Criteria, Is.EqualTo("recovered"));
    }

    /// <summary>建立启用签名加密的管理员上下文，每次解析角色时执行指定回调。</summary>
    private static UaAuthorizationContext Context(UaServer server, Action check) => new(server.AddressSpace,
        new UaAuthorizationPolicy(new() { ResolveRoles = _ => { check(); return new[] { UaRoleIds.SecurityAdmin }; } }),
        new(UserTokenType.UserName, "admin", "urn:admin", new UaNodeId("role-transaction-session", 1)), MessageSecurityMode.SignAndEncrypt, server.TimeProvider);
    /// <summary>方法及布尔写都使用现有语义入口，提交回调只能通过真实授权检查触发。</summary>
    private static async Task<uint> Invoke(UaServer server, UaAuthorizationContext context, UaNodeId role, string operation, CancellationToken token)
    {
        if (operation == "flag") return server.AddressSpace.WriteAttribute(new()
        {
            NodeId = NamespaceMetadataTests.Field(server.AddressSpace, role, "ApplicationsExclude").NodeId,
            AttributeId = UaAttributeIds.Value,
            Value = new(UaVariant.FromBoolean(false))
        }, DateTime.UtcNow, context);
        var request = operation switch
        {
            "add-role" => new CallMethodRequest
            {
                ObjectId = UaRoleIds.RoleSet,
                MethodId = UaRoleIds.AddRoleInstanceMethod,
                InputArguments = new[] { new UaVariant(UaBuiltInType.String, "Created"), new UaVariant(UaBuiltInType.String, null) }
            },
            "remove-role" => new CallMethodRequest
            {
                ObjectId = UaRoleIds.RoleSet,
                MethodId = UaRoleIds.RemoveRoleInstanceMethod,
                InputArguments = new[] { new UaVariant(UaBuiltInType.NodeId, role) }
            },
            _ => new CallMethodRequest
            {
                ObjectId = role,
                MethodId = UaRoleIds.RoleTypeAddIdentity,
                InputArguments = new[] { new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(RoleManagementTests.Rule("added"))) }
            }
        };
        return (await server.AddressSpace.CallAuthorizedAsync(request, context, token)).StatusCode;
    }
    /// <summary>失败同时核对目录、图、旧映射和原布尔值，只有错误码并不能证明未提交副作用。</summary>
    private static void RequireOriginal(UaServer server, UaNodeId role)
    {
        Assert.That(server.Roles.GetRoles(), Has.Length.EqualTo(10)); Assert.That(server.AddressSpace.TryGetNode(role, out _), Is.True);
        Assert.That(server.Roles.TryGet(role, out var value), Is.True); Assert.That(value!.Configuration.Identities.Single().Criteria, Is.EqualTo("original"));
        Assert.That(value.Configuration.ApplicationsExclude, Is.True); Assert.That(server.Roles.GetRoles().Any(item => item.BrowseName.Name == "Created"), Is.False);
    }
    /// <summary>后继请求必须产生准确业务变化，排除整体服务停住或所有操作均拒绝造成的假通过。</summary>
    private static void RequireCommitted(UaServer server, UaNodeId role, string operation)
    {
        if (operation == "add-role") Assert.That(server.Roles.GetRoles().Any(item => item.BrowseName.Name == "Created"), Is.True);
        else if (operation == "remove-role") { Assert.That(server.Roles.TryGet(role, out _), Is.False); Assert.That(server.AddressSpace.TryGetNode(role, out _), Is.False); }
        else
        {
            Assert.That(server.Roles.TryGet(role, out var value), Is.True);
            if (operation == "flag") Assert.That(value!.Configuration.ApplicationsExclude, Is.False);
            else Assert.That(value!.Configuration.Identities.Select(item => item.Criteria), Is.EqualTo(new[] { "original", "added" }));
        }
    }
}
