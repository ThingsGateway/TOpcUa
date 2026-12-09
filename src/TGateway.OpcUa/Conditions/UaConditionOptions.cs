using System;

namespace TGateway.OpcUa;

/// <summary>独立宿主的条件实例合同，安装时固定身份、确认策略及有界历史预算。</summary>
public sealed record UaConditionOptions
{
    /// <summary>已注册业务命名空间中的唯一实例身份，标准命名空间不能被业务条件占用。</summary>
    public required UaNodeId NodeId { get; init; }
    /// <summary>来源对象内唯一的条件名，同时作为实例的浏览名。</summary>
    public required string Name { get; init; }
    /// <summary>必须是非抽象ConditionType派生类型，默认采用离散偏离正常值告警。</summary>
    public UaNodeId EventType { get; init; } = UaNodeIds.OffNormalAlarmType;
    /// <summary>事件路由来源，宿主可以通过HasNotifier把来源连接到Server。</summary>
    public UaNodeId SourceNode { get; init; } = UaNodeIds.Server;
    /// <summary>实例的层次父节点，未指定时沿用事件来源；自来源条件须显式提供已存在的父节点。</summary>
    public UaNodeId ParentNode { get; init; }
    /// <summary>HasCondition 关系的来源，未指定时沿用事件来源，可与层次父节点和事件来源分别配置。</summary>
    public UaNodeId ConditionSourceNode { get; init; }
    /// <summary>显式接纳宿主使用的零严重度，默认仍只接纳 1 到 1000。</summary>
    public bool AllowZeroSeverity { get; init; }
    /// <summary>来源数据变量身份，未提供时保留标准空节点。</summary>
    public UaNodeId InputNode { get; init; }
    /// <summary>条件所属语义类别，由宿主提供真实标准或业务类别节点。</summary>
    public UaNodeId ConditionClassId { get; init; } = UaNodeIds.BaseConditionClassType;
    /// <summary>语义类别显示文本，不作为身份键。</summary>
    public UaLocalizedText ConditionClassName { get; init; }
    /// <summary>是否在确认之后仍要求独立复核；关闭时ConfirmedState始终为真。</summary>
    public bool RequiresConfirmation { get; init; }
    /// <summary>是否创建可选的 ConfirmedState 子树和 Confirm 方法；关闭时不能要求独立复核。</summary>
    public bool SupportsConfirmation { get; init; } = true;
    /// <summary>锁存独立于Active，来源恢复正常、确认及按配置复核后才允许显式Reset清除。</summary>
    public bool Latching { get; init; }
    /// <summary>按每个客户端的事件where维护保留范围，离开范围时发一次Retain=false；开关不作为实例子节点。</summary>
    public bool SupportsFilteredRetain { get; init; }
    /// <summary>允许声音提示的配置，与客户端静音状态分别维护。</summary>
    public bool AudibleEnabled { get; init; } = true;
    /// <summary>声音正文与来源标识，未配置时正文为空；安装时复制，驱动不播放声音。</summary>
    public UaAlarmSound? AudibleSound { get; init; }
    /// <summary>宿主激活延时策略的配置，以标准毫秒暴露；实际采集与计时由宿主执行。</summary>
    public TimeSpan OnDelay { get; init; }
    /// <summary>宿主恢复延时策略的配置，不改变SetActive立即采纳宿主已评估状态的合同。</summary>
    public TimeSpan OffDelay { get; init; }
    /// <summary>证书到期类型的监测对象与期限，其他类型不得配置。</summary>
    public UaCertificateAlarmOptions? CertificateAlarm { get; init; }
    /// <summary>信任列表过期类型的列表身份、最近UTC更新和期望更新频率。</summary>
    public UaTrustListAlarmOptions? TrustListAlarm { get; init; }
    /// <summary>偏差类型的目标变量、等待时间与绝对容差。</summary>
    public UaDiscrepancyAlarmOptions? DiscrepancyAlarm { get; init; }
    /// <summary>宿主已识别的干扰/抖动告警不进入区间速率，激活总数和持续时间仍保留，驱动不臆测设备抖动。</summary>
    public bool ExcludeFromAlarmRate { get; init; }
    /// <summary>宿主重新告警策略的间隔，零表示未启用策略；驱动不为该配置创建自动定时器。</summary>
    public TimeSpan ReAlarmTime { get; init; }
    /// <summary>在标准状态方法提交之前允许宿主否决硬件或业务操作；为空时直接执行标准行为。</summary>
    public UaConditionOperationHandler? OperationHandler { get; init; }
    /// <summary>初始事件严重程度，遵循标准的1到1000范围。</summary>
    public ushort Severity { get; init; } = 500;
    /// <summary>重新激活前尚未完成确认的历史分支上限，超限拒绝新激活且不丢弃旧分支。</summary>
    public int MaximumBranches { get; init; } = 32;
    /// <summary>每个分支保留的历史EventId上限，最旧身份超出预算后明确返回未知事件。</summary>
    public int MaximumEventIdsPerBranch { get; init; } = 128;
    /// <summary>定时和单次搁置均不得超过此期限，避免无期限搁置导致告警永久消失。</summary>
    public TimeSpan MaximumShelvingTime { get; init; } = TimeSpan.FromHours(8);
    /// <summary>初始告警组成员关系，安装时复制；后续成员由真实标准引用维护，重复身份不允许。</summary>
    public UaNodeId[]? Groups { get; init; }
    /// <summary>限值类型的具体阈值；未配置的阈值不参与评估。</summary>
    public UaAlarmLimits? Limits { get; init; }
    /// <summary>偏差告警的设定值来源，数值由宿主随评估输入提供。</summary>
    public UaNodeId SetpointNode { get; init; }
    /// <summary>离散偏离正常值告警的正常状态来源节点。</summary>
    public UaNodeId NormalStateNode { get; init; }
    /// <summary>条件、字段和实例方法的角色与安全约束，安装时深复制，运行中不借用宿主数组。</summary>
    public UaNodeOptions? NodeOptions { get; init; }

    /// <summary>在分配实例和修改模型之前验证预算、时间、字符串及阈值。</summary>
    internal void Validate()
    {
        if (NodeId.IsNull || NodeId.NamespaceIndex == 0 || EventType.IsNull || SourceNode.IsNull)
            throw new ArgumentException("A condition requires a business identity, event type, and source node.");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 256 || Severity > UaEvent.MaximumSeverity || Severity == 0 && !AllowZeroSeverity)
            throw new ArgumentException("The condition name or severity is invalid.");
        if (RequiresConfirmation && !SupportsConfirmation)
            throw new ArgumentException("Required confirmation needs the optional confirmation model.");
        if (MaximumBranches is < 1 or > 1024 || MaximumEventIdsPerBranch is < 1 or > 4096
            || (long)(MaximumBranches + 1) * MaximumEventIdsPerBranch > 65536)
            throw new ArgumentOutOfRangeException(nameof(MaximumBranches), "The condition identity budget is invalid.");
        if (MaximumShelvingTime <= TimeSpan.Zero || MaximumShelvingTime > TimeSpan.FromDays(365))
            throw new ArgumentOutOfRangeException(nameof(MaximumShelvingTime));
        if (ReAlarmTime < TimeSpan.Zero || ReAlarmTime > TimeSpan.FromDays(365))
            throw new ArgumentOutOfRangeException(nameof(ReAlarmTime));
        if (OnDelay < TimeSpan.Zero || OnDelay > TimeSpan.FromDays(365)) throw new ArgumentOutOfRangeException(nameof(OnDelay));
        if (OffDelay < TimeSpan.Zero || OffDelay > TimeSpan.FromDays(365)) throw new ArgumentOutOfRangeException(nameof(OffDelay));
        if (AudibleSound?.Data.Length > UaCondition.MaximumBinaryFieldLength
            || AudibleSound?.ListId?.Length > 4096 || AudibleSound?.AgencyId?.Length > 4096 || AudibleSound?.VersionId?.Length > 4096)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The alarm sound exceeds its field capacity.");
        DiscrepancyAlarm?.Validate();
        if (Groups is { Length: > 256 }) throw new ArgumentOutOfRangeException(nameof(Groups));
        Limits?.Validate();
    }
}
