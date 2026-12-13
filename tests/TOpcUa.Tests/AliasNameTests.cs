using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 别名目录的有界变更、递归过滤、版本、浏览所有权和生命周期，不用同库编解码往返代替业务断言。
/// </summary>
public sealed class AliasNameTests
{
    /// <summary>
    /// 自定义分类和业务目标采用具名字符串身份，与标准数字标识保持独立。
    /// </summary>
    private static readonly UaNodeId Root = new("alias-root", 1), Child = new("alias-child", 1), Target = new("alias-target", 1);

    /// <summary>
    /// 标准根和继承方法在监听前就可浏览，初始化不消费运行时模型版本，LastChange可实际读取。
    /// </summary>
    [Test]
    public async Task StandardCategoriesHaveExactTypesMethodsAndInitialVersions()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        Assert.That(space.ModelVersion, Is.Zero);
        Assert.That(Browse(space, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes).Select(item => item.NodeId.NodeId), Does.Contain(UaNodeIds.Aliases));
        Assert.That(Browse(space, UaNodeIds.Aliases, UaNodeIds.Organizes).Select(item => item.NodeId.NodeId),
            Is.EquivalentTo(new[] { UaNodeIds.TagVariables, UaNodeIds.Topics }));
        foreach (var id in new[] { UaNodeIds.Aliases, UaNodeIds.TagVariables, UaNodeIds.Topics })
        {
            Assert.That(space.TryGetNode(id, out var node), Is.True);
            Assert.That(node!.TypeDefinition, Is.EqualTo(UaNodeIds.AliasNameCategoryType));
            Assert.That(Browse(space, id, UaNodeIds.HasComponent).Select(item => item.BrowseName.Name),
                Is.EquivalentTo(new[] { "FindAlias", "FindAliasVerbose", "AddAliasesToCategory", "DeleteAliasesFromCategory" }));
            var property = Browse(space, id, UaNodeIds.HasProperty).Single();
            Assert.That(property.BrowseName.Name, Is.EqualTo("LastChange"));
            Assert.That(space.TryGetNode(property.NodeId.NodeId, out var value), Is.True);
            Assert.That(value!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.Zero);
            Assert.That(server.Aliases.FindAlias(id, "%"), Is.Empty);
        }
        var input = space.Browse(new BrowseDescription
        {
            NodeId = UaNodeIds.AliasNameCategoryTypeFindAlias,
            ReferenceTypeId = UaNodeIds.HasProperty,
            BrowseDirection = BrowseDirection.Forward
        });
        Assert.That(input.Select(item => item.NodeId.NodeId), Is.EquivalentTo(new[] {
            UaNodeIds.AliasNameCategoryTypeFindAliasInputArguments, UaNodeIds.AliasNameCategoryTypeFindAliasOutputArguments }));
    }

    /// <summary>
    /// 精确容量允许最后一项，重复/空名称/超额逐项拒绝；同一时刻的成功批各推进一次，失败和空批保持版本。
    /// </summary>
    [Test]
    public async Task MutationsPreserveOrderedStatusesExactCapacityAndOneVersionPerSuccessfulBatch()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { AliasOptions = new() { MaximumMappings = 2 } };
        var first = new UaExpandedNodeId(Target); var second = new UaExpandedNodeId(new UaNodeId("other", 1));
        var result = server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { "a", "a", "a", "", "b" },
            new[] { first, first, second, first, first }, null, UaNodeIds.AliasFor);
        Assert.That(result, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadBrowseNameDuplicated,
            UaStatusCodes.Good, UaStatusCodes.BadBrowseNameInvalid, UaStatusCodes.BadOutOfRange }));
        var version = checked((uint)(clock.GetUtcNow() - new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds);
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(version));
        var snapshot = server.Aliases.FindAlias(UaNodeIds.TagVariables, "%").Single();
        Assert.That(snapshot.AliasName, Is.EqualTo(new UaQualifiedName(0, "a")));
        Assert.That(snapshot.ReferencedNodes, Is.EqualTo(new[] { first, second }));
        snapshot.ReferencedNodes![0] = default;
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "a").Single().ReferencedNodes, Is.EqualTo(new[] { first, second }));
        Assert.That(server.Aliases.DeleteAliases(UaNodeIds.Aliases, new[] { "a" }, new[] { first }), Is.EqualTo(new[] { UaStatusCodes.BadNotFound }));
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.Aliases), Is.Zero);
        Assert.That(server.Aliases.DeleteAliases(UaNodeIds.TagVariables, new[] { "a", "missing" }, new[] { first, second }),
            Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNotFound }));
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(version + 1));
        Assert.That(server.Aliases.AddAliases(UaNodeIds.TagVariables, Array.Empty<string>(), Array.Empty<UaExpandedNodeId>(), null, UaNodeIds.AliasFor), Is.Empty);
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(version + 1));
        Assert.That(server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { "b" }, new[] { first }, null, UaNodeIds.AliasFor),
            Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(version + 2));
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "%").Select(item => item.AliasName.Name), Is.EquivalentTo(new[] { "a", "b" }));
    }

    /// <summary>
    /// LIKE按Unicode标量、转义和大小写处理；父查询包含后代，引用筛选同时接受自定义子类型。
    /// </summary>
    [TestCase("Temp%", 2)]
    [TestCase("temp%", 1)]
    [TestCase("温度_", 1)]
    [TestCase("A\\_B", 1)]
    [TestCase("T[e-m]mp1", 1)]
    [TestCase("", 0)]
    [TestCase(null, 0)]
    public async Task RecursiveQueriesUseUnicodeLikeAndReferenceSubtypes(string? pattern, int count)
    {
        await using var server = new UaServer();
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Plant"), MaterializeNodes = false });
        server.Aliases.AddCategory(new() { Id = Child, ParentId = Root, BrowseName = new(1, "Line"), MaterializeNodes = false });
        var subtype = new UaNodeId("custom-alias-reference", 1);
        server.AddressSpace.AddNode(new UaNode(subtype, NodeClass.ReferenceType, new(1, "CustomAlias"), new("CustomAlias")));
        server.AddressSpace.AddReference(UaNodeIds.AliasFor, UaNodeIds.HasSubtype, subtype);
        Assert.That(server.Aliases.AddAliases(Root, new[] { "Temp1", "temp1", "A_B" },
            new[] { new UaExpandedNodeId(Target), new UaExpandedNodeId(Target), new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Aliases.AddAliases(Child, new[] { "Temp2", "温度😀" },
            new[] { new UaExpandedNodeId(Target), new UaExpandedNodeId(Target) }, null, subtype), Is.All.EqualTo(UaStatusCodes.Good));
        var found = server.Aliases.FindAliasVerbose(Root, pattern, UaNodeIds.NonHierarchicalReferences);
        Assert.That(found, Has.Length.EqualTo(count));
        foreach (var alias in found)
        {
            Assert.That(alias.AliasName.NamespaceIndex, Is.EqualTo(1));
            Assert.That(alias.AliasNameCategoryId, Is.EqualTo(alias.AliasName.Name is "Temp2" or "温度😀" ? Child : Root));
            Assert.That(alias.ReferencedNodes, Is.EqualTo(new[] { new UaExpandedNodeId(Target) }));
            Assert.That(alias.ServerUris, Is.EqualTo(new[] { string.Empty }));
        }
        Assert.That(server.Aliases.FindAlias(Root, "%", subtype).Select(item => item.AliasName.Name), Is.EquivalentTo(new[] { "Temp2", "温度😀" }));
        Assert.That(server.Aliases.FindAlias(Root, "%", UaNodeIds.HasComponent), Is.Empty);
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.FindAlias(Root, "[broken"))!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
    }

    /// <summary>
    /// 真实目标具备双向AliasFor，未加载目标和远端目标保留完整展开身份，显式刷新后补齐后加载目标的逆边。
    /// </summary>
    [Test]
    public async Task MaterializedNodesPreserveOfflineRemoteAndLocalTargetsAcrossRefreshAndPartialDelete()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        AddTarget(space, Target);
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Plant") });
        var late = new UaNodeId("later-target", 1); var remote = new UaExpandedNodeId(new UaNodeId("sensor"), "urn:remote:model");
        var targets = new[] { new UaExpandedNodeId(Target), new UaExpandedNodeId(late), remote };
        var servers = new[] { string.Empty, string.Empty, "urn:remote:server" };
        Assert.That(server.Aliases.AddAliases(Root, new[] { "value", "value", "value" }, targets, servers, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
        var aliasId = Browse(space, Root, UaNodeIds.Organizes).Single().NodeId.NodeId;
        var links = Browse(space, aliasId, UaNodeIds.AliasFor);
        Assert.That(links, Has.Length.EqualTo(3));
        Assert.That(links.Select(item => item.NodeId), Does.Contain(targets[0]).And.Contain(targets[1]));
        var remoteLink = links.Single(item => item.NodeId.NamespaceUri == "urn:remote:model");
        Assert.That(remoteLink.NodeId.NodeId, Is.EqualTo(remote.NodeId)); Assert.That(remoteLink.NodeId.ServerIndex, Is.GreaterThan(0));
        Assert.That(Browse(space, Target, UaNodeIds.AliasFor, BrowseDirection.Inverse).Single().NodeId.NodeId, Is.EqualTo(aliasId));
        var detailed = server.Aliases.FindAliasVerbose(Root, "value").Single();
        Assert.That(detailed.ReferencedNodes, Is.EqualTo(targets)); Assert.That(detailed.ServerUris, Is.EqualTo(servers));
        detailed.ServerUris![2] = "urn:changed";
        Assert.That(server.Aliases.FindAliasVerbose(Root, "value").Single().ServerUris![2], Is.EqualTo("urn:remote:server"));
        AddTarget(space, late); var version = server.Aliases.GetLastChange(Root);
        server.Aliases.RefreshNodes(Root);
        Assert.That(server.Aliases.GetLastChange(Root), Is.EqualTo(version));
        Assert.That(Browse(space, late, UaNodeIds.AliasFor, BrowseDirection.Inverse).Single().NodeId.NodeId, Is.EqualTo(aliasId));
        Assert.That(server.Aliases.DeleteAliases(Root, new[] { "value" }, new[] { targets[0] }), Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(Browse(space, Root, UaNodeIds.Organizes).Single().NodeId.NodeId, Is.EqualTo(aliasId));
        Assert.That(Browse(space, Target, UaNodeIds.AliasFor, BrowseDirection.Inverse), Is.Empty);
        Assert.That(Browse(space, aliasId, UaNodeIds.AliasFor), Has.Length.EqualTo(2));
        Assert.That(server.Aliases.FindAlias(Root, "value").Single().ReferencedNodes, Is.EqualTo(targets.Skip(1)));
    }

    /// <summary>
    /// 关闭自动刷新时查询仍实时，旧浏览节点在当前映射删除后继续归目录拥有，并在最终分类退场时释放。
    /// </summary>
    [Test]
    public async Task FrozenBrowseSnapshotsRemainOwnedUntilExplicitRefreshOrCategoryRemoval()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Snapshot"), RefreshNodesOnChange = false });
        var target = new UaExpandedNodeId(Target);
        server.Aliases.AddAliases(Root, new[] { "old" }, new[] { target }, null, UaNodeIds.AliasFor);
        var old = Browse(space, Root, UaNodeIds.Organizes).Single().NodeId.NodeId;
        server.Aliases.DeleteAliases(Root, new[] { "old" }, new[] { target });
        Assert.That(server.Aliases.FindAlias(Root, "%"), Is.Empty);
        Assert.That(Browse(space, Root, UaNodeIds.Organizes).Single().NodeId.NodeId, Is.EqualTo(old));
        server.Aliases.AddAliases(Root, new[] { "new" }, new[] { target }, null, UaNodeIds.AliasFor);
        Assert.That(server.Aliases.FindAlias(Root, "%").Single().AliasName.Name, Is.EqualTo("new"));
        server.Aliases.RefreshNodes(Root);
        Assert.That(space.TryGetNode(old, out _), Is.False);
        var current = Browse(space, Root, UaNodeIds.Organizes).Single(); Assert.That(current.BrowseName.Name, Is.EqualTo("new"));
        server.Aliases.DeleteAliases(Root, new[] { "new" }, new[] { target });
        Assert.That(server.Aliases.RemoveCategory(Root), Is.True);
        Assert.That(space.TryGetNode(current.NodeId.NodeId, out _), Is.False);
        Assert.That(space.TryGetNode(Root, out _), Is.False);
        Assert.That(server.Aliases.RemoveCategory(Root), Is.False);
    }

    /// <summary>
    /// 外部同编号替换别名时后续变更不能覆盖替代实例；失败批次不发布其他新别名，清理也不误删替代节点。
    /// </summary>
    [Test]
    public async Task ReplacedOwnedNodesRejectTheWholeGraphUpdateAndAreNotDeletedByCleanup()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Owned") });
        var first = new UaExpandedNodeId(Target); var second = new UaExpandedNodeId(new UaNodeId("next", 1));
        server.Aliases.AddAliases(Root, new[] { "owned" }, new[] { first }, null, UaNodeIds.AliasFor);
        var id = Browse(space, Root, UaNodeIds.Organizes).Single().NodeId.NodeId;
        var replacement = new UaNode(id, NodeClass.Object, new(1, "Replacement"), new("Replacement"));
        space.ApplyUpdate(new(addedNodes: new[] { replacement }, removedNodes: new[] { id }));
        var version = server.Aliases.GetLastChange(Root);
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.AddAliases(Root, new[] { "owned", "new" },
            new[] { second, first }, null, UaNodeIds.AliasFor))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(server.Aliases.GetLastChange(Root), Is.EqualTo(version));
        Assert.That(server.Aliases.FindAlias(Root, "%").Single().ReferencedNodes, Is.EqualTo(new[] { first }));
        Assert.That(server.Aliases.RemoveCategory(Root), Is.True);
        Assert.That(space.TryGetNode(id, out var retained), Is.True); Assert.That(retained, Is.SameAs(replacement));
    }

    /// <summary>
    /// 外部通知抛错不撤销已经提交的图和查询目录，后续调用仍能在一致快照上继续正常操作。
    /// </summary>
    [Test]
    public async Task NotificationFailuresCannotRollBackTheAlreadyCommittedAliasCatalog()
    {
        await using var server = new UaServer();
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Atomic") });
        var failure = new ApplicationException("The observer failed.");
        void Observer(UaModelChangeSet _) => throw failure;
        server.AddressSpace.ModelChanged += Observer;
        try
        {
            Assert.That(Assert.Throws<ApplicationException>(() => server.Aliases.AddAliases(Root, new[] { "a" },
                new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor)), Is.SameAs(failure));
        }
        finally { server.AddressSpace.ModelChanged -= Observer; }
        Assert.That(server.Aliases.FindAlias(Root, "a").Single().ReferencedNodes, Is.EqualTo(new[] { new UaExpandedNodeId(Target) }));
        Assert.That(Browse(server.AddressSpace, Root, UaNodeIds.Organizes).Single().BrowseName.Name, Is.EqualTo("a"));
        Assert.That(server.Aliases.GetLastChange(Root), Is.GreaterThan(0));
        Assert.That(server.Aliases.AddAliases(Root, new[] { "b" }, new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Aliases.FindAlias(Root, "%"), Has.Length.EqualTo(2));
    }

    /// <summary>
    /// 取消和方法级输入错误在提交前拒绝，精确分类/批次边界和失败后的正常业务分别验证。
    /// </summary>
    [Test]
    public async Task BudgetsCapabilitiesAndCancellationDoNotLeavePartialMutations()
    {
        await using var server = new UaServer() { AliasOptions = new() { MaximumCategories = 4, MaximumBatchSize = 1, MaximumNameLength = 4 } };
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Root"), FindAliasVerbose = false, AddAliases = false, DeleteAliases = false, LastChange = false });
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.AddCategory(new() { Id = Child, BrowseName = new(1, "Next") }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(server.AddressSpace.TryGetNode(Child, out _), Is.False);
        Assert.That(Browse(server.AddressSpace, Root, UaNodeIds.HasComponent).Single().BrowseName.Name, Is.EqualTo("FindAlias"));
        Assert.That(Browse(server.AddressSpace, Root, UaNodeIds.HasProperty), Is.Empty);
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.FindAliasVerbose(Root, "%"))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.AddAliases(Root, new[] { "x" }, new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { "a", "b" },
            new[] { new UaExpandedNodeId(Target), new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { "a" }, Array.Empty<UaExpandedNodeId>(), null, UaNodeIds.AliasFor))!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { "a" }, new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor, cancelled.Token));
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.Zero);
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "%"), Is.Empty);
        Assert.That(server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { "abcd" }, new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "abcd").Single().AliasName.Name, Is.EqualTo("abcd"));
    }

    /// <summary>
    /// 并发批次共用全局容量和提交顺序，读者不枚举正在修改的字典；释放一个槽位后能再次精确使用。
    /// </summary>
    [Test]
    public async Task ConcurrentBatchesPublishWholeSnapshotsWithoutLosingTargetsOrCapacity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer() { AliasOptions = new() { MaximumMappings = 32 } };
        var tasks = Enumerable.Range(0, 32).Select(index => Task.Run(() =>
        {
            var target = new UaExpandedNodeId(new UaNodeId("target-" + index, 1));
            var status = server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { "concurrent" }, new[] { target }, null, UaNodeIds.AliasFor, timeout.Token);
            Assert.That(status, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "concurrent").Single().ReferencedNodes, Does.Contain(target));
        }, timeout.Token)).ToArray();
        await Task.WhenAll(tasks).WaitAsync(timeout.Token);
        var result = server.Aliases.FindAlias(UaNodeIds.TagVariables, "concurrent").Single();
        Assert.That(result.ReferencedNodes!.Select(value => value.NodeId.StringIdentifier),
            Is.EquivalentTo(Enumerable.Range(0, 32).Select(index => "target-" + index)));
        var targetToReuse = new UaExpandedNodeId(Target);
        Assert.That(server.Aliases.AddAliases(UaNodeIds.Topics, new[] { "full" }, new[] { targetToReuse }, null, UaNodeIds.AliasFor),
            Is.EqualTo(new[] { UaStatusCodes.BadOutOfRange }));
        server.Aliases.DeleteAliases(UaNodeIds.TagVariables, new[] { "concurrent" }, new[] { result.ReferencedNodes![0] });
        Assert.That(server.Aliases.AddAliases(UaNodeIds.Topics, new[] { "reused" }, new[] { targetToReuse }, null, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 无法上线编码的名称和无法解释的数字索引逐项失败，合法离线URI与同批正常映射仍完整提交。
    /// </summary>
    [Test]
    public async Task InvalidUnicodeAndTargetIndexesFailPerItemWithoutPoisoningValidMappings()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Boundary") });
        var remoteIndex = space.RegisterServerUri("urn:alias:remote");
        var local = new UaExpandedNodeId(Target);
        var offline = new UaExpandedNodeId(new UaNodeId("offline"), "urn:not-loaded:model");
        var remote = new UaExpandedNodeId(new UaNodeId("remote", ushort.MaxValue), ServerIndex: remoteIndex);
        var states = server.Aliases.AddAliases(Root,
            new[] { "broken\ud800", "unknown-ns", "unknown-server", "mismatch", "invalid-uri", "offline", "remote", "valid😀" },
            new[] { local, new(new UaNodeId("missing", ushort.MaxValue)), new(Target, ServerIndex: uint.MaxValue), remote, local, offline, remote, local },
            new[] { "", "", "", "urn:alias:other", "relative", "", "urn:alias:remote", "" }, UaNodeIds.AliasFor);
        Assert.That(states, Is.EqualTo(new[] { UaStatusCodes.BadBrowseNameInvalid, UaStatusCodes.BadNodeIdInvalid,
            UaStatusCodes.BadNodeIdInvalid, UaStatusCodes.BadNodeIdInvalid, UaStatusCodes.BadInvalidArgument,
            UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(server.Aliases.FindAlias(Root, "%").Select(item => item.AliasName.Name), Is.EquivalentTo(new[] { "offline", "remote", "valid😀" }));
        var aliases = Browse(space, Root, UaNodeIds.Organizes);
        var remoteId = aliases.Single(item => item.BrowseName.Name == "remote").NodeId.NodeId;
        Assert.That(Browse(space, remoteId, UaNodeIds.AliasFor).Single().NodeId, Is.EqualTo(remote));
        var version = server.Aliases.GetLastChange(Root);
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.AddCategory(new() { Id = Child, BrowseName = new(1, "invalid\udfff") }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNodeIdInvalid));
        Assert.That(server.Aliases.GetLastChange(Root), Is.EqualTo(version));
        Assert.That(server.Aliases.DeleteAliases(Root, new[] { "valid😀" }, new[] { local }), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Aliases.FindAlias(Root, "valid_"), Is.Empty);
    }

    /// <summary>
    /// 祖先搜索不能从已被同编号替换的子分类返回旧目录；移除旧分类不会误删外部替代节点。
    /// </summary>
    [Test]
    public async Task AncestorSearchRejectsAReplacedDescendantAndRecoversAfterOwnedRemoval()
    {
        await using var server = new UaServer();
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Parent") });
        server.Aliases.AddCategory(new() { Id = Child, ParentId = Root, BrowseName = new(1, "Child") });
        server.Aliases.AddAliases(Child, new[] { "value" }, new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor);
        Assert.That(server.Aliases.FindAlias(Root, "%").Single().AliasName.Name, Is.EqualTo("value"));
        var replacement = new UaNode(Child, NodeClass.Object, new(1, "Foreign"), new("Foreign"));
        server.AddressSpace.ApplyUpdate(new(new[] { replacement }, new[] { Child }));
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.FindAlias(Root, "%"))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(server.Aliases.RemoveCategory(Child), Is.True);
        Assert.That(server.AddressSpace.TryGetNode(Child, out var actual), Is.True); Assert.That(actual, Is.SameAs(replacement));
        server.Aliases.AddAliases(Root, new[] { "next" }, new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor);
        Assert.That(server.Aliases.FindAlias(Root, "%").Single().AliasName.Name, Is.EqualTo("next"));
    }

    /// <summary>
    /// 同名批次只生成最终目标数组，保持顺序、满容量重复状态和批内重复删除的实际结果。
    /// </summary>
    [Test]
    public async Task LargeSameNameBatchesPreserveOrderingDuplicatesAndExactReleasedCapacity()
    {
        const int count = 2048;
        await using var server = new UaServer() { AliasOptions = new() { MaximumMappings = count } };
        var targets = Enumerable.Range(0, count).Select(index => new UaExpandedNodeId(new UaNodeId("batch-" + index, 1))).ToArray();
        Assert.That(server.Aliases.AddAliases(UaNodeIds.TagVariables, Enumerable.Repeat("same", count).ToArray(), targets, null, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "same").Single().ReferencedNodes, Is.EqualTo(targets));
        var version = server.Aliases.GetLastChange(UaNodeIds.TagVariables);
        Assert.That(server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { "same", "new" }, new[] { targets[0], targets[0] }, null, UaNodeIds.AliasFor),
            Is.EqualTo(new[] { UaStatusCodes.BadBrowseNameDuplicated, UaStatusCodes.BadOutOfRange }));
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(version));
        Assert.That(server.Aliases.DeleteAliases(UaNodeIds.TagVariables, new[] { "same", "same", "same" }, new[] { targets[0], targets[0], targets[1] }),
            Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNotFound, UaStatusCodes.Good }));
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "same").Single().ReferencedNodes, Is.EqualTo(targets.Skip(2)));
        Assert.That(server.Aliases.AddAliases(UaNodeIds.Topics, new[] { "one", "two", "three" }, new[] { targets[0], targets[1], targets[2] }, null, UaNodeIds.AliasFor),
            Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadOutOfRange }));
    }

    /// <summary>
    /// 同一完整身份的不同URI/数字写法在逐项阶段去重，不能到生成引用时才让整批合法项回滚。
    /// </summary>
    [Test]
    public async Task EquivalentUriAndNumericIdentitiesRejectOnlyDuplicateEntries()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Canonical") });
        var index = space.RegisterServerUri("urn:canonical:server");
        var local = new UaExpandedNodeId(Target);
        var uriLocal = new UaExpandedNodeId(new UaNodeId(Target.StringIdentifier!), space.TextEncodingContext.NamespaceUris[Target.NamespaceIndex]);
        var remote = new UaExpandedNodeId(new UaNodeId("remote"), "urn:canonical:model");
        var indexed = remote with { ServerIndex = index };
        Assert.That(server.Aliases.AddAliases(Root, new[] { "local", "local", "remote", "remote", "next" },
            new[] { local, uriLocal, remote, indexed, local }, new[] { "", "", "urn:canonical:server", "", "" }, UaNodeIds.AliasFor),
            Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadBrowseNameDuplicated, UaStatusCodes.Good,
                UaStatusCodes.BadBrowseNameDuplicated, UaStatusCodes.Good }));
        Assert.That(server.Aliases.FindAlias(Root, "%").Select(item => item.AliasName.Name), Is.EquivalentTo(new[] { "local", "remote", "next" }));
        foreach (var node in Browse(space, Root, UaNodeIds.Organizes)) Assert.That(Browse(space, node.NodeId.NodeId, UaNodeIds.AliasFor), Has.Length.EqualTo(1));
    }

    /// <summary>
    /// 仅创建本测试拥有的普通变量，保证本地别名反向引用可实际浏览。
    /// </summary>
    private static void AddTarget(UaAddressSpace space, UaNodeId id)
        => space.AddNode(new UaNode(id, NodeClass.Variable, new(1, id.StringIdentifier), new(id.StringIdentifier), UaNodeIds.Int32, new(UaVariant.FromInt32(57))));

    /// <summary>
    /// 取完整浏览结果用于身份和类型断言，不只检查节点存在。
    /// </summary>
    private static ReferenceDescription[] Browse(UaAddressSpace space, UaNodeId id, UaNodeId reference, BrowseDirection direction = BrowseDirection.Forward)
        => space.Browse(new BrowseDescription { NodeId = id, ReferenceTypeId = reference, BrowseDirection = direction, ResultMask = UaBrowseResultMasks.All });
}
