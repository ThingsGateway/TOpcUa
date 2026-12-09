using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>固定标量与事件档案模拟外部只读库，计算器及会话续点全部使用公开SDK入口。</summary>
internal sealed class SampleExternalHistoryStore : IUaHistoryStore, IUaEventHistoryStore, IUaHistoryRequestValidator,
    IUaHistoryCapabilitiesProvider
{
    /// <summary>宿主用字符串身份区分数值档案与事件来源。</summary>
    internal static readonly UaNodeId DataNode = new("external-history-value", 1), EventNode = new("external-history-events", 1);

    /// <summary>固定UTC原点让读取示例的数值和时间可以直接核对。</summary>
    internal static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>产品级时间点上限只作用于整请求，不改变SDK的默认配置。</summary>
    internal const int MaximumTimePoints = 4;

    /// <summary>服务器和组合读取器共享不可变预算。</summary>
    private readonly UaHistoryOptions _options;

    /// <summary>固定十条Int32记录，没有借用可变正文或在查询时复制全库。</summary>
    private readonly UaDataValue[] _values;

    /// <summary>不可变事件按Time及EventId升序保存。</summary>
    private readonly (DateTime Time, UaEvent Value)[] _events;

    /// <summary>能力目录只公开本提供器实际实现的只读数据、事件和四种聚合。</summary>
    public UaHistoryCapabilities Capabilities { get; } = new()
    {
        AccessHistoryData = true, AccessHistoryEvents = true,
        AggregateFunctions = [UaNodeIds.AggregateFunctionCount, UaNodeIds.AggregateFunctionMinimum,
            UaNodeIds.AggregateFunctionMaximum, UaNodeIds.AggregateFunctionAverage]
    };

    /// <summary>创建宿主档案；实时数据库实现可在相同接口中打开只读事务。</summary>
    internal SampleExternalHistoryStore(UaHistoryOptions options)
    {
        _options = options;
        _values = new UaDataValue[10];
        for (var index = 0; index < _values.Length; index++)
            _values[index] = new UaDataValue(UaVariant.FromInt32(index * 10), SourceTimestamp: Origin.AddSeconds(index));
        _events =
        [
            (Origin.AddSeconds(1), new(UaNodeIds.BaseEventType, EventNode, "Pump", Origin.AddSeconds(1), new("High pressure"), 600, eventId: [1])),
            (Origin.AddSeconds(2), new(UaNodeIds.BaseEventType, EventNode, "Pump", Origin.AddSeconds(2), new("Normal pressure"), 100, eventId: [2])),
            (Origin.AddSeconds(3), new(UaNodeIds.BaseEventType, EventNode, "Pump", Origin.AddSeconds(3), new("High pressure"), 700, eventId: [3]))
        ];
    }

    /// <summary>整体请求违反产品上限时返回服务故障，已有续点不重复执行此校验。</summary>
    public ValueTask ValidateReadAsync(HistoryReadDetails details, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (details is ReadAtTimeDetails { ReqTimes.Length: > MaximumTimePoints })
            throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "The example accepts at most four at-time points per request.");
        return ValueTask.CompletedTask;
    }

    /// <summary>只在已支持的读取中转交源所有权，不支持的节点及详情不创建游标。</summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (nodeId != DataNode) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The data archive node is unknown.");
        return details switch
        {
            ReadAtTimeDetails atTime => UaHistoryProcessing.OpenAtTimeAsync(new SampleHistoryDataSource(_values), atTime, _options, cancellationToken),
            ReadProcessedDetails processed => UaHistoryProcessing.OpenProcessedAsync(new SampleHistoryDataSource(_values), processed, _options, cancellationToken),
            _ => throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "This example supports at-time and processed reads.")
        };
    }

    /// <summary>数据库只选择业务范围，SDK编译并跨源页面复用标准过滤器。</summary>
    public ValueTask<IUaHistoryReader> OpenEventReaderAsync(UaNodeId nodeId, ReadEventDetails details,
        UaAddressSpace addressSpace, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (nodeId != EventNode) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The event archive node is unknown.");
        return ValueTask.FromResult(UaHistoryProcessing.OpenEvents(
            new SampleHistoryEventSource(_events, details.StartTime, details.EndTime), details, addressSpace, _options));
    }

    /// <summary>示例档案只读，不能把未提交的修改报告为成功。</summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });
    }

    /// <summary>事件档案遵循同一只读策略。</summary>
    public ValueTask<HistoryUpdateResult> UpdateEventsAsync(UpdateEventDetails details, UaHistoryUpdateContext context,
        UaAddressSpace addressSpace, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });
    }
}
