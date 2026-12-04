using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 所有服务请求共享的认证、期限与关联头。
/// </summary>
public interface IUaServiceRequest : IUaEncodable
{
    /// <summary>
    /// 调用方提供的诊断与审计选项，提交不会回写认证或关联状态。
    /// </summary>
    RequestHeader RequestHeader { get; set; }

    /// <summary>
    /// 使用本次调用独占的头编码正文，允许同一请求被多个在途调用复用。
    /// </summary>
    void Encode(ref UaBinaryWriter writer, RequestHeader requestHeader);
}
