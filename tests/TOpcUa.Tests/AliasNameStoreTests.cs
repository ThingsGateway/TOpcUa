using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 借用后端的唯一归属、代次、只读贡献、坏响应、取消、停机排空和真实TCP；不以节点存在替代数据结果。
/// </summary>
public sealed class AliasNameStoreTests
{
    /// <summary>
    /// 应用目标及可物化分类采用具名身份，不把任意数字混入标准节点目录。
    /// </summary>
    private static readonly UaNodeId Target = new("store-target", 1), Category = new("store-category", 1);

    /// <summary>
    /// 新代替代、共享同一后端、重叠拒绝和旧租约释放都保留当前实际所有者；后端声明变化不能扩大旧注册。
    /// </summary>
    [Test]
    public async Task RegistrationsHaveIndependentOwnershipAndDoNotRemoveTheirReplacements()
    {
        await using var server = new UaServer(); await using var first = new UaServer(); await using var second = new UaServer();
        Add(first.Aliases, UaNodeIds.TagVariables, "first"); Add(second.Aliases, UaNodeIds.TagVariables, "second");
        var original = new AliasNameStoreProbe(first.Aliases, UaNodeIds.TagVariables);
        var replacement = new AliasNameStoreProbe(second.Aliases, UaNodeIds.TagVariables);
        var owner = Guid.NewGuid();
        using var old = server.Aliases.Stores.Register(original, owner);
        using var current = server.Aliases.Stores.Register(replacement, owner);
        old.Dispose(); original.Emit(UaNodeIds.TagVariables, uint.MaxValue);
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%")).Single().AliasName.Name, Is.EqualTo("second"));
        using var shared = server.Aliases.Stores.Register(replacement, Guid.NewGuid());
        current.Dispose();
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%")).Single().AliasName.Name, Is.EqualTo("second"));
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.Stores.Register(original, Guid.NewGuid()))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        replacement.Categories = new[] { UaNodeIds.TagVariables, UaNodeIds.Topics };
        Add(server.Aliases, UaNodeIds.Topics, "local-topic");
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.Topics, "%")).Single().AliasName.Name, Is.EqualTo("local-topic"));
        shared.Dispose();
        Assert.That(await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%"), Is.Empty);
        Assert.That(first.Aliases.FindAlias(UaNodeIds.TagVariables, "%").Single().AliasName.Name, Is.EqualTo("first"));
        Assert.That(second.Aliases.FindAlias(UaNodeIds.TagVariables, "%").Single().AliasName.Name, Is.EqualTo("second"));
    }

    /// <summary>
    /// 父查询统一递归并执行Unicode和引用筛选，贡献者动态加入查询且增删只进入所有者；结果为独占副本。
    /// </summary>
    [Test]
    public async Task ContributorsMergeReadOnlyResultsAndMutationsUseOnlyTheCurrentOwner()
    {
        await using var server = new UaServer(); await using var ownerServer = new UaServer(); await using var contributed = new UaServer();
        Add(server.Aliases, UaNodeIds.TagVariables, "hidden-local"); Add(server.Aliases, UaNodeIds.Topics, "local-topic");
        Add(ownerServer.Aliases, UaNodeIds.TagVariables, "Temp1"); Add(contributed.Aliases, UaNodeIds.TagVariables, "Temp😀");
        var owner = new AliasNameStoreProbe(ownerServer.Aliases, UaNodeIds.TagVariables);
        var contributor = new AliasNameStoreProbe(contributed.Aliases);
        contributor.Coverage.Add(UaNodeIds.TagVariables);
        using var claim = server.Aliases.Stores.Register(owner, Guid.NewGuid());
        using var contribution = server.Aliases.Stores.Register(contributor, Guid.NewGuid(), contributor: true);
        var found = await server.Aliases.Stores.FindAliasVerboseAsync(UaNodeIds.Aliases, "Temp_", UaNodeIds.NonHierarchicalReferences);
        Assert.That(found.Select(item => item.AliasName.Name), Is.EquivalentTo(new[] { "Temp1", "Temp😀" }));
        Assert.That(found.Select(item => item.AliasNameCategoryId), Is.All.EqualTo(UaNodeIds.TagVariables));
        found[0].ReferencedNodes![0] = default;
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "Temp1")).Single().ReferencedNodes, Is.EqualTo(new[] { new UaExpandedNodeId(Target) }));
        Assert.That(await server.Aliases.Stores.FindAliasAsync(UaNodeIds.Aliases, "%", UaNodeIds.HasComponent), Is.Empty);
        var names = new[] { "new" }; var targets = new[] { new UaExpandedNodeId(Target) };
        Assert.That(await server.Aliases.Stores.AddAliasesAsync(UaNodeIds.TagVariables, names, targets, null, UaNodeIds.AliasFor), Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(owner.ReceivedNames, Is.Not.SameAs(names)); Assert.That(owner.Mutations, Is.EqualTo(1)); Assert.That(contributor.Mutations, Is.Zero);
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(ownerServer.Aliases.GetLastChange(UaNodeIds.TagVariables)));
        contributor.Coverage.Clear();
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "Temp_")).Single().AliasName.Name, Is.EqualTo("Temp1"));
        Assert.That(await server.Aliases.Stores.DeleteAliasesAsync(UaNodeIds.TagVariables, names, targets), Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(owner.Mutations, Is.EqualTo(2)); Assert.That(contributor.Mutations, Is.Zero);
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "%").Single().AliasName.Name, Is.EqualTo("hidden-local"));
    }

    /// <summary>
    /// 旧读取已经进入后端才替代注册，恢复响应必须报告旧代失效，后继读取确实来自新后端。
    /// </summary>
    [Test]
    public async Task ReplacedInFlightReadsCannotReturnOldBackendResults()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); await using var backend = new UaServer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables)
        {
            ReadHandler = async (_, token) =>
            {
                entered.TrySetResult(); await resume.Task.WaitAsync(token); return new[] { Definition("old") };
            }
        };
        var owner = Guid.NewGuid(); using var old = server.Aliases.Stores.Register(original, owner);
        var pending = server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%", cancellationToken: timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        var replacement = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables) { ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(new[] { Definition("new") }) };
        using var current = server.Aliases.Stores.Register(replacement, owner); old.Dispose(); resume.TrySetResult();
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%", cancellationToken: timeout.Token)).Single().AliasName.Name, Is.EqualTo("new"));
    }

    /// <summary>
    /// 外部读取忽略取消时服务器仍须排空真实在途工作；取消传递后不接收迟到结果，也不释放借用的后端。
    /// </summary>
    [Test]
    public async Task ShutdownCancelsAndDrainsBorrowedBackendWork()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var backend = new UaServer(); var server = new UaServer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables)
        {
            ReadHandler = async (_, token) =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult()); entered.TrySetResult();
                await resume.Task; return new[] { Definition("late") };
            }
        };
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        var pending = server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%", cancellationToken: timeout.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token); var stopping = server.DisposeAsync().AsTask();
            await cancelled.Task.WaitAsync(timeout.Token); Assert.That(stopping.IsCompleted, Is.False);
            resume.TrySetResult();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending.WaitAsync(timeout.Token));
            await stopping.WaitAsync(timeout.Token);
            Add(backend.Aliases, UaNodeIds.TagVariables, "still-owned");
            Assert.That(backend.Aliases.FindAlias(UaNodeIds.TagVariables, "%").Single().AliasName.Name, Is.EqualTo("still-owned"));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%"));
        }
        finally { resume.TrySetResult(); await server.DisposeAsync(); }
    }

    /// <summary>
    /// 坏快照整份拒绝且没有部分物化，修正后同一注册仍能正常读取；状态计数错误也不能伪装成功变更。
    /// </summary>
    [TestCase("name")]
    [TestCase("duplicate")]
    [TestCase("reference")]
    [TestCase("target")]
    [TestCase("servers")]
    public async Task InvalidBackendSnapshotsDoNotPublishPartialBrowseModels(string fault)
    {
        await using var server = new UaServer(); await using var backend = new UaServer();
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Backend") });
        backend.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Backend") });
        var invalid = fault switch
        {
            "name" => Definition("broken\ud800"),
            "reference" => Definition("bad") with { ReferenceType = UaNodeIds.HasComponent },
            "target" => Definition("bad") with { Targets = new[] { new UaExpandedNodeId(new UaNodeId("invalid", ushort.MaxValue)) } },
            "servers" => Definition("bad") with { Servers = new[] { "", "" } },
            _ => Definition("valid")
        };
        IReadOnlyList<UaAliasDefinition> snapshot = new[] { Definition("valid"), invalid };
        var store = new AliasNameStoreProbe(backend.Aliases, Category) { ReadHandler = (_, _) => ValueTask.FromResult(snapshot) };
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        var error = await Assert.ThrowsAsync<UaException>(async () => await server.Aliases.Stores.RefreshNodesAsync(Category));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(server.AddressSpace.Browse(new BrowseDescription { NodeId = Category, ReferenceTypeId = UaNodeIds.Organizes }), Is.Empty);
        snapshot = new[] { Definition("valid") }; await server.Aliases.Stores.RefreshNodesAsync(Category);
        var browsed = server.AddressSpace.Browse(new BrowseDescription { NodeId = Category, ReferenceTypeId = UaNodeIds.Organizes, ResultMask = UaBrowseResultMasks.All }).Single();
        Assert.That(browsed.BrowseName.Name, Is.EqualTo("valid"));
        Assert.That(server.AddressSpace.Browse(new BrowseDescription { NodeId = browsed.NodeId.NodeId, ReferenceTypeId = UaNodeIds.AliasFor }).Single().NodeId,
            Is.EqualTo(new UaExpandedNodeId(Target)));
        store.MutationHandler = (_, _, _, _) => ValueTask.FromResult(Array.Empty<uint>());
        error = await Assert.ThrowsAsync<UaException>(async () => await server.Aliases.Stores.AddAliasesAsync(Category, new[] { "bad" }, new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError)); Assert.That(store.Mutations, Is.EqualTo(1));
        claim.Dispose(); server.Aliases.RefreshNodes(Category);
        Assert.That(server.AddressSpace.TryGetNode(browsed.NodeId.NodeId, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(Category, out _), Is.True);
    }

    /// <summary>
    /// 外部后端和贡献者不能各自重新获得完整映射预算，精确上限成功而下一个来源明确失败。
    /// </summary>
    [Test]
    public async Task AllBackendSourcesShareOneMappingAndResultBudget()
    {
        await using var server = new UaServer() { AliasOptions = new() { MaximumMappings = 1 } }; await using var backend = new UaServer();
        var owner = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables) { ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(new[] { Definition("owner") }) };
        var extra = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables) { ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(new[] { Definition("extra") }) };
        using var claim = server.Aliases.Stores.Register(owner, Guid.NewGuid());
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%")).Single().AliasName.Name, Is.EqualTo("owner"));
        using var contribution = server.Aliases.Stores.Register(extra, Guid.NewGuid(), true);
        var error = await Assert.ThrowsAsync<UaException>(async () => await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%"));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        contribution.Dispose();
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%")).Single().AliasName.Name, Is.EqualTo("owner"));
    }

    /// <summary>
    /// 真实线上四方法按调用时后端分派，客户端读回正确正文和逐项状态，释放租约后原Session仍可正常使用本地目录。
    /// </summary>
    [Test]
    public async Task StandardTcpMethodsUseTheBorrowedStoreAndRecoverAfterLeaseRelease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); await using var backend = new UaServer();
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "RemoteStore"), RequireSecurityAdminForMutations = false });
        backend.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "RemoteStore") });
        var store = new AliasNameStoreProbe(backend.Aliases, Category); using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var aliases = new UaAliasNamesClient(client); var target = new UaExpandedNodeId(Target);
        Assert.That(await aliases.AddAliasesToCategoryAsync(Category, new[] { "stored", "stored" }, new[] { target, target }, Array.Empty<string>(), UaNodeIds.AliasFor, timeout.Token),
            Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadBrowseNameDuplicated }));
        Assert.That(server.Aliases.FindAlias(Category, "%"), Is.Empty);
        Assert.That((await aliases.FindAliasVerboseAsync(UaNodeIds.Aliases, "stored", default, timeout.Token)).Single().AliasNameCategoryId, Is.EqualTo(Category));
        Assert.That((await aliases.FindAliasAsync(Category, "%", default, timeout.Token)).Single().ReferencedNodes, Is.EqualTo(new[] { target }));
        Assert.That(await aliases.DeleteAliasesFromCategoryAsync(Category, new[] { "stored" }, new[] { target }, timeout.Token), Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(store.Mutations, Is.EqualTo(2)); claim.Dispose();
        Assert.That(await aliases.AddAliasesToCategoryAsync(Category, new[] { "local" }, new[] { target }, Array.Empty<string>(), UaNodeIds.AliasFor, timeout.Token), Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await aliases.FindAliasAsync(Category, "%", default, timeout.Token)).Single().AliasName.Name, Is.EqualTo("local"));
        Assert.That(store.Mutations, Is.EqualTo(2));
    }

    /// <summary>
    /// 准备版本元数据失败不能先替代当前路由，修复后相同OwnerId仍可完成正式替代。
    /// </summary>
    [Test]
    public async Task RegistrationMetadataFailurePreservesTheCurrentOwnerAndAllowsRetry()
    {
        await using var server = new UaServer(); await using var backend = new UaServer();
        Add(backend.Aliases, UaNodeIds.TagVariables, "original"); var owner = Guid.NewGuid();
        var first = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables);
        using var original = server.Aliases.Stores.Register(first, owner);
        var failure = new ApplicationException("The backend metadata failed.");
        var next = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables) { VersionHandler = _ => throw failure };
        Assert.That(Assert.Throws<ApplicationException>(() => server.Aliases.Stores.Register(next, owner)), Is.SameAs(failure));
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%")).Single().AliasName.Name, Is.EqualTo("original"));
        next.VersionHandler = _ => 57; using var replacement = server.Aliases.Stores.Register(next, owner); original.Dispose();
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(57));
        Assert.That((await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%")).Single().AliasName.Name, Is.EqualTo("original"));
    }

    /// <summary>
    /// 注册读取元数据时后端可同时提交事件，旧同步返回不得覆盖已经接收但尚未发布的版本。
    /// </summary>
    [Test]
    public async Task AChangeDuringRegistrationWinsOverTheOlderMetadataRead()
    {
        await using var server = new UaServer(); await using var backend = new UaServer();
        var store = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables);
        store.VersionHandler = id => { store.Emit(id, 73); return 57; };
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(73));
        store.Emit(UaNodeIds.TagVariables, 74);
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(74));
    }

    /// <summary>
    /// 动态贡献者读取期间同编号分类被重建时，旧响应不能进入新分类；重新发起才使用新模型。
    /// </summary>
    [Test]
    public async Task ContributorResultsCannotCrossARecreatedCategoryGeneration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); await using var backend = new UaServer();
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Before") });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contribution = new AliasNameStoreProbe(backend.Aliases)
        {
            ReadHandler = async (_, token) =>
            {
                entered.TrySetResult(); await resume.Task.WaitAsync(token); return new[] { Definition("old") };
            }
        };
        contribution.Coverage.Add(Category); using var claim = server.Aliases.Stores.Register(contribution, Guid.NewGuid(), true);
        var pending = server.Aliases.Stores.FindAliasAsync(Category, "%", cancellationToken: timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        Assert.That(server.Aliases.RemoveCategory(Category), Is.True);
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "After") }); resume.TrySetResult();
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        contribution.ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(new[] { Definition("new") });
        Assert.That((await server.Aliases.Stores.FindAliasAsync(Category, "%", cancellationToken: timeout.Token)).Single().AliasName.Name, Is.EqualTo("new"));
    }

    /// <summary>
    /// 后端已经提交但响应尚未返回时撤销租约，调用报告失效而不自动重放；后继本地操作只执行一次。
    /// </summary>
    [Test]
    public async Task RetiredMutationDoesNotReplayAnAlreadyCommittedBackendChange()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); await using var backend = new UaServer();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables)
        {
            MutationHandler = async (id, names, targets, token) =>
            {
                var status = backend.Aliases.AddAliases(id, names, targets, null, UaNodeIds.AliasFor, token);
                entered.TrySetResult(); await resume.Task.WaitAsync(token); return status;
            }
        };
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        var pending = server.Aliases.Stores.AddAliasesAsync(UaNodeIds.TagVariables, new[] { "committed" }, new[] { new UaExpandedNodeId(Target) }, null,
            UaNodeIds.AliasFor, timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token); claim.Dispose(); resume.TrySetResult();
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown)); Assert.That(store.Mutations, Is.EqualTo(1));
        Assert.That(backend.Aliases.FindAlias(UaNodeIds.TagVariables, "%").Single().AliasName.Name, Is.EqualTo("committed"));
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "%"), Is.Empty);
        Assert.That(await server.Aliases.Stores.AddAliasesAsync(UaNodeIds.TagVariables, new[] { "next" }, new[] { new UaExpandedNodeId(Target) }, null,
            UaNodeIds.AliasFor, timeout.Token), Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "%").Single().AliasName.Name, Is.EqualTo("next")); Assert.That(store.Mutations, Is.EqualTo(1));
    }

    /// <summary>
    /// 首次物化、事件刷新和关闭刷新后的显式更新都改变实际浏览结果；查询始终读取当前后端。
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task BackendMaterializationHonorsInitialAndAutomaticRefreshOptions(bool automatic)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); await using var backend = new UaServer();
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Browse"), RefreshNodesOnChange = automatic });
        backend.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Browse") });
        Add(backend.Aliases, Category, "initial"); var store = new AliasNameStoreProbe(backend.Aliases, Category);
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        await claim.RefreshCompletion.WaitAsync(timeout.Token);
        Assert.That(BrowseAliases(server), Is.EqualTo(new[] { "initial" }));
        Assert.That(await server.Aliases.Stores.AddAliasesAsync(Category, new[] { "added" }, new[] { new UaExpandedNodeId(Target) }, null,
            UaNodeIds.AliasFor, timeout.Token), Is.EqualTo(new[] { UaStatusCodes.Good }));
        await claim.RefreshCompletion.WaitAsync(timeout.Token);
        Assert.That(BrowseAliases(server), Is.EquivalentTo(automatic ? new[] { "initial", "added" } : new[] { "initial" }));
        Assert.That((await server.Aliases.Stores.FindAliasAsync(Category, "%", cancellationToken: timeout.Token)).Select(item => item.AliasName.Name),
            Is.EquivalentTo(new[] { "initial", "added" }));
        Add(backend.Aliases, Category, "external"); store.Emit(Category);
        await claim.RefreshCompletion.WaitAsync(timeout.Token);
        Assert.That(BrowseAliases(server), Is.EquivalentTo(automatic ? new[] { "initial", "added", "external" } : new[] { "initial" }));
        await server.Aliases.Stores.RefreshNodesAsync(Category, timeout.Token);
        Assert.That(BrowseAliases(server), Is.EquivalentTo(new[] { "initial", "added", "external" }));
        Assert.That(await server.Aliases.Stores.DeleteAliasesAsync(Category, new[] { "initial" }, new[] { new UaExpandedNodeId(Target) }, timeout.Token),
            Is.EqualTo(new[] { UaStatusCodes.Good }));
        await claim.RefreshCompletion.WaitAsync(timeout.Token);
        Assert.That(BrowseAliases(server), Is.EquivalentTo(automatic ? new[] { "added", "external" } : new[] { "initial", "added", "external" }));
        Assert.That(server.Aliases.GetLastChange(Category), Is.EqualTo(backend.Aliases.GetLastChange(Category)));
    }

    /// <summary>
    /// 显式刷新读取期间的变更不能让旧正文或旧VersionTime覆盖新事件，拒绝后相同入口可以恢复。
    /// </summary>
    [Test]
    public async Task RefreshRejectsAStaleSnapshotAndPreservesTheNewerEventVersion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); await using var backend = new UaServer();
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Stable"), MaterializeNodes = false });
        backend.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Stable") });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new AliasNameStoreProbe(backend.Aliases, Category);
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        store.ReadHandler = async (_, token) => { entered.TrySetResult(); await resume.Task.WaitAsync(token); return new[] { Definition("old") }; };
        var refresh = server.Aliases.Stores.RefreshNodesAsync(Category, timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token); store.Emit(Category, 101); store.VersionHandler = _ => 99; resume.TrySetResult();
        var error = await Assert.ThrowsAsync<UaException>(async () => await refresh.WaitAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState)); Assert.That(server.Aliases.GetLastChange(Category), Is.EqualTo(101));
        store.ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(new[] { Definition("new") });
        store.VersionHandler = _ => 102; await server.Aliases.Stores.RefreshNodesAsync(Category, timeout.Token);
        Assert.That(server.Aliases.GetLastChange(Category), Is.EqualTo(102));
        Assert.That((await server.Aliases.Stores.FindAliasAsync(Category, "%", cancellationToken: timeout.Token)).Single().AliasName.Name, Is.EqualTo("new"));
    }

    /// <summary>
    /// 自动刷新期间的事件合并为一次后继读取，旧响应不短暂发布到模型且最终浏览与新版本一致。
    /// </summary>
    [Test]
    public async Task EventsDuringRefreshCoalesceAndPublishOnlyTheCurrentBackendSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); await using var backend = new UaServer();
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Automatic") });
        backend.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Automatic") });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var reads = 0;
        var store = new AliasNameStoreProbe(backend.Aliases, Category)
        {
            ReadHandler = async (_, token) =>
            {
                if (Interlocked.Increment(ref reads) == 1) { entered.TrySetResult(); await resume.Task.WaitAsync(token); return new[] { Definition("stale") }; }
                return new[] { Definition("current") };
            }
        };
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            for (uint version = 201; version <= 210; version++) store.Emit(Category, version);
            store.VersionHandler = _ => 210; resume.TrySetResult(); await claim.RefreshCompletion.WaitAsync(timeout.Token);
            Assert.That(BrowseAliases(server), Is.EqualTo(new[] { "current" })); Assert.That(reads, Is.EqualTo(2));
            Assert.That(server.Aliases.GetLastChange(Category), Is.EqualTo(210));
        }
        finally { resume.TrySetResult(); }
    }

    /// <summary>
    /// 首次后端物化失败可由租约观察；后续事件恢复后发布真实浏览模型且清除失败，不重放任何变更。
    /// </summary>
    [Test]
    public async Task AutomaticRefreshFailuresAreObservableAndRecoverOnTheNextChange()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); await using var backend = new UaServer();
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Recover") });
        backend.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Recover") });
        var store = new AliasNameStoreProbe(backend.Aliases, Category) { ReadHandler = (_, _) => throw new InvalidOperationException("The backend read failed.") };
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await claim.RefreshCompletion.WaitAsync(timeout.Token));
        Assert.That(BrowseAliases(server), Is.Empty);
        store.ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(new[] { Definition("recovered") }); store.Emit(Category, 301);
        await claim.RefreshCompletion.WaitAsync(timeout.Token);
        Assert.That(BrowseAliases(server), Is.EqualTo(new[] { "recovered" })); Assert.That(store.Mutations, Is.Zero);
    }

    /// <summary>
    /// 停机等待自动物化的真实在途调用，取消后迟到正文不再发布且借用后端仍可继续使用。
    /// </summary>
    [Test]
    public async Task ShutdownCancelsAndDrainsAutomaticMaterialization()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var backend = new UaServer(); var server = new UaServer();
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Drain") });
        backend.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Drain") });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new AliasNameStoreProbe(backend.Aliases, Category)
        {
            ReadHandler = async (_, token) =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult()); entered.TrySetResult();
                await resume.Task; return new[] { Definition("late") };
            }
        };
        using var claim = server.Aliases.Stores.Register(store, Guid.NewGuid());
        try
        {
            await entered.Task.WaitAsync(timeout.Token); var stopping = server.DisposeAsync().AsTask();
            await cancelled.Task.WaitAsync(timeout.Token); Assert.That(stopping.IsCompleted, Is.False); resume.TrySetResult();
            await stopping.WaitAsync(timeout.Token); Assert.That(BrowseAliases(server), Is.Empty);
            Add(backend.Aliases, Category, "still-borrowed");
            Assert.That(backend.Aliases.FindAlias(Category, "%").Single().AliasName.Name, Is.EqualTo("still-borrowed"));
        }
        finally { resume.TrySetResult(); await server.DisposeAsync(); }
    }

    /// <summary>
    /// 替代后旧事件解绑失败仍交还有效新租约，旧回调不能改写新目录，停止重试清理失败资源。
    /// </summary>
    [Test]
    public async Task FailedOldUnsubscriptionDoesNotHideThePublishedReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); await using var backend = new UaServer();
        var oldStore = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables) { FailUnsubscribe = true };
        var newStore = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables);
        var owner = Guid.NewGuid(); using var old = server.Aliases.Stores.Register(oldStore, owner);
        using var current = server.Aliases.Stores.Register(newStore, owner);
        Assert.That(old.ReleaseError, Is.TypeOf<InvalidOperationException>()); oldStore.Emit(UaNodeIds.TagVariables, 555);
        Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.EqualTo(backend.Aliases.GetLastChange(UaNodeIds.TagVariables)));
        oldStore.FailUnsubscribe = false; await server.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        Assert.That(oldStore.Subscribers, Is.Zero); Assert.That(newStore.Subscribers, Is.Zero); Assert.That(old.ReleaseError, Is.Null);
    }

    /// <summary>
    /// 一个后端的事件解绑抛出异常不能阻止其余后端清理，服务器在全部收尾后报告准确失败。
    /// </summary>
    [Test]
    public async Task ShutdownAttemptsEveryUnsubscriptionBeforeReportingCleanupFailure()
    {
        await using var backend = new UaServer(); var server = new UaServer();
        var bad = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.TagVariables) { FailUnsubscribe = true };
        var good = new AliasNameStoreProbe(backend.Aliases, UaNodeIds.Topics);
        using var first = server.Aliases.Stores.Register(bad, Guid.NewGuid()); using var second = server.Aliases.Stores.Register(good, Guid.NewGuid());
        await Assert.ThrowsAsync<AggregateException>(async () => await server.DisposeAsync());
        Assert.That(bad.Unsubscriptions, Is.EqualTo(1)); Assert.That(good.Unsubscriptions, Is.EqualTo(1)); Assert.That(good.Subscribers, Is.Zero);
        Assert.That(first.ReleaseError, Is.TypeOf<InvalidOperationException>()); bad.FailUnsubscribe = false; first.Dispose();
        Assert.That(bad.Subscribers, Is.Zero);
    }

    /// <summary>
    /// 不同后端分类的可浏览快照共享映射容量，超额不泄漏半模型，删除后释放容量供同一注册恢复。
    /// </summary>
    [Test]
    public async Task MaterializedBackendCategoriesShareAndReleaseTheInstanceMappingBudget()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer() { AliasOptions = new() { MaximumMappings = 1 } }; await using var backend = new UaServer();
        var other = new UaNodeId("second-category", 1);
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "First") });
        server.Aliases.AddCategory(new() { Id = other, BrowseName = new(1, "Second"), MaterializeNodes = true });
        var snapshot = new[] { Definition("first") };
        var firstStore = new AliasNameStoreProbe(backend.Aliases, Category)
        {
            VersionHandler = _ => null,
            ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(snapshot)
        };
        var secondStore = new AliasNameStoreProbe(backend.Aliases, other)
        {
            VersionHandler = _ => null,
            ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(new[] { Definition("second") })
        };
        using var first = server.Aliases.Stores.Register(firstStore, Guid.NewGuid()); await first.RefreshCompletion.WaitAsync(timeout.Token);
        using var second = server.Aliases.Stores.Register(secondStore, Guid.NewGuid());
        var error = await Assert.ThrowsAsync<UaException>(async () => await second.RefreshCompletion.WaitAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded)); Assert.That(BrowseAliases(server), Is.EqualTo(new[] { "first" }));
        Assert.That(server.AddressSpace.Browse(new BrowseDescription { NodeId = other, ReferenceTypeId = UaNodeIds.Organizes }), Is.Empty);
        snapshot = Array.Empty<UaAliasDefinition>(); firstStore.Emit(Category, 1); await first.RefreshCompletion.WaitAsync(timeout.Token);
        secondStore.Emit(other, 1); await second.RefreshCompletion.WaitAsync(timeout.Token);
        Assert.That(BrowseAliases(server), Is.Empty);
        Assert.That(server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = other,
            ReferenceTypeId = UaNodeIds.Organizes,
            ResultMask = UaBrowseResultMasks.All
        }).Single().BrowseName.Name, Is.EqualTo("second"));
    }

    /// <summary>
    /// 只读取分类直接组织的别名对象，方法与LastChange不会混入可观察结果。
    /// </summary>
    private static string?[] BrowseAliases(UaServer server) => server.AddressSpace.Browse(new BrowseDescription
    {
        NodeId = Category,
        ReferenceTypeId = UaNodeIds.Organizes,
        ResultMask = UaBrowseResultMasks.All
    }).Select(item => item.BrowseName.Name).ToArray();

    /// <summary>
    /// 简洁快照保留实际目标和引用类型，供独立坏输入分区及来源预算测试使用。
    /// </summary>
    private static UaAliasDefinition Definition(string name) => new(new(0, name), UaNodeIds.AliasFor, new[] { new UaExpandedNodeId(Target) });

    /// <summary>
    /// 业务准备通过真实目录变更，失败时立即停止而不留下看似合法的测试前提。
    /// </summary>
    private static void Add(UaAliasManager manager, UaNodeId category, string name)
        => Assert.That(manager.AddAliases(category, new[] { name }, new[] { new UaExpandedNodeId(Target) }, null, UaNodeIds.AliasFor), Is.EqualTo(new[] { UaStatusCodes.Good }));
}
