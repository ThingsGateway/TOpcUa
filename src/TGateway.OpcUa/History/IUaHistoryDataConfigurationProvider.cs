namespace TGateway.OpcUa;

/// <summary>
/// 历史provider公开实际计算配置，服务器据此发布HistoricalDataConfigurationType而不猜测插值和品质规则。
/// </summary>
public interface IUaHistoryDataConfigurationProvider
{
    /// <summary>
    /// 没有逐节点覆盖时实际使用的不可变默认合同。
    /// </summary>
    UaHistoricalDataConfiguration DefaultDataConfiguration { get; }

    /// <summary>
    /// 返回指定变量的实际合同；未单独配置的变量使用DefaultDataConfiguration，不创建新的配置身份。
    /// </summary>
    UaHistoricalDataConfiguration GetDataConfiguration(UaNodeId nodeId);
}
