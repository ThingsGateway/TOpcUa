using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>独立宿主定义设备有限状态图，真实客户端写入实例联锁并通过标准Call驱动转换。</summary>
internal static class SampleStateMachines
{
    /// <summary>业务模型的类型、事件、状态、转换及方法身份与标准身份分别拥有名称。</summary>
    internal static readonly UaNodeId TypeId = new("MotorStateType", 1), EventId = new("MotorTransitionEvent", 1),
        StoppedId = new("MotorState/Stopped", 1), RunningId = new("MotorState/Running", 1),
        StartId = new("MotorState/Start", 1), MethodId = new("MotorState/StartMethod", 1),
        InterlockId = new("MotorState/Interlock", 1), GuardId = new("MotorState/Guard", 1);
    /// <summary>真实业务编号仅在模型属性中声明，状态转换不按数组索引推算编号。</summary>
    private const uint StoppedNumber = 10, RunningNumber = 20, StartNumber = 31;

    /// <summary>完整图与实例安装后启动TCP，标准字段读回与停用品质均经客户端检查。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:state-machines");
        Install(server);
        var machine = server.StateMachines.Create(new UaStateMachineOptions
        {
            NodeId = new("Motor", 1),
            Name = "Motor",
            TypeDefinition = TypeId,
            EventType = EventId
        });
        machine.Activate();
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var inputId = await ResolveAsync(client, machine.NodeId, new[] { new UaQualifiedName(1, "Interlock") }, cancellationToken);
        var before = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = machine.NodeId, MethodId = MethodId } }
        }, cancellationToken);
        if (before.Results!.Single().StatusCode != UaStatusCodes.BadInvalidState)
            throw new InvalidOperationException("A false interlock permitted the motor transition.");
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = inputId,
            AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromBoolean(true)) } }
        }, cancellationToken);
        if (write.Results!.Single() != UaStatusCodes.Good) throw new InvalidOperationException("The instance interlock write failed.");
        var call = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = machine.NodeId, MethodId = MethodId } }
        }, cancellationToken);
        if (call.Results!.Single().StatusCode != UaStatusCodes.Good) throw new InvalidOperationException("The valid motor transition failed.");
        var currentId = await ResolveAsync(client, machine.NodeId, new[] { new UaQualifiedName(0, "CurrentState"), new UaQualifiedName(0, "Id") }, cancellationToken);
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = currentId,
            AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (read.Results!.Single() is not { StatusCode: UaStatusCodes.Good, Value: { Value: UaNodeId state } } || state != RunningId)
            throw new InvalidOperationException("The standard CurrentState identity did not round trip.");
        machine.Deactivate();
        var inactive = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = currentId,
            AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (inactive.Results!.Single().StatusCode != UaStatusCodes.BadStateNotActive)
            throw new InvalidOperationException("The inactive state did not expose BadStateNotActive.");
        Console.WriteLine("PASS: finite state machine, instance expression guard, type method, TCP canonical identity and inactive quality.");
    }

    /// <summary>人工定义业务语义，标准身份、ContentFilter编解码和实例字段由源生成目录提供。</summary>
    internal static void Install(UaServer server)
    {
        var nodes = new List<UaNode> {
            new(TypeId, NodeClass.ObjectType, new(1, "MotorStateType"), new("MotorStateType")),
            new(EventId, NodeClass.ObjectType, new(1, "MotorTransitionEvent"), new("MotorTransitionEvent")),
            new(StoppedId, NodeClass.Object, new(1, "Stopped"), new("Stopped"), typeDefinition: UaNodeIds.InitialStateType),
            new(RunningId, NodeClass.Object, new(1, "Running"), new("Running"), typeDefinition: UaNodeIds.StateType),
            new(StartId, NodeClass.Object, new(1, "StoppedToRunning"), new("Stopped to running"), typeDefinition: UaNodeIds.TransitionType),
            new(MethodId, NodeClass.Method, new(1, "Start"), new("Start")),
            new(InterlockId, NodeClass.Variable, new(1, "Interlock"), new("Interlock"), UaNodeIds.Boolean,
                new UaDataValue(UaVariant.FromBoolean(false)), writable: true, typeDefinition: UaNodeIds.BaseDataVariableType),
            new(GuardId, NodeClass.Variable, new(1, "InterlockGuard"), new("Interlock guard"), UaNodeIds.LocalizedText,
                new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Interlock must be true"))),
                typeDefinition: UaNodeIds.ExpressionGuardVariableType) };
        var references = new List<UaModelReference> {
            new(UaNodeIds.FiniteStateMachineType, UaNodeIds.HasSubtype, TypeId), new(UaNodeIds.TransitionEventType, UaNodeIds.HasSubtype, EventId),
            new(TypeId, UaNodeIds.GeneratesEvent, EventId), new(TypeId, UaNodeIds.HasComponent, StoppedId),
            new(TypeId, UaNodeIds.HasComponent, RunningId), new(TypeId, UaNodeIds.HasComponent, StartId),
            new(TypeId, UaNodeIds.HasComponent, MethodId), new(TypeId, UaNodeIds.HasComponent, InterlockId),
            new(StartId, UaNodeIds.FromState, StoppedId), new(StartId, UaNodeIds.ToState, RunningId), new(StartId, UaNodeIds.HasCause, MethodId),
            new(StartId, UaNodeIds.HasEffect, EventId), new(StartId, UaNodeIds.HasGuard, GuardId) };
        Number(nodes, references, StoppedId, "StateNumber", StoppedNumber);
        Number(nodes, references, RunningId, "StateNumber", RunningNumber);
        Number(nodes, references, StartId, "TransitionNumber", StartNumber);
        var expression = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.Equals,
            FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = TypeId,
                AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(1, "Interlock") } }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(true) }) } } }
        };
        var expressionId = new UaNodeId("MotorState/Guard/Expression", 1);
        nodes.Add(new(expressionId, NodeClass.Variable, new(0, "Expression"), new("Expression"), UaNodeIds.ContentFilter,
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(expression))), typeDefinition: UaNodeIds.PropertyType));
        references.Add(new(GuardId, UaNodeIds.HasProperty, expressionId));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
    }

    /// <summary>标准编号属性是真实UInt32变量，业务身份由其所属节点派生。</summary>
    private static void Number(List<UaNode> nodes, List<UaModelReference> references, UaNodeId owner, string name, uint value)
    {
        var id = new UaNodeId(owner + "/" + name, 1);
        nodes.Add(new(id, NodeClass.Variable, new(0, name), new(name), UaNodeIds.UInt32,
            new UaDataValue(UaVariant.FromUInt32(value)), typeDefinition: UaNodeIds.PropertyType));
        references.Add(new(owner, UaNodeIds.HasProperty, id));
    }

    /// <summary>客户端使用标准Translate按完整限定路径定位，不依赖实例字段的内部字符串身份。</summary>
    private static async Task<UaNodeId> ResolveAsync(UaClient client, UaNodeId root, UaQualifiedName[] path, CancellationToken cancellationToken)
    {
        var response = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = root, RelativePath = new RelativePath { Elements = path.Select(name => new RelativePathElement
                { ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, TargetName = name }).ToArray() } } }
        }, cancellationToken);
        var result = response.Results!.Single();
        if (result.StatusCode != UaStatusCodes.Good || result.Targets is not { Length: 1 })
            throw new InvalidOperationException("The state machine instance path is missing or ambiguous.");
        return result.Targets[0].TargetId.NodeId;
    }
}
