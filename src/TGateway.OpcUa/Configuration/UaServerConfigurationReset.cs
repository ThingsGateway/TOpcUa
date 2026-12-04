using System;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

namespace TGateway.OpcUa;

/// <summary>只拥有显式恢复操作的响应保留、单次定时及在途提供者；正常服务器不创建此调度器。</summary>
internal sealed class UaServerConfigurationReset
{
    /// <summary>实例状态、时钟与最终停机始终归同一服务器。</summary>
    private readonly UaServer _server;
    /// <summary>提供者由宿主拥有，驱动仅在停机前等待自己的调用退场。</summary>
    private readonly IUaServerConfigurationResetProvider _provider;
    /// <summary>宽限在启用配置时验证，执行期间不变。</summary>
    private readonly TimeSpan _delay;
    /// <summary>响应完成、到期与停止以短锁串行，不在锁内调用提供者或等待停机。</summary>
    private readonly object _gate = new();
    /// <summary>恢复使用实例停机令牌，响应返回后的客户端取消不回滚已接受操作。</summary>
    private readonly CancellationTokenSource _shutdown = new();
    /// <summary>保存令牌值供停机排空之后的完成路径使用，避免重新读取已经释放的令牌源。</summary>
    private readonly CancellationToken _shutdownToken;
    /// <summary>原TimerX单次回调可早到，尚未到期时在同次回调退出前重新排期。</summary>
    private TimerX? _timer;
    /// <summary>保留或执行中的操作完成源，宿主可观察实际恢复及停机失败。</summary>
    private TaskCompletionSource? _completion;
    /// <summary>只保护提供者调用，不等待由恢复本身发起的服务器停机，防止自等待。</summary>
    private TaskCompletionSource? _providerFinished;
    /// <summary>已公布的状态同时记录单调起点和上一代状态。</summary>
    private UaServerStatusSnapshot? _announcement;
    /// <summary>响应提交前重新核对原模型及认证；调用在组件门外执行，保持配置门到恢复门的单向锁顺序。</summary>
    private Action? _validate;
    /// <summary>一次操作从响应保留到提供者退场保持独占。</summary>
    private bool _pending, _executing, _stopped;
    /// <summary>重复停止共享取消回调及提供者排空，不重复释放令牌源。</summary>
    private Task? _stopTask;

    /// <summary>只在显式提供恢复者时构造，未安排恢复之前没有TimerX。</summary>
    internal UaServerConfigurationReset(UaServer server, IUaServerConfigurationResetProvider provider, TimeSpan delay)
    { _server = server; _provider = provider; _delay = delay; _shutdownToken = _shutdown.Token; }

    /// <summary>配置变更准入检查包含尚未发包的保留操作。</summary>
    internal bool IsPending { get { lock (_gate) return _pending; } }

    /// <summary>保留单次操作；重复调用准确拒绝，不重复执行供应商副作用。</summary>
    internal Action<bool> Reserve(Action validate)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            if (_pending) throw new UaException(UaStatusCodes.BadInvalidState, "A configuration reset is already pending.");
            _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _providerFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _validate = validate;
            _pending = true;
            return ResponseCompleted;
        }
    }

    /// <summary>等待本次真实恢复及最终停机；取消等待不撤销已经返回成功的方法。</summary>
    internal Task WaitAsync(CancellationToken token)
    {
        lock (_gate) return (_completion?.Task ?? Task.CompletedTask).WaitAsync(token);
    }

    /// <summary>完整响应发送成功后才公告与排期，失败释放保留且不碰宿主配置。</summary>
    private void ResponseCompleted(bool sent)
    {
        Action? validate;
        lock (_gate)
        {
            if (!_pending || _executing || _stopped) return;
            if (!sent) { Finish(new UaException(UaStatusCodes.BadRequestCancelledByRequest, "The reset response was not delivered.")); return; }
            validate = _validate;
        }
        Exception? rejection = null;
        try { validate?.Invoke(); }
        catch (Exception error) { rejection = error; }
        lock (_gate)
        {
            if (!_pending || _executing || _stopped) return;
            if (rejection != null) { Finish(rejection); return; }
            try
            {
                _announcement = _server.ServerStatus.AnnounceReset(_delay);
                _timer = new TimerX(ExecuteAsync, null, DelayMilliseconds(_delay), -1);
            }
            catch (Exception error) { Finish(error); }
        }
    }

    /// <summary>到期后只执行一次提供者，成功才关闭服务器，失败有条件恢复运行并允许明确重试。</summary>
    private async ValueTask ExecuteAsync(object? state)
    {
        lock (_gate)
        {
            if (!_pending || _stopped || _executing) return;
            var remaining = _delay - _server.TimeProvider.GetElapsedTime(_announcement!.ShutdownStarted);
            if (remaining > TimeSpan.Zero) { _timer!.SetNext(DelayMilliseconds(remaining)); return; }
            _executing = true;
        }
        Exception? failure = null;
        try
        {
            _shutdownToken.ThrowIfCancellationRequested();
            await _provider.ResetToServerDefaultsAsync(_shutdownToken).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }
        lock (_gate)
        {
            _providerFinished!.TrySetResult();
            if (failure != null || _stopped) { Finish(failure ?? new OperationCanceledException(_shutdownToken)); return; }
        }
        try { await _server.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        lock (_gate) Finish(failure);
    }

    /// <summary>在组件门内完成状态与任务，错误被观察但仍由宿主等待入口重新抛出。</summary>
    private void Finish(Exception? error)
    {
        _timer?.Dispose(); _timer = null;
        if (error != null && _announcement != null) _server.ServerStatus.WithdrawReset(_announcement);
        _announcement = null; _validate = null; _pending = false; _executing = false;
        _providerFinished?.TrySetResult();
        if (error == null) _completion?.TrySetResult();
        else
        {
            _completion?.TrySetException(error);
            _ = _completion?.Task.Exception;
        }
    }

    /// <summary>停止取消尚未执行的恢复，并等待在途提供者及其取消回调；不等待恢复触发的停机本身。</summary>
    internal Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopTask != null) return _stopTask;
            _stopped = true; _timer?.Dispose(); _timer = null;
            if (_pending && !_executing) Finish(new OperationCanceledException("The server stopped before reset execution."));
            _stopTask = DrainAsync(_shutdown.CancelAsync(), _providerFinished?.Task ?? Task.CompletedTask);
            return _stopTask;
        }
    }

    /// <summary>业务排空保护宿主提供者；取消源只在已登记回调全部退出后释放。</summary>
    private async Task DrainAsync(Task cancellation, Task provider)
    {
        try { await Task.WhenAll(cancellation, provider).ConfigureAwait(false); }
        finally { _shutdown.Dispose(); }
    }

    /// <summary>向上取整到TimerX毫秒，长宽限分段排期，避免提前执行或Int32溢出。</summary>
    private static int DelayMilliseconds(TimeSpan delay) => (int)Math.Clamp(Math.Ceiling(delay.TotalMilliseconds), 0, int.MaxValue);
}
