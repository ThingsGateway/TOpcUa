using System;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>通过真实所有者更新入口约束展示请求、稳定配置副本和无监听模型通知的分配。</summary>
public sealed class NodeMetadataAllocationTests
{
    /// <summary>变化展示保留快照和模型结果，预算另留48字节余量，不允许重新复制完整节点配置。</summary>
    private const int MaximumPresentationBytes = 160;

    /// <summary>同值请求允许少量运行时开销，但不得重新引入136字节引用类型请求。</summary>
    private const int MaximumSameValueBytes = 64;

    /// <summary>固定预热与业务操作数量，线程读数只覆盖本测试的同步提交入口。</summary>
    private const int WarmupOperations = 256, MeasuredOperations = 1024;

    /// <summary>字符串身份和两个显示值在计量前准备，输入文本创建不属于目标成本。</summary>
    private static readonly UaNodeId Signal = new("metadata-allocation-signal", 1);

    /// <summary>同值、说明、显示和已创建管理器分别检查，最终模型仍保留原节点及合法展示内容。</summary>
    [TestCase("display", MaximumPresentationBytes)]
    [TestCase("description", MaximumPresentationBytes)]
    [TestCase("manager", MaximumPresentationBytes)]
    [TestCase("same", MaximumSameValueBytes)]
    public async Task PresentationRequestsDoNotCopyStableOptions(string scenario, int maximumBytes)
    {
        await using var server = new UaServer("urn:metadata-allocation-tests");
        var space = server.AddressSpace;
        var before = new UaLocalizedText("Before");
        var after = new UaLocalizedText("After");
        var node = new UaNode(Signal, NodeClass.Variable, new(1, "Signal"), before, UaNodeIds.Int32,
            new(UaVariant.FromInt32(7)), options: new() { Description = before });
        space.AddNode(node);
        if (scenario == "manager") _ = server.Subscriptions;
        Execute(space, node, scenario, before, after, WarmupOperations);
        var version = space.ModelVersion;
        var started = GC.GetAllocatedBytesForCurrentThread();
        Execute(space, node, scenario, before, after, MeasuredOperations);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - started;
        Assert.That(allocated, Is.LessThanOrEqualTo((long)maximumBytes * MeasuredOperations));
        Assert.That(space.TryGetNode(Signal, out var installed), Is.True);
        Assert.That(installed, Is.SameAs(node));
        Assert.That(node.DisplayName, Is.EqualTo(before));
        Assert.That(node.Read(UaAttributeIds.Description).Value!.Value.Value, Is.EqualTo(before));
        Assert.That(space.ModelVersion, Is.EqualTo(scenario == "same" ? version : version + MeasuredOperations));
    }

    /// <summary>保留每次请求的构造和完整返回状态，偶数循环结束时回到原显示值。</summary>
    private static void Execute(UaAddressSpace space, UaNode node, string scenario, UaLocalizedText before,
        UaLocalizedText after, int operations)
    {
        for (var index = 0; index < operations; index++)
        {
            var text = (index & 1) == 0 ? after : before;
            var request = scenario == "description" ? new UaNodeMetadataUpdate { Description = text }
                : new UaNodeMetadataUpdate { DisplayName = scenario == "same" ? before : text };
            if (space.UpdateMetadata(node, request) != UaStatusCodes.Good)
                throw new InvalidOperationException("The metadata update failed during its allocation check.");
        }
    }
}
