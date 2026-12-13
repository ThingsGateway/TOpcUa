using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 验证地址空间批量更新的原子发布、失败回滚及被替换节点的生命周期。
/// </summary>
public sealed class AddressSpaceUpdateTests
{
    /// <summary>
    /// 节点身份固定在构造地址空间时登记的应用命名空间。
    /// </summary>
    private static readonly UaNodeId ValueId = new("Value", 1), OtherId = new("Other", 1), TypeId = new("Type", 1);

    /// <summary>一次稀疏引用增删包含节点、事务和变更通知，分配预算不随稳定父节点的扇出线性增长。</summary>
    private const int MaximumSparseReferenceAllocation = 128 * 1024;

    /// <summary>批量退役同时清理双向边和残留单向入边，保留其它节点及一次原子变更版本。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void BatchRemovalCleansPairedAndUnpairedIncomingReferences(bool inverseOnly)
    {
        var space = new UaAddressSpace("urn:indexed-batch-removal");
        var first = new UaNode(ValueId, NodeClass.Object, new(1, "First"), default);
        var second = new UaNode(OtherId, NodeClass.Object, new(1, "Second"), default);
        var survivor = new UaNode(TypeId, NodeClass.Object, new(1, "Survivor"), default);
        space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { first, second, survivor }, addedReferences: new[]
        {
            new UaModelReference(TypeId, UaNodeIds.Organizes, ValueId),
            new UaModelReference(TypeId, UaNodeIds.Organizes, OtherId),
            new UaModelReference(ValueId, UaNodeIds.Organizes, OtherId),
            new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, TypeId)
        }));
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = inverseOnly ? TypeId : ValueId,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = inverseOnly,
            TargetNodeId = new UaExpandedNodeId(inverseOnly ? ValueId : TypeId),
            DeleteBidirectional = false
        }), Is.EqualTo(UaStatusCodes.Good));
        var version = space.ModelVersion;
        var removed = space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { ValueId, OtherId }));
        Assert.That(removed.Version, Is.EqualTo(version + 1));
        Assert.That(space.TryGetNode(ValueId, out _), Is.False);
        Assert.That(space.TryGetNode(OtherId, out _), Is.False);
        Assert.That(space.TryGetNode(TypeId, out var current), Is.True);
        Assert.That(current, Is.SameAs(survivor));
        Assert.That(space.Browse(new BrowseDescription { NodeId = TypeId, ReferenceTypeId = UaNodeIds.Organizes }), Is.Empty);
        Assert.That(space.Browse(new BrowseDescription { NodeId = UaNodeIds.ObjectsFolder, ReferenceTypeId = UaNodeIds.Organizes })
            .Any(reference => reference.NodeId.NodeId == TypeId), Is.True);
        Assert.That(removed.Changes.Where(static change => (change.Verb & ModelChangeStructureVerbMask.NodeDeleted) != 0)
            .Select(static change => change.Affected), Is.EquivalentTo(new[] { ValueId, OtherId }));
    }

    /// <summary>大目录中的同批删除恢复不报告伪删除，真正的新增与移除仍保留各自节点和方向。</summary>
    [Test]
    public void HighFanoutMixedChangesReportOnlyFinalReferenceDifferences()
    {
        var space = new UaAddressSpace("urn:mixed-reference-changes");
        var parent = new UaNode(ValueId, NodeClass.Object, new(1, "Parent"), default);
        var children = Enumerable.Range(0, 65).Select(static index => new UaNode(new UaNodeId("Child" + index, 1),
            NodeClass.Object, new UaQualifiedName(1, "Child" + index), default)).ToArray();
        var edges = children.Select(static child => new UaModelReference(ValueId, UaNodeIds.HasComponent, child.NodeId)).ToArray();
        space.ApplyUpdate(new UaAddressSpaceUpdate(children.Append(parent), addedReferences: edges.Take(64)));
        var added = space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { edges[0], edges[64] },
            removedReferences: new[] { edges[0] }));
        Assert.That(added.Changes.Select(static change => (change.Affected, change.Verb)), Is.EquivalentTo(new[]
        {
            (ValueId, ModelChangeStructureVerbMask.ReferenceAdded),
            (children[64].NodeId, ModelChangeStructureVerbMask.ReferenceAdded)
        }));
        var unchanged = space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { edges[1] },
            removedReferences: new[] { edges[1] }));
        Assert.That(unchanged.Changes, Is.Empty);
        Assert.That(unchanged.Version, Is.EqualTo(added.Version));
        var removed = space.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { edges[64] }));
        Assert.That(removed.Changes.Select(static change => (change.Affected, change.Verb)), Is.EquivalentTo(new[]
        {
            (ValueId, ModelChangeStructureVerbMask.ReferenceDeleted),
            (children[64].NodeId, ModelChangeStructureVerbMask.ReferenceDeleted)
        }));
        Assert.That(space.Browse(new BrowseDescription { NodeId = ValueId, ReferenceTypeId = UaNodeIds.HasComponent })
            .Select(static reference => reference.NodeId.NodeId), Is.EquivalentTo(children.Take(64).Select(static child => child.NodeId)));
    }

    /// <summary>模型事务等待准备结果时，节点查找仍读取已发布实例，不能等待模型锁而阻塞持有节点锁的授权路径。</summary>
    [Test]
    public async Task NodeLookupDoesNotWaitForModelUpdate()
    {
        var space = new UaAddressSpace("urn:concurrent-lookup");
        var original = Variable(ValueId, 7);
        space.AddNode(original);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        var update = Task.Run(() => space.ApplyManagedUpdate(_ =>
        {
            entered.Set();
            if (!resume.Wait(timeout + timeout)) throw new TimeoutException();
            return new UaAddressSpaceUpdate(new[] { Variable(OtherId, 8) });
        }, static () => { }));
        Task<UaNode?>? lookup = null;
        try
        {
            Assert.That(entered.Wait(timeout), Is.True);
            lookup = Task.Run(() => space.TryGetNode(ValueId, out var current) ? current : null);
            Assert.That(await lookup.WaitAsync(timeout), Is.SameAs(original));
        }
        finally
        {
            resume.Set();
            await update.WaitAsync(timeout);
            if (lookup != null) await lookup.WaitAsync(timeout);
        }
        Assert.That(space.TryGetNode(OtherId, out var added), Is.True);
        Assert.That(added!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(8));
    }

    /// <summary>
    /// 变量先于其类型出现仍可完整安装，提交一次版本并保留准确类型、引用和事件字段身份。
    /// </summary>
    [Test]
    public void UnorderedBatchesPublishOneCompleteGraphAndVersion()
    {
        var space = new UaAddressSpace("urn:update");
        var instance = new UaNode(ValueId, NodeClass.Object, new UaQualifiedName(1, "Value"), default, typeDefinition: TypeId);
        var type = new UaNode(TypeId, NodeClass.ObjectType, new UaQualifiedName(1, "Type"), default);
        var result = space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { instance, type }, addedReferences: new[]
        {
            new UaModelReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, TypeId),
            new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId)
        }));
        Assert.That(result.Version, Is.EqualTo(1));
        Assert.That(space.ModelVersion, Is.EqualTo(1));
        Assert.That(instance.TypeDefinition, Is.EqualTo(TypeId));
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = ValueId,
            ReferenceTypeId = UaNodeIds.HasTypeDefinition,
            BrowseDirection = BrowseDirection.Forward
        }).Single().NodeId.NodeId, Is.EqualTo(TypeId));
        Assert.That(result.Changes.Single(change => change.Affected == ValueId).AffectedType, Is.EqualTo(TypeId));
        Assert.That(result.Changes.Single(change => change.Affected == ValueId).Verb, Is.EqualTo(ModelChangeStructureVerbMask.NodeAdded));
        Assert.That(result.Changes.Single(change => change.Affected == UaNodeIds.ObjectsFolder).Verb,
            Is.EqualTo(ModelChangeStructureVerbMask.ReferenceAdded));
        Assert.That(space.ApplyUpdate(new UaAddressSpaceUpdate()).Version, Is.EqualTo(1));
        Assert.That(space.ApplyUpdate(new UaAddressSpaceUpdate()).Changes, Is.Empty);
    }

    /// <summary>
    /// 暂存类型定义删除和节点退役之后再失败，原实例、值和关系必须全部保持，后继合法批次仍可执行。
    /// </summary>
    [Test]
    public void FailedUpdatesPreserveOriginalInstancesTypesValuesAndReferences()
    {
        var space = new UaAddressSpace("urn:update");
        var original = Variable(ValueId, 7);
        var other = Variable(OtherId, 9);
        space.AddNode(original);
        space.AddNode(other);
        space.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId);
        var update = new UaAddressSpaceUpdate(new[] { Variable(new UaNodeId("Transient", 1), 11) }, new[] { OtherId },
            new[] { new UaModelReference(new UaNodeId("Missing", 1), UaNodeIds.Organizes, ValueId) },
            new[] { new UaModelReference(ValueId, UaNodeIds.HasTypeDefinition, UaNodeIds.BaseDataVariableType) });
        Assert.That(Assert.Throws<UaException>(() => space.ApplyUpdate(update))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSourceNodeIdInvalid));
        Assert.That(space.ModelVersion, Is.Zero);
        Assert.That(space.TryGetNode(ValueId, out var retained), Is.True);
        Assert.That(retained, Is.SameAs(original));
        Assert.That(original.TypeDefinition, Is.EqualTo(UaNodeIds.BaseDataVariableType));
        Assert.That(other.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(other.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(9));
        Assert.That(space.TryGetNode(new UaNodeId("Transient", 1), out _), Is.False);
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = ValueId,
            ReferenceTypeId = UaNodeIds.HasTypeDefinition,
            BrowseDirection = BrowseDirection.Forward
        }).Single().NodeId.NodeId, Is.EqualTo(UaNodeIds.BaseDataVariableType));
        var replacement = Variable(OtherId, 12);
        Assert.That(space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { replacement }, new[] { OtherId })).Version, Is.EqualTo(1));
        Assert.That(other.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(replacement.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(12));
    }

    /// <summary>
    /// 同身份重建不能复活原节点，成功事务只退役移除的实例，未变节点和其最新值继续保留。
    /// </summary>
    [Test]
    public void ReplacementRetiresOnlyTheRemovedInstances()
    {
        var space = new UaAddressSpace("urn:update");
        var original = Variable(ValueId, 7);
        var untouched = Variable(OtherId, 1);
        space.AddNode(original);
        space.AddNode(untouched);
        Assert.Throws<ArgumentException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { original }, new[] { ValueId })));
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        untouched.UpdateValue(new UaDataValue(UaVariant.FromUInt32(uint.MaxValue)));
        var replacement = Variable(ValueId, 8);
        var result = space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { replacement }, new[] { ValueId }));
        Assert.That(space.TryGetNode(OtherId, out var current), Is.True);
        Assert.That(current, Is.SameAs(untouched));
        Assert.That(current!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(uint.MaxValue));
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(result.Changes.Select(change => change.Verb), Is.EquivalentTo(new[]
            { ModelChangeStructureVerbMask.NodeDeleted, ModelChangeStructureVerbMask.NodeAdded }));
        Assert.Throws<ArgumentException>(() => space.AddNode(original));
        Assert.That(space.TryGetNode(ValueId, out current), Is.True);
        Assert.That(current, Is.SameAs(replacement));
    }

    /// <summary>同批删除后恢复原引用只改变暂存过程，最终图、节点实例和模型版本均应保持，后继真实删除仍正常提交。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ReaddingRemovedReferencePreservesVersionWhenTheGraphIsUnchanged(bool selfReference)
    {
        var space = new UaAddressSpace("urn:unchanged-reference");
        var first = new UaNode(ValueId, NodeClass.Object, new(1, "Value"), default);
        var second = new UaNode(OtherId, NodeClass.Object, new(1, "Other"), default);
        var reference = new UaModelReference(ValueId, UaNodeIds.HasComponent, selfReference ? ValueId : OtherId);
        var initial = space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { first, second }, addedReferences: new[] { reference }));
        var browse = new BrowseDescription { NodeId = ValueId, BrowseDirection = BrowseDirection.Both };
        var before = space.Browse(browse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)).ToArray();

        var restored = space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { reference }, removedReferences: new[] { reference }));

        Assert.That(restored.Changes, Is.Empty);
        Assert.That(restored.Version, Is.EqualTo(initial.Version));
        Assert.That(space.ModelVersion, Is.EqualTo(initial.Version));
        Assert.That(space.TryGetNode(ValueId, out var retained), Is.True);
        Assert.That(retained, Is.SameAs(first));
        Assert.That(space.Browse(browse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)), Is.EquivalentTo(before));
        var removed = space.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { reference }));
        Assert.That(removed.Version, Is.EqualTo(initial.Version + 1));
        Assert.That(removed.Changes.Count, Is.EqualTo(selfReference ? 1 : 2));
        Assert.That(removed.Changes.All(static change => change.Verb == ModelChangeStructureVerbMask.ReferenceDeleted), Is.True);
        Assert.That(space.Browse(browse), Is.Empty);
    }

    /// <summary>
    /// 逐项错误不能变成部分提交，包含类型环、重复身份、无效关系和重复删除，随后原节点仍可读写。
    /// </summary>
    [TestCase("target", TestName = "AddressSpaceUpdate_MissingTargetRollsBack")]
    [TestCase("reference", TestName = "AddressSpaceUpdate_InvalidReferenceTypeRollsBack")]
    [TestCase("cycle", TestName = "AddressSpaceUpdate_TypeCycleRollsBack")]
    [TestCase("duplicate", TestName = "AddressSpaceUpdate_DuplicateNodeRollsBack")]
    [TestCase("delete", TestName = "AddressSpaceUpdate_DuplicateRemovalRollsBack")]
    public void InvalidBatchesNeverLeakPartialGraphs(string scenario)
    {
        var space = new UaAddressSpace("urn:update");
        var original = Variable(ValueId, 7);
        space.AddNode(original);
        var transient = Variable(OtherId, 8);
        var update = scenario switch
        {
            "target" => new UaAddressSpaceUpdate(new[] { transient }, addedReferences: new[]
                { new UaModelReference(OtherId, UaNodeIds.Organizes, new UaNodeId("Missing", 1)) }),
            "reference" => new UaAddressSpaceUpdate(new[] { transient }, addedReferences: new[]
                { new UaModelReference(UaNodeIds.ObjectsFolder, new UaNodeId("Missing", 1), OtherId) }),
            "cycle" => new UaAddressSpaceUpdate(new[] { transient,
                new UaNode(TypeId, NodeClass.VariableType, new UaQualifiedName(1, "Type"), default, UaNodeIds.UInt32) },
                addedReferences: new[] { new UaModelReference(UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype, TypeId),
                    new UaModelReference(TypeId, UaNodeIds.HasSubtype, UaNodeIds.BaseDataVariableType) }),
            "duplicate" => new UaAddressSpaceUpdate(new[] { transient, Variable(ValueId, 9) }),
            _ => new UaAddressSpaceUpdate(new[] { transient }, new[] { ValueId, ValueId })
        };
        Assert.Throws<UaException>(() => space.ApplyUpdate(update));
        Assert.That(space.ModelVersion, Is.Zero);
        Assert.That(space.TryGetNode(OtherId, out _), Is.False);
        Assert.That(space.TryGetNode(TypeId, out _), Is.False);
        Assert.That(space.TryGetNode(ValueId, out var retained), Is.True);
        Assert.That(retained, Is.SameAs(original));
        original.UpdateValue(new UaDataValue(UaVariant.FromUInt32(42)));
        Assert.That(original.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(42));
        Assert.That(space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { transient })).Version, Is.EqualTo(1));
    }

    /// <summary>
    /// 清单不借用调用方数组，四类操作共享总量预算，边界内批次真实提交而超额在触图前拒绝。
    /// </summary>
    [Test]
    public void InputOwnershipAndCombinedOperationLimits()
    {
        var space = new UaAddressSpace("urn:update");
        var original = Variable(ValueId, 7);
        var nodes = new[] { original };
        var references = new[] { new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId) };
        var update = new UaAddressSpaceUpdate(nodes, addedReferences: references, maximumOperations: 2);
        nodes[0] = Variable(OtherId, 8);
        references[0] = new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, OtherId);
        space.ApplyUpdate(update);
        Assert.That(space.TryGetNode(ValueId, out var current), Is.True);
        Assert.That(current, Is.SameAs(original));
        Assert.That(space.TryGetNode(OtherId, out _), Is.False);
        Assert.That(Assert.Throws<UaException>(() => new UaAddressSpaceUpdate(nodes, new[] { ValueId }, references,
            maximumOperations: 2))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(space.ModelVersion, Is.EqualTo(1));
    }

    /// <summary>
    /// 取消和输入枚举异常不消耗提交版本，不将尚未发布的输入当作模型存在；随后合法事务能够恢复。
    /// </summary>
    [Test]
    public void CancellationAndInputFailuresDoNotConsumeModelVersions()
    {
        var space = new UaAddressSpace("urn:update");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { Variable(ValueId, 7) }), canceled.Token));
        Assert.Throws<InvalidOperationException>(() => new UaAddressSpaceUpdate(FailingNodes()));
        Assert.That(space.ModelVersion, Is.Zero);
        Assert.That(space.TryGetNode(ValueId, out _), Is.False);
        Assert.That(space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { Variable(ValueId, 8) })).Version, Is.EqualTo(1));
    }

    /// <summary>
    /// 并发浏览只能看到整张已提交的图，未变高扇出图不会误报引用变更或替换原值实例。
    /// </summary>
    [Test]
    public async Task ConcurrentUpdatesRetainUntouchedNodesAndCompleteBrowseSnapshots()
    {
        var space = new UaAddressSpace("urn:update");
        var nodes = Enumerable.Range(0, 40).Select(index => Variable(new UaNodeId("Stable" + index, 1), (uint)index)).ToArray();
        space.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: nodes.Select(node =>
            new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, node.NodeId))));
        space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { Variable(ValueId, 1) }, addedReferences: new[]
            { new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId) }));
        var browse = new BrowseDescription
        {
            NodeId = UaNodeIds.ObjectsFolder,
            ReferenceTypeId = UaNodeIds.Organizes,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        };
        var readers = Task.Run(() =>
        {
            for (var index = 0; index < 300; index++)
            {
                var result = space.Browse(browse);
                Assert.That(result.Select(item => item.NodeId.NodeId), Is.EquivalentTo(nodes.Select(node => node.NodeId).Append(ValueId).Append(UaNodeIds.Server)));
            }
        });
        for (var index = 0; index < 50; index++)
        {
            nodes[0].UpdateValue(new UaDataValue(UaVariant.FromUInt32((uint)index)));
            var result = space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { Variable(ValueId, (uint)index) }, new[] { ValueId },
                new[] { new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId) }));
            Assert.That(result.Changes.All(change => change.Affected == ValueId), Is.True);
        }
        await readers.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(space.TryGetNode(nodes[0].NodeId, out var current), Is.True);
        Assert.That(current, Is.SameAs(nodes[0]));
        Assert.That(current!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(49));
        Assert.That(space.ModelVersion, Is.EqualTo(52));
    }

    /// <summary>
    /// 远程边的事务差异必须报告精确方向；后半失败不泄漏服务器 URI，成功后能够按已发布索引删除。
    /// </summary>
    [Test]
    public void RemoteReferenceTransactionsPublishDirectoriesAndChangesOnlyAfterCommit()
    {
        var space = new UaAddressSpace("urn:test:remote-transactions");
        var remote = new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new UaNodeId("Target"))
        { TargetServerUri = "urn:transaction:remote", TargetNamespaceUri = "urn:transaction:schema" };
        var invalid = new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new UaNodeId("Missing", 1));
        Assert.That(Assert.Throws<UaException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { remote, invalid })))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        space.TryGetNode(UaNodeIds.ServerArray, out var serverArray);
        Assert.That(serverArray!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { "urn:test:remote-transactions" }));
        Assert.That(space.ModelVersion, Is.Zero);
        var added = space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { remote }));
        Assert.That(added.Changes.Single().Affected, Is.EqualTo(UaNodeIds.ObjectsFolder));
        Assert.That(added.Changes.Single().Verb, Is.EqualTo(ModelChangeStructureVerbMask.ReferenceAdded));
        Assert.That(serverArray.Read(UaAttributeIds.Value).Value!.Value.Value,
            Is.EqualTo(new[] { "urn:test:remote-transactions", "urn:transaction:remote" }));
        var published = remote with { TargetServerIndex = 1, TargetServerUri = null };
        var removed = space.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { published }));
        Assert.That(removed.Version, Is.EqualTo(2));
        Assert.That(removed.Changes.Single().Verb, Is.EqualTo(ModelChangeStructureVerbMask.ReferenceDeleted));
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = UaNodeIds.ObjectsFolder,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.Organizes
        }).All(item => item.NodeId.ServerIndex == 0), Is.True);
    }

    /// <summary>已经存在的本地、远程和自引用列表在失败事务中保持原样，后继合法事务仍能修改同一批节点。</summary>
    [TestCase("local-add")]
    [TestCase("local-remove")]
    [TestCase("self-remove")]
    [TestCase("remote-add")]
    [TestCase("remote-remove")]
    [TestCase("node-remove")]
    public void FailedReferenceEditsPreserveCommittedLists(string operation)
    {
        var space = new UaAddressSpace("urn:reference-rollback");
        var first = new UaNode(ValueId, NodeClass.Object, new(1, "Value"), default);
        var second = new UaNode(OtherId, NodeClass.Object, new(1, "Other"), default);
        var local = new UaModelReference(ValueId, UaNodeIds.HasComponent, OtherId);
        var self = new UaModelReference(ValueId, UaNodeIds.HasComponent, ValueId);
        var remote = new UaModelReference(ValueId, UaNodeIds.Organizes, new UaNodeId("Remote"))
        { TargetServerUri = "urn:remote", TargetNamespaceUri = "urn:remote:model" };
        space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { first, second }, addedReferences: new[] { local, self, remote }));
        var firstBrowse = new BrowseDescription { NodeId = ValueId, BrowseDirection = BrowseDirection.Both };
        var secondBrowse = new BrowseDescription { NodeId = OtherId, BrowseDirection = BrowseDirection.Both };
        var beforeFirst = space.Browse(firstBrowse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)).ToArray();
        var beforeSecond = space.Browse(secondBrowse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)).ToArray();
        var added = operation switch
        {
            "local-add" => new[] { new UaModelReference(OtherId, UaNodeIds.HasComponent, OtherId) },
            "remote-add" => new[] { remote with { Target = new UaNodeId("AnotherRemote") } },
            _ => Array.Empty<UaModelReference>()
        };
        var removed = operation switch
        {
            "local-remove" => new[] { local },
            "self-remove" => new[] { self },
            "remote-remove" => new[] { remote with { TargetServerUri = null, TargetServerIndex = 1 } },
            _ => Array.Empty<UaModelReference>()
        };
        var removedNodes = operation == "node-remove" ? new[] { OtherId } : Array.Empty<UaNodeId>();
        var invalid = new UaModelReference(ValueId, UaNodeIds.HasComponent, new UaNodeId("Missing", 1));
        var rejected = new UaAddressSpaceUpdate(removedNodes: removedNodes, addedReferences: added.Append(invalid), removedReferences: removed);
        Assert.That(Assert.Throws<UaException>(() => space.ApplyUpdate(rejected))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        Assert.That(space.ModelVersion, Is.EqualTo(1));
        Assert.That(space.Browse(firstBrowse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)), Is.EqualTo(beforeFirst));
        Assert.That(space.Browse(secondBrowse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)), Is.EqualTo(beforeSecond));
        Assert.That(space.TryGetNode(OtherId, out var retained), Is.True);
        Assert.That(retained, Is.SameAs(second));
        var accepted = space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: removedNodes, addedReferences: added, removedReferences: removed));
        Assert.That(accepted.Version, Is.EqualTo(2));
        Assert.That(accepted.Changes, Is.Not.Empty);
        Assert.That(space.TryGetNode(ValueId, out retained), Is.True);
        Assert.That(retained, Is.SameAs(first));
    }

    /// <summary>批量退役包含共同入边、继承类型和远程边；失败保留原图，成功仅清理本批目标并退役原实例。</summary>
    [TestCase(2)]
    [TestCase(48)]
    public void BulkRemovalPreservesUntouchedReferencesAndRollsBackFailedBatch(int count)
    {
        var space = new UaAddressSpace("urn:batch-removal");
        var type = new UaNode(TypeId, NodeClass.ObjectType, new(1, "Type"), default);
        var childType = new UaNode(new UaNodeId("ChildType", 1), NodeClass.ObjectType, new(1, "ChildType"), default);
        var retained = new UaNode(ValueId, NodeClass.Object, new(1, "Value"), default, typeDefinition: TypeId);
        var untouched = new UaNode(OtherId, NodeClass.Object, new(1, "Other"), default);
        var nodes = Enumerable.Range(0, count).Select(index => Variable(new UaNodeId("Removed" + index, 1), (uint)index)).ToArray();
        var survivors = Enumerable.Range(0, count).Select(index => Variable(new UaNodeId("Retained" + index, 1), (uint)index)).ToArray();
        var references = nodes.SelectMany((node, index) => new[] { new UaModelReference(ValueId, UaNodeIds.HasComponent, node.NodeId),
            new UaModelReference(ValueId, UaNodeIds.HasComponent, survivors[index].NodeId) }).Concat(new[]
        {
            new UaModelReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, TypeId),
            new UaModelReference(TypeId, UaNodeIds.HasSubtype, childType.NodeId),
            new UaModelReference(ValueId, UaNodeIds.HasComponent, OtherId),
            new UaModelReference(ValueId, UaNodeIds.HasComponent, ValueId),
            new UaModelReference(ValueId, UaNodeIds.Organizes, new UaNodeId("Remote"))
                { TargetServerUri = "urn:batch:remote", TargetNamespaceUri = "urn:batch:remote:model" }
        });
        space.ApplyUpdate(new UaAddressSpaceUpdate(nodes.Concat(survivors).Concat(new[] { type, childType, retained, untouched }), addedReferences: references));
        var browse = new BrowseDescription { NodeId = ValueId, BrowseDirection = BrowseDirection.Both };
        var before = space.Browse(browse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)).ToArray();
        var removed = nodes.Select(static node => node.NodeId).Append(TypeId).Append(childType.NodeId).ToArray();
        var invalid = new UaModelReference(ValueId, UaNodeIds.HasComponent, new UaNodeId("Missing", 1));
        Assert.That(Assert.Throws<UaException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: removed,
            addedReferences: new[] { invalid })))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        Assert.That(space.ModelVersion, Is.EqualTo(1));
        Assert.That(retained.TypeDefinition, Is.EqualTo(TypeId));
        Assert.That(space.Browse(browse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)), Is.EqualTo(before));
        foreach (var node in nodes)
        {
            Assert.That(space.TryGetNode(node.NodeId, out var current), Is.True);
            Assert.That(current, Is.SameAs(node));
            Assert.That(node.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
        var result = space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: removed));
        Assert.That(result.Version, Is.EqualTo(2));
        Assert.That(retained.TypeDefinition.IsNull, Is.True);
        var removedSet = new HashSet<UaNodeId>(removed);
        Assert.That(space.Browse(browse).Select(static item => (item.ReferenceTypeId, item.IsForward, item.NodeId)),
            Is.EqualTo(before.Where(item => !removedSet.Contains(item.NodeId.NodeId))));
        Assert.That(result.Changes.Count(change => change.Verb == ModelChangeStructureVerbMask.NodeDeleted), Is.EqualTo(removed.Length));
        Assert.That(space.TryGetNode(OtherId, out var kept), Is.True);
        Assert.That(kept, Is.SameAs(untouched));
        foreach (var node in nodes)
        {
            Assert.That(space.TryGetNode(node.NodeId, out _), Is.False);
            Assert.That(node.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        }
        foreach (var node in survivors)
        {
            Assert.That(space.TryGetNode(node.NodeId, out var current), Is.True);
            Assert.That(current, Is.SameAs(node));
            Assert.That(node.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
    }

    /// <summary>在大小父节点上反复增删单个子节点，保留原有浏览顺序、实例和事务版本，限制稀疏更新的完整分配。</summary>
    [TestCase(32)]
    [TestCase(4096)]
    [NonParallelizable]
    public void SparseReferenceTransactionsKeepStableBranchesWithinAllocationBudget(int count)
    {
        var space = new UaAddressSpace("urn:sparse-references");
        var parent = new UaNode(ValueId, NodeClass.Object, new(1, "Parent"), default);
        var children = Enumerable.Range(0, count).Select(index => new UaNode(new UaNodeId("Child" + index, 1),
            NodeClass.Object, new UaQualifiedName(1, "Child" + index), default)).ToArray();
        space.ApplyUpdate(new UaAddressSpaceUpdate(children.Append(parent), addedReferences: children.Select(node =>
            new UaModelReference(ValueId, UaNodeIds.HasComponent, node.NodeId))));
        var browse = new BrowseDescription { NodeId = ValueId, BrowseDirection = BrowseDirection.Both };
        var expected = space.Browse(browse).Select(static value => (value.ReferenceTypeId, value.IsForward, value.NodeId)).ToArray();
        for (var iteration = 0; iteration < 4; iteration++) AddAndRemoveTemporaryChild(space);
        var version = space.ModelVersion;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var iteration = 0; iteration < 16; iteration++) AddAndRemoveTemporaryChild(space);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.LessThan(MaximumSparseReferenceAllocation * 16L));
        Assert.That(space.ModelVersion, Is.EqualTo(version + 32));
        Assert.That(space.TryGetNode(OtherId, out _), Is.False);
        Assert.That(space.TryGetNode(ValueId, out var retained), Is.True);
        Assert.That(retained, Is.SameAs(parent));
        Assert.That(space.Browse(browse).Select(static value => (value.ReferenceTypeId, value.IsForward, value.NodeId)), Is.EqualTo(expected));
        foreach (var child in children)
        {
            Assert.That(space.TryGetNode(child.NodeId, out retained), Is.True);
            Assert.That(retained, Is.SameAs(child));
        }
    }

    /// <summary>每次使用全新实例完成真实增删事务，退役对象不得复用，也不在计量内创建浏览结果。</summary>
    private static void AddAndRemoveTemporaryChild(UaAddressSpace space)
    {
        var node = new UaNode(OtherId, NodeClass.Object, new(1, "Temporary"), default);
        space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { node }, addedReferences: new[]
        {
            new UaModelReference(ValueId, UaNodeIds.HasComponent, OtherId)
        }));
        space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { OtherId }));
    }

    /// <summary>
    /// 统一构造有实际可读写值和类型定义的业务变量，避免以空节点掩盖实例生命周期问题。
    /// </summary>
    private static UaNode Variable(UaNodeId id, uint value) => new(id, NodeClass.Variable, new UaQualifiedName(1, id.ToString()),
        default, UaNodeIds.UInt32, new UaDataValue(UaVariant.FromUInt32(value)), writable: true, typeDefinition: UaNodeIds.BaseDataVariableType);

    /// <summary>
    /// 首项成功枚举后抛错，证明输入复制没有提前安装已经取得的节点。
    /// </summary>
    private static IEnumerable<UaNode> FailingNodes()
    {
        yield return Variable(ValueId, 7);
        throw new InvalidOperationException("Input enumeration failed.");
    }
}
