using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TCP验证父状态准入、不可单删属性、程序会话诊断和整组自动退场后的最终事件。</summary>
public sealed class OwnedProgramProtocolTests
{
    /// <summary>本地订阅关联身份与标准节点、状态及方法身份分别定义。</summary>
    private const uint EventHandle = 181;

    /// <summary>父方法激活专用子程序，源生成控制保持真实会话，单删拒绝或自动退场后仍能重传原最终事件。</summary>
    [TestCase(false, TestName = "OwnedProgramTcp_ParentAdmissionAndDeleteRefusal")]
    [TestCase(true, TestName = "OwnedProgramTcp_AutoDeleteGroupRetainsFinalEvent")]
    public async Task ParentOwnedProgramsPreserveTheirProtocolAndCompletedRemovalEvents(bool automatic)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var model = new OwnedProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("owned-tcp-defaults", 1),
            Name = "Defaults",
            AutoDelete = automatic,
            TransitionHandler = ProgramTestModel.Results
        });
        var root = model.Create(); root.Activate(); var program = model.Get(root);
        var stateField = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "CurrentState"), new UaQualifiedName(0, "Id"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var controls = new UaProgramClient(client);
        var inactive = await Assert.ThrowsAsync<UaException>(async () => await controls.StartAsync(program.NodeId, cancellationToken: timeout.Token));
        Assert.That(inactive!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        Assert.That(program.Current.Active, Is.False); var failedTime = program.Diagnostic.LastMethodCallTime;
        var entered = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = root.NodeId, MethodId = model.Outer.MethodId } }
        }, timeout.Token);
        Assert.That(entered.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(entered.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That(program.Diagnostic.LastMethodCallTime, Is.EqualTo(failedTime));
        Assert.That((await Read(client, stateField.NodeId, UaAttributeIds.Value, timeout.Token)).Value?.Value, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        Assert.That(subscription.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var filter = new EventFilter
        {
            WhereClause = new ContentFilter
            {
                Elements = new[] {
            new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] {
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.ProgramTransitionEventType) }) } } }
            },
            SelectClauses = new[] { Field(UaNodeIds.BaseEventType, "SourceNode"), Field(UaNodeIds.TransitionEventType, "Transition", "Id"),
                Field(UaNodeIds.BaseEventType, "EventId") }
        };
        var monitor = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = EventHandle, QueueSize = 16,
                    DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) } } }
        }, timeout.Token);
        Assert.That(monitor.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(monitor.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        await controls.StartAsync(program.NodeId, cancellationToken: timeout.Token);
        var started = await PublishEvents(client, timeout.Token);
        Assert.That(started.Events, Has.Length.EqualTo(1));
        await controls.HaltAsync(program.NodeId, cancellationToken: timeout.Token);
        if (automatic)
        {
            Assert.That((await Read(client, root.NodeId, UaAttributeIds.NodeClass, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
            Assert.That((await Read(client, program.NodeId, UaAttributeIds.NodeClass, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
            Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(server.Programs.Count, Is.Zero); Assert.That(model.InstanceCount(), Is.Zero);
        }
        else
        {
            var diagnosticId = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "ProgramDiagnostic")).NodeId;
            var diagnosticValue = await Read(client, diagnosticId, UaAttributeIds.Value, timeout.Token);
            Assert.That(diagnosticValue.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var diagnostic = (ProgramDiagnostic2DataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)diagnosticValue.Value!.Value.Value!)!;
            Assert.That(diagnostic.LastMethodCall, Is.EqualTo("Halt")); Assert.That(diagnostic.LastMethodSessionId.IsNull, Is.False);
            Assert.That(diagnostic.LastMethodSessionId, Is.Not.EqualTo(client.AuthenticationToken));
            var output = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "FinalResultData"), ProgramTestModel.ResultName);
            Assert.That((await Read(client, output.NodeId, UaAttributeIds.Value, timeout.Token)).Value?.GetUInt32(), Is.EqualTo(73));
            var deletable = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "Deletable"));
            Assert.That((await Read(client, deletable.NodeId, UaAttributeIds.Value, timeout.Token)).Value?.GetBoolean(), Is.False);
            var deleted = await client.DeleteNodesAsync(new DeleteNodesRequest
            {
                NodesToDelete = new[] {
                new DeleteNodesItem { NodeId = program.NodeId, DeleteTargetReferences = true } }
            }, timeout.Token);
            Assert.That(deleted.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.BadNoDeleteRights }));
            Assert.That(root.Current.Active, Is.True); Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeHalted));
        }
        var finished = await PublishEvents(client, timeout.Token);
        Assert.That(finished.Events, Has.Length.EqualTo(1));
        var events = started.Events.Concat(finished.Events).ToArray();
        Assert.That(events.All(item => item.ClientHandle == EventHandle && item.EventFields![0].Value is UaNodeId id && id == program.NodeId), Is.True);
        Assert.That(events.Select(item => item.EventFields![1].Value), Is.EqualTo(new[] {
            UaNodeIds.ProgramStateMachineTypeReadyToRunning, UaNodeIds.ProgramStateMachineTypeRunningToHalted }));
        var final = events[^1].EventFields![2].Value; Assert.That((byte[])final!, Is.Not.Empty);
        var replay = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = finished.Sequence
        }, timeout.Token);
        Assert.That(replay.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var replayed = replay.NotificationMessage.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value)).OfType<EventNotificationList>()
            .SelectMany(item => item.Events!).Last();
        Assert.That(replayed.EventFields![2].Value, Is.EqualTo(final));
        if (!automatic)
        {
            await controls.ResetAsync(program.NodeId, cancellationToken: timeout.Token);
            await controls.StartAsync(program.NodeId, cancellationToken: timeout.Token);
            Assert.That(program.RecycleCount, Is.EqualTo(1)); Assert.That(root.Current.StateId, Is.EqualTo(model.Outer.ReadyId));
        }
    }

    /// <summary>开始事件在来源存活期间消费，最终事件在退场后消费；普通事件不冒充已完成删除权限快照。</summary>
    private static async Task<(uint Sequence, EventFieldList[] Events)> PublishEvents(UaClient client, CancellationToken token)
    {
        while (true)
        {
            var published = await client.PublishAsync(new PublishRequest(), token);
            Assert.That(published.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            var batch = (published.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                .Select(value => UaMessageEncoding.DecodeExtension(value)).OfType<EventNotificationList>().SelectMany(item => item.Events!).ToArray();
            if (batch.Length != 0) return (published.NotificationMessage.SequenceNumber, batch);
        }
    }

    /// <summary>真实Read服务同时校验服务状态及单项数量，逐节点品质保留给业务断言。</summary>
    private static async Task<UaDataValue> Read(UaClient client, UaNodeId id, uint attribute, CancellationToken token)
    {
        var response = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = attribute } } }, token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(response.Results, Has.Length.EqualTo(1));
        return response.Results![0];
    }

    /// <summary>标准事件字段使用真实类型及限定路径，避免把模型通知计为程序转换。</summary>
    private static SimpleAttributeOperand Field(UaNodeId type, params string[] path) => new()
    {
        TypeDefinitionId = type,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
}
