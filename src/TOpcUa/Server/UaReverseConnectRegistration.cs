using System;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

namespace TOpcUa;

/// <summary>
/// 一个持续反向目标只拥有一个非重入TimerX和一个活动通道，失败退避且停止时排空在途建连。
/// </summary>
public sealed class UaReverseConnectRegistration : IAsyncDisposable
{
    /// <summary>
    /// 状态、在途任务和停机所有权由同一冷路径门保护。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 所属服务器拥有应用身份、服务和停机边界。
    /// </summary>
    private readonly UaServer _server;

    /// <summary>持续目标固定一种真实承载，重试不会把WSS降级到TCP或重放业务。</summary>
    private readonly Func<string, int, CancellationToken, ValueTask<UaReverseServerConnection>> _connect;

    /// <summary>
    /// 登记时复制的独立配置，不重新解析调用方地址。
    /// </summary>
    private readonly UaReverseConnectOptions _options;

    /// <summary>
    /// 停止此目标只取消本目标的尝试，不影响其它反向通道。
    /// </summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>
    /// 单次调度回调每次显式设置下轮期限，默认保持非重入。
    /// </summary>
    private TimerX? _timer;

    /// <summary>
    /// 已建立通道在下一轮维护确认断线后退役，不主动制造周期性断线。
    /// </summary>
    private UaReverseServerConnection? _connection;

    /// <summary>
    /// 停机需要等待当前握手释放下游服务器身份，而非等待TimerX本身。
    /// </summary>
    private Task _inflight = Task.CompletedTask;

    /// <summary>
    /// 并发释放共享一次收尾结果。
    /// </summary>
    private TaskCompletionSource? _stop;

    /// <summary>
    /// 最近发布的状态与下一次指数退避值。
    /// </summary>
    private UaReverseConnectStatus _status;

    /// <summary>
    /// 下次失败使用的延迟，成功后恢复首次延迟。
    /// </summary>
    private int _retryDelay;

    /// <summary>
    /// 先验证全部参数且不发起网络，服务器成功登记后才启动维护任务。
    /// </summary>
    internal UaReverseConnectRegistration(UaServer server, UaReverseConnectOptions options,
        Func<string, int, CancellationToken, ValueTask<UaReverseServerConnection>>? connect = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var endpoint = new Uri(options.ListenerUrl, UriKind.Absolute);
        if (endpoint.Port < 1 || (connect == null ? endpoint.Scheme != "opc.tcp" : endpoint.Scheme is not ("wss" or "opc.wss")))
            throw new ArgumentException("The reverse listener does not match its selected transport.", nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ReconnectInterval, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.InitialRetryDelay, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumRetryDelay, options.InitialRetryDelay);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OperationTimeout, 1);
        _server = server;
        _connect = connect ?? server.ConnectReverseAsync;
        _options = new UaReverseConnectOptions
        {
            ListenerUrl = endpoint.AbsoluteUri,
            ReconnectInterval = options.ReconnectInterval,
            InitialRetryDelay = options.InitialRetryDelay,
            MaximumRetryDelay = options.MaximumRetryDelay,
            OperationTimeout = options.OperationTimeout
        };
        _status = new UaReverseConnectStatus { ListenerEndpoint = endpoint };
        _retryDelay = options.InitialRetryDelay;
    }

    /// <summary>
    /// 本地连接当前状态动态取样，最近协议错误和次数保留为不可变快照。
    /// </summary>
    public UaReverseConnectStatus Status
    {
        get { lock (_gate) return _status with { IsConnected = _connection?.IsConnected == true }; }
    }

    /// <summary>
    /// 已登记目标才开始调度，回调等待同一门以避免构造时先于Timer字段发布。
    /// </summary>
    internal void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop != null, this);
            _timer = new TimerX(TickAsync, null, 1, _options.ReconnectInterval);
        }
    }

    /// <summary>
    /// 在线维护不创建客户端或刷新会话；断线后完整重建通道，所有失败保留诊断并封顶退避。
    /// </summary>
    private async Task TickAsync(object? state)
    {
        UaReverseServerConnection? previous;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_stop != null) return;
            _inflight = completed.Task;
            previous = _connection;
        }
        UaReverseServerConnection? opened = null;
        try
        {
            if (previous?.IsConnected == true)
            {
                lock (_gate)
                    if (_stop == null)
                    {
                        _status = _status with { NextAttemptDelay = _options.ReconnectInterval };
                        _timer!.SetNext(_options.ReconnectInterval);
                    }
                return;
            }
            if (previous != null) await previous.DisposeAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _connection = null;
                if (_stop != null) return;
                _status = _status with { ConnectionAttempts = _status.ConnectionAttempts + 1 };
            }
            Exception? failure = null;
            try { opened = await _connect(_options.ListenerUrl, _options.OperationTimeout, _shutdown.Token).ConfigureAwait(false); }
            catch (Exception exception) { failure = exception; }
            lock (_gate)
            {
                if (_stop != null) return;
                var delay = failure == null ? _options.ReconnectInterval : _retryDelay;
                if (failure == null) _retryDelay = _options.InitialRetryDelay;
                else _retryDelay = (int)Math.Min((long)_retryDelay * 2, _options.MaximumRetryDelay);
                _connection = opened;
                opened = null;
                _status = _status with
                {
                    ConsecutiveFailures = failure == null ? 0 : _status.ConsecutiveFailures + 1,
                    LastStatusCode = failure is UaException protocol ? protocol.StatusCode : failure == null ? UaStatusCodes.Good : null,
                    LastError = failure?.Message,
                    NextAttemptDelay = delay
                };
                _timer!.SetNext(delay);
            }
        }
        finally
        {
            try { if (opened != null) await opened.DisposeAsync().ConfigureAwait(false); }
            finally { completed.TrySetResult(); }
        }
    }

    /// <summary>
    /// 阻止后续尝试、取消并排空在途握手，然后关闭已建立通道并撤销服务器登记。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task pending;
        TaskCompletionSource completion;
        bool ownsStop;
        lock (_gate)
        {
            ownsStop = _stop == null;
            completion = _stop ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = _inflight;
            if (ownsStop)
            {
                _status = _status with { IsStopping = true, NextAttemptDelay = 0 };
                _timer?.Dispose();
                _timer = null;
            }
        }
        if (!ownsStop) { await completion.Task.ConfigureAwait(false); return; }
        try
        {
            _shutdown.Cancel();
            await pending.ConfigureAwait(false);
            UaReverseServerConnection? connection;
            lock (_gate) { connection = _connection; _connection = null; }
            if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
            _server.ReleaseReverseRegistration(this);
            lock (_gate) _status = _status with { IsStopped = true, IsConnected = false };
            _shutdown.Dispose();
            completion.TrySetResult();
        }
        catch (Exception exception) { completion.TrySetException(exception); throw; }
    }
}
