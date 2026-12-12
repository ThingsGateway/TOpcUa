using Opc.Ua;

namespace TOpcUa.TransportBenchmarks;

/// <summary>业务输入适配官方条件状态机，仅补充设备激活及报告入口，不替换任何标准方法。</summary>
internal sealed class ReferenceCondition : AlarmConditionState
{
    /// <summary>分支沿用同一个遥测上下文，保持官方克隆和条件方法的资源所有权。</summary>
    private readonly ITelemetryContext _telemetry;

    /// <summary>可选确认和搁置节点必须在官方Create分配实例身份前存在。</summary>
    internal ReferenceCondition(ITelemetryContext telemetry, NodeState parent) : base(telemetry, parent)
    {
        _telemetry = telemetry;
        ConfirmedState = new TwoStateVariableState(this);
        Confirm = new AddCommentMethodState(this);
        ShelvingState = new ShelvedStateMachineState(this);
        MaxTimeShelved = PropertyState<double>.With<VariantBuilder>(this, 28800000);
    }

    /// <summary>重新激活前为尚未完成的旧代次保留官方分支，新的激活需要独立确认。</summary>
    internal void Change(ISystemContext context, bool active)
    {
        if (active && !ActiveState!.Id!.Value)
        {
            if (Retain!.Value && (!AckedState!.Id!.Value || !ConfirmedState!.Id!.Value))
                CreateBranch(context, new NodeId(System.Guid.NewGuid(), NodeId.NamespaceIndex));
            SetAcknowledgedState(context, false);
            SetConfirmedState(context, false);
        }
        SetActiveState(context, active);
        ReportStateChange(context, false);
    }

    /// <summary>官方CreateBranch仍复制完整实例和历史EventId，业务适配器只提供同类型空壳。</summary>
    protected override ConditionState? CreateBranchInstance() => new ReferenceCondition(_telemetry, Parent!);
}
