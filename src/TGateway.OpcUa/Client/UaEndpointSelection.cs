using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 独占的选择结果；广告身份和实际连接地址分别保留，不把发现结果当作信任凭据。
/// </summary>
public sealed class UaEndpointSelection
{
    /// <summary>
    /// 产生本次广告的发现地址，主机替换仅由显式选项控制。
    /// </summary>
    public Uri DiscoveryUrl { get; }

    /// <summary>
    /// 调用方后继建立连接的地址，显式主机替换不改变广告端口或路径。
    /// </summary>
    public Uri ConnectUrl { get; }

    /// <summary>
    /// 已复制证书、应用描述和身份数组的广告端点，修改原始发现响应不会改变此快照。
    /// </summary>
    public EndpointDescription Endpoint { get; }

    /// <summary>
    /// 当前身份类型下选中的可用用户策略，不自动发送任何凭据。
    /// </summary>
    public UserTokenPolicy UserTokenPolicy { get; }

    /// <summary>
    /// 只由完成验证与快照复制的选择器建立结果。
    /// </summary>
    internal UaEndpointSelection(Uri discoveryUrl, Uri connectUrl, EndpointDescription endpoint, UserTokenPolicy token)
    {
        DiscoveryUrl = discoveryUrl;
        ConnectUrl = connectUrl;
        Endpoint = endpoint;
        UserTokenPolicy = token;
    }
}
