using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Https;

/// <summary>以真实 TouchSocket WSS 承载源生成 JSON 服务及完整托管 Session，None 模式由 TLS 提供传输保护。</summary>
public sealed class UaWebSocketJsonClient : IUaServiceTransport, IUaSessionSource, IAsyncDisposable
{
    /// <summary>只复用原消息客户端的身份、Session 代次和生命周期，不创建 HttpClient 或 HTTP 请求。</summary>
    private readonly UaHttpsClient _session;

    /// <summary>本客户端独占实际 WSS 连接及线句柄目录。</summary>
    private readonly UaWebSocketJsonExchange _exchange;

    /// <summary>重复释放观察同一次完整 Session 与网络排空。</summary>
    private readonly object _gate = new();

    /// <summary>首次停止的完整结果供后继释放共享。</summary>
    private Task? _disposal;

    /// <summary>消息选项必须明确指定 JSON 和实际 URI 目录；OpenAPI 可通过标准子协议携带 bearer。</summary>
    public UaWebSocketJsonClient(string endpointUrl, UaHttpsClientOptions options, UaWebSocketClientOptions? tls = null,
        string subProtocol = UaWebSocketProfiles.UaJsonSubProtocol, string? bearerToken = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var endpoint = UaWebSocketProfiles.ParseEndpoint(endpointUrl);
        _exchange = new(endpoint, options.Transport, tls, subProtocol, bearerToken);
        _session = new(endpoint, options, _exchange.CreateTransport, _exchange.Profile);
    }

    /// <summary>实际 WSS 地址始终保留，不采用响应中的其它地址重新拨号。</summary>
    public Uri Endpoint => _session.Endpoint;

    /// <summary>仅完整激活后公开原认证代次，关闭和失效后为空。</summary>
    public UaNodeId AuthenticationToken => _session.AuthenticationToken;

    /// <summary>服务器分配的公开会话标识，不用于服务认证。</summary>
    public UaNodeId SessionId => _session.SessionId;

    /// <summary>远端实际修订的 Session 闲置期限，单位毫秒。</summary>
    public double RevisedSessionTimeout => _session.RevisedSessionTimeout;

    /// <summary>保留首次激活或重新激活的真实状态，包括要求改密等细分类。</summary>
    public uint SessionActivationStatus => _session.SessionActivationStatus;

    /// <summary>现有复杂类型消费者在真实认证代次变更时同步失效，物理 WSS 重连不冒充新 Session。</summary>
    event Action? IUaSessionSource.SessionContextChanged
    {
        add => ((IUaSessionSource)_session).SessionContextChanged += value;
        remove => ((IUaSessionSource)_session).SessionContextChanged -= value;
    }

    /// <summary>真实完成发现、创建与激活，失败不发布半初始化会话。</summary>
    public ValueTask OpenSessionAsync(CancellationToken cancellationToken = default) => _session.OpenSessionAsync(cancellationToken);

    /// <summary>保留最新挑战及原认证代次的显式再激活，不自动重放普通业务。</summary>
    public ValueTask<ActivateSessionResponse> ReactivateSessionAsync(CancellationToken cancellationToken = default)
        => _session.ReactivateSessionAsync(cancellationToken);

    /// <summary>原 Session 使用新用户名证明重新激活，旧捕获请求不能借用后继身份。</summary>
    public ValueTask<ActivateSessionResponse> ReactivateSessionAsync(UaUserNameIdentity userIdentity, CancellationToken cancellationToken = default)
        => _session.ReactivateSessionAsync(userIdentity, cancellationToken);

    /// <summary>标准 CloseSession 清理逻辑会话，真实网络连接仍由本客户端拥有。</summary>
    public ValueTask CloseSessionAsync(CancellationToken cancellationToken = default) => _session.CloseSessionAsync(cancellationToken);

    /// <summary>固定原认证代次供多步骤操作，不在关闭或替换后借用新身份。</summary>
    public IUaServiceTransport CaptureSession() => _session.CaptureSession();

    /// <summary>显式 Binary 正文委托继续可用，JSON 标准响应经过原准确类型、句柄和状态校验。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default)
        where T : IUaServiceResponse => _session.InvokeAsync(request, decoder, cancellationToken);

    /// <summary>源生成服务直接消费完整 JSON 模型，不额外进行 Binary 桥接。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, Func<IUaServiceResponse, T> responseConverter,
        CancellationToken cancellationToken = default) where T : IUaServiceResponse
        => _session.InvokeAsync(request, decoder, responseConverter, cancellationToken);

    /// <summary>先停止和排空托管请求，再释放独占原生网络，重复释放等待同一结果。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposal ??= StopAsync());
    }

    /// <summary>即使 Session 清理失败也释放实际网络，借用 TLS 证书始终由调用方拥有。</summary>
    private async Task StopAsync()
    {
        try { await _session.DisposeAsync().ConfigureAwait(false); }
        finally { await _exchange.DisposeAsync().ConfigureAwait(false); }
    }
}
