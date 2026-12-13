using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 单次测试开读的独占页面状态，既能返回畸形原始页，也能返回不断增长的未来时刻流。
/// </summary>
internal sealed class InitialHistoryPageReader : IUaHistoryReader
{
    /// <summary>
    /// 计数接收者仅属于当前用例，释放不接触其它资源。
    /// </summary>
    private readonly InitialHistoryPageStore _owner;
    /// <summary>
    /// 输入分区与两个UTC边界固定于开读时。
    /// </summary>
    private readonly string _partition;
    /// <summary>
    /// 倒序、重复与未来页面由这些固定边界构造。
    /// </summary>
    private readonly DateTime _origin, _end;
    /// <summary>
    /// 当前游标的页序号，末页以外的页必须由消费者主动续读。
    /// </summary>
    private int _page;
    /// <summary>
    /// 资源归还只能计一次。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 非法负成本和超额成本必须在首读之前被拒绝。
    /// </summary>
    public long RetainedBytes => _partition switch { "negative-bytes" => -1, "snapshot-bytes" => long.MaxValue, _ => 0 };

    /// <summary>
    /// 固定一轮打开的外部输入，后续页不读取测试之外的状态。
    /// </summary>
    internal InitialHistoryPageReader(InitialHistoryPageStore owner, string partition, DateTime origin, DateTime end)
    {
        _owner = owner;
        _partition = partition;
        _origin = origin;
        _end = end;
    }

    /// <summary>
    /// 每个分区只改变一个外部合同，持续未来流保留正确顺序和非空页以单独验证累计扫描预算。
    /// </summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _owner.ReadPage();
        var page = _page++;
        var time = _partition switch
        {
            "descending" => _origin.AddSeconds(1 - page),
            "duplicate" => _origin,
            "future-stream" => _end.AddTicks(page + 1),
            _ => _origin
        };
        var value = new UaDataValue(UaVariant.FromInt32(10), SourceTimestamp: _partition == "missing-time" ? null : time);
        var values = _partition switch
        {
            "empty-continuation" => Array.Empty<UaDataValue>(),
            "null-values" => null!,
            "oversized-page" => new[] { value, value with { SourceTimestamp = time.AddSeconds(1) } },
            _ => new[] { value }
        };
        var more = _partition is "descending" or "duplicate" or "future-stream" or "empty-continuation";
        var result = new UaHistoryPage(values, _partition == "modified-page" ? Array.Empty<ModificationInfo>() : null, more)
        { Events = _partition == "event-page" ? Array.Empty<HistoryEventFieldList>() : null };
        return ValueTask.FromResult(result);
    }

    /// <summary>
    /// 消费者在错误或预算拒绝后必须到达此入口，重复清理仍保持唯一计数。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.ReleaseReader();
    }
}
