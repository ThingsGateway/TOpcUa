using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 经真实地址空间入口验证批量图发布、失败回滚及旧实例退场，不通过反射或测试专用生产入口修改状态。
/// </summary>
public sealed class AddressSpaceUpdateTests
{
    /// <summary>
    /// 节点身份固定在构造地址空间时登记的应用命名空间。
    /// </summary>
    private static readonly UaNodeId ValueId = new("Value", 1), OtherId = new("Other", 1), TypeId = new("Type", 1);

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
        Assert.That(space.Browse(new BrowseDescription { NodeId = ValueId, ReferenceTypeId = UaNodeIds.HasTypeDefinition,
            BrowseDirection = BrowseDirection.Forward }).Single().NodeId.NodeId, Is.EqualTo(TypeId));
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
        Assert.That(space.Browse(new BrowseDescription { NodeId = ValueId, ReferenceTypeId = UaNodeIds.HasTypeDefinition,
            BrowseDirection = BrowseDirection.Forward }).Single().NodeId.NodeId, Is.EqualTo(UaNodeIds.BaseDataVariableType));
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
        var browse = new BrowseDescription { NodeId = UaNodeIds.ObjectsFolder, ReferenceTypeId = UaNodeIds.Organizes,
            BrowseDirection = BrowseDirection.Forward, ResultMask = UaBrowseResultMasks.All };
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
        Assert.That(space.Browse(new BrowseDescription { NodeId = UaNodeIds.ObjectsFolder, BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.Organizes }).All(item => item.NodeId.ServerIndex == 0), Is.True);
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
