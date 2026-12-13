using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TCP验证内嵌程序创建来源、独立控制、客户端局部删除与自动删除最终事件的完整协议合同。</summary>
public sealed class ComponentProgramProtocolTests
{
    /// <summary>订阅句柄属于测试客户端，使用具名常量区分标准协议身份与本地业务关联。</summary>
    private const uint EventHandle = 173;

    /// <summary>类型Create产生的整组程序保留真实创建SessionId，后续另一会话只更新被调用组件的控制诊断。</summary>
    [Test]
    public async Task CreatingAnOwnershipGroupPreservesEachProgramOriginAndIndependentMethodSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var model = new ComponentProgramTestModel(server);
        var containerType = server.Programs.DefineType(new UaProgramTypeOptions
        {
            NodeId = new("tcp-component-container-type", 1),
            Name = "Container",
            Creatable = true,
            InstanceDefaults = new UaProgramOptions
            {
                NodeId = new("unused-tcp-container", 1),
                Name = "Unused",
                MethodHandler = static context => context.InputArguments.IsEmpty ? new() : StateMachineMemberTestModel.Sum(context)
            }
        });
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] {
            new UaModelReference(containerType, UaNodeIds.HasComponent, StateMachineMemberTestModel.Id("First")),
            new(containerType, UaNodeIds.HasComponent, StateMachineMemberTestModel.Id("Second")) }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer(); await peer.ConnectAsync(endpoint, timeout.Token);
        await Request(peer, new CloseSessionRequest(), timeout.Token);
        var creator = await OpenSession(peer, "Program component creator", timeout.Token);
        var createMethod = ProgramTestModel.Resolve(server, containerType, new UaQualifiedName(0, "Create"));
        var id = new UaNodeId("tcp-created-component-container", 1);
        var created = (CallResponse)await Request(peer, new CallRequest
        {
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = containerType, MethodId = createMethod.NodeId, InputArguments = new[] {
                new UaVariant(UaBuiltInType.NodeId, id), new(UaBuiltInType.String, "Container") } } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.Results!.Single().OutputArguments!.Single().Value, Is.EqualTo(id));
        var container = server.Programs.Get(id);
        var first = server.Programs.Get(container.GetComponentMachine(StateMachineMemberTestModel.First, ComponentMachineTests.ControllerName).NodeId);
        var second = server.Programs.Get(container.GetComponentMachine(StateMachineMemberTestModel.Second, ComponentMachineTests.ControllerName).NodeId);
        foreach (var program in new[] { container, first, second })
        {
            Assert.That(program.Diagnostic.CreateSessionId, Is.EqualTo(creator.SessionId));
            Assert.That(program.Diagnostic.CreateClientName, Is.EqualTo("Program component creator"));
        }
        await Request(peer, new CloseSessionRequest(), timeout.Token);
        var controller = await OpenSession(peer, "Program component controller", timeout.Token);
        Assert.That(controller.SessionId, Is.Not.EqualTo(creator.SessionId));
        var called = (CallResponse)await Request(peer, new CallRequest
        {
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = first.NodeId, MethodId = UaNodeIds.ProgramStateMachineTypeStart } }
        }, timeout.Token);
        Assert.That(called.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var diagnosticNode = ProgramTestModel.Resolve(server, first.NodeId, new UaQualifiedName(0, "ProgramDiagnostic"));
        var read = (ReadResponse)await Request(peer, new ReadRequest
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = diagnosticNode.NodeId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var diagnostic = (ProgramDiagnostic2DataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)read.Results!.Single().Value!.Value.Value!)!;
        Assert.That(diagnostic.CreateSessionId, Is.EqualTo(creator.SessionId));
        Assert.That(diagnostic.LastMethodSessionId, Is.EqualTo(controller.SessionId));
        Assert.That(diagnostic.LastMethodSessionId, Is.Not.EqualTo(controller.AuthenticationToken));
        Assert.That(diagnostic.LastMethodCall, Is.EqualTo("Start"));
        Assert.That(container.Diagnostic.LastMethodCall, Is.Null.Or.Empty); Assert.That(second.Diagnostic.LastMethodCall, Is.Null.Or.Empty);
        Assert.That(container.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That(second.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
    }

    /// <summary>DeleteNodes仅删除允许停止的组件，AutoDelete保留最终事件及精确重传，随后兄弟和容器均能继续业务。</summary>
    [TestCase("client", TestName = "ComponentProgramTcp_ClientDeletePreservesContainer")]
    [TestCase("protected", TestName = "ComponentProgramTcp_ProtectedDeleteAndHostRecovery")]
    [TestCase("automatic", TestName = "ComponentProgramTcp_AutoDeleteRetainsFinalEvent")]
    public async Task TcpComponentDeletionPreservesTheContainerAndFinalNotification(string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var model = new ComponentProgramTestModel(server, new UaProgramOptions
        {
            NodeId = new("unused-tcp-deletion", 1),
            Name = "Deletion",
            AutoDelete = mode == "automatic",
            Deletable = mode != "protected",
            TransitionHandler = ProgramTestModel.Results
        });
        var root = model.Create(); var first = model.Get(root); var second = model.Get(root, true);
        var oldField = ProgramTestModel.Resolve(server, first.NodeId, new UaQualifiedName(0, "RecycleCount"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var denied = await client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[] {
            new DeleteNodesItem { NodeId = first.NodeId }, new DeleteNodesItem { NodeId = oldField.NodeId } }
        }, timeout.Token);
        Assert.That(denied.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(denied.Results, Is.EqualTo(new[] { mode == "protected" ? UaStatusCodes.BadNoDeleteRights : UaStatusCodes.BadInvalidState,
            UaStatusCodes.BadNoDeleteRights }));
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        Assert.That(subscription.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var monitor = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server,
                AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = EventHandle, QueueSize = 16, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { WhereClause = new ContentFilter { Elements = new[] {
                        new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] {
                            UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.ProgramTransitionEventType) }) } } } },
                        SelectClauses = new[] { Field(UaNodeIds.BaseEventType, "SourceNode"),
                        Field(UaNodeIds.TransitionEventType, "Transition", "Id"), Field(UaNodeIds.BaseEventType, "EventId") } }) } } }
        }, timeout.Token);
        Assert.That(monitor.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(monitor.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var controls = new UaProgramClient(client); await controls.HaltAsync(first.NodeId, cancellationToken: timeout.Token);
        PublishResponse published;
        EventFieldList[] events;
        do
        {
            published = await client.PublishAsync(new PublishRequest(), timeout.Token);
            Assert.That(published.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            events = (published.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                .Select(value => UaMessageEncoding.DecodeExtension(value)).OfType<EventNotificationList>()
                .SelectMany(value => value.Events!).ToArray();
        } while (events.Length == 0);
        Assert.That(events, Has.Length.EqualTo(1)); Assert.That(events[0].ClientHandle, Is.EqualTo(EventHandle));
        Assert.That(events[0].EventFields![0].Value, Is.EqualTo(first.NodeId));
        Assert.That(events[0].EventFields![1].Value, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReadyToHalted));
        Assert.That((byte[])events[0].EventFields![2].Value!, Is.Not.Empty);
        var replay = await client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var replayed = replay.NotificationMessage.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value))
            .OfType<EventNotificationList>().Single().Events!.Single();
        Assert.That(replayed.EventFields![2].Value, Is.EqualTo(events[0].EventFields![2].Value));
        if (mode != "automatic")
        {
            var deleted = await client.DeleteNodesAsync(new DeleteNodesRequest
            {
                NodesToDelete = new[] {
                new DeleteNodesItem { NodeId = first.NodeId, DeleteTargetReferences = true } }
            }, timeout.Token);
            Assert.That(deleted.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(deleted.Results!.Single(), Is.EqualTo(mode == "protected" ? UaStatusCodes.BadNoDeleteRights : UaStatusCodes.Good));
            if (mode == "protected") first.Remove();
        }
        Assert.That(server.AddressSpace.TryGetNode(first.NodeId, out _), Is.False);
        Assert.That(server.Programs.Count, Is.EqualTo(1)); Assert.That(server.StateMachines.Count, Is.EqualTo(2));
        await controls.StartAsync(second.NodeId, cancellationToken: timeout.Token);
        Assert.That(second.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning));
        Assert.That(root.Current.Active, Is.False);
        root.Activate(); root.Transition(model.Outer.Machine.StartId);
        Assert.That(root.Current.StateId, Is.EqualTo(model.Outer.Machine.ReadyId));
    }

    /// <summary>显式协议会话提供可逐字核对的SessionId和客户端名，认证Token不得冒充诊断身份。</summary>
    private static async Task<CreateSessionResponse> OpenSession(UaTcpTestPeer peer, string name, CancellationToken token)
    {
        var created = (CreateSessionResponse)await Request(peer, new CreateSessionRequest
        {
            RequestedSessionTimeout = 60000,
            ClientDescription = new ApplicationDescription
            {
                ApplicationUri = "urn:component-program-tests",
                ApplicationName = new(name),
                ApplicationType = ApplicationType.Client
            }
        }, token);
        peer.AuthenticationToken = created.AuthenticationToken;
        Assert.That(created.SessionId, Is.Not.EqualTo(created.AuthenticationToken));
        await Request(peer, new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(
            new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, token);
        return created;
    }

    /// <summary>每个请求保留真实服务结果检查，消息关联和编解码由既有Foundation测试对端执行。</summary>
    private static async Task<IUaServiceResponse> Request(UaTcpTestPeer peer, IUaServiceRequest request, CancellationToken token)
    {
        var id = await peer.SendAsync(request, 99, token); var response = await peer.ReadResponseAsync(token);
        Assert.That(response.RequestId, Is.EqualTo(id)); Assert.That(response.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        return response.Response;
    }

    /// <summary>事件字段以标准类型和限定路径选择，保持对真实程序来源、转换身份与EventId的独立校验。</summary>
    private static SimpleAttributeOperand Field(UaNodeId type, params string[] path) => new()
    {
        TypeDefinitionId = type,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
}
