using System;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>一轮条件的独立确认代次；历史EventId始终绑定该对象，重新激活不能改变其归属。</summary>
internal sealed class UaConditionBranch
{
    /// <summary>当前分支为空身份，退入历史分支时只改变该身份而不重绑其事件索引。</summary>
    internal UaNodeId Id;
    /// <summary>来源激活及锁存状态随本代次保存，历史分支不随当前输入继续改变。</summary>
    internal bool Active, Acked = true, Confirmed = true, Latched;
    /// <summary>不支持确认的普通条件由宿主显式维护保留资格，不借用告警ActiveState。</summary>
    internal bool ManualRetain;
    /// <summary>重新告警计数属于本代次，旧分支操作不得改变当前循环的计数。</summary>
    internal short ReAlarmRepeatCount;
    /// <summary>限值状态随原代次固定，历史分支的注释或确认不借用新一轮输入状态。</summary>
    internal UaConditionLimitState Limits;
    /// <summary>分支各两态的独立转换时间，数组在建立代次时一次分配。</summary>
    internal UaConditionStateValue[] StateValues = Array.Empty<UaConditionStateValue>();
    /// <summary>分支自己的限值机转换记录，不随新代次输入变化。</summary>
    internal UaConditionMachineValue LimitMachine;
    /// <summary>有效启用子状态最近改变时刻及当时文本，普通注释报告不会移动它。</summary>
    internal DateTime EffectiveTime;
    /// <summary>有效状态文本在实际子状态变化时固定，事件字段及变量共享此不可变文本。</summary>
    internal UaLocalizedText EffectiveText;
    /// <summary>严重程度及上次严重程度属于本代次，注释旧分支不覆盖当前告警。</summary>
    internal ushort Severity, LastSeverity;
    /// <summary>来源品质在事件及Quality变量中使用相同标准状态。</summary>
    internal uint Quality;
    /// <summary>业务消息和用户注释按值保存，不保存用户凭据。</summary>
    internal UaLocalizedText Message, Comment;
    /// <summary>宿主导入的来源显示名随原代次保存，后续确认不会退回实例默认名称。</summary>
    internal string? SourceName;
    /// <summary>最近成功操作的稳定用户名称，不是会话认证令牌。</summary>
    internal string? ClientUserId;
    /// <summary>各条件变量的来源时刻只有实际值改变才更新。</summary>
    internal DateTime QualityTime, SeverityTime, CommentTime;
    /// <summary>最后报告的完整不可变事件供刷新复用，避免重新生成EventId。</summary>
    internal UaEvent? LastEvent;
    /// <summary>同一代次的有界身份顺序用于确定性淘汰，字典归属由条件实例维护。</summary>
    internal readonly Queue<string> EventIds = new();
}

/// <summary>一次评估原子采纳的四个限值位，不以当前实例的全局字段覆盖历史分支。</summary>
internal readonly record struct UaConditionLimitState(bool HighHigh, bool High, bool Low, bool LowLow);
