using System;

namespace TGateway.OpcUa;

/// <summary>宿主已确定的一份完整告警状态；导入后事件身份、历史分支和标准确认仍由条件实例管理。</summary>
public sealed record UaConditionUpdate
{
    /// <summary>宿主当前业务条件是否处于活动状态。</summary>
    public required bool Active { get; init; }
    /// <summary>宿主是否已经确认本代次；确认与是否活动分别保存。</summary>
    public required bool Acked { get; init; }
    /// <summary>宿主要求保留此代次；活动、未确认、未复核或当前代次锁存时不能指定为假。</summary>
    public required bool Retain { get; init; }
    /// <summary>双阶段确认的复核状态；为空时采用本实例配置，单阶段实例始终为真。</summary>
    public bool? Confirmed { get; init; }
    /// <summary>本次业务事件的UTC时间，也用于本次实际改变的品质、严重程度及注释来源时刻。</summary>
    public required DateTime Time { get; init; }
    /// <summary>宿主收到本次业务事件的UTC时间，允许与业务时间不同。</summary>
    public required DateTime ReceiveTime { get; init; }
    /// <summary>本代次的来源显示名；标准确认和后续报告继续保留此名称，不作为身份键。</summary>
    public required string SourceName { get; init; }
    /// <summary>本次状态的业务消息，空值可显式清除上一条消息。</summary>
    public UaLocalizedText Message { get; init; }
    /// <summary>本次状态的宿主注释，空值可显式清除上一条注释。</summary>
    public UaLocalizedText Comment { get; init; }
    /// <summary>来源品质使用标准状态码，不从活动位或严重程度推断。</summary>
    public uint Quality { get; init; } = UaStatusCodes.Good;
    /// <summary>标准严重程度为1到1000，默认使用中等严重程度。</summary>
    public ushort Severity { get; init; } = 500;
}
