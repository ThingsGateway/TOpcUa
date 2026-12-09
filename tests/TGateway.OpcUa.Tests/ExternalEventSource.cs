using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>异步外部事件分页源，保留同时间不同身份并允许在指定页注入取消或错误。</summary>
internal sealed class ExternalEventSource : IUaEventHistorySource
{
    /// <summary>稳定事件快照只由该源持有，返回页另有独占数组。</summary>
    private UaEvent[] _events;
    /// <summary>实际存储页长和顺序位置。</summary>
    private readonly int _size;
    /// <summary>当前已交付事件数。</summary>
    private int _offset;
    /// <summary>便于核对空筛选中间页真实被访问。</summary>
    internal int Reads { get; private set; }
    /// <summary>指定读页前取消，验证SDK释放已接管的游标。</summary>
    internal CancellationTokenSource? CancelOnSecondRead { get; init; }
    /// <summary>错误页不应被解释成空历史成功。</summary>
    internal Exception? Failure { get; init; }
    /// <summary>修改记录按输入事件索引对应，测试返回页及其元数据都独占。</summary>
    internal ModificationInfo[]? Modifications { get; init; }
    /// <summary>注入非法页面的测试仍通过外部源公共合同驱动SDK。</summary>
    internal Func<UaHistoryEventPage, UaHistoryEventPage>? TransformPage { get; init; }
    /// <summary>源释放次数独立记录，重复释放不重复计数。</summary>
    internal int Disposals { get; private set; }
    /// <summary>测试源保守报告固定事件集，SDK仍须额外计算过滤计划成本。</summary>
    public long RetainedBytes { get; init; } = 65536;

    /// <summary>输入事件已经不可变，源只固定事件引用和批次页长。</summary>
    internal ExternalEventSource(UaEvent[] events, int size = 2)
    {
        _events = events.ToArray();
        _size = size;
    }

    /// <summary>每页经过真实异步挂起，页面数组交给消费者后不再修改。</summary>
    public async ValueTask<UaHistoryEventPage> ReadAsync(int maximumEvents, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Disposals != 0, this);
        await Task.Yield();
        Reads++;
        if (Reads == 2) CancelOnSecondRead?.Cancel();
        cancellationToken.ThrowIfCancellationRequested();
        if (Failure is { } error) throw error;
        var count = Math.Min(Math.Min(_size, maximumEvents), _events.Length - _offset);
        var result = _events.AsSpan(_offset, count).ToArray();
        var modifications = Modifications?.AsSpan(_offset, count).ToArray();
        _offset += count;
        var page = new UaHistoryEventPage(result, _offset < _events.Length, modifications);
        return TransformPage?.Invoke(page) ?? page;
    }

    /// <summary>源不拥有共享服务器，只解除事件快照。</summary>
    public void Dispose()
    {
        if (Disposals != 0) return;
        Disposals++;
        _events = Array.Empty<UaEvent>();
    }
}
