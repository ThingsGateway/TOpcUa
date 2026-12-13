using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>独立历史负载仅安装真实归档节点，普通服务负载不承担这些可选节点的成本。</summary>
internal static class CandidateHistoryModel
{
    /// <summary>使用地址空间实际命名空间，原始 Double 和聚合 Int32 的声明分别固定。</summary>
    internal static void Install(UaServer server, string workload)
    {
        var ns = server.AddressSpace.RegisterNamespace(TransportContract.ModelUri);
        if (HistoryContract.IsEvent(workload))
        {
            var id = new UaNodeId(HistoryContract.EventNodeName, ns);
            server.AddressSpace.AddNode(new UaNode(id, NodeClass.Object, new UaQualifiedName(ns, HistoryContract.EventNodeName),
                new UaLocalizedText(HistoryContract.EventNodeName), typeDefinition: UaNodeIds.BaseObjectType,
                eventNotifier: EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite));
            server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, id);
            return;
        }
        Add(server, ns, HistoryContract.NodeName, UaNodeIds.Double, UaVariant.FromDouble(0));
        Add(server, ns, HistoryContract.AggregateNodeName, UaNodeIds.Int32, UaVariant.FromInt32(0));
    }

    /// <summary>历史写入不改变当前值，权限显式开放原始历史读取与更新。</summary>
    private static void Add(UaServer server, ushort ns, string name, UaNodeId dataType, UaVariant initial)
    {
        var id = new UaNodeId(name, ns);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(ns, name), new UaLocalizedText(name),
            dataType, new UaDataValue(initial), typeDefinition: UaNodeIds.BaseDataVariableType,
            options: new UaNodeOptions
            {
                Historizing = true,
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite
            }));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, id);
    }
}
