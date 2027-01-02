using System;
using System.Linq;
using System.Runtime.CompilerServices;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证高扇出引用在重复建模、单向残留和事务回滚后的所有权与退场。</summary>
public sealed class ReferenceLifecycleTests
{
    /// <summary>同一分区跨越短表和哈希表边界后，双向修改快照均不改变另一方的值、成员或计数。</summary>
    [TestCase(2)]
    [TestCase(8)]
    [TestCase(9)]
    [TestCase(32)]
    [TestCase(33)]
    [TestCase(128)]
    public void CompactDirectorySnapshotsSeparateCollidingKeys(int count)
    {
        var current = new UaCompactDictionary<int, int>();
        for (var index = 0; index < count; index++) current.Add(index * 256, index);
        var snapshot = current.Clone();
        current[0] = -1;
        Assert.That(current.Remove(256), Is.True);
        current.Add(count * 256, count);
        Assert.That(current.Count, Is.EqualTo(count));
        Assert.That(snapshot.Count, Is.EqualTo(count));
        Assert.That(snapshot.Values, Is.EquivalentTo(Enumerable.Range(0, count)));
        Assert.That(current.ContainsKey(256), Is.False);
        Assert.That(snapshot.ContainsKey(count * 256), Is.False);
        snapshot[0] = -2;
        Assert.That(current[0], Is.EqualTo(-1));
        Assert.That(snapshot[0], Is.EqualTo(-2));
        Assert.Throws<ArgumentException>(() => current.Add(0, 100));
        Assert.That(current.Count, Is.EqualTo(count));
    }

    /// <summary>短表及大表边界保持快照独立、完整身份和插入顺序，清空后可重新使用。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(15)]
    [TestCase(16)]
    [TestCase(17)]
    [TestCase(31)]
    [TestCase(32)]
    [TestCase(33)]
    [TestCase(63)]
    [TestCase(64)]
    [TestCase(65)]
    [TestCase(128)]
    [TestCase(255)]
    [TestCase(256)]
    [TestCase(257)]
    [TestCase(513)]
    public void ReferenceSnapshotsPreserveOrderAcrossIndexBoundaries(int count)
    {
        var references = Enumerable.Range(0, count).Select(static index => new UaReference(UaNodeIds.HasComponent,
            index % 2 == 0, new UaNodeId((uint)(index + 100), 1))).ToArray();
        var current = new UaReferenceCollection();
        foreach (var reference in references) current.Add(reference);
        var snapshot = current.Clone();
        foreach (var reference in references)
        {
            Assert.That(current.Contains(reference), Is.True);
            current.Remove(reference);
        }
        Assert.That(current.Count, Is.Zero);
        Assert.That(current.ForwardIndex, Is.Null);
        Assert.That(snapshot, Is.EqualTo(references));
        foreach (var reference in references) current.Add(reference);
        Assert.That(current, Is.EqualTo(references));
        Assert.That(snapshot, Is.EqualTo(references));
    }

    /// <summary>万节点的两条常见引用保存在集合自身，预算不允许每节点再分配短数组。</summary>
    [Test]
    public void TwoReferencesStayWithinPerCollectionBudget()
    {
        var first = new UaReference(UaNodeIds.HasTypeDefinition, true, UaNodeIds.BaseDataVariableType);
        var second = new UaReference(UaNodeIds.Organizes, false, UaNodeIds.ObjectsFolder);
        var warmup = new UaReferenceCollection();
        warmup.Add(first);
        warmup.Add(second);
        var collections = new UaReferenceCollection[10000];
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < collections.Length; index++)
        {
            var collection = collections[index] = new UaReferenceCollection();
            collection.Add(first);
            collection.Add(second);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThanOrEqualTo(136L * collections.Length));
        Assert.That(collections[^1], Is.EqualTo(new[] { first, second }));
        GC.KeepAlive(collections);
    }

    /// <summary>多个不同GUID共享散列时仍按完整关系判重，删除链头、中部和尾部不污染事务快照。</summary>
    [Test]
    public void CollidingHashesPreserveDistinctReferencesAndSnapshots()
    {
        var references = Enumerable.Range(1, 128).Select(static index => new UaReference(UaNodeIds.HasComponent, true,
            new UaNodeId(new Guid(index, 0, 0, 0, 0, 0, 0, (byte)index, 0, 0, 0), 1))).ToArray();
        Assert.That(references.Select(static reference => reference.GetHashCode()).Distinct().Count(), Is.EqualTo(1));
        var current = new UaReferenceCollection();
        foreach (var reference in references) current.Add(reference);
        var snapshot = current.Clone();
        Assert.Throws<ArgumentException>(() => current.Add(references[0]));
        foreach (var index in new[] { 127, 64, 0 })
        {
            Assert.That(current.Contains(references[index]), Is.True);
            current.Remove(references[index]);
            Assert.That(current.Contains(references[index]), Is.False);
        }
        var remaining = references.Where((_, index) => index is not (127 or 64 or 0)).ToArray();
        Assert.That(current, Is.EqualTo(remaining));
        Assert.That(snapshot, Is.EqualTo(references));
        foreach (var index in new[] { 127, 64, 0 }) current.Add(references[index]);
        Assert.That(current, Is.EqualTo(remaining.Concat(new[] { references[127], references[64], references[0] })));
        foreach (var reference in references) Assert.That(current.Contains(reference), Is.True);
        foreach (var reference in references)
            if ((reference.TargetId.GuidIdentifier.ToByteArray()[0] & 1) == 0) current.Remove(reference);
        Assert.That(current, Is.EqualTo(remaining.Concat(new[] { references[127], references[64], references[0] })
            .Where(static reference => (reference.TargetId.GuidIdentifier.ToByteArray()[0] & 1) != 0)));
        Assert.That(snapshot, Is.EqualTo(references));
    }

    /// <summary>保留父节点，反复增删高扇出子节点，已删除的节点和字符串身份都应可回收。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RepeatedDeletionReleasesNodesAndReferenceIdentities(bool keepUnpaired)
    {
        var space = new UaAddressSpace("urn:reference-lifetime");
        var parent = new UaNodeId("parent", 1);
        space.AddNode(new UaNode(parent, NodeClass.Object, new(1, "Parent"), default));
        var query = new BrowseDescription
        {
            NodeId = parent,
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Both
        };
        for (var cycle = 0; cycle < 8; cycle++)
        {
            var retired = AddAndDeleteChildren(space, parent, cycle, keepUnpaired);
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            Assert.That(retired.All(static value => !value.IsAlive), Is.True, $"Cycle {cycle} retained a removed node or identity.");
            Assert.That(space.Browse(query), Is.Empty);
        }
        GC.KeepAlive(space);
    }

    /// <summary>半途发现复用退役实例时整批回滚，成功替换仅退役旧实例并保留新节点身份。</summary>
    [Test]
    public void BulkReplacementRejectsRetiredInstanceWithoutPublishingEarlierChanges()
    {
        var space = new UaAddressSpace("urn:replacement-lifetime");
        var originals = Enumerable.Range(0, 96).Select(static index => new UaNode(new UaNodeId((uint)(index + 100), 1),
            NodeClass.Variable, new(1, "Original"), default, UaNodeIds.Double,
            new UaDataValue(UaVariant.FromDouble(index)))).ToArray();
        foreach (var node in originals) space.AddNode(node);
        var replacements = originals.Select(static node => new UaNode(node.NodeId, NodeClass.Variable,
            new(1, "Replacement"), default, UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(42)))).ToArray();
        var ids = originals.Select(static node => node.NodeId).ToArray();
        var invalid = (UaNode[])replacements.Clone();
        invalid[^1] = originals[^1];
        var version = space.ModelVersion;

        Assert.Throws<ArgumentException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(invalid, ids)));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        foreach (var original in originals)
        {
            Assert.That(space.TryGetNode(original.NodeId, out var actual), Is.True);
            Assert.That(actual, Is.SameAs(original));
            Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }

        space.ApplyUpdate(new UaAddressSpaceUpdate(replacements, ids));
        for (var index = 0; index < originals.Length; index++)
        {
            Assert.That(originals[index].Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
            Assert.That(space.TryGetNode(ids[index], out var actual), Is.True);
            Assert.That(actual, Is.SameAs(replacements[index]));
        }
    }

    /// <summary>远程边以类型、方向和完整目标判重，节点类别变化不能绕过去重，删除后保留其余浏览顺序。</summary>
    [TestCase(0)]
    [TestCase(47)]
    [TestCase(95)]
    public void RemoteReferenceIdentityAndDeletionPreserveBrowseOrder(int removedIndex)
    {
        var space = new UaAddressSpace("urn:remote-identity");
        var parent = new UaNodeId("parent", 1);
        space.AddNode(new UaNode(parent, NodeClass.Object, new(1, "Parent"), default));
        var server = space.RegisterServerUri("urn:remote-target");
        var targets = Enumerable.Range(0, 96).Select(index => new UaExpandedNodeId(new UaNodeId((uint)(index + 100), 1),
            ServerIndex: server)).ToArray();
        foreach (var target in targets)
            Assert.That(space.AddReference(new()
            {
                SourceNodeId = parent,
                ReferenceTypeId = UaNodeIds.Organizes,
                IsForward = true,
                TargetNodeId = target,
                TargetNodeClass = NodeClass.Variable
            }), Is.EqualTo(UaStatusCodes.Good));
        var version = space.ModelVersion;
        Assert.That(space.AddReference(new()
        {
            SourceNodeId = parent,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = targets[removedIndex],
            TargetNodeClass = NodeClass.Unspecified
        }),
            Is.EqualTo(UaStatusCodes.BadDuplicateReferenceNotAllowed));
        Assert.That(space.ModelVersion, Is.EqualTo(version));

        var query = new BrowseDescription
        {
            NodeId = parent,
            ReferenceTypeId = UaNodeIds.Organizes,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        };
        Assert.That(space.Browse(query).Select(static reference => reference.NodeId), Is.EqualTo(targets));
        Assert.That(space.Browse(query).All(static reference => reference.NodeClass == NodeClass.Variable), Is.True);
        var removal = new DeleteReferencesItem
        {
            SourceNodeId = parent,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = targets[removedIndex]
        };
        Assert.That(space.DeleteReference(removal), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.DeleteReference(removal), Is.EqualTo(UaStatusCodes.UncertainReferenceNotDeleted));
        Assert.That(space.Browse(query).Select(static reference => reference.NodeId),
            Is.EqualTo(targets.Where((_, index) => index != removedIndex)));
        Assert.That(space.AddReference(new()
        {
            SourceNodeId = parent,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = targets[removedIndex],
            TargetNodeClass = NodeClass.Variable
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.Browse(query).Select(static reference => reference.NodeId),
            Is.EqualTo(targets.Where((_, index) => index != removedIndex).Append(targets[removedIndex])));
    }

    /// <summary>远程边删除后不保留目标字符串，连续重建并清空同一父节点不会积累旧身份。</summary>
    [Test]
    public void RepeatedRemoteDeletionReleasesTargetIdentities()
    {
        var space = new UaAddressSpace("urn:remote-lifetime");
        var parent = new UaNodeId("parent", 1);
        space.AddNode(new UaNode(parent, NodeClass.Object, new(1, "Parent"), default));
        var server = space.RegisterServerUri("urn:remote-target");
        for (var cycle = 0; cycle < 8; cycle++)
        {
            var retired = AddAndDeleteRemoteReferences(space, parent, server, cycle);
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            Assert.That(retired.All(static value => !value.IsAlive), Is.True);
            Assert.That(space.Browse(new()
            {
                NodeId = parent,
                ReferenceTypeId = UaNodeIds.Organizes,
                BrowseDirection = BrowseDirection.Forward
            }), Is.Empty);
        }
        GC.KeepAlive(space);
    }

    /// <summary>独立栈帧完成远程边增删，仅将目标字符串的弱引用交给回收断言。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] AddAndDeleteRemoteReferences(UaAddressSpace space, UaNodeId parent, uint server, int cycle)
    {
        var identities = new WeakReference[96];
        var targets = new UaExpandedNodeId[96];
        for (var index = 0; index < targets.Length; index++)
        {
            var identity = $"remote-{cycle}-{index}-{new string('x', 256)}";
            targets[index] = new UaExpandedNodeId(new UaNodeId(identity, 1), ServerIndex: server);
            identities[index] = new WeakReference(identity);
            Assert.That(space.AddReference(new()
            {
                SourceNodeId = parent,
                ReferenceTypeId = UaNodeIds.Organizes,
                IsForward = true,
                TargetNodeId = targets[index],
                TargetNodeClass = NodeClass.Variable
            }), Is.EqualTo(UaStatusCodes.Good));
        }
        new Random(cycle).Shuffle(targets);
        foreach (var target in targets)
            Assert.That(space.DeleteReference(new()
            {
                SourceNodeId = parent,
                ReferenceTypeId = UaNodeIds.Organizes,
                IsForward = true,
                TargetNodeId = target
            }), Is.EqualTo(UaStatusCodes.Good));
        return identities;
    }

    /// <summary>独立栈帧交出弱引用，避免局部变量的 JIT 存活期掩盖真实引用退场。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] AddAndDeleteChildren(UaAddressSpace space, UaNodeId parent, int cycle, bool keepUnpaired)
    {
        var retired = new WeakReference[192];
        var ids = new UaNodeId[96];
        for (var index = 0; index < ids.Length; index++)
        {
            var identity = $"child-{cycle}-{index}-{new string('x', 256)}";
            ids[index] = new UaNodeId(identity, 1);
            var node = new UaNode(ids[index], NodeClass.Variable, new(1, "Child"), default,
                UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[8192])));
            retired[index * 2] = new WeakReference(identity);
            retired[index * 2 + 1] = new WeakReference(node);
            space.AddNode(node);
            space.AddReference(parent, UaNodeIds.HasComponent, node.NodeId);
        }
        new Random(cycle).Shuffle(ids);
        foreach (var id in ids)
        {
            if (keepUnpaired)
            {
                Assert.That(space.DeleteReference(new()
                {
                    SourceNodeId = id,
                    ReferenceTypeId = UaNodeIds.HasComponent,
                    IsForward = false,
                    TargetNodeId = new UaExpandedNodeId(parent)
                }), Is.EqualTo(UaStatusCodes.Good));
                Assert.That(space.DeleteNode(new() { NodeId = id, DeleteTargetReferences = false }), Is.EqualTo(UaStatusCodes.Good));
                space.AddNode(new UaNode(id, NodeClass.Object, new(1, "Recreated"), default));
            }
            Assert.That(space.DeleteNode(new() { NodeId = id, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        }
        return retired;
    }
}
