using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Server;
using Opc.Ua.Server.Historian;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>使用官方异步节点管理器实现独立业务图和方法，保持真实标准服务器请求路径。</summary>
internal sealed class ReferenceModel : AsyncCustomNodeManager
{
    /// <summary>负载决定是否安装历史节点及其有界归档容量。</summary>
    private readonly string _workload;

    /// <summary>归档仅属于本节点管理器，退出时在基类排空后释放。</summary>
    private ReferenceHistoryModel? _history;

    /// <summary>管理器及其命名空间仅属于本次服务器进程。</summary>
    internal ReferenceModel(IServerInternal server, ApplicationConfiguration configuration, string workload)
        : base(server, configuration, TransportContract.ModelUri)
    {
        _workload = workload;
    }

    /// <summary>显式启用真实节点管理服务，用于创建、引用变更和删除的完整协议比较。</summary>
    public override bool AllowNodeManagement => true;

    /// <summary>安装与新服务器相同的一千个变量、引用、方法签名及确定性初值。</summary>
    public override async ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences,
        CancellationToken cancellationToken = default)
    {
        var ns = NamespaceIndexes[0];
        var values = new BaseObjectState(null)
        {
            NodeId = new NodeId(TransportContract.ValuesName, ns), BrowseName = new QualifiedName(TransportContract.ValuesName, ns),
            DisplayName = new LocalizedText(TransportContract.ValuesName), TypeDefinitionId = ObjectTypeIds.FolderType
        };
        values.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        await AddPredefinedNodeAsync(SystemContext, values, cancellationToken);
        for (var index = 0; index < TransportContract.VariableCount; index++)
        {
            var name = TransportContract.VariableName(index);
            var variable = new BaseDataVariableState(null)
            {
                NodeId = new NodeId(name, ns), BrowseName = new QualifiedName(name, ns), DisplayName = new LocalizedText(name),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType, DataType = DataTypeIds.Double, ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentReadOrWrite, UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Value = Variant.From(TransportContract.Value(0, index)), StatusCode = StatusCodes.Good, Timestamp = DateTimeUtc.Now
            };
            variable.AddReference(ReferenceTypeIds.Organizes, true, values.NodeId);
            await AddPredefinedNodeAsync(SystemContext, variable, cancellationToken);
        }
        var calculator = new BaseObjectState(null)
        {
            NodeId = new NodeId(TransportContract.CalculatorName, ns), BrowseName = new QualifiedName(TransportContract.CalculatorName, ns),
            DisplayName = new LocalizedText(TransportContract.CalculatorName), TypeDefinitionId = ObjectTypeIds.BaseObjectType
        };
        calculator.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        var method = new MethodState(calculator)
        {
            NodeId = new NodeId(TransportContract.AddName, ns), BrowseName = new QualifiedName("Add", ns), DisplayName = new LocalizedText("Add"),
            ReferenceTypeId = ReferenceTypeIds.HasComponent, Executable = true, UserExecutable = true
        };
        method.InputArguments = Arguments(method, BrowseNames.InputArguments, ns, new[]
        {
            new Argument { Name = "Left", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
            new Argument { Name = "Right", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar }
        });
        method.OutputArguments = Arguments(method, BrowseNames.OutputArguments, ns,
            new[] { new Argument { Name = "Sum", DataType = DataTypeIds.Int64, ValueRank = ValueRanks.Scalar } });
        method.OnCallMethod2 = static (_, _, _, inputs, outputs) =>
        {
            outputs[0] = Variant.From((long)inputs[0].GetInt32() + inputs[1].GetInt32());
            return ServiceResult.Good;
        };
        calculator.AddChild(method);
        await AddPredefinedNodeAsync(SystemContext, calculator, cancellationToken);
        if (TransportContract.IsEventWorkload(_workload)) await InstallEventsAsync(ns, cancellationToken);
        if (HistoryContract.IsWorkload(_workload))
        {
            _history = new ReferenceHistoryModel(ns, _workload);
            if (_history.Events != null) await AddPredefinedNodeAsync(SystemContext, _history.Events, cancellationToken);
            else
            {
                await AddPredefinedNodeAsync(SystemContext, _history.Raw!, cancellationToken);
                await AddPredefinedNodeAsync(SystemContext, _history.Aggregate!, cancellationToken);
            }
        }
        await AddReverseReferencesAsync(externalReferences, cancellationToken);
    }

    /// <summary>官方事件由独立BaseEventState生成，完整经历真实节点管理器及订阅发布。</summary>
    private async ValueTask InstallEventsAsync(ushort ns, CancellationToken cancellationToken)
    {
        var source = new BaseObjectState(null)
        {
            NodeId = new NodeId(TransportContract.EventSourceName, ns),
            BrowseName = new QualifiedName(TransportContract.EventSourceName, ns),
            DisplayName = new LocalizedText(TransportContract.EventSourceName),
            TypeDefinitionId = ObjectTypeIds.BaseObjectType, EventNotifier = EventNotifiers.SubscribeToEvents
        };
        source.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        var method = new MethodState(source)
        {
            NodeId = new NodeId(TransportContract.RaiseEventsName, ns), BrowseName = new QualifiedName("Raise", ns),
            DisplayName = new LocalizedText("Raise"), ReferenceTypeId = ReferenceTypeIds.HasComponent,
            Executable = true, UserExecutable = true
        };
        method.InputArguments = Arguments(method, BrowseNames.InputArguments, ns, new[]
        {
            new Argument { Name = "Iteration", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
            new Argument { Name = "Count", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
            new Argument { Name = "Filtered", DataType = DataTypeIds.Boolean, ValueRank = ValueRanks.Scalar }
        });
        method.OutputArguments = Arguments(method, BrowseNames.OutputArguments, ns,
            new[] { new Argument { Name = "Count", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar } });
        method.OnCallMethod2Async = async (context, _, _, inputs, outputs, token) =>
        {
            var iteration = inputs[0].GetInt32();
            var count = inputs[1].GetInt32();
            var filtered = inputs[2].GetBoolean();
            if (iteration < 0 || count is not (1 or 100 or TransportContract.VariableCount)) return StatusCodes.BadInvalidArgument;
            var total = filtered ? count * 2 : count;
            for (var index = 0; index < total; index++)
            {
                token.ThrowIfCancellationRequested();
                var value = new BaseEventState(source);
                value.Initialize(context, source, EventSeverity.Medium, new LocalizedText(TransportContract.EventMessage(index, _workload)));
                value.EventId!.Value = ByteString.From(TransportContract.EventId(iteration, index));
                value.SourceNode!.Value = source.NodeId;
                value.SourceName!.Value = TransportContract.EventSourceName;
                value.Time!.Value = new DateTimeUtc(TransportContract.EventTime(iteration, index));
                value.ReceiveTime!.Value = value.Time.Value;
                value.Severity!.Value = filtered && (index & 1) != 0 ? TransportContract.EventLowSeverity : TransportContract.EventHighSeverity;
                await source.ReportEventAsync(context, value, token);
            }
            outputs[0] = Variant.From(total);
            return ServiceResult.Good;
        };
        source.AddChild(method);
        await AddPredefinedNodeAsync(SystemContext, source, cancellationToken);
        await AddRootNotifierAsync(source, cancellationToken);
    }

    /// <summary>仅显式声明的历史节点走归档，普通变量继续由官方默认服务处理。</summary>
    protected override IHistorianProvider? GetHistorianProvider(NodeState node)
        => _history != null && (node == _history.Raw || node == _history.Aggregate || node == _history.Events)
            ? _history.Provider : base.GetHistorianProvider(node);

    /// <summary>基类完整排空后释放可选归档，异常时仍完成自有资源清理。</summary>
    protected override async ValueTask DisposeAsyncCore()
    {
        try { await base.DisposeAsyncCore().ConfigureAwait(false); }
        finally { _history?.Dispose(); _history = null; }
    }

    /// <summary>参数使用官方静态结构构造器，标准属性属于零命名空间。</summary>
    private static PropertyState<ArrayOf<Argument>> Arguments(MethodState method, string name, ushort ns, Argument[] arguments)
    {
        method.NodeId.TryGetValue(out string identity);
        return new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
        {
            NodeId = new NodeId(identity + "." + name, ns), BrowseName = new QualifiedName(name), DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty, TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = DataTypeIds.Argument, ValueRank = ValueRanks.OneDimension, AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead, Value = arguments, StatusCode = StatusCodes.Good, Timestamp = DateTimeUtc.Now
        };
    }
}
