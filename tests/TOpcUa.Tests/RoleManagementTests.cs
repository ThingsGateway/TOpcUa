using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证角色目录与地址空间的共同提交、映射所有权以及变更失败后的授权状态。</summary>
public sealed class RoleManagementTests
{
    /// <summary>宿主明确指定的应用身份用于验证碰撞和同身份后继实例。</summary>
    private static readonly UaNodeId Custom = new("roles/custom", 1);

    /// <summary>角色保留原字段节点时，配置换代释放初始及大正文快照，旧节点继续读取最新配置。</summary>
    [Test]
    public async Task RetainedFieldReadersReleaseSupersededRoleSnapshots()
    {
        await using var server = new UaServer();
        var role = server.Roles.AddRole("SnapshotLifetime");
        var field = NamespaceMetadataTests.Field(server.AddressSpace, role, "Applications");
        var retired = ReplaceRoleSnapshots(server, role);
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        Assert.That(retired.All(static item => !item.IsAlive), Is.True);
        Assert.That(field.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { "urn:role:current" }));
        server.Roles.RemoveRole(role);
        Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        GC.KeepAlive(field);
        GC.KeepAlive(server);
    }

    /// <summary>独立栈帧仅交出弱引用，确保回收检查观察目录与节点实际持有的对象。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ReplaceRoleSnapshots(UaServer server, UaNodeId role)
    {
        var user = new UaAuthenticatedUser(UserTokenType.Anonymous, null, null, default);
        var initial = server.Roles.Resolve(user, null, null).Catalog.Roles[role].Snapshot;
        var text = "urn:role:" + new string('x', 2048);
        server.Roles.Configure(role, new() { Applications = new[] { text } });
        var large = server.Roles.Resolve(user, null, null).Catalog.Roles[role].Snapshot;
        server.Roles.Configure(role, new() { Applications = new[] { "urn:role:current" } });
        return new[] { new WeakReference(initial), new WeakReference(large), new WeakReference(text) };
    }

    /// <summary>标准实例、类型和占位均有完整字段及方法图，必选和可选建模规则保持独立。</summary>
    [Test]
    public async Task StandardRolesExposeCompleteFieldsMethodsAndIndependentDeclarations()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        Assert.That(server.Roles.GetRoles(), Has.Length.EqualTo(9));
        Assert.That(space.IsSubtypeOf(UaRoleIds.AuditType, UaNodeIds.AuditUpdateMethodEventType), Is.True);
        foreach (var owner in UaRoleDeclarations.Owners)
        {
            Assert.That(space.TryGetNode(owner.Id, out var root), Is.True);
            Assert.That(root!.NodeClass, Is.EqualTo(owner.Id == UaRoleIds.RoleType ? NodeClass.ObjectType : NodeClass.Object));
            if (root.NodeClass == NodeClass.Object) Assert.That(root.TypeDefinition, Is.EqualTo(UaRoleIds.RoleType));
            var fields = NamespaceMetadataTests.Fields(space, owner.Id); Assert.That(fields, Has.Length.EqualTo(6));
            foreach (var descriptor in UaRoleDeclarations.Fields)
            {
                var field = NamespaceMetadataTests.Field(space, owner.Id, descriptor.Name);
                Assert.That(field.DataType, Is.EqualTo(descriptor.DataType)); Assert.That(field.ValueRank, Is.EqualTo(descriptor.Rank));
                if (owner.Declaration)
                {
                    var rules = space.Browse(new() { NodeId = field.NodeId, ReferenceTypeId = UaNodeIds.HasModellingRule, BrowseDirection = BrowseDirection.Forward }).ToArray();
                    Assert.That(rules.Single().NodeId.NodeId, Is.EqualTo(descriptor.Optional ? UaNodeIds.ModellingRuleOptional : UaNodeIds.ModellingRuleMandatory));
                }
            }
            var methods = space.Browse(new()
            {
                NodeId = owner.Id,
                ReferenceTypeId = UaNodeIds.HasComponent,
                NodeClassMask = (uint)NodeClass.Method,
                BrowseDirection = BrowseDirection.Forward,
                ResultMask = UaBrowseResultMasks.All
            }).ToArray();
            Assert.That(methods, Has.Length.EqualTo(6));
            foreach (var method in methods)
            {
                var declaration = UaRoleDeclarations.Methods.Single(item => item.Name == method.BrowseName.Name);
                var arguments = NamespaceMetadataTests.Field(space, method.NodeId.NodeId, "InputArguments").Read(UaAttributeIds.Value).Value!.Value;
                var decoded = ((UaExtensionObject[])arguments.Value!).Select(item => (Argument)UaMessageEncoding.DecodeExtension(item)!).ToArray();
                Assert.That(decoded.Select(item => (item.Name, item.DataType, item.ValueRank)),
                    Is.EqualTo(declaration.Inputs.Select(item => (item.Name, item.DataType, item.ValueRank))));
            }
        }
    }

    /// <summary>浏览名URI只限定BrowseName，创建和删除各提交一个模型事务，纯配置替换保持原图与版本。</summary>
    [Test]
    public async Task CustomRoleGraphAndDirectoryCommitTogetherAndKeepTheBrowseNamespaceSeparate()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var ns = space.RegisterNamespace("urn:roles:foreign");
        var before = space.ModelVersion; var id = server.Roles.AddRole("ProductionReader", "urn:roles:foreign", Custom);
        Assert.That(id.NamespaceIndex, Is.EqualTo(1)); Assert.That(space.ModelVersion, Is.EqualTo(before + 1));
        Assert.That(server.Roles.TryGet(id, out var role), Is.True); Assert.That(role!.BrowseName, Is.EqualTo(new UaQualifiedName(ns, "ProductionReader")));
        Assert.That(role.Configuration.ApplicationsExclude, Is.True); Assert.That(role.Configuration.EndpointsExclude, Is.True);
        Assert.That(space.TryGetNode(id, out var root), Is.True);
        var children = space.Browse(new()
        {
            NodeId = id,
            ReferenceTypeId = UaNodeIds.Aggregates,
            IncludeSubtypes = true,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).ToArray();
        var nodes = children.Select(item => item.NodeId.NodeId).Concat(children.Where(item => item.NodeClass == NodeClass.Method)
            .SelectMany(item => space.Browse(new()
            {
                NodeId = item.NodeId.NodeId,
                ReferenceTypeId = UaNodeIds.HasProperty,
                BrowseDirection = BrowseDirection.Forward,
                ResultMask = UaBrowseResultMasks.All
            }).Select(argument => argument.NodeId.NodeId))).ToArray();
        Assert.That(nodes, Has.Length.EqualTo(18));
        server.Roles.Configure(id, new() { Identities = new[] { Rule("reader") } });
        Assert.That(space.ModelVersion, Is.EqualTo(before + 1)); Assert.That(space.TryGetNode(id, out var stable), Is.True); Assert.That(stable, Is.SameAs(root));
        server.Roles.RemoveRole(id); Assert.That(space.ModelVersion, Is.EqualTo(before + 2)); Assert.That(server.Roles.TryGet(id, out _), Is.False);
        Assert.That(space.TryGetNode(id, out _), Is.False); Assert.That(root!.Read(UaAttributeIds.NodeId).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        foreach (var child in nodes) Assert.That(space.TryGetNode(child, out _), Is.False);
        Assert.That(space.TryGetNode(UaRoleIds.RoleType, out var roleType), Is.True); Assert.That(roleType!.NodeClass, Is.EqualTo(NodeClass.ObjectType));
        Assert.That(server.Roles.GetRoles(), Has.Length.EqualTo(9));
    }

    /// <summary>根身份碰撞失败后不占名称、目录容量或模型版本，去掉冲突后相同输入可正常安装。</summary>
    [Test]
    public async Task ANodeCollisionDoesNotLeakARoleOrReserveItsNameAndCanRecover()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        var external = new UaNode(Custom, NodeClass.Object, new(1, "External"), default); space.AddNode(external); var version = space.ModelVersion;
        Failure(() => server.Roles.AddRole("Collision", nodeId: Custom), UaStatusCodes.BadNodeIdExists);
        Assert.That(server.Roles.GetRoles(), Has.Length.EqualTo(9)); Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.TryGetNode(Custom, out var retained), Is.True); Assert.That(retained, Is.SameAs(external));
        space.ApplyUpdate(new(removedNodes: new[] { Custom })); Assert.That(server.Roles.AddRole("Collision", nodeId: Custom), Is.EqualTo(Custom));
        Assert.That(server.Roles.GetRoles().Single(item => item.RoleNodeId == Custom).BrowseName.Name, Is.EqualTo("Collision"));
    }

    /// <summary>三个保留角色的完整配置、逐项映射和可写标志都拒绝修改，原始规则保持不变。</summary>
    [TestCase("Anonymous")]
    [TestCase("AuthenticatedUser")]
    [TestCase("TrustedApplication")]
    public async Task ReservedMappingsRejectEveryMutationAndKeepTheirOriginalRules(string name)
    {
        await using var server = new UaServer(); var role = server.Roles.GetRoles().Single(item => item.BrowseName.Name == name); var id = role.RoleNodeId;
        Failure(() => server.Roles.Configure(id, new()), UaStatusCodes.BadRequestNotAllowed);
        Failure(() => server.Roles.AddIdentity(id, Rule("reader")), UaStatusCodes.BadRequestNotAllowed);
        Failure(() => server.Roles.RemoveIdentity(id, role.Configuration.Identities[0]), UaStatusCodes.BadRequestNotAllowed);
        Failure(() => server.Roles.AddApplication(id, "urn:application"), UaStatusCodes.BadRequestNotAllowed);
        Failure(() => server.Roles.RemoveApplication(id, "urn:application"), UaStatusCodes.BadRequestNotAllowed);
        Failure(() => server.Roles.AddEndpoint(id, Endpoint()), UaStatusCodes.BadRequestNotAllowed);
        Failure(() => server.Roles.RemoveEndpoint(id, Endpoint()), UaStatusCodes.BadRequestNotAllowed);
        var flag = NamespaceMetadataTests.Field(server.AddressSpace, id, "ApplicationsExclude");
        Assert.That(flag.Write(new(UaVariant.FromBoolean(false)), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.BadRequestNotAllowed));
        Assert.That(server.Roles.TryGet(id, out var after), Is.True); Assert.That(after!.Configuration.Identities.Select(item => (item.CriteriaType, item.Criteria ?? string.Empty)),
            Is.EqualTo(role.Configuration.Identities.Select(item => (item.CriteriaType, item.Criteria ?? string.Empty))));
        Assert.That(after.Configuration.Applications, Is.Empty); Assert.That(after.Configuration.Endpoints, Is.Empty); Assert.That(after.Configuration.ApplicationsExclude, Is.True);
    }

    /// <summary>九种标准根都不能删除，但普通well-known角色的可变映射仍可由宿主正确配置。</summary>
    [Test]
    public async Task EveryWellKnownRootRemainsAndNonReservedMappingsStayEditable()
    {
        await using var server = new UaServer();
        foreach (var role in server.Roles.GetRoles()) Failure(() => server.Roles.RemoveRole(role.RoleNodeId), UaStatusCodes.BadNoDeleteRights);
        server.Roles.AddIdentity(UaNodeIds.WellKnownRoleObserver, Rule("reader"));
        Assert.That(server.Roles.TryGet(UaNodeIds.WellKnownRoleObserver, out var observer), Is.True);
        Assert.That(observer!.Configuration.Identities.Single().Criteria, Is.EqualTo("reader")); Assert.That(server.Roles.GetRoles(), Has.Length.EqualTo(9));
    }

    /// <summary>输入、公开返回值和属性编码正文均有独占存储，外部原地修改不会更改授权快照。</summary>
    [Test]
    public async Task InputReturnedObjectsAndEncodedPropertyResponsesCannotMutateThePublishedSnapshot()
    {
        await using var server = new UaServer(); var id = server.Roles.AddRole("Independent"); var rule = Rule("reader"); var endpoint = Endpoint();
        var configuration = new UaRoleConfiguration { Identities = new[] { rule }, Applications = new[] { "urn:application" }, Endpoints = new[] { endpoint } };
        server.Roles.Configure(id, configuration); rule.Criteria = "changed"; endpoint.SecurityPolicyUri = "urn:changed"; configuration.Applications[0] = "urn:changed";
        Assert.That(server.Roles.TryGet(id, out var first), Is.True); first!.Configuration.Identities[0].Criteria = "returned"; first.Configuration.Endpoints[0].SecurityPolicyUri = "urn:returned";
        var value = NamespaceMetadataTests.Field(server.AddressSpace, id, "Identities").Read(UaAttributeIds.Value).Value!.Value;
        var body = ((UaExtensionObject[])value.Value!)[0].Body!; Array.Fill(body, byte.MaxValue);
        Assert.That(server.Roles.TryGet(id, out var next), Is.True); Assert.That(next!.Configuration.Identities[0].Criteria, Is.EqualTo("reader"));
        Assert.That(next.Configuration.Applications, Is.EqualTo(new[] { "urn:application" })); Assert.That(next.Configuration.Endpoints[0].SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.Basic256Sha256));
        var fresh = NamespaceMetadataTests.Field(server.AddressSpace, id, "Identities").Read(UaAttributeIds.Value).Value!.Value;
        Assert.That(((IdentityMappingRuleType)UaMessageEncoding.DecodeExtension(((UaExtensionObject[])fresh.Value!)[0])!).Criteria, Is.EqualTo("reader"));
    }

    /// <summary>三类列表的等价重复、未命中及成功删除使用准确错误，成功后只保留其它原条目。</summary>
    [TestCase("identity")]
    [TestCase("application")]
    [TestCase("endpoint")]
    public async Task MappingEditsDistinguishEquivalentDuplicatesMissingEntriesAndExactRemoval(string kind)
    {
        await using var server = new UaServer(); var id = server.Roles.AddRole("Edits");
        Action add = kind switch { "identity" => () => server.Roles.AddIdentity(id, Rule("reader")), "application" => () => server.Roles.AddApplication(id, "urn:app"), _ => () => server.Roles.AddEndpoint(id, Endpoint()) };
        Action remove = kind switch { "identity" => () => server.Roles.RemoveIdentity(id, Rule("reader")), "application" => () => server.Roles.RemoveApplication(id, "urn:app"), _ => () => server.Roles.RemoveEndpoint(id, Endpoint()) };
        Failure(remove, UaStatusCodes.BadNotFound); add(); Failure(add, UaStatusCodes.BadAlreadyExists); remove(); Failure(remove, UaStatusCodes.BadNotFound);
        Assert.That(server.Roles.TryGet(id, out var role), Is.True); Assert.That(role!.Configuration.Identities, Is.Empty); Assert.That(role.Configuration.Applications, Is.Empty); Assert.That(role.Configuration.Endpoints, Is.Empty);
        server.Roles.AddIdentity(id, new() { CriteriaType = IdentityCriteriaType.Anonymous });
        Failure(() => server.Roles.AddIdentity(id, new() { CriteriaType = IdentityCriteriaType.Anonymous, Criteria = string.Empty }), UaStatusCodes.BadAlreadyExists);
    }

    /// <summary>总角色和总映射预算分别在准确边界拒绝，释放配置预算后可继续正常新增。</summary>
    [Test]
    public async Task CapacityIsGlobalAndRecoversAfterRemovingMappings()
    {
        await using var server = new UaServer { RoleOptions = new() { MaximumRoles = 10, MaximumMappings = 5 } };
        var id = server.Roles.AddRole("Last"); Failure(() => server.Roles.AddRole("Overflow"), UaStatusCodes.BadResourceUnavailable);
        Failure(() => server.Roles.AddRole("Last"), UaStatusCodes.BadAlreadyExists);
        server.Roles.AddIdentity(id, Rule("reader")); Failure(() => server.Roles.AddApplication(UaNodeIds.WellKnownRoleObserver, "urn:app"), UaStatusCodes.BadResourceUnavailable);
        server.Roles.RemoveIdentity(id, Rule("reader")); server.Roles.AddApplication(UaNodeIds.WellKnownRoleObserver, "urn:app");
        server.Roles.RemoveRole(id); var replacement = server.Roles.AddRole("Replacement"); Assert.That(replacement, Is.Not.EqualTo(id));
        Assert.That(server.Roles.TryGet(UaNodeIds.WellKnownRoleObserver, out var observer), Is.True); Assert.That(observer!.Configuration.Applications, Is.EqualTo(new[] { "urn:app" }));
    }

    /// <summary>取消、未知命名空间和非法NodeId不能提交部分节点，后继合法配置仍可运行。</summary>
    [Test]
    public async Task InvalidCreationAndCancellationLeaveTheDirectoryUsable()
    {
        await using var server = new UaServer(); var version = server.AddressSpace.ModelVersion;
        Failure(() => server.Roles.AddRole("BadNamespace", "urn:not-registered"), UaStatusCodes.BadInvalidArgument);
        Failure(() => server.Roles.AddRole("BadId", nodeId: UaNodeIds.ObjectsFolder), UaStatusCodes.BadNodeIdInvalid);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => server.Roles.AddRole("Cancelled", cancellationToken: cancelled.Token));
        Assert.That(server.Roles.GetRoles(), Has.Length.EqualTo(9)); Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        var id = server.Roles.AddRole("Cancelled"); server.Roles.AddIdentity(id, Rule("reader"));
        Assert.Throws<OperationCanceledException>(() => server.Roles.Configure(id, new(), cancelled.Token));
        Assert.That(server.Roles.TryGet(id, out var state), Is.True); Assert.That(state!.Configuration.Identities.Single().Criteria, Is.EqualTo("reader"));
    }

    /// <summary>任意原属节点被外部替代后拒绝修改和删除，外部实例保持不变。</summary>
    [TestCase("root")]
    [TestCase("field")]
    [TestCase("method")]
    public async Task ExternalReplacementCannotBeTakenOverByTheRoleDirectory(string part)
    {
        await using var server = new UaServer(); var id = server.Roles.AddRole("Replaced"); var space = server.AddressSpace;
        var replacedId = part == "root" ? id : part == "field" ? NamespaceMetadataTests.Field(space, id, "ApplicationsExclude").NodeId
            : space.Browse(new() { NodeId = id, ReferenceTypeId = UaNodeIds.HasComponent, BrowseDirection = BrowseDirection.Forward }).First().NodeId.NodeId;
        var replacement = new UaNode(replacedId, NodeClass.Object, new(1, "External"), default);
        space.ApplyUpdate(new(new[] { replacement }, new[] { replacedId }));
        Failure(() => server.Roles.Configure(id, new() { Identities = new[] { Rule("reader") } }), UaStatusCodes.BadNodeIdUnknown);
        Failure(() => server.Roles.RemoveRole(id), UaStatusCodes.BadNodeIdUnknown);
        Assert.That(space.TryGetNode(replacedId, out var retained), Is.True); Assert.That(retained, Is.SameAs(replacement));
        Assert.That(server.Roles.TryGet(id, out var role), Is.True); Assert.That(role!.Configuration.Identities, Is.Empty);
    }

    /// <summary>服务器停止后所有新增及修改都拒绝，发布的最终只读配置仍可观察。</summary>
    [Test]
    public async Task StoppedServerRejectsFurtherRoleChanges()
    {
        var server = new UaServer(); var id = server.Roles.AddRole("BeforeStop"); server.Roles.AddIdentity(id, Rule("reader")); await server.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => server.Roles.AddRole("AfterStop")); Assert.Throws<ObjectDisposedException>(() => server.Roles.RemoveRole(id));
        Assert.Throws<ObjectDisposedException>(() => server.Roles.Configure(id, new()));
        Assert.That(server.Roles.TryGet(id, out var final), Is.True); Assert.That(final!.Configuration.Identities.Single().Criteria, Is.EqualTo("reader"));
    }

    /// <summary>只构造规则输入，匹配语义由实际目录和上下文测试独立验证。</summary>
    internal static IdentityMappingRuleType Rule(string user) => new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = user };
    /// <summary>合法端点在存储比较中保留完整策略URI。</summary>
    internal static EndpointType Endpoint() => new() { SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 };
    /// <summary>每个错误断言核对准确协议码，不能用任意异常冒充预期失败。</summary>
    internal static void Failure(Action action, uint status) => Assert.That(Assert.Throws<UaException>(() => action())!.StatusCode, Is.EqualTo(status));
}
