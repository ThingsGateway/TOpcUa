using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>为真实网络负载安装一千个独立变量和有参数元数据的求和方法。</summary>
internal static class CandidateModel
{
    /// <summary>按实际URI登记模型；可浏览变量图和可调用方法使用相同确定性业务合同。</summary>
    internal static void Install(UaServer server, string workload)
    {
        if (workload == "RecoveryNotifications" || MonitorContract.IsWorkload(workload)) RecoverySampling.Initialize();
        if (PersistenceContract.IsWorkload(workload)) RecoverySampling.Initialize(preserveValues: true);
        if (ModelContract.IsWorkload(workload))
        {
            server.AddressSpace.InstallNodeSets(new[] { UaNodeSet.Parse(ModelContract.NodeSetFor(workload)) });
            var modelNs = server.AddressSpace.RegisterNamespace(ModelContract.NamespaceUri);
            for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
            {
                var name = FanoutContract.OwnedName(ModelContract.RuntimeVariable, clientIndex);
                var modelId = new UaNodeId(name, modelNs);
                server.AddressSpace.AddNode(new UaNode(modelId, NodeClass.Variable,
                    new UaQualifiedName(modelNs, name), new UaLocalizedText(name),
                    UaNodeIds.BaseDataType, new UaDataValue(UaVariant.FromInt32(0)), writable: true, valueRank: UaValueRanks.Any,
                    typeDefinition: UaNodeIds.BaseDataVariableType));
                server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, modelId);
            }
        }
        var ns = server.AddressSpace.RegisterNamespace(TransportContract.ModelUri);
        var values = new UaNodeId(TransportContract.ValuesName, ns);
        server.AddressSpace.AddNode(new UaNode(values, NodeClass.Object, new UaQualifiedName(ns, TransportContract.ValuesName),
            new UaLocalizedText(TransportContract.ValuesName), typeDefinition: UaNodeIds.FolderType));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, values);
        for (var index = 0; index < FanoutContract.ModelNodeCount; index++)
        {
            var name = TransportContract.VariableName(index);
            var id = new UaNodeId(name, ns);
            server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(ns, name), new UaLocalizedText(name),
                UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(TransportContract.Value(0, index))),
                writable: true, typeDefinition: UaNodeIds.BaseDataVariableType,
                options: workload == "RecoveryNotifications" || MonitorContract.IsWorkload(workload) || PersistenceContract.IsWorkload(workload) ? CandidateSampling.Create(index)
                    : workload == "SecurityPermissions" ? new UaNodeOptions
                    {
                        WriteMask = (uint)AttributeWriteMask.RolePermissions,
                        UserWriteMask = (uint)AttributeWriteMask.RolePermissions,
                        RolePermissions = CandidateSecurity.Permissions(true, true)
                    } : null));
            server.AddressSpace.AddReference(values, UaNodeIds.Organizes, id);
        }
        var calculator = new UaNodeId(TransportContract.CalculatorName, ns);
        server.AddressSpace.AddNode(new UaNode(calculator, NodeClass.Object, new UaQualifiedName(ns, TransportContract.CalculatorName),
            new UaLocalizedText(TransportContract.CalculatorName), typeDefinition: UaNodeIds.BaseObjectType));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, calculator);
        var method = new UaMethod(new[]
        {
            new Argument { Name = "Left", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
            new Argument { Name = "Right", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar }
        }, new[] { new Argument { Name = "Sum", DataType = UaNodeIds.Int64, ValueRank = UaValueRanks.Scalar } },
        static (context, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new CallMethodResult
            {
                OutputArguments = new[] { UaVariant.FromInt64((long)context.InputArguments.Span[0].GetInt32() + context.InputArguments.Span[1].GetInt32()) }
            });
        });
        server.AddressSpace.AddMethod(calculator, new UaNode(new UaNodeId(TransportContract.AddName, ns), NodeClass.Method,
            new UaQualifiedName(ns, "Add"), new UaLocalizedText("Add"), method: method),
            new UaNodeId(TransportContract.AddName + ".InputArguments", ns), new UaNodeId(TransportContract.AddName + ".OutputArguments", ns));
        if (workload == "TokenOverlap" || FaultContract.Enabled || workload == "HostingRecovery")
            for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
                InstallChannelBarrier(server, calculator, ns, clientIndex);
        if (workload == "RecoveryNotifications")
        {
            CandidateSampling.ObserveQueues(server);
            var barrier = new UaMethod(new[]
            {
                new Argument { Name = "Iteration", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
                new Argument { Name = "Count", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar }
            }, new[] { new Argument { Name = "Count", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } },
            static async (context, token) => new CallMethodResult
            {
                OutputArguments = new[] { UaVariant.FromInt32(
                await RecoverySampling.WaitAsync(context.InputArguments.Span[0].GetInt32(), context.InputArguments.Span[1].GetInt32(), token)) }
            });
            server.AddressSpace.AddMethod(calculator, new UaNode(new UaNodeId(RecoverySampling.MethodName, ns), NodeClass.Method,
                new UaQualifiedName(ns, "AwaitSampling"), new UaLocalizedText("AwaitSampling"), method: barrier),
                new UaNodeId(RecoverySampling.MethodName + ".InputArguments", ns), new UaNodeId(RecoverySampling.MethodName + ".OutputArguments", ns));
        }
        if (MonitorContract.IsWorkload(workload))
        {
            CandidateSampling.ObserveQueues(server);
            var barrier = new UaMethod(new[]
            {
                new Argument { Name = "Iteration", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
                new Argument { Name = "Write", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
                new Argument { Name = "First", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
                new Argument { Name = "Count", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar }
            }, new[] { new Argument { Name = "Count", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } },
            static async (context, token) => new CallMethodResult
            {
                OutputArguments = new[] { UaVariant.FromInt32(
                await RecoverySampling.WaitMonitorAsync(context.InputArguments.Span[0].GetInt32(), context.InputArguments.Span[1].GetInt32(),
                    context.InputArguments.Span[2].GetInt32(), context.InputArguments.Span[3].GetInt32(), token)) }
            });
            server.AddressSpace.AddMethod(calculator, new UaNode(new UaNodeId(MonitorContract.SamplingMethod, ns), NodeClass.Method,
                new UaQualifiedName(ns, "AwaitMonitorSampling"), new UaLocalizedText("AwaitMonitorSampling"), method: barrier),
                new UaNodeId(MonitorContract.SamplingMethod + ".InputArguments", ns), new UaNodeId(MonitorContract.SamplingMethod + ".OutputArguments", ns));
        }
        if (LiveAggregateContract.IsWorkload(workload))
        {
            var id = new UaNodeId(LiveAggregateContract.NodeName, ns);
            server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable,
                new UaQualifiedName(ns, LiveAggregateContract.NodeName), new UaLocalizedText(LiveAggregateContract.NodeName),
                UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0)), writable: true,
                typeDefinition: UaNodeIds.BaseDataVariableType,
                options: new UaNodeOptions
                {
                    AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite
                    | AccessLevelType.TimestampWrite,
                    UserAccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite
                    | AccessLevelType.TimestampWrite
                }));
            server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, id);
            if (workload == "LiveAggregate.AnnotationCount")
            {
                // 注释属性通过真实 Write 和采样进入聚合，父变量普通数值不参与计数。
                var annotations = new UaNodeId(LiveAggregateContract.AnnotationNodeName, ns);
                server.AddressSpace.AddNode(new UaNode(annotations, NodeClass.Variable,
                    new UaQualifiedName(0, "Annotations"), new UaLocalizedText("Annotations"), new UaNodeId(UaDataTypeIds.Annotation),
                    new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, System.Array.Empty<UaExtensionObject>(), true)),
                    valueRank: UaValueRanks.OneDimension, writable: true, typeDefinition: UaNodeIds.PropertyType,
                    options: new UaNodeOptions
                    {
                        AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite | AccessLevelType.TimestampWrite,
                        UserAccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite | AccessLevelType.TimestampWrite
                    }));
                server.AddressSpace.AddReference(id, UaNodeIds.HasProperty, annotations);
            }
        }
        if (TransportContract.IsEventWorkload(workload))
            for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
                InstallEvents(server, ns, workload, clientIndex);
        if (ConditionContract.IsWorkload(workload))
            for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
                InstallCondition(server, ns, clientIndex);
    }

    /// <summary>挂起请求与控制请求共用真实通道，服务器不代替产品进行续期。</summary>
    private static void InstallChannelBarrier(UaServer server, UaNodeId calculator, ushort ns, int clientIndex)
    {
        var barrier = new ChannelBarrier();
        var name = FanoutContract.OwnedName(ChannelBarrier.MethodName, clientIndex);
        var method = new UaMethod(new[]
        {
            new Argument { Name = "Operation", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
            new Argument { Name = "Iteration", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar }
        }, new[] { new Argument { Name = "Iteration", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } },
        async (context, token) => new CallMethodResult
        {
            OutputArguments = new[] { UaVariant.FromInt32(
            await barrier.InvokeAsync(context.InputArguments.Span[0].GetInt32(), context.InputArguments.Span[1].GetInt32(), token)) }
        });
        server.AddressSpace.AddMethod(calculator, new UaNode(new UaNodeId(name, ns), NodeClass.Method,
            new UaQualifiedName(ns, "ChannelBarrier"), new UaLocalizedText("ChannelBarrier"), method: method),
            new UaNodeId(name + ".InputArguments", ns), new UaNodeId(name + ".OutputArguments", ns));
    }

    /// <summary>控制方法只改变真实条件输入，确认、分支、刷新及重传全部经过标准服务。</summary>
    private static void InstallCondition(UaServer server, ushort ns, int clientIndex)
    {
        var sourceName = FanoutContract.OwnedName(ConditionContract.Source, clientIndex);
        var alarmName = FanoutContract.OwnedName(ConditionContract.Alarm, clientIndex);
        var methodName = FanoutContract.OwnedName(ConditionContract.Change, clientIndex);
        var source = new UaNodeId(sourceName, ns);
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new UaQualifiedName(ns, sourceName),
            new UaLocalizedText(sourceName), typeDefinition: UaNodeIds.BaseObjectType, eventNotifier: EventNotifierType.SubscribeToEvents));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, source);
        var alarm = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new UaNodeId(alarmName, ns),
            Name = alarmName,
            SourceNode = source,
            RequiresConfirmation = true
        });
        var method = new UaMethod(new[] { new Argument { Name = "Active", DataType = UaNodeIds.Boolean, ValueRank = UaValueRanks.Scalar } },
            System.Array.Empty<Argument>(), (context, token) =>
            {
                token.ThrowIfCancellationRequested();
                alarm.SetActive(context.InputArguments.Span[0].GetBoolean());
                return ValueTask.FromResult(new CallMethodResult());
            });
        server.AddressSpace.AddMethod(source, new UaNode(new UaNodeId(methodName, ns), NodeClass.Method,
            new UaQualifiedName(ns, "Change"), new UaLocalizedText("Change"), method: method),
            new UaNodeId(methodName + ".InputArguments", ns), new UaNodeId(methodName + ".OutputArguments", ns));
    }

    /// <summary>方法每次生成新的完整事件，过滤和重传通过真实订阅服务执行。</summary>
    private static void InstallEvents(UaServer server, ushort ns, string workload, int clientIndex)
    {
        var sourceName = FanoutContract.OwnedName(TransportContract.EventSourceName, clientIndex);
        var methodName = FanoutContract.OwnedName(TransportContract.RaiseEventsName, clientIndex);
        var source = new UaNodeId(sourceName, ns);
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new UaQualifiedName(ns, TransportContract.EventSourceName),
            new UaLocalizedText(TransportContract.EventSourceName), typeDefinition: UaNodeIds.BaseObjectType,
            eventNotifier: EventNotifierType.SubscribeToEvents));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, source);
        var method = new UaMethod(new[]
        {
            new Argument { Name = "Iteration", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
            new Argument { Name = "Count", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
            new Argument { Name = "Filtered", DataType = UaNodeIds.Boolean, ValueRank = UaValueRanks.Scalar }
        }, new[] { new Argument { Name = "Count", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } },
        (context, cancellationToken) =>
        {
            var iteration = context.InputArguments.Span[0].GetInt32();
            var count = context.InputArguments.Span[1].GetInt32();
            var filtered = context.InputArguments.Span[2].GetBoolean();
            if (iteration < 0 || count is not (1 or 100 or TransportContract.VariableCount))
                throw new UaException(UaStatusCodes.BadInvalidArgument, "The event batch is invalid.");
            var total = filtered ? count * 2 : count;
            for (var index = 0; index < total; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var time = TransportContract.EventTime(iteration, index);
                server.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, source, TransportContract.EventSourceName, time,
                    new UaLocalizedText(TransportContract.EventMessage(index, workload)),
                    filtered && (index & 1) != 0 ? TransportContract.EventLowSeverity : TransportContract.EventHighSeverity,
                    receiveTime: time, eventId: TransportContract.EventId(iteration, index)));
            }
            return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { UaVariant.FromInt32(total) } });
        });
        server.AddressSpace.AddMethod(source, new UaNode(new UaNodeId(methodName, ns), NodeClass.Method,
            new UaQualifiedName(ns, "Raise"), new UaLocalizedText("Raise"), method: method),
            new UaNodeId(methodName + ".InputArguments", ns), new UaNodeId(methodName + ".OutputArguments", ns));
    }
}
