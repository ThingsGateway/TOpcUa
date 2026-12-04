using System;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http;
using TouchSocket.Sockets;

namespace TGateway.OpcUa.Https;

/// <summary>每条TouchSocket连接保存自己已验证的TLS公共叶，响应收尾不等待包含当前回调的连接任务。</summary>
public sealed class UaHttpsSessionClient : HttpSessionClient
{
    /// <summary>TLS验证关联只接受创建该连接的宿主。</summary>
    internal UaHttpsService Owner { get; }

    /// <summary>实际握手验证后的公共DER，不接受HTTP自述证书。</summary>
    public ReadOnlyMemory<byte> TlsClientCertificate { get; private set; }

    /// <summary>每条实际TLS连接持有本代服务器身份，配置轮换不能提前释放其完整链及私钥。</summary>
    private UaTlsCertificateIdentity? _tlsIdentity;
    /// <summary>握手及失败收尾串行，不能在失败释放后重新取得身份。</summary>
    private readonly object? _tlsGate;
    /// <summary>原生连接退场后拒绝后继证书选择。</summary>
    private bool _tlsStopped;
    /// <summary>服务器身份比较只借用本连接拥有的轻量代次。</summary>
    internal object? TlsServerEpoch => _tlsIdentity?.Epoch;
    /// <summary>本次真实握手选择的服务器叶，增强UA会话绑定随连接而非共享宿主配置变化。</summary>
    internal ReadOnlyMemory<byte> TlsServerCertificate => _tlsIdentity?.Certificate.RawDataMemory ?? Owner.FixedTlsCertificate;
    /// <summary>TLS客户端信任只保留轻量代次，不保留完整旧目录。</summary>
    internal object? TlsTrustEpoch { get; set; }
    /// <summary>首次观察到本连接配置过期的单调时刻，后继轮换不能缩短或重置原发送宽限。</summary>
    private long _tlsRetirementStarted;
    /// <summary>维护只读取原连接的首次宽限时刻，零表示没有待复核变更。</summary>
    internal long TlsRetirementStarted => Interlocked.Read(ref _tlsRetirementStarted);
    /// <summary>在原生连接上标记首次变更，不创建每连接计时器或额外索引。</summary>
    internal void MarkTlsRetirement(long started) => Interlocked.CompareExchange(ref _tlsRetirementStarted, started, 0);
    /// <summary>目录复核仍可信时归还本次登记，新变更在下一次维护按最新代次重新识别。</summary>
    internal void ClearTlsRetirement() => Interlocked.Exchange(ref _tlsRetirementStarted, 0);

    /// <summary>UA正文直接借用本连接原生读管线，严格分块读取不创建第二条网络连接。</summary>
    internal PipeReader RequestReader => Transport.Reader;

    /// <summary>WebSocket 升级后继续使用同一实际 TLS 管线，所有权仍属于本宿主连接。</summary>
    internal ITransport WebSocketTransport => Transport;

    /// <summary>连接只由所属服务创建，普通插件不能自行构造可信TLS身份。</summary>
    internal UaHttpsSessionClient(UaHttpsService owner, bool onlineCertificates = false)
    { Owner = owner; _tlsGate = onlineCertificates ? new() : null; }

    /// <summary>只由宿主的真实TLS验证回调提交独占公共叶快照。</summary>
    internal void SetTlsClientCertificate(byte[] certificate, object? trustEpoch = null)
    { TlsClientCertificate = certificate; TlsTrustEpoch = trustEpoch; }

    /// <summary>同一握手重复选择时保持身份不变，第一次选择在配置门内复制当前完整身份。</summary>
    internal UaTlsCertificateIdentity AcquireTlsIdentity(UaServerConfiguration configuration)
    {
        lock (_tlsGate ?? throw new InvalidOperationException("The HTTPS session does not use online certificates."))
        {
            ObjectDisposedException.ThrowIf(_tlsStopped, this);
            return _tlsIdentity ??= configuration.CopyHttpsIdentity();
        }
    }

    /// <summary>关闭底层传输以解除当前响应和请求等待，避免自等待整个HTTP连接任务。</summary>
    public async Task AbortResponseAsync() => await Transport.CloseAsync("The HTTPS response was aborted.").ConfigureAwait(false);

    /// <summary>接收循环开始前检查首个原始HTTP头，成功后仍由原生HTTP解析器处理完整报文。</summary>
    protected override async Task OnTcpConnected(ConnectedEventArgs e)
    {
        await base.OnTcpConnected(e).ConfigureAwait(false);
        Owner.Connected(this);
        await InspectNextHeaderAsync().ConfigureAwait(false);
    }

    /// <summary>原生TLS传输完整退出后才归还本连接身份引用，外部插件失败也必须收尾。</summary>
    protected override async Task OnTcpClosed(ClosedEventArgs e)
    {
        try { await base.OnTcpClosed(e).ConfigureAwait(false); }
        finally { ReleaseTlsIdentity(); }
    }

    /// <summary>握手失败尚未进入Connected时原生框架直接释放连接，仍须归还已选择的独占身份。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        if (disposing && !Online) ReleaseTlsIdentity();
        base.SafetyDispose(disposing);
    }

    /// <summary>失败和正常退场共用幂等释放，不能留下带私钥的空闲连接快照。</summary>
    private void ReleaseTlsIdentity()
    {
        if (_tlsGate == null) return;
        lock (_tlsGate) { _tlsStopped = true; Interlocked.Exchange(ref _tlsIdentity, null)?.Dispose(); }
    }

    /// <summary>预检只借用当前连接读管线，拒绝时排空准确错误响应后关闭，不修改第三方解析器或读取UA正文。</summary>
    private async Task InspectNextHeaderAsync()
    {
        try
        {
            var result = await UaHttpHeaders.InspectAsync(Transport.Reader, ClosedToken, response: false, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            if (result.Accepted) return;
            if (!result.Rejection.IsEmpty)
            {
                await Transport.Writer.WriteAsync(result.Rejection, ClosedToken).ConfigureAwait(false);
                await Transport.CompleteSendAsync(ClosedToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            await AbortResponseAsync().ConfigureAwait(false);
            throw;
        }
        await Transport.CloseAsync("The HTTPS request header did not complete validation.").ConfigureAwait(false);
    }

    /// <summary>非保活响应先完成发送，再关闭传输，避免未消费正文触发框架额外排空。</summary>
    protected override async Task OnReceivedHttpRequest(HttpContext httpContext)
    {
        try
        {
            await base.OnReceivedHttpRequest(httpContext).ConfigureAwait(false);
            if (ClosedToken.IsCancellationRequested) return;
            if (Protocol == TouchSocket.Sockets.Protocol.WebSocket) return;
            if (httpContext.Request.KeepAlive)
            {
                if (httpContext.Request.ContentStatus is ContentCompletionStatus.ContentCompleted or ContentCompletionStatus.ReadCompleted
                    || httpContext.Request.ContentLength == 0 && !httpContext.Request.IsChunk)
                {
                    await InspectNextHeaderAsync().ConfigureAwait(false);
                    return;
                }
                httpContext.Request.KeepAlive = false;
            }
            await Transport.CompleteSendAsync(ClosedToken).ConfigureAwait(false);
            await Transport.CloseAsync("The HTTPS response completed.").ConfigureAwait(false);
        }
        catch
        {
            await AbortResponseAsync().ConfigureAwait(false);
            throw;
        }
    }
}
