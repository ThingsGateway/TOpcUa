using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>为真实网络负载安装一千个独立变量和有参数元数据的求和方法。</summary>
internal static class CandidateModel
{
    /// <summary>按实际URI登记模型；可浏览变量图和可调用方法使用相同确定性业务合同。</summary>
    internal static void Install(UaServer server, string workload)
    {
        var ns = server.AddressSpace.RegisterNamespace(TransportContract.ModelUri);
        var values = new UaNodeId(TransportContract.ValuesName, ns);
        server.AddressSpace.AddNode(new UaNode(values, NodeClass.Object, new UaQualifiedName(ns, TransportContract.ValuesName),
            new UaLocalizedText(TransportContract.ValuesName), typeDefinition: UaNodeIds.FolderType));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, values);
        for (var index = 0; index < TransportContract.VariableCount; index++)
        {
            var name = TransportContract.VariableName(index);
            var id = new UaNodeId(name, ns);
            server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(ns, name), new UaLocalizedText(name),
                UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(TransportContract.Value(0, index))),
                writable: true, typeDefinition: UaNodeIds.BaseDataVariableType));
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
        if (TransportContract.IsEventWorkload(workload)) InstallEvents(server, ns, workload);
    }

    /// <summary>方法每次生成新的完整事件，过滤和重传通过真实订阅服务执行。</summary>
    private static void InstallEvents(UaServer server, ushort ns, string workload)
    {
        var source = new UaNodeId(TransportContract.EventSourceName, ns);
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
        server.AddressSpace.AddMethod(source, new UaNode(new UaNodeId(TransportContract.RaiseEventsName, ns), NodeClass.Method,
            new UaQualifiedName(ns, "Raise"), new UaLocalizedText("Raise"), method: method),
            new UaNodeId(TransportContract.RaiseEventsName + ".InputArguments", ns), new UaNodeId(TransportContract.RaiseEventsName + ".OutputArguments", ns));
    }
}
