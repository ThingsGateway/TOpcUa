using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TUtility;

namespace TOpcUa;

/// <summary>独立服务器的有界条件目录，统一串行状态与单次到期调度，不给每个告警创建线程或轮询器。</summary>
public sealed class UaConditionManager
{
    /// <summary>条件写入与模型提交共用协调锁，模型回调、条件安装和失效范围重采样保持同一锁序。</summary>
    internal readonly object Gate;
    /// <summary>所属服务器拥有真实时间、地址空间及事件路由。</summary>
    internal readonly UaServer Server;
    /// <summary>实例共享源生成签名目录，仅UaMethod安装时复制自己的可变协议参数。</summary>
    internal readonly UaConditionMethod[] Methods = UaConditionMethods.Create();
    /// <summary>单个转换的效果声明有界，不能用大量重叠类型或通知范围放大目录扫描。</summary>
    private const int MaximumTransitionEffects = 256;
    /// <summary>活跃实例按真实身份索引，删除重建不会让旧对象重新获得方法资格。</summary>
    private readonly Dictionary<UaNodeId, UaCondition> _conditions = new();
    /// <summary>搁置对象属于原条件，审计无需扫描全部条件或猜测业务NodeId文本。</summary>
    private readonly Dictionary<UaNodeId, UaCondition> _shelvingOwners = new();
    /// <summary>未安装指标时不分配统计目录，每次条件报告只有空目录快路径。</summary>
    private Dictionary<UaNodeId, UaAlarmMetrics>? _metrics;
    /// <summary>未安装汇总时不分配目录或遍历来源图，告警报告只经过空目录检查。</summary>
    private Dictionary<UaNodeId, UaAlarmSummary>? _summaries;
    /// <summary>单次定时器只跟踪最近期限，重排代次使迟到回调不能清除新定时器。</summary>
    private TimerX? _timer;
    /// <summary>每次重排递增，旧回调在取得目录锁后检查代次。</summary>
    private long _timerVersion;
    /// <summary>TimerX仅弱引用State，目录必须强持有当前装箱代次，防止GC使有效到期回调丢失。</summary>
    private object? _timerState;
    /// <summary>最近到期条件在搁置变化时固定，普通状态访问只检查此期限，未搁置时不扫描整个目录。</summary>
    private UaCondition? _nextShelved;
    /// <summary>停机关闭宿主操作与回调准入，外部持有的条件对象也不能继续报告。</summary>
    private bool _stopped;
    /// <summary>定时报告在停止交错中失败仍可观察，不悄悄记为成功送达。</summary>
    private long _reportFailures;
    /// <summary>分支在建立前预留完整别名环预算，后续注释、确认或到期报告不再竞争容量。</summary>
    private int _reservedBranches, _reservedEventIds;
    /// <summary>每次保留正文发布前推进版本，订阅提交可无锁判定捕获后是否已有新状态，不反向取得条件锁。</summary>
    private long _retainedRevision;

    /// <summary>版本仅由目录锁内发布，跨目录提交使用易失读取，不遍历条件或进入用户回调。</summary>
    internal long RetainedRevision => Volatile.Read(ref _retainedRevision);

    /// <summary>引擎清理在停机后只释放自己的状态来源，不再报告新事件。</summary>
    internal bool IsStopped => Volatile.Read(ref _stopped);

    /// <summary>调用者持有目录锁，直接核对实例所有权，不推进期限或接纳新业务操作。</summary>
    internal bool Owns(UaCondition condition) => _conditions.TryGetValue(condition.NodeId, out var current)
        && ReferenceEquals(condition, current) && !condition.Node.IsDeleted;

    /// <summary>持有目录锁的报告及停止路径使先前捕获失效，版本在事件进入订阅锁前发布。</summary>
    internal void InvalidateRetained() => Volatile.Write(ref _retainedRevision, unchecked(_retainedRevision + 1));

    /// <summary>目录规模在首次创建前由服务器固定，未使用条件时不启动任何定时工作。</summary>
    internal UaConditionManager(UaServer server)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(server.MaximumConditions);
        ArgumentOutOfRangeException.ThrowIfNegative(server.MaximumConditionBranches);
        ArgumentOutOfRangeException.ThrowIfNegative(server.MaximumConditionEventIds);
        ArgumentOutOfRangeException.ThrowIfNegative(server.MaximumAlarmMetrics);
        ArgumentOutOfRangeException.ThrowIfNegative(server.MaximumAlarmSummaries);
        Server = server;
        Gate = server.AddressSpace.ModelUpdateGate;
    }

    /// <summary>当前尚未移除的条件数量。</summary>
    public int Count { get { lock (Gate) return _conditions.Count; } }
    /// <summary>后台到期事件未能报告的累计次数。</summary>
    public long ReportFailures { get { lock (Gate) return _reportFailures; } }

    /// <summary>宿主按真实身份查找仍由目录拥有的条件，删除后的旧对象与同编号替代实例不混用。</summary>
    public bool TryGet(UaNodeId conditionId, out UaCondition? condition)
    {
        lock (Gate)
        {
            RequireActive();
            if (_conditions.TryGetValue(conditionId, out condition) && !condition.Node.IsDeleted) return true;
            condition = null;
            return false;
        }
    }

    /// <summary>原子安装可浏览的普通或抑制组，不复制任何官方对象实现。</summary>
    public UaAlarmGroup CreateGroup(UaAlarmGroupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.NodeId.IsNull || options.NodeId.NamespaceIndex == 0 || string.IsNullOrWhiteSpace(options.Name) || options.Name.Length > 256)
            throw new ArgumentException("An alarm group requires a business identity and a valid browse name.");
        lock (Gate)
        {
            RequireActive();
            var space = Server.AddressSpace;
            if (!space.TryGetNode(options.TypeDefinition, out var type) || type!.NodeClass != NodeClass.ObjectType || type.IsAbstract
                || !space.IsSubtypeOf(options.TypeDefinition, UaNodeIds.AlarmGroupType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "An alarm group requires a concrete AlarmGroupType subtype.");
            var node = new UaNode(options.NodeId, NodeClass.Object, new UaQualifiedName(options.NodeId.NamespaceIndex, options.Name),
                new UaLocalizedText(options.Name), typeDefinition: options.TypeDefinition, options: UaFileModel.CopyOptions(options.NodeOptions));
            space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { node }, addedReferences: new[] { new UaModelReference(options.ParentId, UaNodeIds.Organizes, node.NodeId) }));
            return new UaAlarmGroup(this, node);
        }
    }

    /// <summary>将标准指标原子安装到真实通知对象，已有状态只建立基线，后续实际报告自动推进统计。</summary>
    public UaAlarmMetrics CreateMetrics(UaAlarmMetricsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.NodeId.IsNull || options.NodeId.NamespaceIndex == 0 || string.IsNullOrWhiteSpace(options.Name) || options.Name.Length > 256)
            throw new ArgumentException("Alarm metrics require a business identity and a bounded nonempty name.");
        if (options.Rate == 0) throw new ArgumentOutOfRangeException(nameof(options.Rate));
        lock (Gate)
        {
            RequireActive();
            if ((_metrics?.Count ?? 0) >= Server.MaximumAlarmMetrics)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The alarm metrics capacity has been reached.");
            if (!Server.AddressSpace.TryGetNode(options.ParentId, out var parent) || parent!.NodeClass != NodeClass.Object
                || (parent.EventNotifier & EventNotifierType.SubscribeToEvents) == 0)
                throw new UaException(UaStatusCodes.BadParentNodeIdInvalid, "Alarm metrics require an event notifier object parent.");
            var metrics = new UaAlarmMetrics(this, options, parent);
            Server.AddressSpace.ApplyUpdate(metrics.CreateModel());
            (_metrics ??= new()).Add(metrics.NodeId, metrics);
            SeedMetrics(metrics);
            return metrics;
        }
    }

    /// <summary>指标只读取本目录已安装的真实分支，整个批次结束后才发布不可变视图。</summary>
    internal void SeedMetrics(UaAlarmMetrics metrics)
    {
        var version = Server.AddressSpace.ModelVersion;
        var mutation = Server.AddressSpace.ModelMutationStamp;
        metrics.BeginSeed();
        try { foreach (var condition in _conditions.Values) condition.SeedMetrics(metrics); }
        finally { metrics.EndSeed(version, mutation); }
    }

    /// <summary>报告路径不执行用户代码或创建隐藏订阅，未启用指标时不解析额外来源图。</summary>
    internal void ObserveMetrics(UaCondition condition, UaConditionBranch branch, bool countActivation)
    {
        if (_metrics == null) return;
        foreach (var metrics in _metrics.Values) metrics.Observe(condition, branch, countActivation);
    }

    /// <summary>在真实对象或变量下原子安装标准告警汇总，已报告状态立即进入完整统计基线。</summary>
    public UaAlarmSummary CreateSummary(UaAlarmSummaryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.NodeId.IsNull || options.NodeId.NamespaceIndex == 0 || string.IsNullOrWhiteSpace(options.Name) || options.Name.Length > 256)
            throw new ArgumentException("An alarm summary requires a business identity and a bounded nonempty name.");
        lock (Gate)
        {
            RequireActive();
            if ((_summaries?.Count ?? 0) >= Server.MaximumAlarmSummaries)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The alarm summary capacity has been reached.");
            if (!Server.AddressSpace.TryGetNode(options.ParentId, out var parent) || parent!.NodeClass is not (NodeClass.Object or NodeClass.Variable))
                throw new UaException(UaStatusCodes.BadParentNodeIdInvalid, "An alarm summary requires an existing object or variable parent.");
            var summary = new UaAlarmSummary(this, options, parent);
            Server.AddressSpace.ApplyUpdate(summary.CreateModel());
            (_summaries ??= new()).Add(summary.NodeId, summary);
            SeedSummary(summary);
            return summary;
        }
    }

    /// <summary>仅采纳目录拥有的当前和历史分支，整个过滤及来源重建结束后一次发布。</summary>
    internal void SeedSummary(UaAlarmSummary summary)
    {
        var version = Server.AddressSpace.ModelVersion;
        var mutation = Server.AddressSpace.ModelMutationStamp;
        summary.BeginSeed();
        try { foreach (var condition in _conditions.Values) condition.SeedSummary(summary); }
        finally { summary.EndSeed(version, mutation); }
    }

    /// <summary>报告采用刚冻结的事件更新汇总，不创建隐藏订阅，也不在热路径重新编译过滤器。</summary>
    internal void ObserveSummaries(UaCondition condition, UaConditionBranch branch)
    {
        if (_summaries == null) return;
        foreach (var summary in _summaries.Values) summary.Observe(condition, branch);
    }

    /// <summary>显式卸载仅操作原实例节点，不能按相同编号删除替代节点或改变真实告警。</summary>
    internal void RemoveSummary(UaAlarmSummary summary)
    {
        lock (Gate)
        {
            RequireActive();
            if (_summaries == null || !_summaries.TryGetValue(summary.NodeId, out var current) || !ReferenceEquals(summary, current))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm summary instance is no longer registered.");
            Server.AddressSpace.RemoveOwnedNodes(summary.ModelNodes);
            _summaries.Remove(summary.NodeId);
            summary.Retire();
        }
    }

    /// <summary>模型提交后更新统计范围并释放退役实例，删除重建相同编号不继承旧跟踪图。</summary>
    internal void UpdateMetricsModel()
    {
        lock (Gate)
        {
            if (_stopped) return;
            if (_metrics != null)
                foreach (var item in _metrics)
                    if (!item.Value.IsCurrent) { item.Value.Retire(); _metrics.Remove(item.Key); }
                    else SeedMetrics(item.Value);
            if (_summaries != null)
                foreach (var item in _summaries)
                    if (!item.Value.IsCurrent) { item.Value.Retire(); _summaries.Remove(item.Key); }
                    else SeedSummary(item.Value);
        }
    }

    /// <summary>显式移除核对原实例，清理只操作仍属原统计器的节点，不撤销告警状态。</summary>
    internal void RemoveMetrics(UaAlarmMetrics metrics)
    {
        lock (Gate)
        {
            RequireActive();
            if (_metrics == null || !_metrics.TryGetValue(metrics.NodeId, out var current) || !ReferenceEquals(metrics, current))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm metrics instance is no longer registered.");
            Server.AddressSpace.RemoveOwnedNodes(metrics.ModelNodes);
            _metrics.Remove(metrics.NodeId);
            metrics.Retire();
        }
    }

    /// <summary>为已存在的标准组或告警自己的FirstInGroup对象建立保有原节点所有权的类型化包装。</summary>
    public UaAlarmGroup GetGroup(UaNodeId groupId)
    {
        lock (Gate)
        {
            RequireActive();
            if (!Server.AddressSpace.TryGetNode(groupId, out var node))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm group does not exist.");
            if (node!.NodeClass != NodeClass.Object || !Server.AddressSpace.IsSubtypeOf(node.TypeDefinition, UaNodeIds.AlarmGroupType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The node is not an AlarmGroupType instance.");
            return new UaAlarmGroup(this, node);
        }
    }

    /// <summary>可信宿主报告真实状态转换后应用标准告警效果；先验证全部目标，取消只在整批提交前生效，返回可观察状态实际改变的告警数。</summary>
    public int ApplyTransitionEffects(UaNodeId stateMachineId, UaNodeId transitionId, CancellationToken cancellationToken = default)
    {
        lock (Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = PrepareTransitionEffects(stateMachineId, transitionId, cancellationToken);
            return CommitTransitionEffects(plan);
        }
    }

    /// <summary>调用者保有模型协调锁，报告门使停机无法在已校验批次的两个告警之间切断事件提交。</summary>
    internal int CommitTransitionEffects(Dictionary<UaCondition, UaAlarmTransitionControl> plan)
    {
        lock (Server.EventReportGate)
        {
            Server.RequireEventReports();
            var changed = 0;
            foreach (var item in plan) if (item.Key.ApplyTransitionControl(item.Value.Enabled, item.Value.Suppressed)) changed++;
            return changed;
        }
    }

    /// <summary>准备阶段只读取真实模型和告警，去重后核对所有权与重入；通用状态机可在自身提交前复用同一计划。</summary>
    internal Dictionary<UaCondition, UaAlarmTransitionControl> PrepareTransitionEffects(UaNodeId stateMachineId, UaNodeId transitionId, CancellationToken cancellationToken)
    {
        RequireActive();
        var space = Server.AddressSpace;
        if (!space.TryGetNode(stateMachineId, out var machine) || !space.TryGetNode(transitionId, out var transition))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The state machine or transition no longer exists.");
        if (machine!.NodeClass != NodeClass.Object || !space.IsSubtypeOf(machine.TypeDefinition, UaNodeIds.StateMachineType)
            || transition!.NodeClass != NodeClass.Object || !space.IsSubtypeOf(transition.TypeDefinition, UaNodeIds.TransitionType))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Alarm effects require a state machine instance and a TransitionType object.");
        var belongs = false;
        foreach (var owner in space.Browse(new BrowseDescription
        {
            NodeId = transitionId,
            BrowseDirection = BrowseDirection.Inverse,
            ReferenceTypeId = UaNodeIds.HasComponent,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        }))
            if (owner.NodeId.ServerIndex == 0 && owner.NodeId.NamespaceUri == null && (owner.NodeId.NodeId == stateMachineId
                || owner.NodeClass == NodeClass.ObjectType && space.IsSubtypeOf(machine.TypeDefinition, owner.NodeId.NodeId))) { belongs = true; break; }
        if (!belongs) throw new UaException(UaStatusCodes.BadInvalidArgument, "The transition does not belong to this state machine.");
        var plan = new Dictionary<UaCondition, UaAlarmTransitionControl>();
        UaNodeId[]? parents = null;
        var effects = 0;
        foreach (var reference in space.Browse(new BrowseDescription
        {
            NodeId = transitionId,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasEffect,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        }))
        {
            bool? enabled = null, suppressed = null;
            if (space.IsReferenceSubtype(reference.ReferenceTypeId, UaNodeIds.HasEffectDisable)) enabled = false;
            else if (space.IsReferenceSubtype(reference.ReferenceTypeId, UaNodeIds.HasEffectEnable)) enabled = true;
            else if (space.IsReferenceSubtype(reference.ReferenceTypeId, UaNodeIds.HasEffectSuppressed)) suppressed = true;
            else if (space.IsReferenceSubtype(reference.ReferenceTypeId, UaNodeIds.HasEffectUnsuppressed)) suppressed = false;
            else continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (++effects > MaximumTransitionEffects) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The transition alarm effect capacity was exceeded.");
            if (reference.NodeId.ServerIndex != 0 || reference.NodeId.NamespaceUri != null)
                throw new UaException(UaStatusCodes.BadNotSupported, "Alarm effects cannot control a remote target.");
            if (!space.TryGetNode(reference.NodeId.NodeId, out var target))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm effect target no longer exists.");
            if (target!.NodeClass == NodeClass.Object && space.IsSubtypeOf(target.TypeDefinition, UaNodeIds.AlarmConditionType))
            {
                if (!_conditions.TryGetValue(target.NodeId, out var alarm) || !ReferenceEquals(alarm.Node, target))
                    throw new UaException(UaStatusCodes.BadNotSupported, "The alarm effect target is not owned by this condition manager.");
                AddTransitionControl(plan, alarm, enabled, suppressed);
            }
            else if (target.NodeClass == NodeClass.ObjectType && space.IsSubtypeOf(target.NodeId, UaNodeIds.AlarmConditionType))
            {
                if (parents == null)
                {
                    var scopes = new List<UaNodeId>();
                    foreach (var parent in space.Browse(new BrowseDescription
                    {
                        NodeId = stateMachineId,
                        BrowseDirection = BrowseDirection.Inverse,
                        ReferenceTypeId = UaNodeIds.HasComponent,
                        IncludeSubtypes = true,
                        ResultMask = UaBrowseResultMasks.All
                    }))
                        if (parent.NodeClass == NodeClass.Object && parent.NodeId.ServerIndex == 0 && parent.NodeId.NamespaceUri == null) scopes.Add(parent.NodeId.NodeId);
                    if (scopes.Count == 0) throw new UaException(UaStatusCodes.BadParentNodeIdInvalid, "An alarm type effect requires a containing object for the state machine.");
                    parents = scopes.ToArray();
                }
                foreach (var alarm in _conditions.Values)
                    if (space.IsSubtypeOf(alarm.Node.TypeDefinition, target.NodeId))
                        foreach (var scope in parents)
                            if (alarm.InAlarmNotifierScope(scope)) { AddTransitionControl(plan, alarm, enabled, suppressed); break; }
            }
            else if (target.NodeClass is NodeClass.Object or NodeClass.Variable)
            {
                foreach (var alarm in _conditions.Values)
                    if (alarm.InAlarmNotifierScope(target.NodeId)) AddTransitionControl(plan, alarm, enabled, suppressed);
            }
            else throw new UaException(UaStatusCodes.BadNotSupported, "The alarm effect target has no supported alarm scope.");
        }
        foreach (var alarm in plan.Keys) alarm.RequireTransitionControl();
        cancellationToken.ThrowIfCancellationRequested();
        return plan;
    }

    /// <summary>重叠目标合并为一次写入，启禁或抑制相互冲突时在任何告警变化前拒绝整批。</summary>
    internal static void AddTransitionControl(Dictionary<UaCondition, UaAlarmTransitionControl> plan, UaCondition alarm, bool? enabled, bool? suppressed)
    {
        plan.TryGetValue(alarm, out var previous);
        if (enabled.HasValue && previous.Enabled.HasValue && enabled != previous.Enabled
            || suppressed.HasValue && previous.Suppressed.HasValue && suppressed != previous.Suppressed)
            throw new UaException(UaStatusCodes.BadInvalidState, "The transition contains conflicting alarm effects.");
        plan[alarm] = new(enabled ?? previous.Enabled, suppressed ?? previous.Suppressed);
    }

    /// <summary>验证全部合同后原子安装实例、真实字段及标准方法，失败不留下半个条件模型。</summary>
    public UaCondition Create(UaConditionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        lock (Gate)
        {
            RequireActive();
            if (_conditions.Count >= Server.MaximumConditions)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The server condition capacity has been reached.");
            if (_conditions.ContainsKey(options.NodeId)) throw new UaException(UaStatusCodes.BadNodeIdExists, "The condition identity already exists.");
            var space = Server.AddressSpace;
            if (!space.TryGetNode(options.EventType, out var type) || type!.NodeClass != NodeClass.ObjectType || type.IsAbstract
                || !space.IsSubtypeOf(options.EventType, UaNodeIds.ConditionType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "A condition requires a concrete ConditionType subtype.");
            if (options.ReAlarmTime > TimeSpan.Zero && !space.IsSubtypeOf(options.EventType, UaNodeIds.AlarmConditionType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Re-alarm configuration requires an AlarmConditionType instance.");
            if (options.CertificateAlarm != null && !space.IsSubtypeOf(options.EventType, UaNodeIds.CertificateExpirationAlarmType)
                || options.DiscrepancyAlarm != null && !space.IsSubtypeOf(options.EventType, UaNodeIds.DiscrepancyAlarmType)
                || options.TrustListAlarm != null && !space.IsSubtypeOf(options.EventType, UaNodeIds.TrustListOutOfDateAlarmType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The alarm metadata does not match its declared alarm type.");
            if (options.DiscrepancyAlarm is { } discrepancy && (!space.TryGetNode(discrepancy.TargetValueNode, out var target) || target!.NodeClass != NodeClass.Variable))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The discrepancy target must be an existing variable.");
            if (options.SourceNode != options.NodeId && (!space.TryGetNode(options.SourceNode, out var source) || source!.NodeClass is not (NodeClass.Object or NodeClass.Variable)))
                throw new UaException(UaStatusCodes.BadParentNodeIdInvalid, "The condition source must be an existing object or variable.");
            var parentId = options.ParentNode.IsNull ? options.SourceNode : options.ParentNode;
            var conditionSourceId = options.ConditionSourceNode.IsNull ? options.SourceNode : options.ConditionSourceNode;
            if (!space.TryGetNode(parentId, out var parent) || parent!.NodeClass is not (NodeClass.Object or NodeClass.Variable)
                || conditionSourceId != options.NodeId && (!space.TryGetNode(conditionSourceId, out var conditionSource)
                    || conditionSource!.NodeClass is not (NodeClass.Object or NodeClass.Variable)))
                throw new UaException(UaStatusCodes.BadParentNodeIdInvalid, "The condition parent and relationship source must exist.");
            if (!space.TryGetNode(options.ConditionClassId, out var classification) || classification!.NodeClass != NodeClass.ObjectType
                || !space.IsSubtypeOf(options.ConditionClassId, UaNodeIds.BaseConditionClassType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The condition classification type does not exist.");
            var groups = options.Groups?.AsSpan().ToArray() ?? Array.Empty<UaNodeId>();
            var uniqueGroups = new HashSet<UaNodeId>();
            foreach (var group in groups)
                if (!uniqueGroups.Add(group) || !space.TryGetNode(group, out var node) || node!.NodeClass != NodeClass.Object
                    || !space.IsSubtypeOf(node.TypeDefinition, UaNodeIds.AlarmGroupType))
                    throw new UaException(UaStatusCodes.BadInvalidArgument, "Alarm memberships require distinct existing AlarmGroupType objects.");
            ReserveBranch(options.MaximumEventIdsPerBranch);
            try
            {
                var condition = new UaCondition(this, options with
                {
                    Groups = groups,
                    NodeOptions = UaFileModel.CopyOptions(options.NodeOptions),
                    CertificateAlarm = options.CertificateAlarm?.Copy(),
                    TrustListAlarm = options.TrustListAlarm?.Copy(),
                    AudibleSound = options.AudibleSound is { } sound ? sound with { Data = sound.Data.ToArray() } : null
                });
                space.ApplyUpdate(condition.CreateModel());
                _conditions.Add(condition.NodeId, condition);
                if (space.IsSubtypeOf(options.EventType, UaNodeIds.AlarmConditionType)) _shelvingOwners.Add(condition.ShelvingStateId, condition);
                return condition;
            }
            catch { ReleaseBranches(1, options.MaximumEventIdsPerBranch); throw; }
        }
    }

    /// <summary>配置图发布前整体核对标准实例预算，未提交的图不占用条件、分支或别名额度。</summary>
    internal void PrepareStandardRegistration(IReadOnlyList<UaCondition> conditions)
    {
        RequireActive();
        long eventIds = 0;
        foreach (var condition in conditions)
        {
            if (condition.NodeId.NamespaceIndex != 0 || _conditions.ContainsKey(condition.NodeId))
                throw new UaException(UaStatusCodes.BadNodeIdExists, "A standard condition identity is already registered.");
            eventIds += condition.EventIdCapacity;
        }
        if (conditions.Count > Server.MaximumConditions - _conditions.Count || conditions.Count > Server.MaximumConditionBranches - _reservedBranches
            || eventIds > Server.MaximumConditionEventIds - _reservedEventIds)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The configuration alarms exceed the server condition budget.");
        _conditions.EnsureCapacity(_conditions.Count + conditions.Count);
        _shelvingOwners.EnsureCapacity(_shelvingOwners.Count + conditions.Count);
    }

    /// <summary>调用者仍持有模型门，验证过的整批实例在图发布后、外部通知前登记，不执行可失败的验证或报告。</summary>
    internal void CommitStandardRegistration(IReadOnlyList<UaCondition> conditions)
    {
        foreach (var condition in conditions)
        {
            _reservedBranches++; _reservedEventIds += condition.EventIdCapacity;
            _conditions.Add(condition.NodeId, condition);
            _shelvingOwners.Add(condition.ShelvingStateId, condition);
        }
    }

    /// <summary>先原子移除仍属本实例的模型，再发送带原权限边界的最终Retain=false状态，旧句柄不能指向替代实例。</summary>
    public bool Remove(UaNodeId conditionId)
    {
        lock (Gate)
        {
            RequireActive();
            if (!_conditions.TryGetValue(conditionId, out var condition)) return false;
            Server.AddressSpace.RemoveOwnedNodes(condition.ModelNodes);
            try { condition.Retire(); }
            finally
            {
                Server.Subscriptions.DiscardConditionScopes(condition.Node);
                condition.ReleaseBudget();
                _conditions.Remove(conditionId);
                _shelvingOwners.Remove(condition.ShelvingStateId);
                Schedule();
            }
            return true;
        }
    }

    /// <summary>准入只读检查可重复执行，不占用预算或修改输入；旧分支仍可报告最终确认事件。</summary>
    internal void CheckBranchBudget(int eventIds)
    {
        if (_reservedBranches >= Server.MaximumConditionBranches || eventIds > Server.MaximumConditionEventIds - _reservedEventIds)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The server condition branch or event identity budget has been reached.");
    }

    /// <summary>调用者持有目录锁，完整预留发生在建立分支或改变旧输入之前。</summary>
    internal void ReserveBranch(int eventIds)
    {
        CheckBranchBudget(eventIds);
        _reservedBranches++;
        _reservedEventIds += eventIds;
    }

    /// <summary>历史分支完成及实例移除准确释放已预留容量，不等待GC或事件队列排空。</summary>
    internal void ReleaseBranches(int count, int eventIdsPerBranch)
    {
        _reservedBranches -= count;
        _reservedEventIds -= count * eventIdsPerBranch;
    }

    /// <summary>只为实际目录拥有的条件或搁置对象报告审计，远端不能用相似名称伪造标准事件。</summary>
    internal void Audit(CallMethodRequest request, CallMethodResult result, UaAuthenticatedUser? user, string? auditEntryId)
    {
        lock (Gate)
        {
            if (!_stopped && _metrics != null && _metrics.TryGetValue(request.ObjectId, out var metrics)
                && metrics.IsCurrent && (request.MethodId == metrics.ResetMethod.Id || request.MethodId == metrics.ResetMethodId))
            {
                try { UaConditionAudit.Report(Server, metrics.Node, metrics.ResetMethod, request, result, user, auditEntryId); }
                catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadNodeIdUnknown) { _reportFailures++; }
                return;
            }
            if (_stopped || !_conditions.TryGetValue(request.ObjectId, out var condition) && !_shelvingOwners.TryGetValue(request.ObjectId, out condition)) return;
            if (condition!.Node.IsDeleted || !condition.TryResolveAuditMethod(request.MethodId, out var method)) return;
            try { UaConditionAudit.Report(Server, condition.Node, method, request, result, user, auditEntryId); }
            catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadNodeIdUnknown) { _reportFailures++; }
        }
    }

    /// <summary>保留状态使用最后报告的原EventId快照，单次捕获不会持有订阅锁或执行用户委托。</summary>
    internal UaEvent[] RetainedEvents()
        => CaptureRetained().Events;

    /// <summary>在同一目录临界区取得保留正文和版本，提交失败可重新捕获，不把旧状态放在已发布的新事件之后。</summary>
    internal UaConditionCapture CaptureRetained()
    {
        lock (Gate)
        {
            RequireActive();
            if (ProcessDue()) Schedule();
            var result = new List<UaEvent>();
            foreach (var condition in _conditions.Values) condition.AppendRetained(result);
            return new UaConditionCapture(result.ToArray(), _retainedRevision);
        }
    }

    /// <summary>类型方法只接受真实实例，订阅刷新仍交给服务器验证已激活会话和订阅所有权。</summary>
    internal ValueTask<CallMethodResult> Invoke(UaMethodContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.MethodId == UaNodeIds.ConditionTypeConditionRefresh || context.MethodId == UaNodeIds.ConditionTypeConditionRefresh2)
            return Server.RefreshConditions(context, cancellationToken);
        lock (Gate)
        {
            RequireActive();
            if (_metrics != null && _metrics.TryGetValue(context.ObjectId, out var metrics) && context.MethodId == UaNodeIds.AlarmMetricsTypeReset)
                return metrics.InvokeReset(context, cancellationToken);
            if (!_conditions.TryGetValue(context.ObjectId, out var condition))
                throw new UaException(UaStatusCodes.BadMethodInvalid, "The condition method object is not a registered instance.");
            return ValueTask.FromResult(condition.Execute(context.MethodId, context, cancellationToken));
        }
    }

    /// <summary>所有宿主与实例方法都核对对象引用，线上删除重建同NodeId不能复活旧条件。</summary>
    internal void Require(UaCondition condition)
    {
        RequireActive();
        if (!_conditions.TryGetValue(condition.NodeId, out var current) || !ReferenceEquals(condition, current) || condition.Node.IsDeleted)
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The condition instance has been removed.");
        if (_metrics != null)
            foreach (var metrics in _metrics.Values) metrics.RefreshSources();
        if (ProcessDue()) Schedule();
    }

    /// <summary>到期推进可由真实定时器或下一次业务访问触发，比较只使用宿主单调时钟。</summary>
    private bool ProcessDue()
    {
        if (_nextShelved == null) return false;
        var now = Server.TimeProvider.GetTimestamp();
        if (_nextShelved.RemainingShelving(now) > 0) return false;
        foreach (var condition in _conditions.Values) condition.ExpireShelving(now);
        return true;
    }

    /// <summary>仅为实际尚未到期的搁置建立一个最近期限唤醒，长期期限按Int32上限分段而不提前解除。</summary>
    internal void Schedule()
    {
        _timer?.Dispose();
        _timer = null;
        _timerState = null;
        _nextShelved = null;
        var version = ++_timerVersion;
        if (_stopped) return;
        double minimum = double.PositiveInfinity;
        var now = Server.TimeProvider.GetTimestamp();
        foreach (var condition in _conditions.Values)
        {
            var remaining = condition.RemainingShelving(now);
            if (remaining < minimum) { minimum = remaining; _nextShelved = condition; }
        }
        if (!double.IsFinite(minimum)) return;
        var due = (int)Math.Clamp(Math.Ceiling(minimum), 1, int.MaxValue);
        _timerState = version;
        _timer = new TimerX(OnTimer, _timerState, due, Timeout.Infinite) { Async = true };
    }

    /// <summary>旧代次直接退出；当前单次回调重新安排下一期限，不复用已经退场的单次定时器。</summary>
    private void OnTimer(object? state)
    {
        lock (Gate)
        {
            if (_stopped || state is not long version || version != _timerVersion) return;
            _timer?.Dispose();
            _timer = null;
            _timerState = null;
            try { ProcessDue(); }
            catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadSessionClosed) { _reportFailures++; }
            Schedule();
        }
    }

    /// <summary>服务器在生命周期锁外停止目录，等待正在持有状态锁的同步报告退出后释放定时器。</summary>
    internal void Stop()
    {
        lock (Gate)
        {
            Volatile.Write(ref _stopped, true);
            if (_metrics != null) { foreach (var metrics in _metrics.Values) metrics.Retire(); _metrics.Clear(); }
            if (_summaries != null) { foreach (var summary in _summaries.Values) summary.Retire(); _summaries.Clear(); }
            InvalidateRetained();
            _timerVersion++;
            _timer?.Dispose();
            _timer = null;
            _timerState = null;
            _nextShelved = null;
        }
    }

    /// <summary>关闭后的目录不再创建节点、获取保留正文或接受宿主状态变更。</summary>
    internal void RequireActive()
    {
        if (_stopped) throw new UaException(UaStatusCodes.BadSessionClosed, "The condition manager has stopped.");
    }
}

/// <summary>同一告警的重叠转换效果合并为可空的启禁与抑制指令，未指定的控制位保持原值。</summary>
internal readonly record struct UaAlarmTransitionControl(bool? Enabled, bool? Suppressed);
