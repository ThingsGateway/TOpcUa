using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>独立历史夹具只安装声明，运行时地址空间与显式历史provider分别拥有自己的状态。</summary>
internal static class IndependentHistoryModel
{
    /// <summary>历史访问不会改变变量当前值，节点按真实样例业务命名空间公开。</summary>
    internal static void Install(UaServer server)
    {
        var id = new UaNodeId("History", 1);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "History"), new UaLocalizedText("History"),
            UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(0)), options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite,
                Historizing = true
            }));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, id);
        var notifier = new UaNodeId("HistoryEvents", 1);
        server.AddressSpace.AddNode(new UaNode(notifier, NodeClass.Object, new UaQualifiedName(1, "HistoryEvents"),
            new UaLocalizedText("HistoryEvents"), eventNotifier: EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, notifier);
        var aggregate = new UaNodeId("AggregateHistory", 1);
        server.AddressSpace.AddNode(new UaNode(aggregate, NodeClass.Variable, new UaQualifiedName(1, "AggregateHistory"),
            new UaLocalizedText("AggregateHistory"), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0)), options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite,
                Historizing = true
            }));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, aggregate);
    }
}
