using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>多步骤客户端借用的HTTPS原会话句柄，退休后失败而不跟随后继认证。</summary>
internal sealed class UaHttpsSessionTransport : IUaServiceTransport
{
    /// <summary>认证与HTTP服务资源仍由原客户端统一拥有。</summary>
    private readonly UaHttpsClient _client;

    /// <summary>引用身份区分同一客户端的先后逻辑Session。</summary>
    private readonly UaHttpsSessionState _session;

    /// <summary>只在调用方捕获多步骤操作时创建，不为每个普通请求分配。</summary>
    internal UaHttpsSessionTransport(UaHttpsClient client, UaHttpsSessionState session)
    {
        _client = client;
        _session = session;
    }

    /// <summary>在正式请求准入处复核原会话，取消和清理不能被发给新Session。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default)
        where T : IUaServiceResponse => _client.InvokeSessionAsync(request, decoder, _session, cancellationToken);

    /// <summary>JSON源生成模型转换仍绑定捕获时的原Session，不能在退休后流向后继认证。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, Func<IUaServiceResponse, T> responseConverter,
        CancellationToken cancellationToken = default) where T : IUaServiceResponse
    {
        ArgumentNullException.ThrowIfNull(responseConverter);
        return _client.InvokeSessionAsync(request, decoder, _session, cancellationToken, responseConverter);
    }
}
