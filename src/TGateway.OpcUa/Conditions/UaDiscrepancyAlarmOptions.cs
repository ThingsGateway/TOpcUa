using System;

namespace TGateway.OpcUa;

/// <summary>实际值到达目标值的偏差合同，采集调度由宿主提供，连续偏差按服务器单调时钟评估。</summary>
public sealed record UaDiscrepancyAlarmOptions
{
    /// <summary>目标值的来源变量身份，宿主评估时传入同一业务来源的实际目标值。</summary>
    public required UaNodeId TargetValueNode { get; init; }
    /// <summary>同一目标下允许连续偏差的时间，零表示首次评估即可激活。</summary>
    public TimeSpan ExpectedTime { get; init; }
    /// <summary>允许的非负绝对差，等于容差时仍为正常。</summary>
    public double Tolerance { get; init; }

    /// <summary>目标、期限及容差在模型建立前完整校验，不采纳非有限或负数合同。</summary>
    internal void Validate()
    {
        if (TargetValueNode.IsNull) throw new ArgumentException("A discrepancy alarm requires a target value node.");
        if (ExpectedTime < TimeSpan.Zero || ExpectedTime > TimeSpan.FromDays(365)) throw new ArgumentOutOfRangeException(nameof(ExpectedTime));
        if (!double.IsFinite(Tolerance) || Tolerance < 0) throw new ArgumentOutOfRangeException(nameof(Tolerance));
    }
}
