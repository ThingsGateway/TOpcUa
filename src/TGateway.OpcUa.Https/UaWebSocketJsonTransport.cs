using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Https;

/// <summary>固定认证令牌或无会话的真实 WSS JSON 服务入口，复用全部源生成代理而不隐式创建 Session。</summary>
public sealed class UaWebSocketJsonTransport : IUaServiceTransport, IAsyncDisposable
{
    /// <summary>固定消息预算、独占头及源生成响应校验由已有消息运行时拥有。</summary>
    private readonly UaHttpsTransport _messages;

    /// <summary>本传输独占的实际原生 WSS 连接与关联来源。</summary>
    private readonly UaWebSocketJsonExchange _exchange;

    /// <summary>停止与重复释放共享一次完整网络退场。</summary>
    private readonly object _gate = new();

    /// <summary>已开始释放的完成结果，不能只观察请求取消而提前返回。</summary>
    private Task? _disposal;

    /// <summary>固定 JSON URI 目录和可选 Sessionless Token；不安装系统信任或创建额外 HTTP 交换。</summary>
    public UaWebSocketJsonTransport(string endpointUrl, UaHttpsTransportOptions options, UaWebSocketClientOptions? tls = null,
        string subProtocol = UaWebSocketProfiles.UaJsonSubProtocol, string? bearerToken = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Endpoint = UaWebSocketProfiles.ParseEndpoint(endpointUrl);
        _exchange = new(Endpoint, options, tls, subProtocol, bearerToken);
        _messages = _exchange.CreateTransport(options.AuthenticationToken, options);
    }

    /// <summary>所有请求实际使用同一原始 WSS 地址，不追随发现结果重定向。</summary>
    public Uri Endpoint { get; }

    /// <summary>显式正文委托经过原标准模型校验后消费准确 Binary 桥接正文。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default)
        where T : IUaServiceResponse => _messages.InvokeAsync(request, decoder, cancellationToken);

    /// <summary>源生成代理直接取得独占 JSON 模型，关联、类型和服务故障均保持原校验。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, Func<IUaServiceResponse, T> responseConverter,
        CancellationToken cancellationToken = default) where T : IUaServiceResponse
        => _messages.InvokeAsync(request, decoder, responseConverter, cancellationToken);

    /// <summary>先取消并排空本实例消息，再释放全部独占 WebSocket 连接。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposal ??= StopAsync());
    }

    /// <summary>消息运行时清理失败仍回收实际原生资源，不释放借用 TLS 证书。</summary>
    private async Task StopAsync()
    {
        try { await _messages.DisposeAsync().ConfigureAwait(false); }
        finally { await _exchange.DisposeAsync().ConfigureAwait(false); }
    }
}
