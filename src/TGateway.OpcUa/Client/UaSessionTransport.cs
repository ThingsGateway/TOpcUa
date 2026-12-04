using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 借用客户端的原逻辑会话，既不拥有通道也不回退到另一个会话的认证信息。
/// </summary>
internal sealed class UaSessionTransport : IUaServiceTransport
{
    /// <summary>连接和安全材料仍由客户端统一拥有。</summary>
    private readonly UaClient _client;

    /// <summary>固定认证身份；同一逻辑会话重新激活后仍可继续使用原句柄。</summary>
    private readonly UaClientSession _session;

    /// <summary>业务多步骤操作取得一次绑定，避免每个分块创建会话快照。</summary>
    internal UaSessionTransport(UaClient client, UaClientSession session)
    {
        _client = client;
        _session = session;
    }

    /// <summary>当前会话变化即失败，旧句柄和Cancel不会被发给后继会话。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default)
        where T : IUaServiceResponse => _client.InvokeSessionAsync(request, decoder, _session, cancellationToken);

    /// <summary>真实客户端捕获会话；其它传输须自行保证其逻辑会话的生命周期。</summary>
    internal static IUaServiceTransport Capture(IUaServiceTransport transport) => transport is IUaSessionSource client ? client.CaptureSession() : transport;
}
