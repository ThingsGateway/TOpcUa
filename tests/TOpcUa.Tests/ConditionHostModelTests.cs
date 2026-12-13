using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证宿主条件模型的显式例外及默认准入，避免混淆父节点、事件来源和输入变量。</summary>
public sealed class ConditionHostModelTests
{
    /// <summary>默认创建仍拒绝抽象类型、零严重度和不存在的父节点，失败不占条件容量。</summary>
    [Test]
    public async Task DefaultValidationRemainsStrictAndFailedCreationIsAtomic()
    {
        await using var server = new UaServer();
        var options = new UaConditionOptions { NodeId = new("host-validation", 1), Name = "host-validation" };
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options with { EventType = UaNodeIds.ConditionType }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.Throws<ArgumentException>(() => server.Conditions.Create(options with { Severity = 0 }));
        Assert.Throws<ArgumentException>(() => server.Conditions.Create(options with { SupportsConfirmation = false, RequiresConfirmation = true }));
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options with { SourceNode = options.NodeId }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadParentNodeIdInvalid));
        Assert.That(server.Conditions.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        Assert.Throws<ArgumentOutOfRangeException>(() => new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "source", DateTime.UtcNow, default, 0));
    }

    /// <summary>明确配置的自来源和零严重度完整保留，恢复及旧身份仍由原生状态机管理。</summary>
    [Test]
    public async Task HostModelSeparatesRelationshipsAndPreservesEventIdentity()
    {
        await using var server = new UaServer();
        var parent = new UaNodeId("host-device", 1);
        var input = new UaNodeId("host-input", 1);
        var id = new UaNodeId("host-alarm", 1);
        server.AddressSpace.AddNode(new(parent, NodeClass.Object, new(1, "device"), new("device"),
            typeDefinition: UaNodeIds.FolderType, eventNotifier: EventNotifierType.SubscribeToEvents));
        server.AddressSpace.AddNode(new(input, NodeClass.Variable, new(1, "input"), new("input"),
            UaNodeIds.Int32, new(UaVariant.FromInt32(1)), typeDefinition: UaNodeIds.BaseDataVariableType));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, parent);
        var condition = server.Conditions.Create(new()
        {
            NodeId = id,
            Name = "host",
            EventType = UaNodeIds.AlarmConditionType,
            SourceNode = id,
            ParentNode = parent,
            ConditionSourceNode = input,
            InputNode = input,
            AllowZeroSeverity = true,
            Severity = 0,
            SupportsConfirmation = false
        });
        server.AddressSpace.AddReference(parent, UaNodeIds.HasEventSource, id);
        var now = DateTime.UtcNow;
        var update = new UaConditionUpdate
        {
            Active = true,
            Acked = false,
            Retain = true,
            Severity = 0,
            Time = now.AddMinutes(-1),
            ReceiveTime = now,
            SourceName = "device.input",
            Message = new("alarm", "zh-CN")
        };
        var active = condition.ImportState(update);
        Assert.That(active.Event.EventType, Is.EqualTo(UaNodeIds.AlarmConditionType));
        Assert.That(active.Event.SourceNode, Is.EqualTo(id));
        Assert.That(active.Severity, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True);
        Assert.That(node!.TypeDefinition, Is.EqualTo(UaNodeIds.AlarmConditionType));
        var children = server.AddressSpace.Browse(new()
        {
            NodeId = id,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HierarchicalReferences,
            IncludeSubtypes = true
        });
        Assert.That(children.Any(static item => item.BrowseName.Name is "ConfirmedState" or "Confirm"), Is.False);
        var parents = server.AddressSpace.Browse(new()
        {
            NodeId = id,
            BrowseDirection = BrowseDirection.Inverse,
            ReferenceTypeId = UaNodeIds.HasComponent
        });
        Assert.That(parents.Select(static item => item.NodeId.NodeId), Is.EqualTo(new[] { parent }));
        var related = server.AddressSpace.Browse(new()
        {
            NodeId = input,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasCondition
        });
        Assert.That(related.Select(static item => item.NodeId.NodeId), Is.EqualTo(new[] { id }));
        var completed = condition.ImportState(update with { Active = false, Acked = true, Retain = false }, active.EventId.Span);
        Assert.That(completed.Retain, Is.False);
        Assert.That(condition.GetSnapshot(active.EventId.Span).Acked, Is.True);
        var next = condition.ImportState(update with { Time = now });
        Assert.That(next.EventId.ToArray(), Is.Not.EqualTo(active.EventId.ToArray()));
        Assert.That(Assert.Throws<UaException>(() => condition.GetSnapshot(active.EventId.Span))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEventIdUnknown));
    }
}
