namespace TGateway.OpcUa;

/// <summary>
/// 历史provider显式声明可浏览的能力，未实现此可选合同的provider不被推断为可写或支持聚合。
/// </summary>
public interface IUaHistoryCapabilitiesProvider
{
    /// <summary>
    /// 服务器首次启动时读取并复制一次；后续业务请求仍由provider执行自己的权限和操作校验。
    /// </summary>
    UaHistoryCapabilities Capabilities { get; }
}
