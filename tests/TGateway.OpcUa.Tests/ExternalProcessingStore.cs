using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>真实TCP夹具的外部provider只交付快照源，所有标准计算与会话分页均由SDK完成。</summary>
internal sealed class ExternalProcessingStore : IUaHistoryStore, IUaEventHistoryStore, IUaHistoryRequestValidator
{
    /// <summary>固定数据库值不在provider打开时全量复制，组合入口只查询所需窗口。</summary>
    private readonly UaDataValue[] _values;
    /// <summary>事件库保存独占不可变快照，以稳定时间顺序交付。</summary>
    private readonly UaEvent[] _events;
    /// <summary>实例使用的公开预算与服务器会话一致。</summary>
    private readonly UaHistoryOptions _options;
    /// <summary>记录外部范围实际交付条数，用于验证网络请求没有转成全库装载。</summary>
    internal ExternalHistoryDataSource? LastData { get; private set; }
    /// <summary>记录外部事件游标释放和读取次数。</summary>
    internal ExternalEventSource? LastEvents { get; private set; }
    /// <summary>固定查询库、事件库和配置，不注册会话或续点。</summary>
    internal ExternalProcessingStore(UaDataValue[] values, UaEvent[] events, UaHistoryOptions options)
    {
        _values = values;
        _events = events;
        _options = options;
    }

    /// <summary>测试产品只禁止过多时间点，其余标准验证由SDK及节点入口负责。</summary>
    public ValueTask ValidateReadAsync(HistoryReadDetails details, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (details is ReadAtTimeDetails { ReqTimes.Length: > 4 })
            throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "The product at-time limit was exceeded.");
        return ValueTask.CompletedTask;
    }

    /// <summary>公开组合reader直接返回会话，provider不实现插值、聚合或续点。</summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details,
        CancellationToken cancellationToken = default)
    {
        LastData = new ExternalHistoryDataSource(_values);
        return details switch
        {
            ReadAtTimeDetails atTime => UaHistoryProcessing.OpenAtTimeAsync(LastData, atTime, _options, cancellationToken),
            ReadProcessedDetails processed => UaHistoryProcessing.OpenProcessedAsync(LastData, processed, _options, cancellationToken),
            _ => throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "This external test source only provides calculated history.")
        };
    }

    /// <summary>源只承担数据库顺序，字段选择、where与有限分页仍交给SDK。</summary>
    public ValueTask<IUaHistoryReader> OpenEventReaderAsync(UaNodeId nodeId, ReadEventDetails details, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastEvents = new ExternalEventSource(details.StartTime > details.EndTime ? _events.Reverse().ToArray() : _events, 1);
        return ValueTask.FromResult(UaHistoryProcessing.OpenEvents(LastEvents, details, addressSpace, _options));
    }

    /// <summary>只读外部provider明确拒绝修改，不能模拟成功。</summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });

    /// <summary>事件库同样只读，不把更新写入测试数组。</summary>
    public ValueTask<HistoryUpdateResult> UpdateEventsAsync(UpdateEventDetails details, UaHistoryUpdateContext context,
        UaAddressSpace addressSpace, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });
}
