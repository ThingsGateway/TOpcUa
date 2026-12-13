using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>独立程序例子通过真实TCP调用五种源生成控制，读取结果与会话诊断并消费标准转换事件。</summary>
internal static class SamplePrograms
{
    /// <summary>业务类型、实例和结果名称均为显式业务身份，标准编号只来自具名目录。</summary>
    private static readonly UaNodeId TypeId = new("BatchProgram/Type", 1), ProgramId = new("BatchProgram/Invocation", 1);
    /// <summary>最终结果的签名及路径必须使用同一个业务限定名。</summary>
    private static readonly UaQualifiedName OutputName = new(1, "ProcessedCount");
    /// <summary>转换准备器的业务值，独立于标准状态编号和转换编号。</summary>
    private const uint IntermediateCount = 37, FinalCount = 73;

    /// <summary>实例和类型由宿主拥有，借用会话的程序客户端不创建额外连接，例子完成后全部释放。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer();
        server.Programs.DefineType(new UaProgramTypeOptions
        {
            NodeId = TypeId,
            Name = "BatchProgramType",
            MaximumInstances = 1,
            MaximumRecycleCount = 1,
            FinalResultFields = new[] { new Argument { Name = OutputName.Name, DataType = UaNodeIds.UInt32,
                ValueRank = UaValueRanks.Scalar, Description = new("Processed work items") } }
        });
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = ProgramId,
            Name = "BatchProgram",
            TypeDefinition = TypeId,
            TransitionHandler = Prepare
        });
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, cancellationToken);
        var filter = new EventFilter
        {
            WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.OfType,
            FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.ProgramTransitionEventType) }) } } }
            },
            SelectClauses = new[] { Field(UaNodeIds.BaseEventType, "SourceNode"), Field(UaNodeIds.ProgramTransitionEventType, "IntermediateResult"),
                Field(UaNodeIds.TransitionEventType, "Transition", "Number") }
        };
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = 37, QueueSize = 16, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(filter) } } }
        }, cancellationToken);
        if (monitored.Results!.Single().StatusCode != UaStatusCodes.Good) throw new InvalidOperationException("The program event monitor could not be created.");
        var output = await ResolveAsync(client, new[] { new UaQualifiedName(0, "FinalResultData"), OutputName }, cancellationToken);
        var controls = new UaProgramClient(client);
        await controls.StartAsync(ProgramId, cancellationToken: cancellationToken);
        await controls.SuspendAsync(ProgramId, cancellationToken: cancellationToken);
        await controls.ResumeAsync(ProgramId, cancellationToken: cancellationToken);
        await controls.HaltAsync(ProgramId, cancellationToken: cancellationToken);
        RequireFinal(await ReadAsync(client, output, cancellationToken));
        await controls.ResetAsync(ProgramId, cancellationToken: cancellationToken);
        RequireFinal(await ReadAsync(client, output, cancellationToken));
        await controls.StartAsync(ProgramId, cancellationToken: cancellationToken);
        if ((await ReadAsync(client, output, cancellationToken)).StatusCode != UaStatusCodes.BadNoData)
            throw new InvalidOperationException("A new program run retained the previous final result.");
        await controls.HaltAsync(ProgramId, cancellationToken: cancellationToken);
        RequireFinal(await ReadAsync(client, output, cancellationToken));
        var diagnosticId = await ResolveAsync(client, new[] { new UaQualifiedName(0, "ProgramDiagnostic") }, cancellationToken);
        var diagnosticValue = await ReadAsync(client, diagnosticId, cancellationToken);
        if (diagnosticValue.StatusCode != UaStatusCodes.Good || diagnosticValue.Value?.Value is not UaExtensionObject encoded
            || UaMessageEncoding.DecodeExtension(encoded) is not ProgramDiagnostic2DataType diagnostic || diagnostic.LastMethodCall != "Halt"
            || diagnostic.LastMethodSessionId.IsNull || diagnostic.LastMethodSessionId == client.AuthenticationToken || !diagnostic.CreateSessionId.IsNull
            || program.RecycleCount != 1) throw new InvalidOperationException("The program diagnostics did not preserve their real invocation origin.");
        var events = new List<EventFieldList>();
        while (events.Count < 7)
        {
            var response = await client.PublishAsync(new PublishRequest(), cancellationToken);
            foreach (var body in response.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(body) is EventNotificationList batch) events.AddRange(batch.Events!);
        }
        if (events.Count != 7 || events.Any(item => item.EventFields![0].Value is not UaNodeId id || id != ProgramId
            || item.EventFields[1].GetUInt32() != IntermediateCount)
            || !events.Select(item => item.EventFields![2].GetUInt32()).SequenceEqual(new uint[] { 2, 5, 6, 3, 1, 2, 3 }))
            throw new InvalidOperationException("The program transition sequence or intermediate values were incorrect.");
        var removed = await client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[] { new DeleteNodesItem { NodeId = ProgramId,
            DeleteTargetReferences = true } }
        }, cancellationToken);
        if (removed.Results!.Single() != UaStatusCodes.Good || server.Programs.Count != 0)
            throw new InvalidOperationException("The completed program could not be deleted.");
        Console.WriteLine("PASS: source-generated program controls, final-result lifetime, real session diagnostics, seven TCP events and completed deletion.");
    }

    /// <summary>纯准备函数只生成协议值，实际设备动作由宿主的独立生命周期负责。</summary>
    private static UaProgramTransitionResult Prepare(UaProgramTransitionContext context) => new()
    {
        IntermediateResult = UaVariant.FromUInt32(IntermediateCount),
        FinalResults = context.TargetStateId == UaNodeIds.ProgramStateMachineTypeHalted ? new[] { UaVariant.FromUInt32(FinalCount) } : null
    };
    /// <summary>最终数据必须经过标准Read真实返回，不能只读取本地程序句柄作为协议证据。</summary>
    private static void RequireFinal(UaDataValue value)
    {
        if (value.StatusCode != UaStatusCodes.Good || value.Value?.GetUInt32() != FinalCount)
            throw new InvalidOperationException("The program final result did not round trip.");
    }
    /// <summary>每个读取都验证服务包络和单项长度，坏品质留给具体业务边界判断。</summary>
    private static async Task<UaDataValue> ReadAsync(UaClient client, UaNodeId node, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 })
            throw new InvalidOperationException("The program read response was invalid.");
        return response.Results[0];
    }
    /// <summary>客户端按公开限定路径发现结果和诊断，不依赖服务器生成实例节点的私有字符串格式。</summary>
    private static async Task<UaNodeId> ResolveAsync(UaClient client, UaQualifiedName[] path, CancellationToken cancellationToken)
    {
        var response = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = ProgramId, RelativePath = new() { Elements = path.Select(name => new RelativePathElement {
                ReferenceTypeId = UaNodeIds.Aggregates, IncludeSubtypes = true, TargetName = name }).ToArray() } } }
        }, cancellationToken);
        var result = response.Results!.Single();
        if (result.StatusCode != UaStatusCodes.Good || result.Targets is not { Length: 1 }) throw new InvalidOperationException("The program path is missing or ambiguous.");
        return result.Targets[0].TargetId.NodeId;
    }
    /// <summary>程序事件的标准字段和继承字段都通过同一限定路径投影。</summary>
    private static SimpleAttributeOperand Field(UaNodeId type, params string[] names) => new()
    {
        TypeDefinitionId = type,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = names.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
}
