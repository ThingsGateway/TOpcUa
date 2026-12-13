using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>父程序的Running状态拥有专用加工程序，TCP演示父状态准入、结果保留、真实诊断和结构删除边界。</summary>
internal static class SampleOwnedPrograms
{
    /// <summary>业务声明与运行身份固定命名，所有标准状态、方法和属性使用生成目录。</summary>
    private static readonly UaNodeId ParentType = new("OwnedProgram/ParentType", 1), ChildType = new("OwnedProgram/ChildType", 1),
        ParentId = new("OwnedProgram/Parent", 1), RunningId = new("OwnedProgram/ParentType/Running", 1),
        RunningNumberId = new("OwnedProgram/ParentType/Running/Number", 1), ChildDeclaration = new("OwnedProgram/ParentType/Processing", 1);
    /// <summary>子机与最终结果的业务限定名同时用于模型声明及客户端路径。</summary>
    private static readonly UaQualifiedName ChildName = new(1, "Processing"), OutputName = new(1, "ProcessedCount");
    /// <summary>业务结果与协议状态编号相互独立。</summary>
    private const uint CompletedCount = 73;

    /// <summary>同一客户端分别控制父子程序，父级暂停/恢复只改变子机活动性，不伪造子程序方法或清除结果。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:owned-programs");
        var parent = Install(server); var child = server.Programs.Get(parent.GetSubmachine(ChildName).NodeId);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, cancellationToken); await client.OpenSessionAsync(cancellationToken);
        var controls = new UaProgramClient(client);
        var stateId = await ResolveAsync(client, child.NodeId, cancellationToken, new(0, "CurrentState"), new(0, "Id"));
        if ((await ReadAsync(client, stateId, UaAttributeIds.Value, cancellationToken)).StatusCode != UaStatusCodes.BadStateNotActive)
            throw new InvalidOperationException("The owned program was active before its parent state.");
        await controls.StartAsync(ParentId, cancellationToken: cancellationToken);
        if ((await ReadAsync(client, stateId, UaAttributeIds.Value, cancellationToken)).Value?.Value is not UaNodeId ready
            || ready != UaNodeIds.ProgramStateMachineTypeReady) throw new InvalidOperationException("The parent did not initialize the owned program.");
        await controls.StartAsync(child.NodeId, cancellationToken: cancellationToken);
        await controls.SuspendAsync(child.NodeId, cancellationToken: cancellationToken);
        await controls.ResumeAsync(child.NodeId, cancellationToken: cancellationToken);
        await controls.HaltAsync(child.NodeId, cancellationToken: cancellationToken);
        var output = await ResolveAsync(client, child.NodeId, cancellationToken, new(0, "FinalResultData"), OutputName);
        RequireFinal(await ReadAsync(client, output, UaAttributeIds.Value, cancellationToken));
        var deleted = await client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[] {
            new DeleteNodesItem { NodeId = child.NodeId, DeleteTargetReferences = true } }
        }, cancellationToken);
        if (deleted.ResponseHeader.ServiceResult != UaStatusCodes.Good || deleted.Results is not [UaStatusCodes.BadNoDeleteRights])
            throw new InvalidOperationException("A structurally owned program allowed independent client deletion.");
        await controls.SuspendAsync(ParentId, cancellationToken: cancellationToken);
        if ((await ReadAsync(client, stateId, UaAttributeIds.Value, cancellationToken)).StatusCode != UaStatusCodes.BadStateNotActive)
            throw new InvalidOperationException("Leaving the owning parent state did not deactivate the program.");
        RequireFinal(await ReadAsync(client, output, UaAttributeIds.Value, cancellationToken));
        await controls.ResumeAsync(ParentId, cancellationToken: cancellationToken);
        RequireFinal(await ReadAsync(client, output, UaAttributeIds.Value, cancellationToken));
        if (child.Diagnostic.LastMethodCall != "Halt" || child.RecycleCount != 0)
            throw new InvalidOperationException("Parent reentry changed the child method origin or recycle count.");
        await controls.StartAsync(child.NodeId, cancellationToken: cancellationToken);
        if ((await ReadAsync(client, output, UaAttributeIds.Value, cancellationToken)).StatusCode != UaStatusCodes.BadNoData || child.RecycleCount != 1)
            throw new InvalidOperationException("A real child restart did not clear the old result and count one recycle.");
        await controls.HaltAsync(child.NodeId, cancellationToken: cancellationToken);
        RequireFinal(await ReadAsync(client, output, UaAttributeIds.Value, cancellationToken));
        await controls.HaltAsync(ParentId, cancellationToken: cancellationToken);
        await controls.ResetAsync(ParentId, cancellationToken: cancellationToken);
        var diagnosticId = await ResolveAsync(client, child.NodeId, cancellationToken, new UaQualifiedName(0, "ProgramDiagnostic"));
        var value = await ReadAsync(client, diagnosticId, UaAttributeIds.Value, cancellationToken);
        if (value.StatusCode != UaStatusCodes.Good || value.Value?.Value is not UaExtensionObject encoded
            || UaMessageEncoding.DecodeExtension(encoded) is not ProgramDiagnostic2DataType diagnostic || diagnostic.LastMethodCall != "Halt"
            || diagnostic.LastMethodSessionId.IsNull || diagnostic.LastMethodSessionId == client.AuthenticationToken
            || parent.Diagnostic.LastMethodCall != "Reset" || child.Current.Active)
            throw new InvalidOperationException("Parent and child program control diagnostics were mixed.");
        child.Remove();
        if (server.Programs.Count != 0 || server.StateMachines.Count != 0
            || (await ReadAsync(client, ParentId, UaAttributeIds.NodeClass, cancellationToken)).StatusCode != UaStatusCodes.BadNodeIdUnknown)
            throw new InvalidOperationException("Removing the owned program did not retire its original ownership group.");
        Console.WriteLine("PASS: parent-owned program activation, controls, retained results, recycle accounting, real diagnostics and structural deletion over TCP.");
    }

    /// <summary>子程序挂到父类型自己的Running覆盖声明，保持标准规范身份且不修改全局共享标准状态。</summary>
    private static UaProgram Install(UaServer server)
    {
        server.Programs.DefineType(new UaProgramTypeOptions { NodeId = ParentType, Name = "ParentProgramType" });
        server.Programs.DefineType(new UaProgramTypeOptions
        {
            NodeId = ChildType,
            Name = "ProcessingProgramType",
            FinalResultFields = new[] { new Argument { Name = OutputName.Name, DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } },
            InstanceDefaults = new UaProgramOptions { NodeId = new("OwnedProgram/Defaults", 1), Name = "Defaults", TransitionHandler = Prepare }
        });
        if (!server.AddressSpace.TryGetNode(UaNodeIds.ProgramStateMachineTypeRunningStateNumber, out var standardNumber))
            throw new InvalidOperationException("The standard program state number was unavailable.");
        var number = standardNumber!.Read(UaAttributeIds.Value);
        if (number.StatusCode != UaStatusCodes.Good || number.Value?.Type != UaBuiltInType.UInt32)
            throw new InvalidOperationException("The standard program state number was invalid.");
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] {
            new UaNode(RunningId, NodeClass.Object, new(0, "Running"), new("Running"), typeDefinition: UaNodeIds.StateType),
            new UaNode(RunningNumberId, NodeClass.Variable, new(0, "StateNumber"), new("StateNumber"), UaNodeIds.UInt32,
                new UaDataValue(number.Value), typeDefinition: UaNodeIds.PropertyType),
            new UaNode(ChildDeclaration, NodeClass.Object, ChildName, new("Processing"), typeDefinition: ChildType) },
            addedReferences: new[] { new UaModelReference(ParentType, UaNodeIds.HasComponent, RunningId),
                new(RunningId, UaNodeIds.HasProperty, RunningNumberId), new(ParentType, UaNodeIds.HasComponent, ChildDeclaration),
                new(RunningId, UaNodeIds.HasSubStateMachine, ChildDeclaration) }));
        return server.Programs.Create(new UaProgramOptions { NodeId = ParentId, Name = "Parent", TypeDefinition = ParentType });
    }

    /// <summary>进入Halted时准备完整最终结果，其它边沿不提前暴露终态数据。</summary>
    private static UaProgramTransitionResult Prepare(UaProgramTransitionContext context) => new()
    {
        FinalResults = context.TargetStateId == UaNodeIds.ProgramStateMachineTypeHalted ? new[] { UaVariant.FromUInt32(CompletedCount) } : null
    };

    /// <summary>终态结果的品质和值必须同时符合业务合同，父状态退出不能清除该正文。</summary>
    private static void RequireFinal(UaDataValue value)
    {
        if (value.StatusCode != UaStatusCodes.Good || value.Value?.GetUInt32() != CompletedCount)
            throw new InvalidOperationException("The owned program result did not retain its final value.");
    }

    /// <summary>真实服务结果与逐节点结果分别校验，未知节点等坏品质保留给调用方。</summary>
    private static async Task<UaDataValue> ReadAsync(UaClient client, UaNodeId id, uint attribute, CancellationToken token)
    {
        var response = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = attribute } } }, token);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 })
            throw new InvalidOperationException("The owned program read did not return one result.");
        return response.Results[0];
    }

    /// <summary>完整限定路径必须唯一且在本服务器解析完毕，不依赖实例NodeId的实现格式。</summary>
    private static async Task<UaNodeId> ResolveAsync(UaClient client, UaNodeId start, CancellationToken token, params UaQualifiedName[] path)
    {
        var response = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = start, RelativePath = new() { Elements = path.Select(name => new RelativePathElement {
                TargetName = name, ReferenceTypeId = UaNodeIds.Aggregates, IncludeSubtypes = true }).ToArray() } } }
        }, token);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 } results
            || results[0].StatusCode != UaStatusCodes.Good || results[0].Targets is not { Length: 1 } targets
            || targets[0].RemainingPathIndex != uint.MaxValue || targets[0].TargetId.ServerIndex != 0 || targets[0].TargetId.NamespaceUri != null)
            throw new InvalidOperationException("The owned program path was missing or ambiguous.");
        return targets[0].TargetId.NodeId;
    }
}
