using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 标准单项管理只报告已提交的真实图差异，并在锁外通知，保持版本、逐项错误及完整事务的所有权。
/// </summary>
public sealed class NodeManagementModelChangeTests
{
    /// <summary>
    /// 业务节点使用应用字符串身份，标准类型、引用与状态只使用生成常量。
    /// </summary>
    private static readonly UaNodeId Owner = new("managed-owner", 1), Peer = new("managed-peer", 1), Child = new("managed-child", 1);

    /// <summary>
    /// 创建与删除只发布一批，新增或删除节点不重复携带自身引用动词，原批次快照不随后继操作改变。
    /// </summary>
    [Test]
    public void ManagedCreationAndDeletionPublishExactImmutableBatches()
    {
        var space = CreateSpace();
        var property = AttachVersion(space, Owner);
        var initial = Counter(property);
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        var added = space.CreateNode(NewObject(Owner, Child));
        Assert.That(added.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(added.AddedNodeId, Is.EqualTo(Child));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0].Version, Is.EqualTo(1));
        var expected = new[]
        {
            new UaModelChange(Child, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.NodeAdded),
            new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceAdded),
            new UaModelChange(UaNodeIds.BaseObjectType, default, ModelChangeStructureVerbMask.ReferenceAdded)
        };
        Assert.That(events[0].Changes, Is.EquivalentTo(expected));
        Assert.That(Counter(property), Is.EqualTo(initial + 1));
        Assert.That(space.CreateNode(NewObject(Owner, Child)).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.CreateNode(NewObject(new UaNodeId("missing-parent", 1), new UaNodeId("unused", 1))).StatusCode,
            Is.EqualTo(UaStatusCodes.BadParentNodeIdInvalid));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(space.ModelVersion, Is.EqualTo(1));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Child, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events[1].Version, Is.EqualTo(2));
        Assert.That(events[1].Changes, Is.EquivalentTo(new[]
        {
            new UaModelChange(Child, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.NodeDeleted),
            new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceDeleted),
            new UaModelChange(UaNodeIds.BaseObjectType, default, ModelChangeStructureVerbMask.ReferenceDeleted)
        }));
        Assert.That(events[0].Changes, Is.EquivalentTo(expected));
        Assert.That(Counter(property), Is.EqualTo(initial + 2));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Child }), Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = UaNodeIds.Server }), Is.EqualTo(UaStatusCodes.BadNoDeleteRights));
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(space.ModelVersion, Is.EqualTo(2));
    }

    /// <summary>
    /// 同一父类型同时收到类型定义逆边与组件正边时，两个动词合并且可选版本只推进一次。
    /// </summary>
    [Test]
    public void RepeatedAffectedOwnerAdvancesOnlyOneVersionPerManagedItem()
    {
        var space = CreateSpace();
        var property = AttachVersion(space, UaNodeIds.BaseObjectType);
        var before = Counter(property);
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        var request = NewObject(UaNodeIds.BaseObjectType, Child);
        request.ReferenceTypeId = UaNodeIds.HasComponent;
        Assert.That(space.CreateNode(request).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events.Single().Changes, Is.EquivalentTo(new[]
        {
            new UaModelChange(Child, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.NodeAdded),
            new UaModelChange(UaNodeIds.BaseObjectType, default, ModelChangeStructureVerbMask.ReferenceAdded)
        }));
        Assert.That(Counter(property), Is.EqualTo(before + 1));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Child, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Counter(property), Is.EqualTo(before + 2));
        Assert.That(events[1].Changes, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// 反向请求与正向请求都按实际改变的一侧报告，单向删除后补边不能误报完整的对侧或重复请求。
    /// </summary>
    [TestCase(false, TestName = "ManagedChanges_ForwardReference")]
    [TestCase(true, TestName = "ManagedChanges_InverseReference")]
    public void ReferenceChangesTrackExactSidesAndIgnoreFailedOperations(bool inverse)
    {
        var space = CreateSpace();
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        var add = new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = !inverse,
            TargetNodeId = new UaExpandedNodeId(Peer)
        };
        Assert.That(space.AddReference(add), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events.Single().Changes, Is.EquivalentTo(new[]
        {
            new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceAdded),
            new UaModelChange(Peer, default, ModelChangeStructureVerbMask.ReferenceAdded)
        }));
        Assert.That(space.AddReference(add), Is.EqualTo(UaStatusCodes.BadDuplicateReferenceNotAllowed));
        var remove = new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = !inverse,
            TargetNodeId = new UaExpandedNodeId(Peer)
        };
        Assert.That(space.DeleteReference(remove), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events[1].Changes, Is.EqualTo(new[] { new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceDeleted) }));
        Assert.That(space.AddReference(add), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events[2].Changes, Is.EqualTo(new[] { new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceAdded) }));
        remove.DeleteBidirectional = true;
        Assert.That(space.DeleteReference(remove), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events[3].Changes, Is.EquivalentTo(new[]
        {
            new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceDeleted),
            new UaModelChange(Peer, default, ModelChangeStructureVerbMask.ReferenceDeleted)
        }));
        Assert.That(space.DeleteReference(remove), Is.EqualTo(UaStatusCodes.UncertainReferenceNotDeleted));
        Assert.That(events.Select(item => item.Version), Is.EqualTo(new long[] { 1, 2, 3, 4 }));
        Assert.That(space.ModelVersion, Is.EqualTo(4));
    }

    /// <summary>
    /// 自引用的两个方向合并成一条事件明细，版本和模型代次分别只增加一次。
    /// </summary>
    [Test]
    public void SelfReferencesDoNotDuplicateChangesOrVersions()
    {
        var space = CreateSpace();
        var property = AttachVersion(space, Owner);
        var before = Counter(property);
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        Assert.That(space.AddReference(new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Owner)
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events.Single().Changes, Is.EqualTo(new[] { new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceAdded) }));
        Assert.That(Counter(property), Is.EqualTo(before + 1));
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Owner),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events[1].Changes, Is.EqualTo(new[] { new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceDeleted) }));
        Assert.That(Counter(property), Is.EqualTo(before + 2));
    }

    /// <summary>
    /// 外部服务器的正反引用只通知本地所有者，重复或无效目标拒绝不消费版本且后继删除仍正常。
    /// </summary>
    [TestCase(false, TestName = "ManagedChanges_RemoteForward")]
    [TestCase(true, TestName = "ManagedChanges_RemoteInverse")]
    public void RemoteChangesNeverInventRemoteAffectedNodes(bool inverse)
    {
        var space = CreateSpace();
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        var add = new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = !inverse,
            TargetServerUri = "urn:managed-remote",
            TargetNodeId = new UaExpandedNodeId(new UaNodeId("external", 2), "urn:remote-model"),
            TargetNodeClass = NodeClass.Object
        };
        Assert.That(space.AddReference(add), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events.Single().Changes, Is.EqualTo(new[] { new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceAdded) }));
        Assert.That(space.AddReference(add), Is.EqualTo(UaStatusCodes.BadDuplicateReferenceNotAllowed));
        var remove = new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = !inverse,
            TargetNodeId = add.TargetNodeId with { ServerIndex = 1 },
            DeleteBidirectional = true
        };
        Assert.That(space.DeleteReference(remove), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events[1].Changes, Is.EqualTo(new[] { new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceDeleted) }));
        Assert.That(space.DeleteReference(remove), Is.EqualTo(UaStatusCodes.UncertainReferenceNotDeleted));
        Assert.That(events.Select(item => item.Version), Is.EqualTo(new long[] { 1, 2 }));
        Assert.That(space.AddReference(new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(new UaNodeId("missing", 1))
        }), Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        Assert.That(space.ModelVersion, Is.EqualTo(2));
    }

    /// <summary>
    /// 删除目标引用开关决定哪些保留节点收到明细，不能仅因邻接目标退役就虚报引用已经移除。
    /// </summary>
    [TestCase(false, TestName = "ManagedChanges_DeleteKeepsReferences")]
    [TestCase(true, TestName = "ManagedChanges_DeleteRemovesReferences")]
    public void DeletionReportsOnlyReferencesActuallyRemoved(bool removeTargets)
    {
        var space = CreateSpace();
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Peer, DeleteTargetReferences = removeTargets }), Is.EqualTo(UaStatusCodes.Good));
        var expected = new List<UaModelChange> { new(Peer, default, ModelChangeStructureVerbMask.NodeDeleted) };
        if (removeTargets) expected.Add(new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceDeleted));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events.Single().Changes, Is.EquivalentTo(expected));
        Assert.That(space.ModelVersion, Is.EqualTo(1));
        if (!removeTargets)
        {
            Assert.That(space.DeleteReference(new DeleteReferencesItem
            {
                SourceNodeId = Owner,
                ReferenceTypeId = UaNodeIds.Organizes,
                IsForward = true,
                TargetNodeId = new UaExpandedNodeId(Peer),
                DeleteBidirectional = true
            }), Is.EqualTo(UaStatusCodes.Good));
            Assert.That(events[1].Changes, Is.EqualTo(new[] { new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceDeleted) }));
            Assert.That(space.ModelVersion, Is.EqualTo(2));
        }
    }

    /// <summary>
    /// 移除或恢复类型定义引用时，明细使用提交后的实际类型，旧快照不能被后继类型恢复改写。
    /// </summary>
    [Test]
    public void TypeDefinitionChangesPublishTheCommittedAffectedType()
    {
        var space = CreateSpace();
        space.AddReference(Owner, UaNodeIds.HasTypeDefinition, UaNodeIds.BaseObjectType);
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.HasTypeDefinition,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(UaNodeIds.BaseObjectType),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0].Changes.Single(item => item.Affected == Owner),
            Is.EqualTo(new UaModelChange(Owner, default, ModelChangeStructureVerbMask.ReferenceDeleted)));
        Assert.That(space.AddReference(new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.HasTypeDefinition,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(UaNodeIds.BaseObjectType)
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events[1].Changes.Single(item => item.Affected == Owner),
            Is.EqualTo(new UaModelChange(Owner, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceAdded)));
        Assert.That(events[0].Changes.Single(item => item.Affected == Owner).AffectedType, Is.EqualTo(default(UaNodeId)));
        Assert.That(space.TryGetNode(Owner, out var owner), Is.True);
        Assert.That(owner!.TypeDefinition, Is.EqualTo(UaNodeIds.BaseObjectType));
    }

    /// <summary>
    /// 通过标准管理创建版本属性后才开始跟踪，删除该属性不得继续更新已经退役的实例。
    /// </summary>
    [Test]
    public void ManagedVersionPropertiesFollowCommittedOwnershipAndRetirement()
    {
        var space = CreateSpace();
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        var result = space.CreateNode(new AddNodesItem
        {
            ParentNodeId = new UaExpandedNodeId(Owner),
            ReferenceTypeId = UaNodeIds.HasProperty,
            RequestedNewNodeId = new UaExpandedNodeId(Child),
            BrowseName = new UaQualifiedName(0, "NodeVersion"),
            NodeClass = NodeClass.Variable,
            TypeDefinition = new UaExpandedNodeId(UaNodeIds.PropertyType),
            NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
            {
                SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.ValueRank | NodeAttributesMask.Value),
                DataType = UaNodeIds.String,
                ValueRank = UaValueRanks.Scalar,
                Value = new UaVariant(UaBuiltInType.String, "external-version")
            })
        });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(space.TryGetNode(Child, out var property), Is.True);
        Assert.That(property!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("1"));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Child, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events[1].Changes.Single(item => item.Affected == Child),
            Is.EqualTo(new UaModelChange(Child, UaNodeIds.PropertyType, ModelChangeStructureVerbMask.NodeDeleted)));
        Assert.That(property.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.ModelVersion, Is.EqualTo(2));
    }

    /// <summary>
    /// 现有完整事务只产生原有的一批，失败事务不泄漏中间单项事件，低层构图保留显式通知边界。
    /// </summary>
    [Test]
    public void StagedTransactionsAndInitializationNeverEmitIntermediateManagedBatches()
    {
        var space = CreateSpace();
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        space.AddNode(Object(Child));
        space.AddReference(Owner, UaNodeIds.Organizes, Peer);
        Assert.That(events, Is.Empty);
        Assert.That(space.ModelVersion, Is.Zero);
        var reference = new UaModelReference(Owner, UaNodeIds.Organizes, Child);
        var committed = space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { reference }));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0], Is.SameAs(committed));
        Assert.That(events[0].Changes, Has.Count.EqualTo(2));
        Assert.That(Assert.Throws<UaException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { Peer },
            addedReferences: new[] { new UaModelReference(Owner, UaNodeIds.Organizes, new UaNodeId("missing", 1)) })))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(space.TryGetNode(Peer, out var retained), Is.True);
        Assert.That(retained!.Read(UaAttributeIds.NodeId).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 通知期间另一线程可读模型，观察器异常之后已提交图保留，后继管理与事务不会继承旧锁或旧记录。
    /// </summary>
    [Test]
    public void CallbackReadersRunOutsideModelLockAndFailuresReleaseTheMutationScope()
    {
        var space = CreateSpace();
        Action<UaModelChangeSet> observer = _ =>
        {
            var pending = Task.Run(() => space.Browse(new BrowseDescription { NodeId = Owner, ReferenceTypeId = UaNodeIds.Organizes }));
            Assert.That(pending.Wait(TimeSpan.FromSeconds(3)), Is.True, "A model observer retained the model lock.");
            Assert.That(pending.Result.Select(item => item.NodeId.NodeId), Is.EqualTo(new[] { Peer }));
            throw new InvalidOperationException("Expected observer failure.");
        };
        space.ModelChanged += observer;
        var error = Assert.Throws<InvalidOperationException>(() => space.AddReference(new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer)
        }));
        Assert.That(error!.Message, Is.EqualTo("Expected observer failure."));
        space.ModelChanged -= observer;
        Assert.That(space.ModelVersion, Is.EqualTo(1));
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events.Single().Version, Is.EqualTo(2));
        Assert.That(events.Single().Changes, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// 单项管理与完整事务共享提交顺序，两个并发调用族不能丢失版本或把彼此明细合并。
    /// </summary>
    [Test]
    public async Task ConcurrentManagedAndTransactionalUpdatesKeepExactCommitOwnership()
    {
        var space = CreateSpace();
        var property = AttachVersion(space, Owner);
        var before = Counter(property);
        const int count = 40;
        var targets = Enumerable.Range(0, count).Select(index => new UaNodeId("managed-concurrent/" + index, 1)).ToArray();
        foreach (var target in targets) space.AddNode(Object(target));
        var events = new ConcurrentQueue<UaModelChangeSet>();
        space.ModelChanged += events.Enqueue;
        await Task.WhenAll(targets.Select((target, index) => Task.Run(() =>
        {
            if (index % 2 == 0)
                Assert.That(space.AddReference(new AddReferencesItem
                {
                    SourceNodeId = Owner,
                    ReferenceTypeId = UaNodeIds.Organizes,
                    IsForward = true,
                    TargetNodeId = new UaExpandedNodeId(target)
                }), Is.EqualTo(UaStatusCodes.Good));
            else space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { new UaModelReference(Owner, UaNodeIds.Organizes, target) }));
        })));
        Assert.That(events.Select(item => item.Version), Is.EqualTo(Enumerable.Range(1, count).Select(value => (long)value)));
        Assert.That(events.Select(item => item.Changes.Count), Is.All.EqualTo(2));
        Assert.That(events.SelectMany(item => item.Changes).Where(item => item.Affected != Owner).Select(item => item.Affected), Is.EquivalentTo(targets));
        Assert.That(Counter(property), Is.EqualTo(before + count));
        Assert.That(space.ModelVersion, Is.EqualTo(count));
    }

    /// <summary>
    /// 精确明细上限保留全部受影响身份，多一条改发基础事件，末尾可选版本不随明细降级丢失。
    /// </summary>
    [TestCase(4096, TestName = "ManagedChanges_ExactDetailLimit")]
    [TestCase(4097, TestName = "ManagedChanges_ExceededDetailLimit")]
    public void LargeDeletionsBoundDetailsWithoutLosingVersionUpdates(int details)
    {
        var space = CreateSpace();
        var neighbors = Enumerable.Range(0, details - 1).Select(index => new UaNodeId("managed-fanout/" + index, 1)).ToArray();
        foreach (var id in neighbors)
        {
            space.AddNode(Object(id));
            space.AddReference(id, UaNodeIds.Organizes, Peer);
        }
        var first = AttachVersion(space, neighbors[0]);
        var last = AttachVersion(space, neighbors[^1]);
        var firstBefore = Counter(first);
        var lastBefore = Counter(last);
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Peer, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(1));
        var result = events.Single();
        Assert.That(result.Version, Is.EqualTo(1));
        if (details == 4096)
        {
            Assert.That(result.Changes, Has.Count.EqualTo(details));
            Assert.That(result.Changes.Select(item => item.Affected), Is.EquivalentTo(neighbors.Append(Peer)));
            Assert.That(result.Changes.Single(item => item.Affected == Peer).Verb, Is.EqualTo(ModelChangeStructureVerbMask.NodeDeleted));
            Assert.That(result.Changes.Where(item => item.Affected != Peer).Select(item => item.Verb), Is.All.EqualTo(ModelChangeStructureVerbMask.ReferenceDeleted));
        }
        else Assert.That(result.Changes, Is.Empty);
        Assert.That(Counter(first), Is.EqualTo(firstBefore + 1));
        Assert.That(Counter(last), Is.EqualTo(lastBefore + 1));
        Assert.That(space.TryGetNode(Peer, out _), Is.False);
    }

    /// <summary>
    /// 基础夹具仅用低层构图入口安装两个独立对象，不引入已经提交的管理代次。
    /// </summary>
    private static UaAddressSpace CreateSpace()
    {
        var space = new UaAddressSpace("urn:managed-model-tests");
        space.AddNode(Object(Owner));
        space.AddNode(Object(Peer));
        return space;
    }

    /// <summary>
    /// 无显式类型的对象可隔离应用引用差异，避免将标准类型逆边数量误认为被测关系数量。
    /// </summary>
    private static UaNode Object(UaNodeId id) => new(id, NodeClass.Object, new UaQualifiedName(1, "ManagedObject"), default);

    /// <summary>
    /// 标准对象属性正文经实际节点管理入口创建，默认类型由服务按规范补齐。
    /// </summary>
    private static AddNodesItem NewObject(UaNodeId owner, UaNodeId id) => new()
    {
        ParentNodeId = new UaExpandedNodeId(owner),
        ReferenceTypeId = UaNodeIds.Organizes,
        RequestedNewNodeId = new UaExpandedNodeId(id),
        BrowseName = new UaQualifiedName(1, "ManagedChild"),
        NodeClass = NodeClass.Object,
        NodeAttributes = UaMessageEncoding.EncodeExtension(new ObjectAttributes())
    };

    /// <summary>
    /// 版本属性使用独立应用身份和标准限定浏览名，挂接阶段的初值只作为后续相对基线。
    /// </summary>
    private static UaNode AttachVersion(UaAddressSpace space, UaNodeId owner)
    {
        var id = new UaNodeId(owner + ".NodeVersion", 1);
        var property = new UaNode(id, NodeClass.Variable, new UaQualifiedName(0, "NodeVersion"), default, UaNodeIds.String,
            new UaDataValue(new UaVariant(UaBuiltInType.String, "1")), typeDefinition: UaNodeIds.PropertyType);
        space.AddNode(property);
        space.AddReference(owner, UaNodeIds.HasProperty, id);
        return property;
    }

    /// <summary>
    /// 精确推进次数用于检测同批重复或丢失更新，生产客户端仍只比较版本字符串。
    /// </summary>
    private static ulong Counter(UaNode property) => ulong.Parse((string)property.Read(UaAttributeIds.Value).Value!.Value.Value!, CultureInfo.InvariantCulture);
}
