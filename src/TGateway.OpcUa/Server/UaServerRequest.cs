using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 服务操作独占的取消期限与完成任务，由连接停止流程等待。
/// </summary>
internal sealed class UaServerRequest : IAsyncDisposable
{
    /// <summary>
    /// 取消与释放共享生命周期门，避免 Cancel 快照中的请求恰好已经释放令牌源。
    /// </summary>
    private readonly object _lifetimeGate = new();

    /// <summary>
    /// 服务完成后不再向已经释放的令牌源发送取消。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 保存异步取消回调，释放令牌源之前等待回调退场，不在生命周期锁内执行业务代码。
    /// </summary>
    private Task _cancellationCompletion = Task.CompletedTask;

    /// <summary>
    /// 客户端 RequestHeader 中的服务句柄。
    /// </summary>
    internal uint RequestHandle { get; }

    /// <summary>请求准入时固定的Session令牌，跨HTTP并发取消不能只比较可重复的服务句柄。</summary>
    internal UaNodeId AuthenticationToken { get; }

    /// <summary>准入时固定原逻辑会话，跨await不得借用同通道其他请求后来选择的Session。</summary>
    internal UaServerSession? Session { get; set; }
    /// <summary>本请求的不可变响应预算；其他会话创建、迁移或关闭不能放宽或收紧在途正文。</summary>
    internal UaEncodingLimits ResponseLimits { get; set; } = UaEncodingLimits.Default;

    /// <summary>TCP无会话身份独归原在途请求，不能写入共享连接字段或原Session授权。</summary>
    internal UaAuthorizationContext? SessionlessAuthorization { get; set; }
    /// <summary>响应发送前仍核对本请求准确凭据期限，不把后继主体的证明用于旧请求。</summary>
    internal UaSessionlessIdentity? SessionlessIdentity { get; set; }

    /// <summary>
    /// 由连接关闭、Cancel 服务或客户端期限共同取消。
    /// </summary>
    internal CancellationTokenSource Cancellation { get; }

    /// <summary>
    /// 服务处理、响应发送及异常收尾的完整任务。
    /// </summary>
    internal Task Completion { get; set; } = Task.CompletedTask;

    /// <summary>
    /// 普通请求的零期限使用两分钟上限；空期限由 Publish 状态机负责，避免重复计时产生错误取消状态。
    /// </summary>
    internal UaServerRequest(uint requestHandle, CancellationToken closed, uint? timeoutHint, UaNodeId authenticationToken = default)
    {
        RequestHandle = requestHandle;
        AuthenticationToken = authenticationToken;
        Cancellation = CancellationTokenSource.CreateLinkedTokenSource(closed);
        if (timeoutHint is { } timeout)
            Cancellation.CancelAfter(TimeSpan.FromMilliseconds(timeout == 0 ? 120000 : Math.Min(timeout, 120000u)));
    }

    /// <summary>
    /// 仅取消仍活动且尚未取消的请求，完成或重复取消不增加 CancelCount。
    /// </summary>
    internal bool TryCancel()
    {
        lock (_lifetimeGate)
        {
            if (_disposed || Cancellation.IsCancellationRequested)
            {
                return false;
            }

            _cancellationCompletion = Cancellation.CancelAsync();
            return true;
        }
    }

    /// <summary>
    /// 服务完全退场后释放取消登记与期限计时资源；用户取消回调异常不破坏其它服务响应。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task cancellationCompletion;
        lock (_lifetimeGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cancellationCompletion = _cancellationCompletion;
        }

        try
        {
            await cancellationCompletion.ConfigureAwait(false);
        }
        catch (AggregateException)
        {
        }
        finally
        {
            Cancellation.Dispose();
        }
    }
}
