using System;

namespace TOpcUa.InteropReference;

/// <summary>官方夹具只使用官方内存历史provider，时间保留关闭且容量显式有界。</summary>
internal sealed class OfficialHistoryModel : IDisposable
{
    /// <summary>归档与审计属于当前独立服务器，不共享外部存储或新驱动对象。</summary>
    private readonly InMemoryHistorianProvider _provider = new(new InMemoryHistorianOptions
    {
        RawDataRetentionPeriod = TimeSpan.Zero,
        MaxSamplesPerNode = 16,
        MaxModifiedEntriesPerNode = 64
    });

    /// <summary>节点的当前值独立于历史数据，历史服务由节点管理器路由到该provider。</summary>
    internal BaseDataVariableState Variable { get; }

    /// <summary>历史事件权限由独立对象的EventNotifier声明，不借普通变量历史权限放行。</summary>
    internal BaseObjectState Notifier { get; }

    /// <summary>六点Int32聚合向量使用独立归档，避免历史更新场景改变聚合输入。</summary>
    internal BaseDataVariableState AggregateVariable { get; }

    /// <summary>通过官方公开能力接口路由历史读取与更新。</summary>
    internal IHistorianProvider Provider => _provider;

    /// <summary>预登记实际节点，显式开启历史读写并加入Objects层级供真实浏览。</summary>
    internal OfficialHistoryModel(ushort namespaceIndex)
    {
        Variable = new BaseDataVariableState(null)
        {
            NodeId = new NodeId("History", namespaceIndex),
            BrowseName = new QualifiedName("History", namespaceIndex),
            DisplayName = new LocalizedText("History"),
            TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
            DataType = DataTypeIds.Double,
            ValueRank = ValueRanks.Scalar,
            Value = Variant.From(0.0),
            StatusCode = StatusCodes.Good,
            Timestamp = DateTimeUtc.Now,
            Historizing = true,
            AccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead | AccessLevels.HistoryWrite,
            UserAccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead | AccessLevels.HistoryWrite
        };
        Variable.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        _provider.Register(Variable.NodeId);
        Notifier = new BaseObjectState(null)
        {
            NodeId = new NodeId("HistoryEvents", namespaceIndex),
            BrowseName = new QualifiedName("HistoryEvents", namespaceIndex),
            DisplayName = new LocalizedText("HistoryEvents"),
            TypeDefinitionId = ObjectTypeIds.BaseObjectType,
            EventNotifier = EventNotifiers.HistoryRead | EventNotifiers.HistoryWrite
        };
        Notifier.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        _provider.Register(Notifier.NodeId, HistorianNodeCapabilities.EventReadWrite);
        AggregateVariable = new BaseDataVariableState(null)
        {
            NodeId = new NodeId("AggregateHistory", namespaceIndex),
            BrowseName = new QualifiedName("AggregateHistory", namespaceIndex),
            DisplayName = new LocalizedText("AggregateHistory"),
            TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
            DataType = DataTypeIds.Int32,
            ValueRank = ValueRanks.Scalar,
            Value = Variant.From(0),
            StatusCode = StatusCodes.Good,
            Timestamp = DateTimeUtc.Now,
            Historizing = true,
            AccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead | AccessLevels.HistoryWrite,
            UserAccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead | AccessLevels.HistoryWrite
        };
        AggregateVariable.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        _provider.Register(AggregateVariable.NodeId);
    }

    /// <summary>节点管理器排空已接纳请求之后统一释放真实历史归档。</summary>
    public void Dispose() => _provider.Dispose();
}
