using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>使用官方异步节点管理器实现独立业务图和方法，保持真实标准服务器请求路径。</summary>
internal sealed class ReferenceModel : AsyncCustomNodeManager
{
    /// <summary>负载决定是否安装历史节点及其有界归档容量。</summary>
    private readonly string _workload;

    /// <summary>归档仅属于本节点管理器，退出时在基类排空后释放。</summary>
    private ReferenceHistoryModel? _history;

    /// <summary>只保留当前监控项的观察引用，删除时同步清除，避免记录污染后续操作。</summary>
    private readonly Dictionary<int, MonitoredItem> _monitoredQueues = new();

    /// <summary>观察目录的锁与监控项本身的入队锁分开，持锁期间不改变原队列。</summary>
    private readonly object _monitorGate = new();

    /// <summary>读取官方原入队锁，确保最后值的提交已经完成。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_lock")]
    private static extern ref Lock GetQueueLock(MonitoredItem item);

    /// <summary>官方最后值在原队列接纳后更新，仅用于观察完成边界。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_lastValue")]
    private static extern ref DataValue GetQueueValue(MonitoredItem item);

    /// <summary>登记真实原监控项，节点名称只用于找到本模型的独占分区。</summary>
    protected override void OnMonitoredItemCreated(ServerSystemContext context, NodeHandle handle,
        ISampledDataChangeMonitoredItem monitoredItem)
    {
        if ((_workload == "RecoveryNotifications" || MonitorContract.IsWorkload(_workload)) && handle.NodeId.TryGetValue(out string? name)
            && name.StartsWith("Value.", StringComparison.Ordinal) && int.TryParse(name.AsSpan(6), out var index))
            lock (_monitorGate) _monitoredQueues.Add(index, (MonitoredItem)monitoredItem);
    }

    /// <summary>删除后释放观察引用，下一次创建必须绑定新的监控实例。</summary>
    protected override ValueTask OnMonitoredItemDeletedAsync(ServerSystemContext context, NodeHandle handle,
        ISampledDataChangeMonitoredItem monitoredItem, CancellationToken cancellationToken = default)
    {
        if ((_workload == "RecoveryNotifications" || MonitorContract.IsWorkload(_workload)) && handle.NodeId.TryGetValue(out string? name)
            && name.StartsWith("Value.", StringComparison.Ordinal) && int.TryParse(name.AsSpan(6), out var index))
            lock (_monitorGate) _monitoredQueues.Remove(index);
        return ValueTask.CompletedTask;
    }

    /// <summary>持有每个原监控项的入队锁，确认本批全部值已提交后才释放业务屏障。</summary>
    private bool MonitorCommitted(int iteration, int write, int first, int count)
    {
        lock (_monitorGate)
            for (var index = 0; index < count; index++)
            {
                if (!_monitoredQueues.TryGetValue(first + index, out var item)) return false;
                lock (GetQueueLock(item))
                    if (GetQueueValue(item).WrappedValue.GetDouble() != (write < 0
                        ? TransportContract.Value(iteration, index) : MonitorContract.Value(iteration, write, index))) return false;
            }
        return true;
    }

    /// <summary>管理器及其命名空间仅属于本次服务器进程。</summary>
    internal ReferenceModel(IServerInternal server, ApplicationConfiguration configuration, string workload)
        : base(server, configuration, TransportContract.ModelUri, ModelContract.NamespaceUri)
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
        if (ModelContract.IsWorkload(_workload))
        {
            using var stream = new System.IO.MemoryStream(ModelContract.NodeSetFor(_workload), false);
            var nodes = new NodeStateCollection();
            Opc.Ua.Export.UANodeSet.Read(stream)!.Import(SystemContext, nodes, linkParentChild: true);
            if (ModelContract.LegacyDictionary)
                foreach (var node in nodes)
                    if (node is DataTypeState type && type.NodeId.TryGetValue(out uint number)
                        && (number == 1001 || number >= 1006))
                        type.DataTypeDefinition = ExtensionObject.Null;
            foreach (var node in nodes) await AddPredefinedNodeAsync(SystemContext, node, PredefinedNodeRegistration.TopLevel, cancellationToken);
            var modelNs = NamespaceIndexes[1];
            for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
            {
                var name = FanoutContract.OwnedName(ModelContract.RuntimeVariable, clientIndex);
                var value = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId(name, modelNs),
                    BrowseName = new QualifiedName(name, modelNs),
                    DisplayName = new LocalizedText(name),
                    TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                    DataType = DataTypeIds.BaseDataType,
                    ValueRank = ValueRanks.Any,
                    AccessLevel = AccessLevels.CurrentReadOrWrite,
                    UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                    Value = Variant.From(0),
                    StatusCode = StatusCodes.Good,
                    Timestamp = DateTimeUtc.Now
                };
                value.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                await AddPredefinedNodeAsync(SystemContext, value, PredefinedNodeRegistration.TopLevel, cancellationToken);
            }
        }
        if (_workload == "RecoveryNotifications" || MonitorContract.IsWorkload(_workload))
        {
            RecoverySampling.Initialize();
            RecoverySampling.MonitorCommitted = MonitorCommitted;
        }
        if (PersistenceContract.IsWorkload(_workload)) RecoverySampling.Initialize(preserveValues: true);
        var values = new BaseObjectState(null)
        {
            NodeId = new NodeId(TransportContract.ValuesName, ns),
            BrowseName = new QualifiedName(TransportContract.ValuesName, ns),
            DisplayName = new LocalizedText(TransportContract.ValuesName),
            TypeDefinitionId = ObjectTypeIds.FolderType
        };
        values.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        await AddPredefinedNodeAsync(SystemContext, values, PredefinedNodeRegistration.TopLevel, cancellationToken);
        for (var index = 0; index < FanoutContract.ModelNodeCount; index++)
        {
            var name = TransportContract.VariableName(index);
            var variable = new BaseDataVariableState(null)
            {
                NodeId = new NodeId(name, ns),
                BrowseName = new QualifiedName(name, ns),
                DisplayName = new LocalizedText(name),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Value = Variant.From(TransportContract.Value(0, index)),
                StatusCode = StatusCodes.Good,
                Timestamp = DateTimeUtc.Now
            };
            if (_workload == "SecurityPermissions")
            {
                variable.WriteMask = AttributeWriteMask.RolePermissions;
                variable.UserWriteMask = AttributeWriteMask.RolePermissions;
                variable.RolePermissions = ReferenceSecurity.Permissions(true, true);
            }
            if (_workload == "RecoveryNotifications" || MonitorContract.IsWorkload(_workload) || PersistenceContract.IsWorkload(_workload))
            {
                var position = index;
                variable.OnSimpleReadValue = (ISystemContext _, NodeState _, ref Variant value) =>
                {
                    value = Variant.From(RecoverySampling.Read(position));
                    return ServiceResult.Good;
                };
                variable.OnSimpleWriteValue = (ISystemContext _, NodeState _, ref Variant value) =>
                {
                    RecoverySampling.Write(position, value.GetDouble());
                    return ServiceResult.Good;
                };
            }
            variable.AddReference(ReferenceTypeIds.Organizes, true, values.NodeId);
            await AddPredefinedNodeAsync(SystemContext, variable, PredefinedNodeRegistration.TopLevel, cancellationToken);
        }
        if (LiveAggregateContract.IsWorkload(_workload))
        {
            var signal = new BaseDataVariableState(null)
            {
                NodeId = new NodeId(LiveAggregateContract.NodeName, ns),
                BrowseName = new QualifiedName(LiveAggregateContract.NodeName, ns),
                DisplayName = new LocalizedText(LiveAggregateContract.NodeName),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                DataType = DataTypeIds.Int32,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentReadOrWrite | AccessLevels.TimestampWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite | AccessLevels.TimestampWrite,
                Value = Variant.From(0),
                StatusCode = StatusCodes.Good,
                Timestamp = DateTimeUtc.Now
            };
            signal.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
            await AddPredefinedNodeAsync(SystemContext, signal, PredefinedNodeRegistration.TopLevel, cancellationToken);
            if (_workload == "LiveAggregate.AnnotationCount")
            {
                // 官方计算器收到的每个数据样本都是独立注释数组，禁止借用父变量数值。
                var annotations = new BaseDataVariableState(signal)
                {
                    NodeId = new NodeId(LiveAggregateContract.AnnotationNodeName, ns),
                    BrowseName = new QualifiedName("Annotations"),
                    DisplayName = new LocalizedText("Annotations"),
                    TypeDefinitionId = VariableTypeIds.PropertyType,
                    DataType = DataTypeIds.Annotation,
                    ValueRank = ValueRanks.OneDimension,
                    AccessLevel = AccessLevels.CurrentReadOrWrite | AccessLevels.TimestampWrite,
                    UserAccessLevel = AccessLevels.CurrentReadOrWrite | AccessLevels.TimestampWrite,
                    Value = Variant.From(ArrayOf<ExtensionObject>.Empty),
                    StatusCode = StatusCodes.Good,
                    Timestamp = DateTimeUtc.Now
                };
                signal.AddChild(annotations);
                await AddPredefinedNodeAsync(SystemContext, annotations, PredefinedNodeRegistration.TopLevel, cancellationToken);
            }
        }
        var calculator = new BaseObjectState(null)
        {
            NodeId = new NodeId(TransportContract.CalculatorName, ns),
            BrowseName = new QualifiedName(TransportContract.CalculatorName, ns),
            DisplayName = new LocalizedText(TransportContract.CalculatorName),
            TypeDefinitionId = ObjectTypeIds.BaseObjectType
        };
        calculator.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        var method = new MethodState(calculator)
        {
            NodeId = new NodeId(TransportContract.AddName, ns),
            BrowseName = new QualifiedName("Add", ns),
            DisplayName = new LocalizedText("Add"),
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            Executable = true,
            UserExecutable = true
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
        if (_workload == "TokenOverlap" || FaultContract.Enabled || _workload == "HostingRecovery")
        {
            for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
            {
                var barrier = new ChannelBarrier();
                var name = FanoutContract.OwnedName(ChannelBarrier.MethodName, clientIndex);
                var heldMethod = new MethodState(calculator)
                {
                    NodeId = new NodeId(name, ns),
                    BrowseName = new QualifiedName("ChannelBarrier", ns),
                    DisplayName = new LocalizedText("ChannelBarrier"),
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    Executable = true,
                    UserExecutable = true
                };
                heldMethod.InputArguments = Arguments(heldMethod, BrowseNames.InputArguments, ns, new[]
                {
                    new Argument { Name = "Operation", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
                    new Argument { Name = "Iteration", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar }
                });
                heldMethod.OutputArguments = Arguments(heldMethod, BrowseNames.OutputArguments, ns,
                    new[] { new Argument { Name = "Iteration", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar } });
                heldMethod.OnCallMethod2Async = async (_, _, _, inputs, outputs, token) =>
                {
                    outputs[0] = Variant.From(await barrier.InvokeAsync(inputs[0].GetInt32(), inputs[1].GetInt32(), token));
                    return ServiceResult.Good;
                };
                calculator.AddChild(heldMethod);
            }
        }
        if (_workload == "RecoveryNotifications")
        {
            var barrier = new MethodState(calculator)
            {
                NodeId = new NodeId(RecoverySampling.MethodName, ns),
                BrowseName = new QualifiedName("AwaitSampling", ns),
                DisplayName = new LocalizedText("AwaitSampling"),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                Executable = true,
                UserExecutable = true
            };
            barrier.InputArguments = Arguments(barrier, BrowseNames.InputArguments, ns, new[]
            {
                new Argument { Name = "Iteration", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
                new Argument { Name = "Count", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar }
            });
            barrier.OutputArguments = Arguments(barrier, BrowseNames.OutputArguments, ns,
                new[] { new Argument { Name = "Count", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar } });
            barrier.OnCallMethod2Async = static async (_, _, _, inputs, outputs, token) =>
            {
                outputs[0] = Variant.From(await RecoverySampling.WaitAsync(inputs[0].GetInt32(), inputs[1].GetInt32(), token));
                return ServiceResult.Good;
            };
            calculator.AddChild(barrier);
        }
        if (MonitorContract.IsWorkload(_workload))
        {
            RecoverySampling.MonitorCommitted = MonitorCommitted;
            var barrier = new MethodState(calculator)
            {
                NodeId = new NodeId(MonitorContract.SamplingMethod, ns),
                BrowseName = new QualifiedName("AwaitMonitorSampling", ns),
                DisplayName = new LocalizedText("AwaitMonitorSampling"),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                Executable = true,
                UserExecutable = true
            };
            barrier.InputArguments = Arguments(barrier, BrowseNames.InputArguments, ns, new[]
            {
                new Argument { Name = "Iteration", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
                new Argument { Name = "Write", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
                new Argument { Name = "First", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
                new Argument { Name = "Count", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar }
            });
            barrier.OutputArguments = Arguments(barrier, BrowseNames.OutputArguments, ns,
                new[] { new Argument { Name = "Count", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar } });
            barrier.OnCallMethod2Async = static async (_, _, _, inputs, outputs, token) =>
            {
                outputs[0] = Variant.From(await RecoverySampling.WaitMonitorAsync(inputs[0].GetInt32(), inputs[1].GetInt32(),
                    inputs[2].GetInt32(), inputs[3].GetInt32(), token));
                return ServiceResult.Good;
            };
            calculator.AddChild(barrier);
        }
        await AddPredefinedNodeAsync(SystemContext, calculator, PredefinedNodeRegistration.TopLevel, cancellationToken);
        if (TransportContract.IsEventWorkload(_workload))
            for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
                await InstallEventsAsync(ns, clientIndex, cancellationToken);
        if (ConditionContract.IsWorkload(_workload))
            for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
                await InstallConditionAsync(ns, clientIndex, cancellationToken);
        if (HistoryContract.IsWorkload(_workload))
        {
            _history = new ReferenceHistoryModel(ns, _workload);
            if (_history.Events != null) await AddPredefinedNodeAsync(SystemContext, _history.Events, PredefinedNodeRegistration.TopLevel, cancellationToken);
            else
            {
                await AddPredefinedNodeAsync(SystemContext, _history.Raw!, PredefinedNodeRegistration.TopLevel, cancellationToken);
                await AddPredefinedNodeAsync(SystemContext, _history.Aggregate!, PredefinedNodeRegistration.TopLevel, cancellationToken);
            }
        }
        await AddReverseReferencesAsync(externalReferences, cancellationToken);
    }

    /// <summary>每个客户端安装独立官方条件实例，标准方法由官方节点状态处理。</summary>
    private async ValueTask InstallConditionAsync(ushort ns, int clientIndex, CancellationToken cancellationToken)
    {
        var sourceName = FanoutContract.OwnedName(ConditionContract.Source, clientIndex);
        var alarmName = FanoutContract.OwnedName(ConditionContract.Alarm, clientIndex);
        var methodName = FanoutContract.OwnedName(ConditionContract.Change, clientIndex);
        var source = new BaseObjectState(null)
        {
            NodeId = new NodeId(sourceName, ns),
            BrowseName = new QualifiedName(sourceName, ns),
            DisplayName = new LocalizedText(sourceName),
            TypeDefinitionId = ObjectTypeIds.BaseObjectType,
            EventNotifier = EventNotifiers.SubscribeToEvents
        };
        source.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        var alarm = new ReferenceCondition(new ReferenceTelemetry(), source);
        alarm.Create(SystemContext, new NodeId(alarmName, ns), new QualifiedName(alarmName, ns), new LocalizedText(alarmName), true);
        alarm.MaxTimeShelved!.Value = 28800000d;
        alarm.TypeDefinitionId = ObjectTypeIds.OffNormalAlarmType;
        alarm.EventType!.Value = ObjectTypeIds.OffNormalAlarmType;
        source.AddChild(alarm);
        source.AddReference(ReferenceTypeIds.HasCondition, false, alarm.NodeId);
        alarm.SourceNode!.Value = source.NodeId;
        alarm.SourceName!.Value = sourceName;
        alarm.ConditionName!.Value = alarmName;
        alarm.AutoReportStateChanges = true;
        alarm.OnAcknowledge = static (_, condition, eventId, _) => condition.GetBranch(eventId) != null || condition.EventId!.Value == eventId
            ? ServiceResult.Good : StatusCodes.BadEventIdUnknown;
        alarm.OnConfirm = static (_, condition, eventId, _) => condition.GetBranch(eventId) != null || condition.EventId!.Value == eventId
            ? ServiceResult.Good : StatusCodes.BadEventIdUnknown;
        // 设备回调交回官方状态机执行搁置和定时恢复，不替代标准方法。
        alarm.OnShelve = static (context, condition, shelving, oneShot, duration) =>
        {
            condition.SetShelvingState(context, shelving, oneShot, duration);
            return ServiceResult.Good;
        };
        alarm.SetEnableState(SystemContext, true);
        alarm.SetAcknowledgedState(SystemContext, true);
        alarm.SetConfirmedState(SystemContext, true);
        alarm.SetSeverity(SystemContext, EventSeverity.Medium);
        var method = new MethodState(source)
        {
            NodeId = new NodeId(methodName, ns),
            BrowseName = new QualifiedName("Change", ns),
            DisplayName = new LocalizedText("Change"),
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            Executable = true,
            UserExecutable = true
        };
        method.InputArguments = Arguments(method, BrowseNames.InputArguments, ns, new[]
            { new Argument { Name = "Active", DataType = DataTypeIds.Boolean, ValueRank = ValueRanks.Scalar } });
        method.OutputArguments = Arguments(method, BrowseNames.OutputArguments, ns, Array.Empty<Argument>());
        method.OnCallMethod2 = (context, _, _, inputs, _) => { alarm.Change(context, inputs[0].GetBoolean()); return ServiceResult.Good; };
        source.AddChild(method);
        await AddPredefinedNodeAsync(SystemContext, source, PredefinedNodeRegistration.TopLevel, cancellationToken);
        await AddRootNotifierAsync(source, cancellationToken);
    }

    /// <summary>官方事件由独立BaseEventState生成，完整经历真实节点管理器及订阅发布。</summary>
    private async ValueTask InstallEventsAsync(ushort ns, int clientIndex, CancellationToken cancellationToken)
    {
        var source = new BaseObjectState(null)
        {
            NodeId = new NodeId(FanoutContract.OwnedName(TransportContract.EventSourceName, clientIndex), ns),
            BrowseName = new QualifiedName(TransportContract.EventSourceName, ns),
            DisplayName = new LocalizedText(TransportContract.EventSourceName),
            TypeDefinitionId = ObjectTypeIds.BaseObjectType,
            EventNotifier = EventNotifiers.SubscribeToEvents
        };
        source.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        var method = new MethodState(source)
        {
            NodeId = new NodeId(FanoutContract.OwnedName(TransportContract.RaiseEventsName, clientIndex), ns),
            BrowseName = new QualifiedName("Raise", ns),
            DisplayName = new LocalizedText("Raise"),
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            Executable = true,
            UserExecutable = true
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
        await AddPredefinedNodeAsync(SystemContext, source, PredefinedNodeRegistration.TopLevel, cancellationToken);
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
            NodeId = new NodeId(identity + "." + name, ns),
            BrowseName = new QualifiedName(name),
            DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty,
            TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = DataTypeIds.Argument,
            ValueRank = ValueRanks.OneDimension,
            AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead,
            Value = arguments,
            StatusCode = StatusCodes.Good,
            Timestamp = DateTimeUtc.Now
        };
    }
}
