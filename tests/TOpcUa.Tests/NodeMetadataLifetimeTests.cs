using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>显示快照替换后仅由真实外部读者保留旧文本，初始字段不额外持有已覆盖的名称和说明。</summary>
public sealed class NodeMetadataLifetimeTests
{
    /// <summary>独立地址空间中的固定业务身份避免与标准节点和其他夹具共享正文。</summary>
    private static readonly UaNodeId Signal = new("metadata-lifetime-signal", 1);

    /// <summary>非驻留的大文本用于区分真实持有关系，不依赖分配采样权重判断回收。</summary>
    private const int DescriptionLength = 4096;

    /// <summary>宿主原位更新和协议属性写入均应解除未被读者保留的初始显示文本。</summary>
    [TestCase(false, UaAttributeIds.Description)]
    [TestCase(true, UaAttributeIds.Description)]
    [TestCase(false, UaAttributeIds.DisplayName)]
    [TestCase(true, UaAttributeIds.DisplayName)]
    [TestCase(false, UaAttributeIds.BrowseName)]
    [TestCase(true, UaAttributeIds.BrowseName)]
    public void ReplacingPresentationReleasesUnownedInitialText(bool protocolWrite, uint attributeId)
    {
        var space = new UaAddressSpace("urn:tests:metadata-lifetime");
        var (node, previous) = Install(space, attributeId);
        Collect();
        AssertAlive(previous, true);

        Replace(space, node, protocolWrite, attributeId);
        Collect();
        AssertAlive(previous, false);
        Assert.That(ReadText(node.Read(attributeId), attributeId), Is.EqualTo("Replacement"));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(7));
        Assert.That(space.TryGetNode(Signal, out var current), Is.True);
        Assert.That(current, Is.SameAs(node));
        GC.KeepAlive(node);
        GC.KeepAlive(space);
    }

    /// <summary>旧属性返回值可以跨更新继续使用，退出该读者后才解除它拥有的文本引用。</summary>
    [TestCase(false, UaAttributeIds.Description)]
    [TestCase(true, UaAttributeIds.Description)]
    [TestCase(false, UaAttributeIds.DisplayName)]
    [TestCase(true, UaAttributeIds.DisplayName)]
    [TestCase(false, UaAttributeIds.BrowseName)]
    [TestCase(true, UaAttributeIds.BrowseName)]
    public void RetainedAttributeValueKeepsItsTextUntilReaderReturns(bool protocolWrite, uint attributeId)
    {
        var space = new UaAddressSpace("urn:tests:metadata-retained-description");
        var previous = RetainAttributeValue(space, protocolWrite, attributeId);
        Collect();
        AssertAlive(previous, false);
        Assert.That(space.TryGetNode(Signal, out var current), Is.True);
        Assert.That(ReadText(current!.Read(attributeId), attributeId), Is.EqualTo("Replacement"));
        GC.KeepAlive(space);
    }

    /// <summary>诊断读取器在线改名后仍收到构造时的字段名，展示名称单独采用当前快照。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RenamedContextReaderKeepsOriginalFieldBinding(bool protocolWrite)
    {
        var space = new UaAddressSpace("urn:tests:metadata-reader-binding");
        string? fieldName = null;
        var node = new UaNode(Signal, NodeClass.Variable, new(1, "Original"), new("Signal"), UaNodeIds.Int32,
            options: new()
            {
                ContextValueReader = (_, name) =>
                {
                    fieldName = name;
                    return new(UaVariant.FromInt32(7));
                },
                WriteMask = (uint)AttributeWriteMask.BrowseName,
                UserWriteMask = (uint)AttributeWriteMask.BrowseName
            });
        space.AddNode(node);
        Replace(space, node, protocolWrite, UaAttributeIds.BrowseName);
        Assert.That(node.BrowseName, Is.EqualTo(new UaQualifiedName(1, "Replacement")));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(7));
        Assert.That(fieldName, Is.EqualTo("Original"));
    }

    /// <summary>首次发布期间并发读取完整名称和语言，读者只能看到初始值或对应的新值。</summary>
    [Test]
    public async Task ConcurrentPresentationReadsKeepCompleteNames()
    {
        var space = new UaAddressSpace("urn:tests:metadata-presentation-race");
        var nodes = new UaNode[512];
        var before = new UaLocalizedText("Original", "zh-CN");
        var after = new UaLocalizedText("Replacement", "en-US");
        var beforeName = new UaQualifiedName(1, "Original");
        var afterName = new UaQualifiedName(1, "Replacement");
        for (var index = 0; index < nodes.Length; index++)
        {
            nodes[index] = new UaNode(new((uint)index + 10000, 1), NodeClass.Variable, beforeName, before,
                UaNodeIds.Int32, new(UaVariant.FromInt32(7)));
            space.AddNode(nodes[index]);
        }
        using var start = new Barrier(2);
        var writer = Task.Run(() =>
        {
            start.SignalAndWait();
            foreach (var node in nodes)
                Assert.That(space.UpdateMetadata(node, new() { BrowseName = afterName, DisplayName = after }),
                    Is.EqualTo(UaStatusCodes.Good));
        });
        var reader = Task.Run(() =>
        {
            start.SignalAndWait();
            for (var pass = 0; pass < 4; pass++)
                foreach (var node in nodes)
                {
                    Assert.That(node.BrowseName, Is.EqualTo(beforeName).Or.EqualTo(afterName));
                    Assert.That(node.DisplayName, Is.EqualTo(before).Or.EqualTo(after));
                    Assert.That(node.Read(UaAttributeIds.DisplayName).Value!.Value.GetLocalizedText(),
                        Is.EqualTo(before).Or.EqualTo(after));
                }
        });
        await Task.WhenAll(writer, reader).WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var node in nodes)
        {
            Assert.That(node.BrowseName, Is.EqualTo(afterName));
            Assert.That(node.DisplayName, Is.EqualTo(after));
        }
    }

    /// <summary>构造帧退出后只留下节点与弱引用，原选项和原文本都没有测试栈上的强持有者。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaNode Node, WeakReference<string> Text) Install(UaAddressSpace space, uint attributeId)
    {
        var text = new string('d', DescriptionLength);
        var node = new UaNode(Signal, NodeClass.Variable,
            new(1, attributeId == UaAttributeIds.BrowseName ? text : "Signal"),
            new(attributeId == UaAttributeIds.DisplayName ? text : "Signal"), UaNodeIds.Int32,
            new(UaVariant.FromInt32(7)), typeDefinition: UaNodeIds.BaseDataVariableType,
            options: new()
            {
                Description = attributeId == UaAttributeIds.Description ? new(text) : null,
                WriteMask = (uint)(AttributeWriteMask.Description | AttributeWriteMask.DisplayName | AttributeWriteMask.BrowseName),
                UserWriteMask = (uint)(AttributeWriteMask.Description | AttributeWriteMask.DisplayName | AttributeWriteMask.BrowseName)
            });
        space.AddNode(node);
        return (node, new(text));
    }

    /// <summary>真实属性值在独立调用帧中持有，回收检查期间不会提前丢弃合法读者。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<string> RetainAttributeValue(UaAddressSpace space, bool protocolWrite, uint attributeId)
    {
        var (node, previous) = Install(space, attributeId);
        var retained = node.Read(attributeId);
        Replace(space, node, protocolWrite, attributeId);
        Collect();
        AssertAlive(previous, true);
        var text = ReadText(retained, attributeId)!;
        Assert.That(text.Length, Is.EqualTo(DescriptionLength));
        Assert.That(text.AsSpan().IndexOfAnyExcept('d'), Is.EqualTo(-1));
        GC.KeepAlive(retained);
        return previous;
    }

    /// <summary>两个实际更新入口共用相同的替换值与品质校验，不读取或改写私有元数据。</summary>
    private static void Replace(UaAddressSpace space, UaNode node, bool protocolWrite, uint attributeId)
    {
        var value = attributeId == UaAttributeIds.BrowseName
            ? new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Replacement"))
            : UaVariant.FromLocalizedText(new("Replacement"));
        var update = attributeId switch
        {
            UaAttributeIds.BrowseName => new UaNodeMetadataUpdate { BrowseName = new(1, "Replacement") },
            UaAttributeIds.DisplayName => new UaNodeMetadataUpdate { DisplayName = new("Replacement") },
            _ => new UaNodeMetadataUpdate { Description = new("Replacement") }
        };
        var status = protocolWrite
            ? space.WriteAttribute(new() { NodeId = Signal, AttributeId = attributeId, Value = new(value) }, DateTime.UtcNow, null)
            : space.UpdateMetadata(node, update);
        Assert.That(status, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>按真实属性类型读取名称或说明，保持强类型协议读取路径。</summary>
    private static string? ReadText(UaDataValue value, uint attributeId)
        => attributeId == UaAttributeIds.BrowseName
            ? ((UaQualifiedName)value.Value!.Value.Value!).Name : value.Value!.Value.GetLocalizedText().Text;

    /// <summary>弱目标只在独立帧中短暂读取，避免检查本身跨过下一次完整收集延长寿命。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertAlive(WeakReference<string> reference, bool expected)
        => Assert.That(reference.TryGetTarget(out _), Is.EqualTo(expected));

    /// <summary>生命周期回归的完整收集位于成本测量之外，不当作自然GC或性能收益。</summary>
    private static void Collect()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
}
