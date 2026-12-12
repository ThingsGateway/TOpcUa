using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 历史和监控聚合的品质策略，在打开游标前完成配置。
/// </summary>
public sealed record UaAggregateOptions
{
    /// <summary>
    /// 时间品质与允许配置的函数将不确定样本计为坏值；函数自身的明确规则优先。
    /// </summary>
    public bool TreatUncertainAsBad { get; set; } = true;

    /// <summary>
    /// 判为坏品质所需的坏数据比例，单位百分数，包含等于阈值的情况。
    /// </summary>
    public byte PercentDataBad { get; set; } = 100;

    /// <summary>
    /// 判为好品质所需的好数据比例，单位百分数，包含等于阈值的情况。
    /// </summary>
    public byte PercentDataGood { get; set; } = 100;

    /// <summary>
    /// 插值边界超过末尾时使用最后两个非坏样本的斜率，否则保持末值并标记不确定。
    /// </summary>
    public bool UseSlopedExtrapolation { get; set; }

    /// <summary>
    /// 拒绝超出百分数域的配置，不悄悄截断或调整客户端品质要求。
    /// </summary>
    internal void Validate()
    {
        if (PercentDataBad > 100 || PercentDataGood > 100)
            throw new UaException(UaStatusCodes.BadAggregateConfigurationRejected, "Aggregate quality percentages must be between zero and one hundred.");
    }

    /// <summary>
    /// 源生成协议模型只在边界读取一次，后续修改请求对象不会改变活动游标。
    /// </summary>
    internal static UaAggregateOptions Capture(AggregateConfiguration configuration, UaAggregateOptions defaults)
    {
        if (configuration == null)
            throw new UaException(UaStatusCodes.BadAggregateConfigurationRejected, "Aggregate quality configuration is required.");
        var result = configuration.UseServerCapabilitiesDefaults ? defaults : new UaAggregateOptions
        {
            TreatUncertainAsBad = configuration.TreatUncertainAsBad,
            PercentDataBad = configuration.PercentDataBad,
            PercentDataGood = configuration.PercentDataGood,
            UseSlopedExtrapolation = configuration.UseSlopedExtrapolation
        };
        result.Validate();
        return result;
    }
}
