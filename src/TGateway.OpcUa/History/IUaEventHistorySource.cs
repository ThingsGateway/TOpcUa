using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>外部历史事件的稳定分页快照，按请求方向的Time/EventId顺序交付未筛选事件。</summary>
public interface IUaEventHistorySource : IDisposable
{
    /// <summary>源索引及最大一页事件对象图的保守字节数，包含交给组合游标但尚未消费的页，释放前不变。</summary>
    long RetainedBytes { get; }

    /// <summary>交付不超过指定数量的独占数组和不可变事件，非末页不得为空；后继读取不改变已交付事件。</summary>
    ValueTask<UaHistoryEventPage> ReadAsync(int maximumEvents, CancellationToken cancellationToken = default);
}

/// <summary>原始事件页的数组归组合游标，修改信息按事件索引对应；标准过滤及字段选择交给SDK。</summary>
public sealed record UaHistoryEventPage(UaEvent[] Events, bool HasMore, ModificationInfo[]? ModificationInfos = null);
