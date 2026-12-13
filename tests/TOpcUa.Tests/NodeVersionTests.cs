using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 标准可选版本属性在图提交、声明写和外部写入中保持准确变化与失败隔离。
/// </summary>
public sealed class NodeVersionTests
{
    /// <summary>
    /// 测试身份均属于应用命名空间，标准引用和属性编号只使用生成常量。
    /// </summary>
    private static readonly UaNodeId Owner = new("version-owner", 1), Peer = new("version-peer", 1),
        Other = new("version-other", 1), Version = new("version-owner.property", 1), PeerVersion = new("version-peer.property", 1);

    /// <summary>大量反向边不改变版本属性的正向顺序，属性改名、恢复及移除后仍按当前图选择。</summary>
    [Test]
    public void HighFanoutVersionLookupFollowsCurrentOrderedForwardReferences()
    {
        var space = CreateSpace();
        for (var index = 0; index < 64; index++)
        {
            var incoming = new UaNodeId("incoming-" + index, 1);
            space.AddNode(Object(incoming));
            space.AddReference(incoming, UaNodeIds.HasComponent, Owner);
        }
        var first = Attach(space, Owner, Version);
        var second = Attach(space, Owner, PeerVersion);
        var beforeFirst = Read(first);
        var beforeSecond = Read(second);
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        Assert.That(Read(first), Is.EqualTo(beforeFirst + 1));
        Assert.That(Read(second), Is.EqualTo(beforeSecond));
        Assert.That(space.UpdateMetadata(first, new() { BrowseName = new UaQualifiedName(1, "BusinessVersion") }), Is.EqualTo(UaStatusCodes.Good));
        space.AddReference(Owner, UaNodeIds.Organizes, Other);
        Assert.That(Read(first), Is.EqualTo(beforeFirst + 1));
        Assert.That(Read(second), Is.EqualTo(beforeSecond + 1));
        Assert.That(space.UpdateMetadata(first, new() { BrowseName = new UaQualifiedName(0, "NodeVersion") }), Is.EqualTo(UaStatusCodes.Good));
        space.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { new UaModelReference(Owner, UaNodeIds.Organizes, Other) }));
        Assert.That(Read(first), Is.EqualTo(beforeFirst + 2));
        Assert.That(Read(second), Is.EqualTo(beforeSecond + 1));
        space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { Version }));
        Assert.That(first.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Read(second), Is.EqualTo(beforeSecond + 2));
    }

    /// <summary>大量普通正向边与两种属性引用并存时，版本选择保持全局引用顺序并响应类型继承变化。</summary>
    [Test]
    public void HighFanoutVersionLookupPreservesOrderAcrossPropertyReferenceTypes()
    {
        var space = CreateSpace();
        for (var index = 0; index < 64; index++)
        {
            var child = new UaNodeId("outgoing-" + index, 1);
            space.AddNode(Object(child));
            space.AddReference(Owner, UaNodeIds.Organizes, child);
        }
        var customReference = new UaNodeId("version-reference", 1);
        space.AddNode(new UaNode(customReference, NodeClass.ReferenceType, new UaQualifiedName(1, "VersionReference"), default));
        var first = Property(Version);
        space.AddNode(first);
        space.AddReference(Owner, customReference, Version);
        var second = Attach(space, Owner, PeerVersion);
        var beforeFirst = Read(first);
        var beforeSecond = Read(second);
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        Assert.That(Read(first), Is.EqualTo(beforeFirst));
        Assert.That(Read(second), Is.EqualTo(beforeSecond + 1));
        space.AddReference(UaNodeIds.HasProperty, UaNodeIds.HasSubtype, customReference);
        space.AddReference(Owner, UaNodeIds.Organizes, Other);
        Assert.That(Read(first), Is.EqualTo(beforeFirst + 1));
        Assert.That(Read(second), Is.EqualTo(beforeSecond + 1));
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = customReference,
            TargetNodeId = new UaExpandedNodeId(Version),
            IsForward = true,
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(first), Is.EqualTo(beforeFirst + 1));
        Assert.That(Read(second), Is.EqualTo(beforeSecond + 2));
        space.AddReference(Owner, customReference, Version);
        Assert.That(Read(first), Is.EqualTo(beforeFirst + 1));
        Assert.That(Read(second), Is.EqualTo(beforeSecond + 3));
    }

    /// <summary>
    /// 一批多边只推进一次，失败、取消及删后重建相同引用的净空事务不改属性或原节点。
    /// </summary>
    [Test]
    public void TransactionsAdvanceAffectedVersionsOnceAndRollbackStaysSilent()
    {
        var space = CreateSpace();
        var version = Attach(space, Owner, Version);
        var peerVersion = Attach(space, Peer, PeerVersion);
        var initial = Read(version);
        var peerInitial = Read(peerVersion);
        var first = new UaModelReference(Owner, UaNodeIds.Organizes, Peer);
        var second = new UaModelReference(Owner, UaNodeIds.Organizes, Other);
        var update = space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { first, second }));
        Assert.That(Read(version), Is.EqualTo(initial + 1));
        Assert.That(Read(peerVersion), Is.EqualTo(peerInitial + 1));
        Assert.That(version.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(version.Read(UaAttributeIds.Value).SourceTimestamp, Is.Not.Null);
        var stable = Read(version);
        var noChange = space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { first }, removedReferences: new[] { first }));
        Assert.That(noChange.Changes, Is.Empty);
        Assert.That(noChange.Version, Is.EqualTo(update.Version));
        Assert.That(Read(version), Is.EqualTo(stable));
        var failed = Assert.Throws<UaException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { first },
            addedReferences: new[] { new UaModelReference(Owner, UaNodeIds.Organizes, new UaNodeId("version-missing", 1)) })));
        Assert.That(failed!.StatusCode, Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        Assert.That(Read(version), Is.EqualTo(stable));
        Assert.That(Read(peerVersion), Is.EqualTo(peerInitial + 1));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { first }), cancelled.Token));
        Assert.That(Read(version), Is.EqualTo(stable));
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            BrowseDirection = BrowseDirection.Forward
        }).Select(item => item.NodeId.NodeId), Is.EquivalentTo(new[] { Peer, Other }));
        space.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { first, second }));
        Assert.That(Read(version), Is.EqualTo(stable + 1));
        Assert.That(Read(peerVersion), Is.EqualTo(peerInitial + 2));
    }

    /// <summary>
    /// 单向删除只推进实际失去边的一侧，补回缺边不推进仍完整的对侧，重复请求没有版本副作用。
    /// </summary>
    [Test]
    public void DirectReferenceDirectionsTrackOnlyChangedSidesAndIgnoreDuplicates()
    {
        var space = CreateSpace();
        var version = Attach(space, Owner, Version);
        var peerVersion = Attach(space, Peer, PeerVersion);
        var first = Read(version);
        var second = Read(peerVersion);
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        Assert.That(Read(version), Is.EqualTo(first + 1));
        Assert.That(Read(peerVersion), Is.EqualTo(second + 1));
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        var duplicate = space.AddReference(new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer)
        });
        Assert.That(duplicate, Is.EqualTo(UaStatusCodes.BadDuplicateReferenceNotAllowed));
        Assert.That(Read(version), Is.EqualTo(first + 1));
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer)
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(version), Is.EqualTo(first + 2));
        Assert.That(Read(peerVersion), Is.EqualTo(second + 1));
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        Assert.That(Read(version), Is.EqualTo(first + 3));
        Assert.That(Read(peerVersion), Is.EqualTo(second + 1));
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Peer,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = false,
            TargetNodeId = new UaExpandedNodeId(Owner),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(version), Is.EqualTo(first + 4));
        Assert.That(Read(peerVersion), Is.EqualTo(second + 2));
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Peer,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = false,
            TargetNodeId = new UaExpandedNodeId(Owner),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.UncertainReferenceNotDeleted));
        Assert.That(Read(version), Is.EqualTo(first + 4));
        Assert.That(Read(peerVersion), Is.EqualTo(second + 2));
    }

    /// <summary>
    /// 自引用的两个方向属于同一个受影响节点，一次改变不能把同一版本推进两次。
    /// </summary>
    [Test]
    public void SelfReferencesAdvanceOneVersionPerChange()
    {
        var space = CreateSpace();
        var version = Attach(space, Owner, Version);
        var before = Read(version);
        space.AddReference(Owner, UaNodeIds.Organizes, Owner);
        Assert.That(Read(version), Is.EqualTo(before + 1));
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Owner),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(version), Is.EqualTo(before + 2));
    }

    /// <summary>
    /// 仅当DeleteTargetReferences真的移除邻接边时推进保留节点的版本，遗留边不虚报变化。
    /// </summary>
    [TestCase(false, TestName = "NodeVersion_DeleteRetainsTargetReferences")]
    [TestCase(true, TestName = "NodeVersion_DeleteRemovesTargetReferences")]
    public void NodeDeletionAdvancesOnlyActuallyRemovedTargetReferences(bool removeTargets)
    {
        var space = CreateSpace();
        var version = Attach(space, Owner, Version);
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        var before = Read(version);
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Peer, DeleteTargetReferences = removeTargets }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(version), Is.EqualTo(before + (removeTargets ? 1UL : 0UL)));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Peer, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Read(version), Is.EqualTo(before + (removeTargets ? 1UL : 0UL)));
        space.AddReference(Owner, UaNodeIds.Organizes, Other);
        Assert.That(Read(version), Is.EqualTo(before + (removeTargets ? 2UL : 1UL)));
    }

    /// <summary>
    /// 远端边只由本地源拥有，重复添加和再次删除拒绝后不改变版本，合法后继仍可提交。
    /// </summary>
    [Test]
    public void RemoteReferencesAdvanceOnlyOnSuccessfulLocalChanges()
    {
        var space = CreateSpace();
        var version = Attach(space, Owner, Version);
        var before = Read(version);
        var server = space.RegisterServerUri("urn:node-version:remote");
        var target = new UaExpandedNodeId(Peer, ServerIndex: server);
        var add = new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = target,
            TargetNodeClass = NodeClass.Object
        };
        Assert.That(space.AddReference(add), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(version), Is.EqualTo(before + 1));
        Assert.That(space.AddReference(add), Is.EqualTo(UaStatusCodes.BadDuplicateReferenceNotAllowed));
        Assert.That(Read(version), Is.EqualTo(before + 1));
        var remove = new DeleteReferencesItem { SourceNodeId = Owner, ReferenceTypeId = UaNodeIds.Organizes, IsForward = true, TargetNodeId = target };
        Assert.That(space.DeleteReference(remove), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(version), Is.EqualTo(before + 2));
        Assert.That(space.DeleteReference(remove), Is.EqualTo(UaStatusCodes.UncertainReferenceNotDeleted));
        Assert.That(Read(version), Is.EqualTo(before + 2));
        Assert.That(space.AddReference(add), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(version), Is.EqualTo(before + 3));
    }

    /// <summary>
    /// 空值、不透明文本及最大计数都是合法String版本，下一次模型变化必须产生不同的可读版本。
    /// </summary>
    [TestCase(null, "1", TestName = "NodeVersion_InitialNull")]
    [TestCase("opaque-tag", "1", TestName = "NodeVersion_InitialOpaque")]
    [TestCase("41", "42", TestName = "NodeVersion_InitialDecimal")]
    [TestCase("18446744073709551615", "1", TestName = "NodeVersion_CounterWrap")]
    public void VersionValuesKeepOpaqueStringContractAndRecoverFromCounterWrap(string? initial, string expected)
    {
        var space = CreateSpace();
        var version = Attach(space, Owner, Version);
        version.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.String, initial)));
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        Assert.That(version.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(expected));
        Assert.That(version.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 同名业务字段、错误声明、错误关系都不参与标准版本计数，不会被改写成不符合声明的值。
    /// </summary>
    [TestCase("namespace", TestName = "NodeVersion_RequiresStandardBrowseNamespace")]
    [TestCase("datatype", TestName = "NodeVersion_RequiresStringDeclaration")]
    [TestCase("rank", TestName = "NodeVersion_RequiresScalarDeclaration")]
    [TestCase("type", TestName = "NodeVersion_RequiresPropertyType")]
    [TestCase("reference", TestName = "NodeVersion_RequiresHasProperty")]
    public void VersionSelectionRejectsLookalikeBusinessNodes(string fault)
    {
        var space = CreateSpace();
        var original = fault == "datatype" ? UaVariant.FromUInt32(11)
            : fault == "rank" ? new UaVariant(UaBuiltInType.String, new[] { "business" }, true)
            : new UaVariant(UaBuiltInType.String, "business");
        var version = new UaNode(Version, NodeClass.Variable, new UaQualifiedName(fault == "namespace" ? (ushort)1 : (ushort)0, "NodeVersion"), default,
            fault == "datatype" ? UaNodeIds.UInt32 : UaNodeIds.String, new UaDataValue(original),
            valueRank: fault == "rank" ? UaValueRanks.OneDimension : UaValueRanks.Scalar,
            typeDefinition: fault == "type" ? UaNodeIds.BaseDataVariableType : UaNodeIds.PropertyType);
        space.AddNode(version);
        space.AddReference(Owner, fault == "reference" ? UaNodeIds.HasComponent : UaNodeIds.HasProperty, Version);
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        Assert.That(UaValueOperations.ContentEquals(version.Read(UaAttributeIds.Value).Value!.Value, original), Is.True);
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(UaValueOperations.ContentEquals(version.Read(UaAttributeIds.Value).Value!.Value, original), Is.True);
    }

    /// <summary>
    /// 同身份版本属性替换后只更新新实例，旧属性保持退役；并行事务不丢失已提交的版本推进。
    /// </summary>
    [Test]
    public void ReplacementAndConcurrentTransactionsKeepCurrentPropertyOwnership()
    {
        var space = CreateSpace();
        var original = Attach(space, Owner, Version);
        var replacement = Property(Version);
        space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { replacement }, new[] { Version },
            new[] { new UaModelReference(Owner, UaNodeIds.HasProperty, Version) }));
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var initial = Read(replacement);
        const int count = 24;
        var children = Enumerable.Range(0, count).Select(index => new UaNodeId("version-child/" + index, 1)).ToArray();
        foreach (var child in children) space.AddNode(Object(child));
        Parallel.ForEach(children, child => space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences:
            new[] { new UaModelReference(Owner, UaNodeIds.Organizes, child) })));
        Assert.That(Read(replacement), Is.EqualTo(initial + count));
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            BrowseDirection = BrowseDirection.Forward
        }).Select(item => item.NodeId.NodeId), Is.EquivalentTo(children));
    }

    /// <summary>
    /// 创建三个真实对象，跟踪属性由调用方显式安装，默认节点没有额外版本实例。
    /// </summary>
    private static UaAddressSpace CreateSpace()
    {
        var space = new UaAddressSpace("urn:node-version");
        space.AddNode(Object(Owner));
        space.AddNode(Object(Peer));
        space.AddNode(Object(Other));
        return space;
    }

    /// <summary>
    /// 普通对象仅有应用身份，可通过现有引用管理入口触发标准版本变化。
    /// </summary>
    private static UaNode Object(UaNodeId id) => new(id, NodeClass.Object, new UaQualifiedName(1, "Object"), default,
        typeDefinition: UaNodeIds.BaseObjectType);

    /// <summary>
    /// 标准浏览名与应用NodeId分别设置，属性值通过真实节点读取而非私有状态检查。
    /// </summary>
    private static UaNode Property(UaNodeId id) => new(id, NodeClass.Variable, new UaQualifiedName(0, "NodeVersion"), default,
        UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, "1")), typeDefinition: UaNodeIds.PropertyType);

    /// <summary>
    /// 在现有对象上显式附加可选属性，创建阶段的版本作为后续相对变化基线。
    /// </summary>
    private static UaNode Attach(UaAddressSpace space, UaNodeId owner, UaNodeId id)
    {
        var property = Property(id);
        space.AddNode(property);
        space.AddReference(owner, UaNodeIds.HasProperty, id);
        return property;
    }

    /// <summary>
    /// 断言精确十进制值以检出丢失更新或双重推进，业务消费者仍应将版本作为不透明字符串。
    /// </summary>
    private static ulong Read(UaNode property) => ulong.Parse((string)property.Read(UaAttributeIds.Value).Value!.Value.Value!, CultureInfo.InvariantCulture);
}
