using System.Collections.Generic;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>真实AlarmStateVariableType自动汇总启用告警，过滤和分支索引由所属目录串行更新，节点读取投影不可变快照。</summary>
public sealed class UaAlarmSummary
{
    /// <summary>写入与模型提交沿现有协调锁，读取不访问这些可变索引。</summary>
    private readonly UaConditionManager _manager;
    /// <summary>根和父对象始终保留原节点身份，同编号替代不能接管原汇总。</summary>
    private readonly UaNode _parent;
    /// <summary>卸载清单仅包含本实例创建的节点，不按文本路径删除替代对象。</summary>
    private readonly List<UaNode> _nodes = new();
    /// <summary>按真实分支对象去重，当前分支退入历史时不重复增加未确认数量。</summary>
    private readonly Dictionary<UaConditionBranch, UaAlarmSummaryBranch> _branches = new();
    /// <summary>严重程度只维护实际出现的键，空汇总不预分配两份千项数组。</summary>
    private readonly SortedSet<ushort> _activeSeverities = new(), _unackSeverities = new();
    /// <summary>同严重程度的多个分支分别退出，不能因移除一个就清空其余分支的峰值。</summary>
    private readonly Dictionary<ushort, int> _activeSeverityCounts = new(), _unackSeverityCounts = new();
    /// <summary>模型改变时一次建立来源范围，普通报告只做来源身份查询。</summary>
    private HashSet<UaNodeId>? _sources;
    /// <summary>已发布汇总所覆盖的模型代次，单项属性提交也能触发范围复核。</summary>
    private long _sourceVersion = -1;
    /// <summary>直接引用写入不发布批次版本，使用实际结构戳使来源快照失效。</summary>
    private long _sourceMutation = -1;
    /// <summary>编译过滤计划及其冻结线正文同时替换，运行时不再解码或编译。</summary>
    private UaEventFilterPlan? _filter;
    /// <summary>内部过滤正文不向节点读者借出其可变数组。</summary>
    private UaExtensionObject _encodedFilter;
    /// <summary>计数由有界目录中的实际分支边沿维护，不逐读取遍历全部告警。</summary>
    private uint _activeCount, _unackCount, _unconfirmedCount;
    /// <summary>批次重建结束前不发布中间状态，退役后不再接纳宿主操作。</summary>
    private bool _seeding, _retired;
    /// <summary>统计及过滤正文按一次易失写入发布。</summary>
    private UaAlarmSummaryView _view;
    /// <summary>实际安装的只读汇总变量，生命周期检查不凭NodeId猜测归属。</summary>
    internal UaNode Node { get; }

    /// <summary>完整校验过滤器后构造私有模型，安装失败不会发布半份变量及属性。</summary>
    internal UaAlarmSummary(UaConditionManager manager, UaAlarmSummaryOptions options, UaNode parent)
    {
        _manager = manager;
        _parent = parent;
        (_filter, _encodedFilter) = Compile(options.Filter);
        _view = new(default, _encodedFilter);
        var metadata = UaFileModel.ReadOnlyOptions(UaFileModel.CopyOptions(options.NodeOptions)) ?? new UaNodeOptions();
        Node = new UaNode(options.NodeId, NodeClass.Variable, new UaQualifiedName(options.NodeId.NamespaceIndex, options.Name),
            new UaLocalizedText(options.Name), UaNodeIds.AlarmMask, typeDefinition: UaNodeIds.AlarmStateVariableType,
            options: metadata with { ValueReader = () => ReadField(null) });
        _nodes.Add(Node);
        foreach (var field in UaConditionDeclarations.Fields)
            if (field.Owner == UaNodeIds.AlarmStateVariableType)
            {
                var name = field.Name;
                _nodes.Add(new UaNode(FieldId(field.Name), NodeClass.Variable, new UaQualifiedName(0, field.Name), new UaLocalizedText(field.Name),
                    field.DataType, typeDefinition: field.TypeDefinition, options: metadata with { ValueReader = () => ReadField(name) }));
            }
    }

    /// <summary>客户端浏览、读取或监控所使用的真实变量身份。</summary>
    public UaNodeId NodeId => Node.NodeId;
    /// <summary>一次读取整份同代次汇总，调用者不能修改内部统计和过滤计划。</summary>
    public UaAlarmSummarySnapshot Current
    {
        get { lock (_manager.Gate) { Require(); RefreshSources(); return Volatile.Read(ref _view).Snapshot; } }
    }

    /// <summary>宿主完整复制并验证新过滤器后才更新范围统计，失败保持旧过滤及全部当前计数。</summary>
    public void UpdateFilter(ContentFilter? filter)
    {
        lock (_manager.Gate)
        {
            Require();
            var prepared = Compile(filter);
            _filter = prepared.Plan;
            _encodedFilter = prepared.Encoded;
            _manager.SeedSummary(this);
        }
    }

    /// <summary>卸载原变量及六个属性，真实告警和父来源保持各自所有权。</summary>
    public void Remove() => _manager.RemoveSummary(this);
    /// <summary>根、字段及真实HasComponent/HasProperty关系在一个事务中安装。</summary>
    internal UaAddressSpaceUpdate CreateModel()
    {
        var references = new List<UaModelReference> { new(_parent.NodeId, UaNodeIds.HasComponent, NodeId) };
        foreach (var field in UaConditionDeclarations.Fields)
            if (field.Owner == UaNodeIds.AlarmStateVariableType) references.Add(new(NodeId, field.Reference, FieldId(field.Name)));
        return new UaAddressSpaceUpdate(_nodes, addedReferences: references);
    }

    /// <summary>每次正式报告只移除旧贡献并加入新贡献，过滤、严重程度与确认变化均采用该分支自己的最新冻结事件。</summary>
    internal void Observe(UaCondition condition, UaConditionBranch branch)
    {
        if (!_seeding && SourcesChanged())
        {
            _manager.SeedSummary(this);
            return;
        }
        _branches.TryGetValue(branch, out var previous);
        var included = condition.InSummaryScope(_parent.NodeId, _sources) && branch.LastEvent is { } value && (_filter?.Matches(value) ?? true);
        var current = new UaAlarmSummaryBranch(condition, included && branch.Id.IsNull && branch.Active,
            included && !branch.Acked, included && !branch.Confirmed, branch.Severity);
        if (current == previous) return;
        ChangeSeverity(_activeSeverities, _activeSeverityCounts, previous.Active, previous.Severity, current.Active, current.Severity, ref _activeCount);
        ChangeSeverity(_unackSeverities, _unackSeverityCounts, previous.UnAck, previous.Severity, current.UnAck, current.Severity, ref _unackCount);
        if (previous.Unconfirmed != current.Unconfirmed) { if (current.Unconfirmed) _unconfirmedCount++; else _unconfirmedCount--; }
        if (current.Active || current.UnAck || current.Unconfirmed) _branches[branch] = current;
        else _branches.Remove(branch);
        if (!_seeding) Publish();
    }

    /// <summary>创建、模型变化和过滤更新先释放原索引再一次采纳当前状态，不保留已删除条件或过期来源。</summary>
    internal void BeginSeed()
    {
        _seeding = true;
        _sources = _parent.NodeId == UaNodeIds.Server ? null : _manager.Server.AddressSpace.AlarmSummarySources(_parent.NodeId);
        _branches.Clear(); _activeSeverities.Clear(); _unackSeverities.Clear(); _activeSeverityCounts.Clear(); _unackSeverityCounts.Clear();
        _activeCount = _unackCount = _unconfirmedCount = 0;
    }

    /// <summary>先发布完整视图再推进缓存戳，重建期间发生的新写入仍会在下次访问时失效。</summary>
    internal void EndSeed(long version, long mutation)
    {
        _seeding = false;
        Publish();
        Volatile.Write(ref _sourceVersion, version);
        Volatile.Write(ref _sourceMutation, mutation);
    }

    /// <summary>稳定模型直接复用已发布视图，不为每次读取重新遍历来源。</summary>
    private bool SourcesChanged() => Volatile.Read(ref _sourceVersion) != _manager.Server.AddressSpace.ModelVersion
        || Volatile.Read(ref _sourceMutation) != _manager.Server.AddressSpace.ModelMutationStamp;

    /// <summary>调用方持有目录锁；重新采纳全部分支，避免只刷新触发本次报告的告警。</summary>
    private void RefreshSources()
    {
        if (!_seeding && SourcesChanged()) _manager.SeedSummary(this);
    }
    /// <summary>删除或替代根/父节点使旧汇总永久退役，不继承同编号的新图。</summary>
    internal bool IsCurrent => !_retired && !Node.IsDeleted && !_parent.IsDeleted
        && _manager.Server.AddressSpace.TryGetNode(NodeId, out var root) && ReferenceEquals(root, Node)
        && _manager.Server.AddressSpace.TryGetNode(_parent.NodeId, out var parent) && ReferenceEquals(parent, _parent);
    /// <summary>目录退场立即释放来源、分支及过滤引用，外部旧句柄不维持可变告警图。</summary>
    internal void Retire()
    {
        Volatile.Write(ref _retired, true);
        _sources = null; _filter = null; _encodedFilter = default;
        _branches.Clear(); _activeSeverities.Clear(); _unackSeverities.Clear(); _activeSeverityCounts.Clear(); _unackSeverityCounts.Clear();
        Volatile.Write(ref _view, new(default, default));
    }
    /// <summary>显式移除传递原节点目录，不能删除同编号替代对象。</summary>
    internal IReadOnlyList<UaNode> ModelNodes => _nodes;

    /// <summary>所有宿主操作必须属于仍运行的原目录实例。</summary>
    private void Require()
    {
        _manager.RequireActive();
        if (!IsCurrent) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm summary has been removed or replaced.");
    }

    /// <summary>内容过滤先通过有界协议编解码取得独占正文，再编译成复用工作区，错误不改变任何现有汇总。</summary>
    private (UaEventFilterPlan? Plan, UaExtensionObject Encoded) Compile(ContentFilter? filter)
    {
        if (filter == null) return (null, default);
        var encoded = UaMessageEncoding.EncodeExtension(filter);
        var copied = (ContentFilter)UaMessageEncoding.DecodeExtension(encoded)!;
        var plan = new UaEventFilterPlan(new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand
            { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "Severity") } } },
            WhereClause = copied
        }, _manager.Server.AddressSpace);
        if (plan.Status != UaStatusCodes.Good) throw new UaException(plan.Status, "The alarm summary content filter is invalid.");
        return (plan, encoded);
    }

    /// <summary>稳定模型读取不可变视图；结构变化时在目录锁内刷新一次，过滤正文交付独占副本。</summary>
    private UaDataValue ReadField(string? path)
    {
        if (Volatile.Read(ref _retired) || Node.IsDeleted || _parent.IsDeleted || _manager.IsStopped)
            return new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown);
        if (SourcesChanged())
        {
            lock (_manager.Gate)
            {
                if (_retired || Node.IsDeleted || _parent.IsDeleted || _manager.IsStopped)
                    return new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown);
                RefreshSources();
            }
        }
        var view = Volatile.Read(ref _view);
        var value = view.Snapshot;
        var field = path switch
        {
            null => UaVariant.FromUInt16((ushort)value.State),
            "HighestActiveSeverity" => UaVariant.FromUInt16(value.HighestActiveSeverity),
            "HighestUnackSeverity" => UaVariant.FromUInt16(value.HighestUnackSeverity),
            "ActiveCount" => UaVariant.FromUInt32(value.ActiveCount),
            "UnacknowledgedCount" => UaVariant.FromUInt32(value.UnacknowledgedCount),
            "UnconfirmedCount" => UaVariant.FromUInt32(value.UnconfirmedCount),
            _ => UaValueOperations.Clone(new UaVariant(UaBuiltInType.ExtensionObject, view.Filter))
        };
        return new UaDataValue(field, SourceTimestamp: _manager.Server.TimeProvider.GetUtcNow().UtcDateTime);
    }

    /// <summary>同严重程度共享索引项并独立计数，最高值查找不产生枚举器或扫描全部分支。</summary>
    private static void ChangeSeverity(SortedSet<ushort> severities, Dictionary<ushort, int> counts, bool before, ushort oldSeverity,
        bool after, ushort severity, ref uint total)
    {
        if (before && (!after || severity != oldSeverity))
        {
            if (counts[oldSeverity] == 1) { counts.Remove(oldSeverity); severities.Remove(oldSeverity); } else counts[oldSeverity]--;
            total--;
        }
        if (after && (!before || severity != oldSeverity))
        {
            counts.TryGetValue(severity, out var count);
            if (count == 0) severities.Add(severity);
            counts[severity] = count + 1;
            total++;
        }
    }

    /// <summary>只有计数、严重程度或过滤正文真正变化时才创建新视图，同值报告不产生汇总快照分配。</summary>
    private void Publish()
    {
        var state = (_activeCount == 0 ? default : AlarmMask.Active) | (_unackCount == 0 ? default : AlarmMask.Unacknowledged)
            | (_unconfirmedCount == 0 ? default : AlarmMask.Unconfirmed);
        var snapshot = new UaAlarmSummarySnapshot(state, _activeSeverities.Count == 0 ? (ushort)0 : _activeSeverities.Max,
            _unackSeverities.Count == 0 ? (ushort)0 : _unackSeverities.Max, _activeCount, _unackCount, _unconfirmedCount);
        if (_view.Snapshot != snapshot || _view.Filter.EncodingId != _encodedFilter.EncodingId || !ReferenceEquals(_view.Filter.Body, _encodedFilter.Body))
            Volatile.Write(ref _view, new(snapshot, _encodedFilter));
    }

    /// <summary>在汇总节点的命名空间中，用其节点标识和标准字段名生成子节点标识。</summary>
    private UaNodeId FieldId(string name) => new("AlarmSummary/" + NodeId + "/" + name, NodeId.NamespaceIndex);
}

/// <summary>单个仍需汇总的真实告警分支贡献，确认和复核完成且非活动时立即退出索引。</summary>
internal readonly record struct UaAlarmSummaryBranch(UaCondition Owner, bool Active, bool UnAck, bool Unconfirmed, ushort Severity);
