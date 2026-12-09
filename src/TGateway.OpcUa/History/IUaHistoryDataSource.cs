using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>外部数据源的一次稳定读取快照，范围页和边界查询必须看到同一提交状态。</summary>
public interface IUaHistoryDataSource : IDisposable
{
    /// <summary>源持有的索引、工作区和返回页的保守最大保留字节数，释放前保持不变。</summary>
    long RetainedBytes { get; }

    /// <summary>整个快照最早来源时刻；空源的首末时刻均为空。</summary>
    DateTime? FirstTimestamp { get; }

    /// <summary>整个快照最晚来源时刻，供窗口外和部分覆盖判断，不要求装载窗口外正文。</summary>
    DateTime? LastTimestamp { get; }

    /// <summary>打开包含两端的原始范围，按来源时间递增且同时间顺序稳定；返回值和页数组归调用方。</summary>
    ValueTask<IUaHistoryReader> OpenRangeAsync(DateTime first, DateTime last, CancellationToken cancellationToken = default);

    /// <summary>返回目标之前最后一条记录；包含目标时可选等时记录，非坏限定排除Bad严重度但保留Uncertain。</summary>
    ValueTask<UaDataValue?> ReadPreviousAsync(DateTime timestamp, bool inclusive, bool nonBadOnly,
        CancellationToken cancellationToken = default);

    /// <summary>返回目标之后第一条记录；包含目标时可选等时记录，非坏限定排除Bad严重度但保留Uncertain。</summary>
    ValueTask<UaDataValue?> ReadNextAsync(DateTime timestamp, bool inclusive, bool nonBadOnly,
        CancellationToken cancellationToken = default);
}
