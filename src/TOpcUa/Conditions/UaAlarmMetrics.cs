using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>按标准通知范围自动统计真实告警，分支索引只保留活动或未确认状态，稳定读取使用已发布视图。</summary>
public sealed class UaAlarmMetrics
{
    /// <summary>写入沿所属条件目录串行，节点读取仅访问易失发布的不可变视图。</summary>
    private readonly UaConditionManager _manager;
    /// <summary>父通知对象的原节点实例，替代同编号对象不能接管旧统计器。</summary>
    private readonly UaNode _parent;
    /// <summary>安装时固定并复制的指标合同，不向宿主暴露内部权限数组。</summary>
    private readonly UaAlarmMetricsOptions _options;
    /// <summary>本对象的全部模型节点，只允许移除仍属原实例的节点。</summary>
    private readonly List<UaNode> _nodes = new();
    /// <summary>分支使用对象身份，当前分支退入历史时编号变化不会重计一次告警。</summary>
    private readonly Dictionary<UaConditionBranch, UaAlarmMetricBranch> _branches = new();
    /// <summary>按开始时刻有序聚合，重复时刻保存引用数，逐报告只做对数级更新。</summary>
    private readonly SortedSet<long> _activeStarts = new(), _unackStarts = new();
    /// <summary>同一刻度的并发状态共享树节点并分别计数，最早起点读取不创建树枚举器或临时栈。</summary>
    private readonly Dictionary<long, int> _activeCounts = new(), _unackCounts = new();
    /// <summary>局部指标只拥有一份正向来源集合，不让每个条件重复保留整张通知图。</summary>
    private HashSet<UaNodeId>? _sources;
    /// <summary>完整统计视图对应的模型版本，批次提交后重新采纳全部分支。</summary>
    private long _sourceVersion = -1;
    /// <summary>直接节点或引用写入也使来源集合失效，不能只等待模型变更事件。</summary>
    private long _sourceMutation = -1;
    /// <summary>单调时间起点只在构造时固定，Reset使用相同时间轴。</summary>
    private readonly long _origin;
    /// <summary>标准方法和实例方法共享源生成签名及准确的声明身份。</summary>
    internal readonly UaConditionMethod ResetMethod;
    /// <summary>实际指标根节点不暴露可重新绑定的对象身份。</summary>
    internal UaNode Node { get; }
    /// <summary>标准实例Reset节点身份，线上调用和审计都能回溯到相同声明。</summary>
    internal UaNodeId ResetMethodId => FieldId("Reset");
    /// <summary>单次发布替换整份统计基线，不让读取混合不同事件的字段。</summary>
    private UaAlarmMetricsView _view = null!;
    /// <summary>已完成连续状态的峰值和当前统计窗口均使用相对单调刻度。</summary>
    private long _maximumActive, _maximumUnack, _windowStart, _completedWindows;
    /// <summary>计数饱和而不回绕，长期运行不会把超过上界的累计数量变成较小值。</summary>
    private uint _alarmCount, _maximumReAlarm;
    /// <summary>区间数量无需保存每次激活记录，内存不随高频抖动增加。</summary>
    private ulong _windowCount, _completedCount;
    /// <summary>只发布最近完整区间的数量及已完成区间峰值。</summary>
    private double _currentRate, _maximumRate;
    /// <summary>初始化和Reset只建立现有状态基线，不把历史活动重算为新发生告警。</summary>
    private bool _seeding, _retired;
    /// <summary>同一批种子共享单调时刻，各分支的统计起点不会随遍历耗时偏移。</summary>
    private long _seedTime;
    /// <summary>UTC起点供客户端解释统计范围，持续时间计算不使用它。</summary>
    private DateTime _startTime;

    /// <summary>构造完整私有模型后才由目录发布；此阶段不触发后台任务。</summary>
    internal UaAlarmMetrics(UaConditionManager manager, UaAlarmMetricsOptions options, UaNode parent)
    {
        _manager = manager;
        _parent = parent;
        _options = options with { NodeOptions = UaFileModel.CopyOptions(options.NodeOptions) };
        _origin = manager.Server.TimeProvider.GetTimestamp();
        foreach (var method in manager.Methods)
            if (method.Owner == UaNodeIds.AlarmMetricsType) ResetMethod = method;
        Node = new UaNode(options.NodeId, NodeClass.Object, new UaQualifiedName(options.NodeId.NamespaceIndex, options.Name),
            new UaLocalizedText(options.Name), typeDefinition: UaNodeIds.AlarmMetricsType, options: _options.NodeOptions);
        _nodes.Add(Node);
        ResetCore();
        foreach (var field in UaConditionDeclarations.Fields)
            if (field.Owner == UaNodeIds.AlarmMetricsType)
            {
                var path = field.Path;
                var metadata = (UaFileModel.ReadOnlyOptions(_options.NodeOptions) ?? new UaNodeOptions()) with { ValueReader = () => ReadField(path) };
                _nodes.Add(new UaNode(FieldId(field.Path), NodeClass.Variable, new UaQualifiedName(0, field.Name), new UaLocalizedText(field.Name), field.DataType,
                    typeDefinition: field.TypeDefinition, options: metadata));
            }
        _nodes.Add(new UaNode(ResetMethodId, NodeClass.Method, new UaQualifiedName(0, "Reset"), new UaLocalizedText("Reset"),
            method: new UaMethod(ResetMethod.Inputs, ResetMethod.Outputs, InvokeReset), options: UaFileModel.ReadOnlyOptions(_options.NodeOptions)));
    }

    /// <summary>标准指标对象的业务身份。</summary>
    public UaNodeId NodeId => _options.NodeId;
    /// <summary>每Rate分钟为一个完整区间，不能将该数值解释为秒或每秒速率。</summary>
    public ushort Rate => _options.Rate;

    /// <summary>原子取得独立值快照，读者不修改内部区间或持续时间索引。</summary>
    public UaAlarmMetricsSnapshot Current
    {
        get { lock (_manager.Gate) { Require(); RefreshSources(); return Volatile.Read(ref _view).Read(Elapsed()); } }
    }

    /// <summary>复位全部统计并以当前正在发生的状态重新建立计时基线，不清除告警本身的确认或活动状态。</summary>
    public void Reset()
    {
        lock (_manager.Gate) { Require(); ResetCore(); _manager.SeedMetrics(this); }
    }

    /// <summary>显式卸载本指标及其原模型节点，告警和父通知对象保持各自生命周期。</summary>
    public void Remove() => _manager.RemoveMetrics(this);

    /// <summary>根、字段、嵌套Rate和方法在一个模型事务内安装。</summary>
    internal UaAddressSpaceUpdate CreateModel()
    {
        var references = new List<UaModelReference> { new(_parent.NodeId, UaNodeIds.HasComponent, NodeId), new(NodeId, UaNodeIds.HasComponent, ResetMethodId) };
        foreach (var field in UaConditionDeclarations.Fields)
            if (field.Owner == UaNodeIds.AlarmMetricsType)
            {
                var slash = field.Path.LastIndexOf('/');
                references.Add(new(slash < 0 ? NodeId : FieldId(field.Path[..slash]), field.Reference, FieldId(field.Path)));
            }
        return new UaAddressSpaceUpdate(_nodes, addedReferences: references);
    }

    /// <summary>标准和实例方法都进入正式目录归属检查，取消不能复位已关闭或替代的指标。</summary>
    internal ValueTask<CallMethodResult> InvokeReset(UaMethodContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Reset();
        return ValueTask.FromResult(new CallMethodResult());
    }

    /// <summary>每次真实报告采纳分支边沿，普通同值报告不增加告警数量或重置连续计时。</summary>
    internal void Observe(UaCondition condition, UaConditionBranch branch, bool countActivation = true)
    {
        if (!_seeding && SourcesChanged()) RefreshSources();
        var now = _seeding ? _seedTime : Elapsed();
        Roll(now);
        _branches.TryGetValue(branch, out var previous);
        var included = IsCurrent && (_parent.EventNotifier & EventNotifierType.SubscribeToEvents) != 0
            && condition.InMetricsScope(_parent.NodeId, _sources);
        var active = included && branch.Active;
        var unack = included && !branch.Acked;
        var activeStart = ChangeState(_activeStarts, _activeCounts, previous.Active, active, previous.ActiveStart, now, ref _maximumActive);
        var unackStart = ChangeState(_unackStarts, _unackCounts, previous.UnAck, unack, previous.UnAckStart, now, ref _maximumUnack);
        if (countActivation && active && !previous.Active && branch.Id.IsNull)
        {
            if (_alarmCount != uint.MaxValue) _alarmCount++;
            if (condition.IncludeInAlarmRate && _windowCount != ulong.MaxValue) _windowCount++;
        }
        if (countActivation && included) _maximumReAlarm = Math.Max(_maximumReAlarm, (uint)branch.ReAlarmRepeatCount);
        if (active || unack) _branches[branch] = new(condition, active, unack, activeStart, unackStart);
        else _branches.Remove(branch);
        if (!_seeding) Publish();
    }

    /// <summary>模型变化或Reset时由目录一次重采样；期间不发布中间视图，也不重计已有活动。</summary>
    internal void BeginSeed()
    {
        _seeding = true;
        if (SourcesChanged())
            _sources = _parent.NodeId == UaNodeIds.Server ? null : _manager.Server.AddressSpace.EventSources(_parent.NodeId);
        var now = _seedTime = Elapsed();
        foreach (var item in _branches)
            if (!_manager.Owns(item.Value.Owner))
            {
                ChangeState(_activeStarts, _activeCounts, item.Value.Active, false, item.Value.ActiveStart, now, ref _maximumActive);
                ChangeState(_unackStarts, _unackCounts, item.Value.UnAck, false, item.Value.UnAckStart, now, ref _maximumUnack);
                _branches.Remove(item.Key);
            }
    }

    /// <summary>同一批种子状态全部采纳后再发布，让客户端只看到完整统计基线。</summary>
    internal void EndSeed(long version, long mutation)
    {
        _seeding = false;
        Publish();
        Volatile.Write(ref _sourceVersion, version);
        Volatile.Write(ref _sourceMutation, mutation);
    }

    /// <summary>读取只对比两个结构戳，稳定模型不遍历来源或重新计算统计。</summary>
    private bool SourcesChanged() => Volatile.Read(ref _sourceVersion) != _manager.Server.AddressSpace.ModelVersion
        || Volatile.Read(ref _sourceMutation) != _manager.Server.AddressSpace.ModelMutationStamp;

    /// <summary>调用方持有条件目录锁，来源变化后统一采纳现有分支而不重计历史激活。</summary>
    internal void RefreshSources()
    {
        if (!_seeding && SourcesChanged()) _manager.SeedMetrics(this);
    }

    /// <summary>根或父对象被删除、替代时旧统计句柄永远失效。</summary>
    internal bool IsCurrent => !_retired && !Node.IsDeleted && !_parent.IsDeleted
        && _manager.Server.AddressSpace.TryGetNode(NodeId, out var root) && ReferenceEquals(root, Node)
        && _manager.Server.AddressSpace.TryGetNode(_parent.NodeId, out var parent) && ReferenceEquals(parent, _parent);

    /// <summary>外部删除或停机即释放全部分支与树节点引用，旧宿主句柄不保留活跃统计图。</summary>
    internal void Retire() { Volatile.Write(ref _retired, true); _sources = null; _branches.Clear(); _activeStarts.Clear(); _unackStarts.Clear(); _activeCounts.Clear(); _unackCounts.Clear(); }
    /// <summary>移除只传出内部只读节点目录，不能按文本身份误删替代对象。</summary>
    internal IReadOnlyList<UaNode> ModelNodes => _nodes;

    /// <summary>公开操作核对原实例、目录运行状态和父对象的事件订阅能力。</summary>
    private void Require()
    {
        _manager.RequireActive();
        if (!IsCurrent) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm metrics instance has been removed or replaced.");
        if ((_parent.EventNotifier & EventNotifierType.SubscribeToEvents) == 0)
            throw new UaException(UaStatusCodes.BadNotSupported, "The alarm metrics parent no longer supports event subscriptions.");
    }

    /// <summary>协议动态读取只投影不可变视图，不进入目录或节点值锁。</summary>
    private UaDataValue ReadField(string path)
    {
        if (Volatile.Read(ref _retired) || Node.IsDeleted || _parent.IsDeleted || _manager.IsStopped) return new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown);
        if ((_parent.EventNotifier & EventNotifierType.SubscribeToEvents) == 0) return new UaDataValue(null, UaStatusCodes.BadNotSupported);
        if (SourcesChanged())
        {
            lock (_manager.Gate)
            {
                if (_retired || Node.IsDeleted || _parent.IsDeleted || _manager.IsStopped)
                    return new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown);
                RefreshSources();
            }
        }
        var value = Volatile.Read(ref _view).Read(Elapsed());
        var field = path switch
        {
            "AlarmCount" => UaVariant.FromUInt32(value.AlarmCount),
            "StartTime" => UaVariant.FromDateTime(value.StartTime),
            "MaximumActiveState" => UaVariant.FromDouble(value.MaximumActiveState.TotalMilliseconds),
            "MaximumUnAck" => UaVariant.FromDouble(value.MaximumUnAck.TotalMilliseconds),
            "CurrentAlarmRate" => UaVariant.FromDouble(value.CurrentAlarmRate),
            "MaximumAlarmRate" => UaVariant.FromDouble(value.MaximumAlarmRate),
            "AverageAlarmRate" => UaVariant.FromDouble(value.AverageAlarmRate),
            "MaximumReAlarmCount" => UaVariant.FromUInt32(value.MaximumReAlarmCount),
            _ => UaVariant.FromUInt16(value.Rate)
        };
        return new UaDataValue(field, SourceTimestamp: _manager.Server.TimeProvider.GetUtcNow().UtcDateTime);
    }

    /// <summary>复位计数及所有索引，正在进行的告警随后从零持续时间建立基线。</summary>
    private void ResetCore()
    {
        _branches.Clear(); _activeStarts.Clear(); _unackStarts.Clear(); _activeCounts.Clear(); _unackCounts.Clear();
        _alarmCount = _maximumReAlarm = 0;
        _maximumActive = _maximumUnack = _completedWindows = 0;
        _windowCount = _completedCount = 0;
        _currentRate = _maximumRate = 0;
        _windowStart = Elapsed();
        _startTime = _manager.Server.TimeProvider.GetUtcNow().UtcDateTime;
        Publish();
    }

    /// <summary>跳过的空周期以算术一次采纳，成本不随空闲时间或发生次数增长。</summary>
    private void Roll(long now)
    {
        var duration = TimeSpan.FromMinutes(Rate).Ticks;
        var windows = Math.Max(0, now - _windowStart) / duration;
        if (windows == 0) return;
        _currentRate = windows == 1 ? _windowCount : 0;
        _maximumRate = Math.Max(_maximumRate, _windowCount);
        _completedCount = ulong.MaxValue - _completedCount < _windowCount ? ulong.MaxValue : _completedCount + _windowCount;
        _completedWindows += windows;
        _windowCount = 0;
        _windowStart += windows * duration;
    }

    /// <summary>同一单调起点可对应多个状态，进入和退出仅增减该时刻的计数，不建立每次采样对象。</summary>
    private static long ChangeState(SortedSet<long> starts, Dictionary<long, int> counts, bool before, bool after, long started, long now, ref long maximum)
    {
        if (before && !after)
        {
            maximum = Math.Max(maximum, Math.Max(0, now - started));
            if (counts[started] == 1) { starts.Remove(started); counts.Remove(started); } else counts[started]--;
        }
        if (!before && after) { counts.TryGetValue(now, out var count); if (count == 0) starts.Add(now); counts[now] = count + 1; return now; }
        return started;
    }

    /// <summary>最早仍在进行的起点足以投影最大持续时间，无需在每次读取或报告时扫描全部分支。</summary>
    private static long? Oldest(SortedSet<long> starts) => starts.Count == 0 ? null : starts.Min;

    /// <summary>完整基线一次发布，读者只承担固定算术和最终协议标量值分配。</summary>
    private void Publish() => Volatile.Write(ref _view, new(_startTime, _alarmCount, _maximumActive, _maximumUnack,
        Oldest(_activeStarts), Oldest(_unackStarts), _maximumReAlarm, _windowStart, _windowCount, _completedCount, _completedWindows, _currentRate, _maximumRate, Rate));
    /// <summary>内部期限全部映射到同一相对单调时间轴，墙钟回拨不改变统计持续时间。</summary>
    private long Elapsed() => _manager.Server.TimeProvider.GetElapsedTime(_origin).Ticks;
    /// <summary>业务根身份包含NodeId种类与命名空间，字段路径不占用标准数字节点。</summary>
    private UaNodeId FieldId(string path) => new("AlarmMetrics/" + NodeId + "/" + path, NodeId.NamespaceIndex);
}

/// <summary>单个仍活动或未确认分支的有界跟踪值，分支完成后立即移除，旧条件不能迁移到同编号替代实例。</summary>
internal readonly record struct UaAlarmMetricBranch(UaCondition Owner, bool Active, bool UnAck, long ActiveStart, long UnAckStart);
