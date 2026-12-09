using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>在真实外部读页等待处提供可控屏障，验证等待期间撤权、取消及会话退场。</summary>
internal sealed class PausedEventHistorySource : IUaEventHistorySource
{
    /// <summary>源独占事件引用快照，输出页面独立拥有数组。</summary>
    private UaEvent[] _events;
    /// <summary>每次只交付一条以固定后继页边界。</summary>
    private int _offset;
    /// <summary>第二次查询进入后通知测试线程。</summary>
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>控制第二次真实异步页的完成时间。</summary>
    internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>释放计数用于验证错误页后的资源归属。</summary>
    internal int Disposals { get; private set; }
    /// <summary>保守预算独立于当前消费进度。</summary>
    public long RetainedBytes => 65536;

    /// <summary>固定外部快照，调用者后续不能替换页面数组。</summary>
    internal PausedEventHistorySource(UaEvent[] events) => _events = (UaEvent[])events.Clone();

    /// <summary>第二页等待期间仍遵守调用方取消，失败由reader负责释放源。</summary>
    public async ValueTask<UaHistoryEventPage> ReadAsync(int maximumEvents, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Disposals != 0, this);
        if (_offset == 1)
        {
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var values = _offset == _events.Length ? Array.Empty<UaEvent>() : new[] { _events[_offset++] };
        return new(values, _offset < _events.Length);
    }

    /// <summary>一次释放解除全部事件引用，不持有服务器或授权上下文。</summary>
    public void Dispose()
    {
        if (Disposals != 0) return;
        Disposals++;
        _events = Array.Empty<UaEvent>();
    }
}
