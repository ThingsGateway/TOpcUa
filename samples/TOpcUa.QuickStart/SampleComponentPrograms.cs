using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>普通容器中的程序分别控制、保留结果和退场，真实TCP验证删除不会带走容器或兄弟。</summary>
internal static class SampleComponentPrograms
{
    /// <summary>示例业务类型与实例拥有固定身份，标准状态及服务属性全部使用生成常量。</summary>
    private static readonly UaNodeId ContainerType = new("ProgramCell/Type", 1), PanelType = new("ProgramCell/PanelType", 1),
        AutomaticPanelType = new("ProgramCell/AutomaticPanelType", 1),
        ProgramType = new("ProgramCell/ProgramType", 1), AutomaticType = new("ProgramCell/AutomaticType", 1),
        ContainerId = new("ProgramCell/Instance", 1);
    /// <summary>最终结果使用与类型声明相同的业务限定名。</summary>
    private static readonly UaQualifiedName OutputName = new(1, "ProcessedCount");
    /// <summary>转换准备器返回的业务结果独立于协议编号。</summary>
    private const uint CompletedCount = 73;

    /// <summary>三个程序原子安装并共用一个客户端；手动和自动删除之后仍从TCP读回存活模型。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:component-programs");
        Install(server);
        var container = server.StateMachines.Create(new UaStateMachineOptions
        {
            NodeId = ContainerId,
            Name = "ProgramCell",
            TypeDefinition = ContainerType
        });
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var first = await ResolveAsync(client, ContainerId, cancellationToken, new(1, "First"), new(1, "Controller"));
        var second = await ResolveAsync(client, ContainerId, cancellationToken, new(1, "Second"), new(1, "Controller"));
        var automatic = await ResolveAsync(client, ContainerId, cancellationToken, new(1, "Automatic"), new(1, "Controller"));
        var controls = new UaProgramClient(client);
        await controls.StartAsync(first, cancellationToken: cancellationToken);
        await controls.HaltAsync(first, cancellationToken: cancellationToken);
        await RequireResultAsync(client, first, cancellationToken);
        var diagnosticId = await ResolveAsync(client, first, cancellationToken, new UaQualifiedName(0, "ProgramDiagnostic"));
        var diagnosticValue = await ReadAsync(client, diagnosticId, UaAttributeIds.Value, cancellationToken);
        if (diagnosticValue.StatusCode != UaStatusCodes.Good || diagnosticValue.Value?.Value is not UaExtensionObject encoded
            || UaMessageEncoding.DecodeExtension(encoded) is not ProgramDiagnostic2DataType diagnostic
            || diagnostic.LastMethodCall != "Halt" || diagnostic.LastMethodSessionId.IsNull || !diagnostic.CreateSessionId.IsNull)
            throw new InvalidOperationException("The component program did not preserve its method and creation origins.");
        var removed = await client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[] {
            new DeleteNodesItem { NodeId = first, DeleteTargetReferences = true } }
        }, cancellationToken);
        if (removed.ResponseHeader.ServiceResult != UaStatusCodes.Good || removed.Results is not [UaStatusCodes.Good]
            || (await ReadAsync(client, first, UaAttributeIds.NodeClass, cancellationToken)).StatusCode != UaStatusCodes.BadNodeIdUnknown)
            throw new InvalidOperationException("The stopped component program was not deleted.");
        await controls.StartAsync(second, cancellationToken: cancellationToken);
        await controls.SuspendAsync(second, cancellationToken: cancellationToken);
        await controls.ResumeAsync(second, cancellationToken: cancellationToken);
        await controls.HaltAsync(second, cancellationToken: cancellationToken);
        await RequireResultAsync(client, second, cancellationToken);
        await controls.StartAsync(automatic, cancellationToken: cancellationToken);
        await controls.HaltAsync(automatic, cancellationToken: cancellationToken);
        if ((await ReadAsync(client, automatic, UaAttributeIds.NodeClass, cancellationToken)).StatusCode != UaStatusCodes.BadNodeIdUnknown
            || (await ReadAsync(client, ContainerId, UaAttributeIds.NodeClass, cancellationToken)).StatusCode != UaStatusCodes.Good
            || (await ReadAsync(client, second, UaAttributeIds.NodeClass, cancellationToken)).StatusCode != UaStatusCodes.Good
            || server.Programs.Count != 1 || server.StateMachines.Count != 2 || container.Current.Active)
            throw new InvalidOperationException("Component removal changed the container or the surviving program.");
        await controls.ResetAsync(second, cancellationToken: cancellationToken);
        await RequireResultAsync(client, second, cancellationToken);
        container.Remove();
        if (server.Programs.Count != 0 || server.StateMachines.Count != 0)
            throw new InvalidOperationException("Removing the original container left component registrations behind.");
        Console.WriteLine("PASS: independent component program controls, results, diagnostics, client deletion, sibling recovery and automatic deletion over TCP.");
    }

    /// <summary>普通Panel类型声明共享程序类型；自动程序的配置只属于其自身注册类型。</summary>
    private static void Install(UaServer server)
    {
        SampleStateMachines.Install(server);
        server.Programs.DefineType(new UaProgramTypeOptions
        {
            NodeId = ProgramType,
            Name = "CellProgramType",
            MaximumInstances = 3,
            FinalResultFields = new[] { new Argument { Name = OutputName.Name, DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } },
            InstanceDefaults = new UaProgramOptions { NodeId = new("ProgramCell/Defaults", 1), Name = "Defaults", TransitionHandler = Prepare }
        });
        server.Programs.DefineType(new UaProgramTypeOptions
        {
            NodeId = AutomaticType,
            Name = "AutomaticProgramType",
            BaseType = ProgramType,
            InstanceDefaults = new UaProgramOptions
            {
                NodeId = new("ProgramCell/AutomaticDefaults", 1),
                Name = "Defaults",
                AutoDelete = true,
                TransitionHandler = Prepare
            }
        });
        var first = new UaNodeId("ProgramCell/Type/First", 1); var second = new UaNodeId("ProgramCell/Type/Second", 1);
        var controller = new UaNodeId("ProgramCell/PanelType/Controller", 1); var automatic = new UaNodeId("ProgramCell/Type/Automatic", 1);
        var automaticController = new UaNodeId("ProgramCell/AutomaticPanelType/Controller", 1);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] {
            new UaNode(ContainerType, NodeClass.ObjectType, new(1, "ProgramCellType"), new("ProgramCellType")),
            new UaNode(PanelType, NodeClass.ObjectType, new(1, "PanelType"), new("PanelType")),
            new UaNode(AutomaticPanelType, NodeClass.ObjectType, new(1, "AutomaticPanelType"), new("AutomaticPanelType")),
            new UaNode(first, NodeClass.Object, new(1, "First"), new("First"), typeDefinition: PanelType),
            new UaNode(second, NodeClass.Object, new(1, "Second"), new("Second"), typeDefinition: PanelType),
            new UaNode(controller, NodeClass.Object, new(1, "Controller"), new("Controller"), typeDefinition: ProgramType),
            new UaNode(automatic, NodeClass.Object, new(1, "Automatic"), new("Automatic"), typeDefinition: AutomaticPanelType),
            new UaNode(automaticController, NodeClass.Object, new(1, "Controller"), new("Controller"), typeDefinition: AutomaticType) },
            addedReferences: new[] { new UaModelReference(SampleStateMachines.TypeId, UaNodeIds.HasSubtype, ContainerType),
                new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, PanelType), new(ContainerType, UaNodeIds.HasComponent, first),
                new(ContainerType, UaNodeIds.HasComponent, second), new(PanelType, UaNodeIds.HasComponent, controller),
                new(ContainerType, UaNodeIds.HasComponent, automatic), new(PanelType, UaNodeIds.HasSubtype, AutomaticPanelType),
                new(AutomaticPanelType, UaNodeIds.HasComponent, automaticController) }));
    }

    /// <summary>只有进入Halted才提供完整终态结果，容器和其它程序的状态不会被准备器访问。</summary>
    private static UaProgramTransitionResult Prepare(UaProgramTransitionContext context) => new()
    {
        FinalResults = context.TargetStateId == UaNodeIds.ProgramStateMachineTypeHalted ? new[] { UaVariant.FromUInt32(CompletedCount) } : null
    };

    /// <summary>按客户端浏览路径读取结果，Reset必须保留上一轮结果。</summary>
    private static async Task RequireResultAsync(UaClient client, UaNodeId program, CancellationToken cancellationToken)
    {
        var id = await ResolveAsync(client, program, cancellationToken, new(0, "FinalResultData"), OutputName);
        var value = await ReadAsync(client, id, UaAttributeIds.Value, cancellationToken);
        if (value.StatusCode != UaStatusCodes.Good || value.Value?.GetUInt32() != CompletedCount)
            throw new InvalidOperationException("The component program final result did not round trip.");
    }

    /// <summary>协议层及逐节点状态都由调用方核对，结果数量异常直接中止示例。</summary>
    private static async Task<UaDataValue> ReadAsync(UaClient client, UaNodeId id, uint attribute, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = id, AttributeId = attribute } }
        }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 })
            throw new InvalidOperationException("The component program read did not return one result.");
        return response.Results[0];
    }

    /// <summary>只接受完整且唯一的本机路径，示例不依赖服务端实例身份的编码方式。</summary>
    private static async Task<UaNodeId> ResolveAsync(UaClient client, UaNodeId start, CancellationToken cancellationToken, params UaQualifiedName[] path)
    {
        var response = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = start, RelativePath = new() { Elements = path.Select(name => new RelativePathElement {
                TargetName = name, ReferenceTypeId = UaNodeIds.Aggregates, IncludeSubtypes = true }).ToArray() } } }
        }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 } results
            || results[0].StatusCode != UaStatusCodes.Good || results[0].Targets is not { Length: 1 } targets
            || targets[0].RemainingPathIndex != uint.MaxValue || targets[0].TargetId.ServerIndex != 0 || targets[0].TargetId.NamespaceUri != null)
            throw new InvalidOperationException("The component program path was missing or ambiguous.");
        return targets[0].TargetId.NodeId;
    }
}
