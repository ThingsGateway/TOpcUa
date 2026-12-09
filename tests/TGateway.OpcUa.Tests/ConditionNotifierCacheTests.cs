using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>通知范围缓存只计算实际需要的局部图，标准Server范围仍校验来源是否存在。</summary>
public sealed class ConditionNotifierCacheTests
{
    /// <summary>模型失效后活动条件只保留范围判断结果，不应继续强持有中央缓存已淘汰的完整通知图。</summary>
    [Test]
    [NonParallelizable]
    public async Task ActiveConditionDoesNotRetainAnInvalidatedNotifierGraph()
    {
        await using var server = new UaServer();
        var source = new UaNodeId("active-cache-source", 1);
        var first = new UaNodeId("active-cache-first", 1);
        var second = new UaNodeId("active-cache-second", 1);
        server.AddressSpace.ApplyUpdate(new(new[] {
            new UaNode(source, NodeClass.Object, new(1, "Source"), default),
            new UaNode(first, NodeClass.Object, new(1, "First"), default),
            new UaNode(second, NodeClass.Object, new(1, "Second"), default) },
            addedReferences: new[] { new UaModelReference(first, UaNodeIds.HasEventSource, source) }));
        var alarm = Create(server, "active-cache-alarm", source);
        var graph = ObserveNotifierGraph(server, alarm, source, first);
        Assert.That(alarm.InAlarmNotifierScope(second), Is.False);
        server.AddressSpace.AddReference(second, UaNodeIds.HasEventSource, source);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(graph.IsAlive, Is.False);
        Assert.That(alarm.InAlarmNotifierScope(first), Is.True);
        Assert.That(alarm.InAlarmNotifierScope(second), Is.True);
        GC.KeepAlive(alarm);
        GC.KeepAlive(server);
    }

    /// <summary>Server固定接收所有有效来源，不应为这一判断复制整条通知链。</summary>
    [Test]
    [NonParallelizable]
    public async Task ServerScopeDoesNotBuildAnUnusedNotifierGraph()
    {
        const int count = 256;
        await using var server = new UaServer();
        var sources = new[] { new UaNodeId("scope-source-first", 1), new UaNodeId("scope-source-second", 1) };
        var nodes = new UaNode[count + sources.Length];
        var references = new UaModelReference[count + 1];
        for (var index = 0; index < sources.Length; index++)
            nodes[index] = new UaNode(sources[index], NodeClass.Object, new(1, "Source"), default);
        for (var index = 0; index < count; index++)
        {
            nodes[index + sources.Length] = new UaNode(new UaNodeId("scope-parent-" + index, 1), NodeClass.Object, new(1, "Parent"), default);
            if (index > 0) references[index + 1] = new(nodes[index + sources.Length].NodeId, UaNodeIds.HasNotifier, nodes[index + sources.Length - 1].NodeId);
        }
        references[0] = new(nodes[sources.Length].NodeId, UaNodeIds.HasEventSource, sources[0]);
        references[1] = new(nodes[sources.Length].NodeId, UaNodeIds.HasEventSource, sources[1]);
        server.AddressSpace.ApplyUpdate(new(nodes, addedReferences: references));
        var first = Create(server, "scope-first", sources[0]);
        var second = Create(server, "scope-second", sources[1]);
        for (var index = 0; index < 64; index++) _ = first.InAlarmNotifierScope(UaNodeIds.Server);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var included = second.InAlarmNotifierScope(UaNodeIds.Server);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(included, Is.True);
        Assert.That(allocated, Is.LessThanOrEqualTo(256));
        Assert.That(second.InAlarmNotifierScope(nodes[^1].NodeId), Is.True);
        GC.KeepAlive(server);
    }

    /// <summary>Server与局部范围都跟随来源删除、同编号重建及真实通知边变化，不沿用旧缓存。</summary>
    [Test]
    public async Task ServerAndLocalScopesFollowSourceAndReferenceChanges()
    {
        await using var server = new UaServer();
        var source = new UaNodeId("scope-source", 1);
        var parent = new UaNodeId("scope-parent", 1);
        server.AddressSpace.ApplyUpdate(new(new[] {
            new UaNode(source, NodeClass.Object, new(1, "Source"), default),
            new UaNode(parent, NodeClass.Object, new(1, "Parent"), default) },
            addedReferences: new[] { new UaModelReference(parent, UaNodeIds.HasEventSource, source) }));
        var alarm = Create(server, "scope-alarm", source);
        Assert.That(alarm.InAlarmNotifierScope(UaNodeIds.Server), Is.True);
        Assert.That(alarm.InAlarmNotifierScope(parent), Is.True);
        server.AddressSpace.ApplyUpdate(new(removedReferences: new[] { new UaModelReference(parent, UaNodeIds.HasEventSource, source) }));
        Assert.That(alarm.InAlarmNotifierScope(parent), Is.False);
        Assert.That(alarm.InAlarmNotifierScope(UaNodeIds.Server), Is.True);
        server.AddressSpace.ApplyUpdate(new(removedNodes: new[] { source }));
        Assert.That(alarm.InAlarmNotifierScope(UaNodeIds.Server), Is.False);
        Assert.That(alarm.InAlarmNotifierScope(source), Is.False);
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new(1, "Replacement"), default));
        Assert.That(alarm.InAlarmNotifierScope(UaNodeIds.Server), Is.True);
        Assert.That(alarm.InAlarmNotifierScope(source), Is.True);
        Assert.That(alarm.InAlarmNotifierScope(parent), Is.False);
        server.AddressSpace.AddReference(parent, UaNodeIds.HasEventSource, source);
        Assert.That(alarm.InAlarmNotifierScope(parent), Is.True);
        var replacement = Create(server, "replacement-alarm", source);
        Assert.That(replacement.InAlarmNotifierScope(UaNodeIds.Server), Is.True);
        Assert.That(replacement.InAlarmNotifierScope(parent), Is.True);
    }

    /// <summary>移除后仍由宿主持有的告警不能保留已经退出中央缓存的局部通知图。</summary>
    [Test]
    [NonParallelizable]
    public async Task RemovedConditionReleasesItsNotifierGraph()
    {
        await using var server = new UaServer();
        var source = new UaNodeId("retired-source", 1);
        var parent = new UaNodeId("retired-parent", 1);
        server.AddressSpace.ApplyUpdate(new(new[] {
            new UaNode(source, NodeClass.Object, new(1, "Source"), default),
            new UaNode(parent, NodeClass.Object, new(1, "Parent"), default) },
            addedReferences: new[] { new UaModelReference(parent, UaNodeIds.HasEventSource, source) }));
        var alarm = Create(server, "retired-alarm", source);
        var graph = ObserveNotifierGraph(server, alarm, source, parent);
        Assert.That(server.Conditions.Remove(alarm.NodeId), Is.True);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(graph.IsAlive, Is.False);
        Assert.That(alarm.InAlarmNotifierScope(parent), Is.False);
        GC.KeepAlive(alarm);
        GC.KeepAlive(server);
    }

    /// <summary>独立栈帧只交付弱引用，测试自身不会保持已缓存的集合。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ObserveNotifierGraph(UaServer server, UaCondition alarm, UaNodeId source, UaNodeId parent)
    {
        Assert.That(alarm.InAlarmNotifierScope(parent), Is.True);
        return new WeakReference(server.AddressSpace.EventNotifiers(source));
    }

    /// <summary>每个用例创建真实告警，保持标准条件目录和来源校验。</summary>
    private static UaCondition Create(UaServer server, string name, UaNodeId source)
        => server.Conditions.Create(new UaConditionOptions { NodeId = new(name, 1), Name = name, SourceNode = source });
}
