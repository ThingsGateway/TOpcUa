using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Hosting;

namespace TGateway.OpcUa.Hosting;

/// <summary>具名协议实例的唯一资源拥有者，合并重复启动/停止，取消在途启动后排空再关闭和释放。</summary>
public sealed class UaHostedInstance<T> : IHostedService, IAsyncDisposable where T : class, IAsyncDisposable
{
    /// <summary>短锁只登记阶段和任务，绝不在锁内执行用户工厂、协议回调或取消回调。</summary>
    private readonly object _gate = new();
    /// <summary>本实例的停止信号只取消启动，不复用为优雅关闭请求的已取消令牌。</summary>
    private readonly CancellationTokenSource _shutdown = new();
    /// <summary>两条真实Client/Server路径共用资源所有权，协议操作仍由静态委托明确给出。</summary>
    private readonly Func<T, CancellationToken, ValueTask> _start;
    /// <summary>客户端关闭Session，服务器直接进入释放；没有隐式业务重放。</summary>
    private readonly Func<T, CancellationToken, ValueTask>? _close;
    /// <summary>优雅网络收尾的独立毫秒预算，不改变原始业务的操作超时。</summary>
    private readonly int _shutdownTimeout;
    /// <summary>所有调用者观察同一个阶段任务，失败也不自动重新创建资源或重放初始化。</summary>
    private Task? _starting, _stoppingTask, _releasing;
    /// <summary>停止登记后禁止新启动，最终Dispose只释放一次取消源。</summary>
    private bool _stopping;
    /// <summary>DI可能经多个合同引用同一拥有者，重复释放不能再次执行底层副作用。</summary>
    private int _disposed;

    /// <summary>显式静态装配创建资源及动作，构造不启动监听、连接或后台任务。</summary>
    internal UaHostedInstance(string name, T instance, Func<T, CancellationToken, ValueTask> start,
        Func<T, CancellationToken, ValueTask>? close, int shutdownTimeout)
    {
        Name = name; Instance = instance; _start = start; _close = close; _shutdownTimeout = shutdownTimeout;
    }

    /// <summary>注册时固定的实例名，日志和业务解析均不从类型名称推断。</summary>
    public string Name { get; }
    /// <summary>只借用所属协议实例，正常关闭与最终释放由本拥有者统一处理。</summary>
    public T Instance { get; }

    /// <summary>并发调用共享首次启动结果，停止后不能让同一已退场实例重新连接。</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_stopping) throw new InvalidOperationException("The hosted instance is stopping and cannot be started again.");
            if (_starting != null) return _starting;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _starting = completion.Task;
        }
        _ = StartCoreAsync(completion, cancellationToken); return completion.Task;
    }

    /// <summary>所有外部调用在锁外执行；失败也等待实际资源释放，并保留初始化与清理的两种错误。</summary>
    private async Task StartCoreAsync(TaskCompletionSource completion, CancellationToken cancellationToken)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try
        {
            startup.Token.ThrowIfCancellationRequested();
            await _start(Instance, startup.Token).ConfigureAwait(false);
            startup.Token.ThrowIfCancellationRequested(); completion.TrySetResult();
        }
        catch (Exception error)
        {
            try { await ReleaseAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { error = new AggregateException("Hosted startup and resource cleanup failed.", error, cleanup); }
            if (error is OperationCanceledException && startup.IsCancellationRequested) completion.TrySetCanceled(startup.Token);
            else completion.TrySetException(error);
        }
    }

    /// <summary>调用者取消只结束自己的等待，唯一收尾仍继续；最终Dispose会等待排空而不抢先释放在途资源。</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource? completion = null;
        Task? starting;
        Task stopping;
        lock (_gate)
        {
            _stopping = true; starting = _starting;
            if (_stoppingTask == null)
            {
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _stoppingTask = completion.Task;
            }
            stopping = _stoppingTask;
        }
        if (completion != null) _ = StopCoreAsync(completion, starting);
        return cancellationToken.CanBeCanceled ? stopping.WaitAsync(cancellationToken) : stopping;
    }

    /// <summary>停止首先取消在途启动，完整排空后才优雅关闭，任何关闭错误都不能跳过最终释放。</summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "启动失败由原启动任务报告，停止仍须等待启动退场并完成资源释放。")]
    private async Task StopCoreAsync(TaskCompletionSource completion, Task? starting)
    {
        List<Exception>? errors = null;
        try { await _shutdown.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { (errors ??= new()).Add(error); }
        if (starting != null)
        {
            try { await starting.ConfigureAwait(false); }
            catch (Exception) { }
        }
        if (starting?.IsCompletedSuccessfully == true && _close != null)
        {
            using var closing = new CancellationTokenSource(_shutdownTimeout);
            try { await _close(Instance, closing.Token).ConfigureAwait(false); }
            catch (Exception error) { (errors ??= new()).Add(error); }
        }
        try { await ReleaseAsync().ConfigureAwait(false); }
        catch (Exception error) { (errors ??= new()).Add(error); }
        if (errors == null) completion.TrySetResult();
        else if (errors.Count == 1) completion.TrySetException(errors[0]);
        else completion.TrySetException(new AggregateException("Hosted shutdown encountered multiple failures.", errors));
    }

    /// <summary>失败启动和正常停止可能竞争退场，两者始终等待同一个实际Dispose任务。</summary>
    private Task ReleaseAsync()
    {
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_releasing != null) return _releasing;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _releasing = completion.Task;
        }
        _ = ReleaseCoreAsync(completion); return completion.Task;
    }

    /// <summary>底层资源只释放一次，结果包括清理失败也原样交给全部等待者。</summary>
    private async Task ReleaseCoreAsync(TaskCompletionSource completion)
    {
        try { await Instance.DisposeAsync().ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    /// <summary>容器最终释放等待自己的完整收尾；重复DI引用不重复关闭或释放协议资源。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(CancellationToken.None).ConfigureAwait(false); }
        finally { if (Interlocked.Exchange(ref _disposed, 1) == 0) _shutdown.Dispose(); }
    }
}
