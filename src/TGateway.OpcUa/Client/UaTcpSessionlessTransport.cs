using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>固定原TCP通道及访问令牌的无会话传输，复用源生成服务和UASC，不拥有连接或自动重放副作用。</summary>
internal sealed class UaTcpSessionlessTransport : IUaServiceTransport
{
    /// <summary>调用方继续拥有连接、通道续期和最终释放。</summary>
    private readonly UaClient _client;
    /// <summary>原物理通道必须仍然在线，不能在重新连接后沿用旧凭据绑定。</summary>
    private readonly IClientChannel _channel;
    /// <summary>空NodeId表示显式匿名，String NodeId保存实际访问令牌而非Session身份。</summary>
    private readonly UaNodeId _accessToken;

    /// <summary>创建前已校验凭据及加密模式，只保留不可变身份和原通道。</summary>
    internal UaTcpSessionlessTransport(UaClient client, IClientChannel channel, UaNodeId accessToken)
    { _client = client; _channel = channel; _accessToken = accessToken; }

    /// <summary>不允许以无会话身份创建订阅、打开Session或调用依赖Session所有权的服务。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default) where T : IUaServiceResponse
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsAllowed(request)) throw new UaException(UaStatusCodes.BadServiceUnsupported, "The UA service requires a session.");
        return _client.InvokeSessionlessAsync(request, decoder, _channel, _accessToken, cancellationToken);
    }

    /// <summary>Part4第6.3节允许的十四服务共用同一静态类型判定，不通过方法名、反射或动态代码分派。</summary>
    internal static bool IsAllowed(IUaServiceRequest request) => request is ReadRequest or WriteRequest or HistoryReadRequest or HistoryUpdateRequest
        or CallRequest or BrowseRequest or BrowseNextRequest or TranslateBrowsePathsToNodeIdsRequest
        or AddNodesRequest or AddReferencesRequest or DeleteNodesRequest or DeleteReferencesRequest or QueryFirstRequest or QueryNextRequest;
}
