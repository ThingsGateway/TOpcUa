using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>程序的普通组件从类型展开真实变量和方法，客户端使用浏览路径与标准Call进行业务。</summary>
internal static class SampleMachineMembers
{
    /// <summary>类型及方法声明使用稳定业务身份，标准协议身份使用生成常量。</summary>
    private static readonly UaNodeId ProgramType = new("PanelProgramType", 1), PanelType = new("PanelType", 1),
        ProgramId = new("PanelProgram", 1), TargetId = new("PanelType/Target", 1), InspectId = new("PanelType/Inspect", 1);

    /// <summary>两个同类型组件独立实例化，通过TCP验证变量写入隔离与省略可选尾参数的正确结果。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:machine-members");
        SampleStateMachines.Install(server);
        server.Programs.DefineType(new UaProgramTypeOptions { NodeId = ProgramType, Name = "PanelProgramType" });
        var first = new UaNodeId("PanelProgramType/First", 1); var second = new UaNodeId("PanelProgramType/Second", 1);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[]
        {
            new UaNode(PanelType, NodeClass.ObjectType, new(1, "PanelType"), new("PanelType")),
            new UaNode(TargetId, NodeClass.Variable, new(1, "Target"), new("Target"), UaNodeIds.UInt32,
                new UaDataValue(UaVariant.FromUInt32(42)), writable: true, typeDefinition: UaNodeIds.BaseDataVariableType),
            new UaNode(first, NodeClass.Object, new(1, "First"), new("First"), typeDefinition: PanelType),
            new UaNode(second, NodeClass.Object, new(1, "Second"), new("Second"), typeDefinition: PanelType)
        }, addedReferences: new[] { new UaModelReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, PanelType),
            new(PanelType, UaNodeIds.HasComponent, TargetId), new(ProgramType, UaNodeIds.HasComponent, first), new(ProgramType, UaNodeIds.HasComponent, second) }));
        var signature = new UaMethod(new[] { Argument("Amount"), Argument("Offset") }, new[] { Argument("Total") },
            static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }), optionalInputCount: 1)
        { Executable = false };
        server.AddressSpace.AddMethod(PanelType, new UaNode(InspectId, NodeClass.Method, new(1, "Inspect"), new("Inspect"), method: signature),
            new("PanelType/Inspect/Inputs", 1), new("PanelType/Inspect/Outputs", 1), new[] { new UaNodeId("PanelType/Inspect/Offset", 1) });
        var declaration = new UaNode(new UaNodeId("PanelType/Controller", 1), NodeClass.Object, new(1, "Controller"),
            new("Controller"), typeDefinition: SampleStateMachines.TypeId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { declaration },
            addedReferences: new[] { new UaModelReference(PanelType, UaNodeIds.HasComponent, declaration.NodeId) }));
        var program = server.Programs.Create(new UaProgramOptions { NodeId = ProgramId, Name = "PanelProgram", TypeDefinition = ProgramType, MethodHandler = Prepare });
        var controller = program.GetComponentMachine(new(1, "First"), new(1, "Controller"));
        controller.Activate();
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken); await client.OpenSessionAsync(cancellationToken);
        await new UaProgramClient(client).StartAsync(ProgramId, cancellationToken: cancellationToken);
        var owner = await Resolve(client, cancellationToken, "First");
        var leftValue = await Resolve(client, cancellationToken, "First", "Target");
        var rightValue = await Resolve(client, cancellationToken, "Second", "Target");
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = leftValue,
            AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromUInt32(43)) } }
        }, cancellationToken);
        if (write.ResponseHeader.ServiceResult != UaStatusCodes.Good || write.Results is not [UaStatusCodes.Good])
            throw new InvalidOperationException("The component target write failed.");
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = leftValue, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = rightValue, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (read.ResponseHeader.ServiceResult != UaStatusCodes.Good || read.Results is not { Length: 2 }
            || read.Results.Any(value => value.StatusCode != UaStatusCodes.Good)
            || read.Results[0].Value?.GetUInt32() != 43 || read.Results[1].Value?.GetUInt32() != 42)
            throw new InvalidOperationException("The two component values were not independent.");
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = owner,
            MethodId = InspectId, InputArguments = new[] { UaVariant.FromUInt32(37) } } }
        }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 } results
            || results[0].StatusCode != UaStatusCodes.Good || results[0].InputArgumentResults is not [UaStatusCodes.Good]
            || results[0].OutputArguments is not { Length: 1 } output || output[0].GetUInt32() != 37)
            throw new InvalidOperationException("The inherited component method did not preserve its optional signature.");
        var controllerId = await Resolve(client, cancellationToken, "First", "Controller");
        var interlock = await Resolve(client, cancellationToken, "First", "Controller", "Interlock");
        var allowed = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = interlock,
            AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromBoolean(true)) } }
        }, cancellationToken);
        var started = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest {
            ObjectId = controllerId, MethodId = SampleStateMachines.MethodId } }
        }, cancellationToken);
        if (allowed.ResponseHeader.ServiceResult != UaStatusCodes.Good || allowed.Results is not [UaStatusCodes.Good]
            || started.ResponseHeader.ServiceResult != UaStatusCodes.Good || started.Results is not { Length: 1 } controllerResults
            || controllerResults[0].StatusCode != UaStatusCodes.Good || controller.Current.StateId != SampleStateMachines.RunningId
            || program.GetComponentMachine(new(1, "Second"), new(1, "Controller")).Current.Active)
            throw new InvalidOperationException("The component state machines did not preserve their independent state and instance guard.");
        if (program.Current.StateId != UaNodeIds.ProgramStateMachineTypeRunning || program.Diagnostic.LastMethodCall != "Start")
            throw new InvalidOperationException("A component method changed the program state or control diagnostics.");
        Console.WriteLine("PASS: inherited component methods, optional results, independent values and embedded state machines with unchanged program control diagnostics over TCP.");
    }

    /// <summary>程序控制保持空输出；组件方法只准备加法结果，省略参数仍保持Null填充值语义。</summary>
    private static CallMethodResult Prepare(UaMethodContext context)
    {
        if (context.InputArguments.IsEmpty) return new();
        uint total = 0;
        foreach (var value in context.InputArguments.Span) if (value.Type != UaBuiltInType.Null) total += value.GetUInt32();
        return new()
        {
            OutputArguments = new[] { UaVariant.FromUInt32(total) },
            InputArgumentResults = new uint[context.InputArguments.Span[1].Type == UaBuiltInType.Null ? 1 : 2]
        };
    }

    /// <summary>实际客户端按完整业务限定路径定位成员，不依赖服务端生成身份格式。</summary>
    private static async Task<UaNodeId> Resolve(UaClient client, CancellationToken cancellationToken, params string[] names)
    {
        var response = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = ProgramId, RelativePath = new() { Elements = names.Select(name => new RelativePathElement {
                TargetName = new UaQualifiedName(1, name), ReferenceTypeId = UaNodeIds.Aggregates, IncludeSubtypes = true }).ToArray() } } }
        }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 } results
            || results[0].StatusCode != UaStatusCodes.Good || results[0].Targets is not { Length: 1 } targets || targets[0].RemainingPathIndex != uint.MaxValue)
            throw new InvalidOperationException("The component browse path was missing or ambiguous.");
        return targets[0].TargetId.NodeId;
    }

    /// <summary>类型方法发布固定UInt32标量签名，实际编解码由协议源生成目录承担。</summary>
    private static Argument Argument(string name) => new() { Name = name, DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar };
}
