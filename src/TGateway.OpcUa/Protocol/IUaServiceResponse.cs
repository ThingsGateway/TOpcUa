using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 所有服务响应共享的服务状态与操作诊断头。
/// </summary>
public interface IUaServiceResponse : IUaEncodable
{
    /// <summary>
    /// 响应头中的句柄与服务结果独立于操作结果数组。
    /// </summary>
    ResponseHeader ResponseHeader { get; set; }
}
