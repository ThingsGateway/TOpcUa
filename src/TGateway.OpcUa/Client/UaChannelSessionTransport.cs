using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>同一客户端物理通道上的独立协议Session绑定，不借用或退休客户端的默认会话。</summary>
internal sealed class UaChannelSessionTransport : IUaServiceTransport
{
    /// <summary>连接、安全材料及通道续期仍归原客户端统一拥有。</summary>
    private readonly UaClient _client;
    /// <summary>固定原通道，重新连接不能把旧绑定自动用于另一条UASC。</summary>
    private readonly IClientChannel _channel;
    /// <summary>空值仅用于创建，非空值始终采用服务器签发的原Session认证标识。</summary>
    private readonly UaNodeId _authenticationToken;

    /// <summary>只借用已建立通道，不复制证书、创建Session或改变其生命周期。</summary>
    internal UaChannelSessionTransport(UaClient client, IClientChannel channel, UaNodeId authenticationToken)
    {
        _client = client;
        _channel = channel;
        _authenticationToken = authenticationToken;
    }

    /// <summary>所有服务经过同一源生成编码、UASC保护及响应关联，取消按原会话令牌发送标准Cancel。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default)
        where T : IUaServiceResponse
        => _client.InvokeChannelSessionAsync(request, decoder, _channel, _authenticationToken, cancellationToken);
}
