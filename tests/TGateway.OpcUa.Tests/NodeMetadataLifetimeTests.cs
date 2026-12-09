using System;
using System.Runtime.CompilerServices;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>显示快照替换后仅由真实外部读者保留旧说明，稳定配置不额外根持有已覆盖的文本。</summary>
public sealed class NodeMetadataLifetimeTests
{
    /// <summary>独立地址空间中的固定业务身份避免与标准节点和其他夹具共享正文。</summary>
    private static readonly UaNodeId Signal = new("metadata-lifetime-signal", 1);

    /// <summary>非驻留的大说明用于区分真实持有关系，不依赖分配采样权重判断回收。</summary>
    private const int DescriptionLength = 4096;

    /// <summary>宿主原位更新和协议属性写入均应解除未被读者保留的初始说明。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ReplacingDescriptionReleasesUnownedInitialText(bool protocolWrite)
    {
        var space = new UaAddressSpace("urn:tests:metadata-lifetime");
        var (node, previous) = Install(space);
        Collect();
        AssertAlive(previous, true);

        Replace(space, node, protocolWrite);
        Collect();
        AssertAlive(previous, false);
        Assert.That(node.Read(UaAttributeIds.Description).Value!.Value.GetLocalizedText(),
            Is.EqualTo(new UaLocalizedText("Replacement")));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(7));
        Assert.That(space.TryGetNode(Signal, out var current), Is.True);
        Assert.That(current, Is.SameAs(node));
        GC.KeepAlive(node);
        GC.KeepAlive(space);
    }

    /// <summary>旧属性返回值可以跨更新继续使用，退出该读者后才解除它拥有的文本引用。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RetainedAttributeValueKeepsItsDescriptionUntilReaderReturns(bool protocolWrite)
    {
        var space = new UaAddressSpace("urn:tests:metadata-retained-description");
        var previous = RetainAttributeValue(space, protocolWrite);
        Collect();
        AssertAlive(previous, false);
        Assert.That(space.TryGetNode(Signal, out var current), Is.True);
        Assert.That(current!.Read(UaAttributeIds.Description).Value!.Value.GetLocalizedText(),
            Is.EqualTo(new UaLocalizedText("Replacement")));
        GC.KeepAlive(space);
    }

    /// <summary>构造帧退出后只留下节点与弱引用，原选项和原说明都没有测试栈上的强持有者。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaNode Node, WeakReference<string> Description) Install(UaAddressSpace space)
    {
        var text = new string('d', DescriptionLength);
        var node = new UaNode(Signal, NodeClass.Variable, new(1, "Signal"), new("Signal"), UaNodeIds.Int32,
            new(UaVariant.FromInt32(7)), typeDefinition: UaNodeIds.BaseDataVariableType,
            options: new()
            {
                Description = new(text),
                WriteMask = (uint)AttributeWriteMask.Description,
                UserWriteMask = (uint)AttributeWriteMask.Description
            });
        space.AddNode(node);
        return (node, new(text));
    }

    /// <summary>真实属性值在独立调用帧中持有，回收检查期间不会提前丢弃合法读者。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<string> RetainAttributeValue(UaAddressSpace space, bool protocolWrite)
    {
        var (node, previous) = Install(space);
        var retained = node.Read(UaAttributeIds.Description);
        Replace(space, node, protocolWrite);
        Collect();
        AssertAlive(previous, true);
        var text = retained.Value!.Value.GetLocalizedText().Text!;
        Assert.That(text.Length, Is.EqualTo(DescriptionLength));
        Assert.That(text.AsSpan().IndexOfAnyExcept('d'), Is.EqualTo(-1));
        GC.KeepAlive(retained);
        return previous;
    }

    /// <summary>两个实际更新入口共用相同的替换值与品质校验，不读取或改写私有元数据。</summary>
    private static void Replace(UaAddressSpace space, UaNode node, bool protocolWrite)
    {
        var status = protocolWrite
            ? space.WriteAttribute(new() { NodeId = Signal, AttributeId = UaAttributeIds.Description,
                Value = new(UaVariant.FromLocalizedText(new("Replacement"))) }, DateTime.UtcNow, null)
            : space.UpdateMetadata(node, new() { Description = new("Replacement") });
        Assert.That(status, Is.EqualTo(UaStatusCodes.Good));
    }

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
