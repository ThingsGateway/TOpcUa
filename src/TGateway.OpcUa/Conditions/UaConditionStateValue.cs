using System;

namespace TGateway.OpcUa;

/// <summary>两态的最近真实转换；重复报告不移动时刻，实例共享状态与分支状态分别保存。</summary>
internal struct UaConditionStateValue
{
    /// <summary>最近采纳的布尔状态，仅用于识别实际边沿。</summary>
    internal bool Value;
    /// <summary>状态首次建立或最近改变的UTC时刻，不是本次事件报告时刻。</summary>
    internal DateTime TransitionTime;

    /// <summary>只在初值或边沿更新转换时刻，返回是否需要推进有效子状态时间。</summary>
    internal bool Observe(bool value, DateTime now)
    {
        if (TransitionTime != default && value == Value) return false;
        Value = value;
        TransitionTime = now;
        return true;
    }
}
