using System;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>宿主显式调度的抑制与首发规则，先完整采样再合并提交，无后台线程且不覆盖其他引擎或人工抑制。</summary>
public sealed class UaAlarmSuppressionEngine : IDisposable
{
    /// <summary>规则与告警目录共用同步边界，避免目录锁和引擎锁互相等待。</summary>
    private readonly UaConditionManager _manager;
    /// <summary>注册容量在首次规则前固定，删除失效组或注销会归还容量。</summary>
    private readonly int _maximumGroups;
    /// <summary>单个组在本引擎只有一个来源；不同组及不同引擎可控制相同告警。</summary>
    private readonly Dictionary<UaNodeId, UaAlarmSuppressionRule> _rules = new();
    /// <summary>复用采样计划，来源异常时尚未改变任何规则的上次成功状态。</summary>
    private readonly List<(UaAlarmSuppressionRule Rule, bool Active, bool Retired)> _plan = new();
    /// <summary>双缓冲保留本引擎上次与本次合并结果，来源切换不产生短暂解除再抑制。</summary>
    private HashSet<UaCondition> _suppressed = new(), _nextSuppressed = new(), _first = new(), _nextFirst = new();
    /// <summary>本次受影响实例包含新旧结果，动态移除成员仍能撤销本引擎自己的贡献。</summary>
    private readonly HashSet<UaCondition> _affected = new();
    /// <summary>源函数不能递归评估、注册或释放本引擎；失败后恢复正常准入。</summary>
    private bool _evaluating, _disposed;

    /// <summary>所有时间与生命周期归所属条件目录，零容量可显式关闭规则注册。</summary>
    public UaAlarmSuppressionEngine(UaConditionManager manager, int maximumGroups = 256)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumGroups);
        _manager = manager;
        _maximumGroups = maximumGroups;
    }

    /// <summary>注册真实抑制组；来源函数须同步无阻塞，第一次Evaluate即采纳当前值。</summary>
    public void RegisterSuppressionGroup(UaAlarmGroup group, Func<bool> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_manager.Gate)
        {
            RequireRegistration(group);
            if (!_manager.Server.AddressSpace.IsSubtypeOf(group.Node.TypeDefinition, UaNodeIds.AlarmSuppressionGroupType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "A suppression rule requires an AlarmSuppressionGroupType instance.");
            _rules.Add(group.NodeId, new(group, source, null));
        }
    }

    /// <summary>使用告警自己的标准FirstInGroup对象作为成员目录；活动时设置首发标记并抑制其组内其他告警。</summary>
    public void RegisterFirstInGroupAlarm(UaCondition firstAlarm)
    {
        ArgumentNullException.ThrowIfNull(firstAlarm);
        lock (_manager.Gate)
        {
            RequireMutable();
            _manager.Require(firstAlarm);
            var group = firstAlarm.FirstInGroup;
            RequireRegistration(group);
            _rules.Add(group.NodeId, new(group, null, firstAlarm));
        }
    }

    /// <summary>在一次可重入保护内采样全部来源并准备全部成员，任何来源或模型错误都不会发布半次规则结果。</summary>
    public void Evaluate()
    {
        lock (_manager.Gate)
        {
            RequireMutable();
            _manager.RequireActive();
            _evaluating = true;
            try { Reconcile(true); }
            finally { ClearWork(); _evaluating = false; }
        }
    }

    /// <summary>注销只撤销该规则贡献，其余来源沿用上次已采纳值，不额外执行用户来源函数。</summary>
    public bool Unregister(UaNodeId groupId)
    {
        lock (_manager.Gate)
        {
            RequireMutable();
            if (!_rules.ContainsKey(groupId)) return false;
            ValidateApplied();
            _evaluating = true;
            try { Reconcile(false, groupId); }
            finally { ClearWork(); _evaluating = false; }
            return true;
        }
    }

    /// <summary>释放全部本引擎贡献，重复释放无副作用；服务器已停止时只清除来源引用而不报告事件。</summary>
    public void Dispose()
    {
        lock (_manager.Gate)
        {
            if (_disposed) return;
            RequireMutable();
            ValidateApplied();
            _evaluating = true;
            try { Reconcile(false, clear: true); _disposed = true; }
            finally { ClearWork(); _evaluating = false; }
            _plan.Clear();
            _affected.Clear();
            _nextSuppressed.Clear();
            _nextFirst.Clear();
        }
    }

    /// <summary>注册前验证服务器与实例所有权、重复身份和容量，失败不改变已安装规则。</summary>
    private void RequireRegistration(UaAlarmGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        RequireMutable();
        if (!ReferenceEquals(group.Manager, _manager)) throw new UaException(UaStatusCodes.BadInvalidArgument, "The group belongs to another condition manager.");
        group.Require();
        if (_rules.ContainsKey(group.NodeId)) throw new UaException(UaStatusCodes.BadNodeIdExists, "The alarm group already has a rule in this engine.");
        if (_rules.Count >= _maximumGroups) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The suppression rule capacity has been reached.");
    }

    /// <summary>先验证全部可能写入的存活对象，审批回调内不能通过释放引擎重入改变同一告警。</summary>
    private void ValidateApplied()
    {
        if (_manager.IsStopped) return;
        foreach (var alarm in _suppressed) if (_manager.Owns(alarm)) alarm.RequireAlarmControl();
        foreach (var alarm in _first) if (_manager.Owns(alarm)) alarm.RequireAlarmControl();
    }

    /// <summary>稳定规则和成员目录复用缓冲；删除组自动退役，旧实例的来源引用仍在本次完整清理。</summary>
    private void Reconcile(bool sample, UaNodeId excludedGroup = default, bool clear = false)
    {
        _plan.Clear();
        _nextSuppressed.Clear();
        _nextFirst.Clear();
        var space = _manager.Server.AddressSpace;
        var modelVersion = space.ModelVersion;
        var modelMutation = space.ModelMutationStamp;
        foreach (var rule in _rules.Values)
        {
            var retired = clear || rule.Group.NodeId == excludedGroup || rule.Group.Node.IsDeleted || rule.FirstAlarm != null && !_manager.Owns(rule.FirstAlarm);
            var active = !retired && (sample ? rule.FirstAlarm?.Current.Active ?? rule.Source!() : rule.Active);
            _plan.Add((rule, active, retired));
            if (!active) continue;
            rule.Group.CollectAlarms(_nextSuppressed, rule.FirstAlarm);
            if (rule.FirstAlarm != null) _nextFirst.Add(rule.FirstAlarm);
        }
        if (modelVersion != space.ModelVersion || modelMutation != space.ModelMutationStamp)
            throw new UaException(UaStatusCodes.BadInvalidState, "The alarm model changed while suppression sources were being sampled.");
        _affected.Clear();
        _affected.UnionWith(_suppressed);
        _affected.UnionWith(_nextSuppressed);
        _affected.UnionWith(_first);
        _affected.UnionWith(_nextFirst);
        if (!_manager.IsStopped)
            foreach (var alarm in _affected) if (_manager.Owns(alarm)) alarm.RequireAlarmControl();
        foreach (var alarm in _affected)
            alarm.ApplyEngineControl(this, _nextSuppressed.Contains(alarm), _nextFirst.Contains(alarm), !_manager.IsStopped && _manager.Owns(alarm));
        foreach (var item in _plan)
        {
            item.Rule.Active = item.Active;
            if (item.Retired) _rules.Remove(item.Rule.Group.NodeId);
        }
        (_suppressed, _nextSuppressed) = (_nextSuppressed, _suppressed);
        (_first, _nextFirst) = (_nextFirst, _first);
    }

    /// <summary>来源回调期间的结构重入必须明确失败，避免枚举失效或清理覆盖尚未提交的结果。</summary>
    private void RequireMutable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_evaluating) throw new UaException(UaStatusCodes.BadInvalidState, "A suppression source cannot reenter the engine.");
    }

    /// <summary>工作缓冲保留容量但释放本次引用，已退役规则和移除成员不会一直被上一轮临时集合持有。</summary>
    private void ClearWork()
    {
        _plan.Clear();
        _affected.Clear();
        _nextSuppressed.Clear();
        _nextFirst.Clear();
    }
}

/// <summary>单条规则只保存来源、实际组及上次成功采纳值，状态与清理由所属引擎统一管理。</summary>
internal sealed record UaAlarmSuppressionRule(UaAlarmGroup Group, Func<bool>? Source, UaCondition? FirstAlarm)
{
    /// <summary>注销其它规则时使用最近已采纳状态，不重新执行用户来源函数。</summary>
    internal bool Active { get; set; }
}
