namespace TGateway.OpcUa;

/// <summary>
/// 历史变量的不可变插值与聚合配置，配置对象身份允许多个变量共享同一合同。
/// </summary>
public sealed record UaHistoricalDataConfiguration
{
    /// <summary>
    /// 标准默认对象使用HAConfiguration；独立业务配置必须提供非零命名空间身份。
    /// </summary>
    public UaNodeId ConfigurationId { get; init; } = UaNodeIds.HAConfiguration;

    /// <summary>
    /// 指定时刻和时间加权聚合使用阶梯保持，关闭时按数值斜率插值。
    /// </summary>
    public bool Stepped { get; init; }

    /// <summary>
    /// 请求UseServerCapabilitiesDefaults时实际采用的品质与外推策略。
    /// </summary>
    public UaAggregateOptions AggregateConfiguration { get; init; } = new();

    /// <summary>
    /// 拒绝空身份、占用其它标准身份或非法品质，不能发布与计算器不同的配置。
    /// </summary>
    internal void Validate()
    {
        if (ConfigurationId.IsNull || ConfigurationId.NamespaceIndex == 0 && ConfigurationId != UaNodeIds.HAConfiguration
            || AggregateConfiguration == null)
            throw new System.ArgumentException("A historical data configuration requires a valid object identity and aggregate defaults.");
        AggregateConfiguration.Validate();
    }
}
