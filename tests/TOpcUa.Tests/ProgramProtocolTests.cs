using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实Foundation TCP验证标准程序Call、会话诊断、事件和DeleteNodes生命周期。</summary>
public sealed class ProgramProtocolTests
{
    /// <summary>Create入口和控制方法的诊断必须等于线上真实SessionId，不能误用AuthenticationToken或伪造本地创建来源。</summary>
    [Test]
    public async Task RealSessionIdentityAndClientNameReachCreationAndMethodDiagnostics()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server, creatable: true, defaults: new UaProgramOptions
        {
            NodeId = new("defaults", 1),
            Name = "Defaults",
            TransitionHandler = ProgramTestModel.Results
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token);
        await Request(peer, new CloseSessionRequest(), timeout.Token);
        var created = (CreateSessionResponse)await Request(peer, new CreateSessionRequest
        {
            RequestedSessionTimeout = 60000,
            ClientDescription = new ApplicationDescription
            {
                ApplicationUri = "urn:program-tests",
                ApplicationName = new("Program diagnostic client"),
                ApplicationType = ApplicationType.Client
            }
        }, timeout.Token);
        peer.AuthenticationToken = created.AuthenticationToken;
        Assert.That(created.SessionId, Is.Not.EqualTo(created.AuthenticationToken));
        await Request(peer, new ActivateSessionRequest { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }) }, timeout.Token);
        var createMethod = ProgramTestModel.Resolve(server, type, new UaQualifiedName(0, "Create"));
        var programId = new UaNodeId("tcp-created-program", 1);
        var response = (CallResponse)await Request(peer, new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = type,
            MethodId = createMethod.NodeId, InputArguments = new[] { new UaVariant(UaBuiltInType.NodeId, programId), new UaVariant(UaBuiltInType.String, "Created") } } }
        }, timeout.Token);
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results!.Single().OutputArguments!.Single().Value, Is.EqualTo(programId));
        var diagnosticNode = ProgramTestModel.Resolve(server, programId, new UaQualifiedName(0, "ProgramDiagnostic"));
        var diagnostic = (ProgramDiagnostic2DataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)diagnosticNode.Read(UaAttributeIds.Value).Value!.Value.Value!)!;
        Assert.That(diagnostic.CreateSessionId, Is.EqualTo(created.SessionId));
        Assert.That(diagnostic.CreateClientName, Is.EqualTo("Program diagnostic client"));
        var called = (CallResponse)await Request(peer, new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = programId,
            MethodId = UaNodeIds.ProgramStateMachineTypeStart } }
        }, timeout.Token);
        Assert.That(called.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var read = (ReadResponse)await Request(peer, new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = diagnosticNode.NodeId,
            AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var actual = (ProgramDiagnostic2DataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)read.Results!.Single().Value!.Value.Value!)!;
        Assert.That(actual.LastMethodSessionId, Is.EqualTo(created.SessionId));
        Assert.That(actual.LastMethodCall, Is.EqualTo("Start"));
        Assert.That(actual.LastMethodReturnStatus, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(actual.LastMethodCallTime, Is.EqualTo(actual.LastTransitionTime));
    }

    /// <summary>具体转换和审计事件携带真实来源、结果、控制原因与旧新状态，失败控制也记录独立审计。</summary>
    [TestCase(false, TestName = "ProgramTcp_EventsWithoutAuditing")]
    [TestCase(true, TestName = "ProgramTcp_EventsWithAuditing")]
    public async Task ClientControlsPublishTransitionResultsAndAccurateAudits(bool auditing)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer { Auditing = auditing };
        var type = ProgramTestModel.Define(server);
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("tcp-program", 1),
            Name = "TCP Program",
            TypeDefinition = type,
            TransitionHandler = ProgramTestModel.Results
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.BaseEventType, "SourceNode"),
            Field(UaNodeIds.ProgramTransitionEventType, "IntermediateResult"), Field(UaNodeIds.TransitionEventType, "Transition", "Number"),
            Field(UaNodeIds.AuditUpdateStateEventType, "OldStateId"), Field(UaNodeIds.AuditUpdateStateEventType, "NewStateId"),
            Field(UaNodeIds.AuditProgramTransitionEventType, "TransitionNumber"), Field(UaNodeIds.AuditEventType, "Status"),
            Field(UaNodeIds.BaseEventType, "SourceName"), Field(UaNodeIds.AuditUpdateMethodEventType, "StatusCodeId") }
        };
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server,
                AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters {
                    ClientHandle = 27, QueueSize = 32, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) } } }
        }, timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var controls = new UaProgramClient(client);
        await controls.StartAsync(program.NodeId, cancellationToken: timeout.Token);
        var refused = await Assert.ThrowsAsync<UaException>(async () => await controls.StartAsync(program.NodeId, cancellationToken: timeout.Token));
        Assert.That(refused!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        await controls.HaltAsync(program.NodeId, cancellationToken: timeout.Token);
        Assert.That(program.Diagnostic.LastMethodSessionId.IsNull, Is.False);
        Assert.That(program.Diagnostic.LastMethodSessionId, Is.Not.EqualTo(client.AuthenticationToken));
        var expected = auditing ? 5 : 2; var events = new List<EventFieldList>();
        do
        {
            var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
            foreach (var extension in published.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList list) events.AddRange(list.Events!);
        } while (events.Count < expected);
        Assert.That(events, Has.Count.EqualTo(expected));
        Assert.That(events.Select(item => item.ClientHandle), Is.All.EqualTo(27));
        var transitions = events.Where(item => server.AddressSpace.IsSubtypeOf((UaNodeId)item.EventFields![0].Value!, UaNodeIds.ProgramTransitionEventType)).ToArray();
        Assert.That(transitions, Has.Length.EqualTo(2));
        Assert.That(transitions.Select(item => item.EventFields![1].Value), Is.All.EqualTo(program.NodeId));
        Assert.That(transitions.Select(item => item.EventFields![2].GetUInt32()), Is.EqualTo(new uint[] { 37, 37 }));
        Assert.That(transitions.Select(item => item.EventFields![3].GetUInt32()), Is.EqualTo(new uint[] { 2, 3 }));
        if (!auditing) return;
        var audits = events.Except(transitions).ToArray();
        Assert.That(audits.Select(item => item.EventFields![7].GetBoolean()), Is.EqualTo(new[] { true, false, true }));
        Assert.That(audits.Select(item => item.EventFields![6].GetUInt32()), Is.EqualTo(new uint[] { 2, 0, 3 }));
        Assert.That(audits.Select(item => item.EventFields![8].Value), Is.EqualTo(new[] { "Method/Start", "Method/Start", "Method/Halt" }));
        Assert.That(audits[0].EventFields![4].Value, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That(audits[0].EventFields![5].Value, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning));
        Assert.That(audits[1].EventFields![9].GetStatusCode(), Is.EqualTo(UaStatusCodes.BadNotExecutable));
    }

    /// <summary>客户端删除需要Deletable与Halted，内部字段不能单删；自动删除仍保留已排队的最终事件和成功Call。</summary>
    [Test]
    public async Task ClientDeletionAndAutoDeleteRespectLifecycleAndDeliverTheFinalEvent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var program = server.Programs.Create(new UaProgramOptions { NodeId = new("tcp-delete", 1), Name = "Delete" });
        var protectedProgram = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("tcp-protected", 1),
            Name = "Protected",
            Deletable = false,
            InitialState = UaNodeIds.ProgramStateMachineTypeHalted
        });
        var automatic = server.Programs.Create(new UaProgramOptions { NodeId = new("tcp-automatic", 1), Name = "Automatic", AutoDelete = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var inside = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "RecycleCount"));
        var denied = await client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[] { new DeleteNodesItem { NodeId = program.NodeId },
            new DeleteNodesItem { NodeId = protectedProgram.NodeId }, new DeleteNodesItem { NodeId = inside.NodeId } }
        }, timeout.Token);
        Assert.That(denied.Results, Is.EqualTo(new[] { UaStatusCodes.BadInvalidState, UaStatusCodes.BadNoDeleteRights, UaStatusCodes.BadNoDeleteRights }));
        var controls = new UaProgramClient(client); await controls.HaltAsync(program.NodeId, cancellationToken: timeout.Token);
        var deleted = await client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[] { new DeleteNodesItem { NodeId = program.NodeId,
            DeleteTargetReferences = true } }
        }, timeout.Token);
        Assert.That(deleted.Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.AddressSpace.TryGetNode(inside.NodeId, out _), Is.False);
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var monitor = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            ItemsToCreate = new[] {
            new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { QueueSize = 16, ClientHandle = 31, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = new[] { Field(UaNodeIds.BaseEventType, "SourceNode"),
                        Field(UaNodeIds.TransitionEventType, "Transition", "Number") } }) } } }
        }, timeout.Token);
        Assert.That(monitor.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        await controls.HaltAsync(automatic.NodeId, cancellationToken: timeout.Token);
        Assert.That(server.AddressSpace.TryGetNode(automatic.NodeId, out _), Is.False);
        var published = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var events = published.NotificationMessage.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value))
            .OfType<EventNotificationList>().SelectMany(item => item.Events!).Where(item => item.EventFields![0].Value is UaNodeId id && id == automatic.NodeId).ToArray();
        Assert.That(events, Has.Length.EqualTo(1));
        Assert.That(events.Single().EventFields![1].GetUInt32(), Is.EqualTo(9u));
    }

    /// <summary>原始对端保留请求关联并返回实际响应，测试可独立观察CreateSession的SessionId。</summary>
    private static async Task<IUaServiceResponse> Request(UaTcpTestPeer peer, IUaServiceRequest request, CancellationToken cancellationToken)
    {
        var id = await peer.SendAsync(request, 99, cancellationToken);
        var response = await peer.ReadResponseAsync(cancellationToken);
        Assert.That(response.RequestId, Is.EqualTo(id));
        Assert.That(response.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        return response.Response;
    }

    /// <summary>事件选择按标准声明的真实字段类型和完整限定路径验证。</summary>
    private static SimpleAttributeOperand Field(UaNodeId type, params string[] names) => new()
    {
        TypeDefinitionId = type,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = names.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
}
