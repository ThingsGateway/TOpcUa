using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证共享节点配置、惰性元数据及分块引用在更新和回滚时保持各节点独立。</summary>
public sealed class NodeMemoryTests
{
    /// <summary>相同配置的节点原地更新后互不影响，说明清空和名称回退保持标准语义。</summary>
    [Test]
    public void SharedOptionsKeepNodeMetadataIndependent()
    {
        var space = new UaAddressSpace("urn:shared-options");
        var options = new UaNodeOptions { Description = new("Original"), AccessLevel = AccessLevelType.CurrentRead };
        var first = new UaNode(new(100, 1), NodeClass.Variable, new(1, "First"), new("First"), UaNodeIds.Int32, options: options);
        var second = new UaNode(new(101, 1), NodeClass.Variable, new(1, "Second"), new("Second"), UaNodeIds.Int32, options: options);
        space.AddNode(first);
        space.AddNode(second);
        Assert.That(space.UpdateMetadata(first, new() { DisplayName = new("Changed"), Description = new("") }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.DisplayName.Text, Is.EqualTo("Changed"));
        Assert.That(((UaLocalizedText)first.Read(UaAttributeIds.Description).Value!.Value.Value!).Text, Is.Empty);
        Assert.That(second.DisplayName.Text, Is.EqualTo("Second"));
        Assert.That(((UaLocalizedText)second.Read(UaAttributeIds.Description).Value!.Value.Value!).Text, Is.EqualTo("Original"));
    }

    /// <summary>共享异步委托通过宿主状态区分节点，成功写入仍只提交各自值。</summary>
    [Test]
    public async Task SharedWriterReceivesEachNodesHostState()
    {
        var space = new UaAddressSpace("urn:shared-writer");
        var firstState = new object();
        var secondState = new object();
        object? received = null;
        var options = new UaNodeOptions
        {
            ValueWriterAsync = (context, _) =>
        {
            received = context.State;
            return new(UaStatusCodes.Good);
        }
        };
        var first = new UaNode(new(100, 1), NodeClass.Variable, new(1, "First"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(0)), writable: true, options: options)
        { ValueWriteState = firstState };
        var second = new UaNode(new(101, 1), NodeClass.Variable, new(1, "Second"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(0)), writable: true, options: options)
        { ValueWriteState = secondState };
        space.AddNode(first);
        space.AddNode(second);
        foreach (var pair in new[] { (first, firstState, 11), (second, secondState, 22) })
        {
            var status = await pair.Item1.WriteValueAsync(new()
            {
                NodeId = pair.Item1.NodeId,
                AttributeId = UaAttributeIds.Value,
                Value = new(UaVariant.FromInt32(pair.Item3))
            }, DateTime.UtcNow, space, null, CancellationToken.None);
            Assert.That(status, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(received, Is.SameAs(pair.Item2));
        }
        Assert.That(first.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(11));
        Assert.That(second.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(22));
    }

    /// <summary>共享配置的万节点构造不创建逐节点显示快照，预算只约束节点与值锁的必要分配。</summary>
    [Test]
    public void SharedConfigurationConstructionStaysWithinPerNodeBudget()
    {
        var options = new UaNodeOptions { Description = new("Shared") };
        _ = new UaNode(new(1, 1), NodeClass.Variable, default, default, options: options);
        var nodes = new UaNode[10000];
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < nodes.Length; index++)
            nodes[index] = new UaNode(new((uint)index + 1, 1), NodeClass.Variable, default, default, options: options);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(280L * nodes.Length));
        Assert.That(nodes[9999].NodeId, Is.EqualTo(new UaNodeId(10000, 1)));
        GC.KeepAlive(nodes);
    }

    /// <summary>跨多个块删除多数边时失败事务保持原图，成功后压缩和重新追加保留浏览顺序。</summary>
    [Test]
    public void ReferenceCompactionAndRollbackPreserveOrder()
    {
        var space = new UaAddressSpace("urn:reference-compaction");
        var owner = new UaNodeId(1000, 1);
        space.AddNode(new(owner, NodeClass.Object, new(1, "Owner"), default));
        var children = Enumerable.Range(2000, 600).Select(static value => new UaNodeId((uint)value, 1)).ToArray();
        foreach (var id in children)
        {
            space.AddNode(new(id, NodeClass.Object, new(1, "Child"), default));
            space.AddReference(owner, UaNodeIds.HasComponent, id);
        }
        var query = new BrowseDescription { NodeId = owner, ReferenceTypeId = UaNodeIds.HasComponent };
        var removed = children.Take(401).Select(id => new UaModelReference(owner, UaNodeIds.HasComponent, id)).ToArray();
        Assert.Throws<UaException>(() => space.ApplyUpdate(new(removedReferences: removed,
            addedReferences: [new(owner, UaNodeIds.HasComponent, new(999999, 1))])));
        Assert.That(space.Browse(query).Select(static item => item.NodeId.NodeId), Is.EqualTo(children));
        space.ApplyUpdate(new(removedReferences: removed));
        foreach (var id in children.Take(15)) space.AddReference(owner, UaNodeIds.HasComponent, id);
        Assert.That(space.Browse(query).Select(static item => item.NodeId.NodeId), Is.EqualTo(children.Skip(401).Concat(children.Take(15))));
    }
}
