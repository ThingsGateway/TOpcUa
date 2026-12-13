using System;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方历史负载拥有自己的有界内存归档，原始值经标准 HistoryUpdate 写入。</summary>
internal sealed class ReferenceHistoryModel : IDisposable
{
    /// <summary>固定历史样本不会随当前时间过期，容量与输入规模一致且不使用无界存储。</summary>
    private readonly InMemoryHistorianProvider _provider;

    /// <summary>原始和插值读取使用 Double 类型节点。</summary>
    internal BaseDataVariableState? Raw { get; }

    /// <summary>聚合输入使用六个 Int32，避免把所有函数结果统一降为 Double。</summary>
    internal BaseDataVariableState? Aggregate { get; }

    /// <summary>事件历史使用具有历史读写权限的对象，不借用普通变量权限。</summary>
    internal BaseObjectState? Events { get; }

    /// <summary>节点管理器将这两个节点的历史服务定向到本实例。</summary>
    internal IHistorianProvider Provider => _provider;

    /// <summary>节点只在显式历史负载启动时登记，生命周期由所属节点管理器负责。</summary>
    internal ReferenceHistoryModel(ushort ns, string workload)
    {
        _provider = new(new InMemoryHistorianOptions
        {
            RawDataRetentionPeriod = TimeSpan.Zero,
            MaxSamplesPerNode = HistoryContract.SampleCount,
            MaxModifiedEntriesPerNode = checked((uint)(HistoryContract.SampleCount * (HistoryContract.IsMutation(workload) ? 2 : 1)))
        });
        if (HistoryContract.IsEvent(workload))
        {
            Events = new BaseObjectState(null)
            {
                NodeId = new NodeId(HistoryContract.EventNodeName, ns),
                BrowseName = new QualifiedName(HistoryContract.EventNodeName, ns),
                DisplayName = new LocalizedText(HistoryContract.EventNodeName),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType,
                EventNotifier = EventNotifiers.HistoryRead | EventNotifiers.HistoryWrite
            };
            Events.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
            _provider.Register(Events.NodeId, HistorianNodeCapabilities.EventReadWrite);
            return;
        }
        Raw = Create(ns, HistoryContract.NodeName, DataTypeIds.Double, Variant.From(0.0));
        Aggregate = Create(ns, HistoryContract.AggregateNodeName, DataTypeIds.Int32, Variant.From(0));
        _provider.Register(Raw.NodeId);
        _provider.Register(Aggregate.NodeId);
    }

    /// <summary>历史读写与当前值分离，类型、权限和初值与候选端一致。</summary>
    private static BaseDataVariableState Create(ushort ns, string name, NodeId type, Variant initial)
    {
        var value = new BaseDataVariableState(null)
        {
            NodeId = new NodeId(name, ns),
            BrowseName = new QualifiedName(name, ns),
            DisplayName = new LocalizedText(name),
            TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
            DataType = type,
            ValueRank = ValueRanks.Scalar,
            Value = initial,
            StatusCode = StatusCodes.Good,
            Timestamp = DateTimeUtc.Now,
            Historizing = true,
            AccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead | AccessLevels.HistoryWrite,
            UserAccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead | AccessLevels.HistoryWrite
        };
        value.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        return value;
    }

    /// <summary>请求与节点管理器排空后释放归档及其资源。</summary>
    public void Dispose() => _provider.Dispose();
}
