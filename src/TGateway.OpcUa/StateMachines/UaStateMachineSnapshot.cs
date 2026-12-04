using System;

namespace TGateway.OpcUa;

/// <summary>单代次状态与最近转换的不可变视图，停用保留历史信息但协议值返回BadStateNotActive。</summary>
public sealed record UaStateMachineSnapshot
{
    /// <summary>标准对象的诊断及结果与状态共用同一不可变发布代次，不向宿主暴露内部存储。</summary>
    internal UaStateMachineData? Data { get; init; }
    /// <summary>是否具有活动状态，不能将空NodeId解释为一个成功的状态。</summary>
    public bool Active { get; init; }
    /// <summary>最初声明状态的NodeId，派生类型复制声明不改变线上身份。</summary>
    public UaNodeId StateId { get; init; }
    /// <summary>状态完整BrowseName，命名空间参与唯一性。</summary>
    public UaQualifiedName StateName { get; init; }
    /// <summary>状态面向人的本地化显示名。</summary>
    public UaLocalizedText StateDisplayName { get; init; }
    /// <summary>结合活动子机的有效显示名；存在多个并行子机时使用声明顺序中最后一个活动子机。</summary>
    public UaLocalizedText EffectiveDisplayName { get; init; }
    /// <summary>来自真实StateNumber属性，不按数组下标推算。</summary>
    public uint StateNumber { get; init; }
    /// <summary>最近实际通过的最初声明转换身份，无转换时为空。</summary>
    public UaNodeId TransitionId { get; init; }
    /// <summary>最近转换完整BrowseName。</summary>
    public UaQualifiedName TransitionName { get; init; }
    /// <summary>最近转换的本地化显示名。</summary>
    public UaLocalizedText TransitionDisplayName { get; init; }
    /// <summary>来自必需TransitionNumber属性，尚无最近转换时保持零。</summary>
    public uint TransitionNumber { get; init; }
    /// <summary>最近真实转换的UTC时刻，不随读取、同值或可用列表更新改变。</summary>
    public DateTime TransitionTime { get; init; }
    /// <summary>当前状态或活动后代最近进入的UTC时间，不改写祖先本地TransitionTime。</summary>
    public DateTime EffectiveTransitionTime { get; init; }
    /// <summary>当前状态进入时刻，用作CurrentState的源时标。</summary>
    public DateTime StateTime { get; init; }
}
