using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>一个标准条件实例，当前代次与历史分支分别确认，事件快照和真实变量使用同一原子状态。</summary>
public sealed class UaCondition
{
    /// <summary>声音与证书正文各自限制为一MiB，防止单条件事件放大全部分支与订阅队列。</summary>
    public const int MaximumBinaryFieldLength = 1_048_576;
    /// <summary>标准对话索引的无选项标记，不将尚未回应误报为第一个选项。</summary>
    public const int NoResponse = -1;
    /// <summary>事件身份长度和文本预算限制远端索引与本地快照的内存放大。</summary>
    private const int EventIdBytes = 16, MaximumTextLength = 4096, MaximumDialogOptions = 128;
    /// <summary>所属目录串行所有状态，不在条件内创建第二套锁。</summary>
    private readonly UaConditionManager _manager;
    /// <summary>安装时已固定的独占合同，外部修改原数组不会改变组和权限。</summary>
    private readonly UaConditionOptions _options;
    /// <summary>仅内部配置组使用标准数值身份；普通业务实例继续使用独立业务路径。</summary>
    private readonly UaCertificateGroupAlarmLayout? _standardLayout;
    /// <summary>标准组方法和受控写入在副作用前复核整个配置模型的原所有权。</summary>
    private readonly Action? _requireStandardOwnership;
    /// <summary>标准窗口或更新频率保留客户端写入的毫秒值，非正值由各自规范解释。</summary>
    private double _standardDuration;
    /// <summary>安装时固定标准类型能力，实时操作不重复遍历类型继承图。</summary>
    private readonly bool _alarm, _acknowledgeable;
    /// <summary>只包含实际事件类型继承到的字段，报告时不再扫描整个标准目录。</summary>
    private readonly UaConditionField[] _fields;
    /// <summary>源生成字段筛选出的两态根路径及槽位，后续元数据读取不分配子字符串。</summary>
    private readonly Dictionary<string, int> _statePaths = new(StringComparer.Ordinal);
    /// <summary>启禁、抑制、停用、静音及对话归实例共享，历史分支读取相同的真实转换时刻。</summary>
    private readonly UaConditionStateValue[] _sharedStates;
    /// <summary>搁置机属于实例，其最近转换不因旧分支确认重新计时。</summary>
    private UaConditionMachineValue _shelvingMachine;
    /// <summary>实例所有变量的路径索引只在创建时构造，实时发布只做固定路径更新。</summary>
    private readonly Dictionary<string, UaNode> _variables = new(StringComparer.Ordinal);
    /// <summary>全部实例模型节点归本条件拥有，显式移除时原子退场。</summary>
    private readonly List<UaNode> _nodes = new();
    /// <summary>模型关系与节点一起提交，任何身份冲突都不会留下半个实例。</summary>
    private readonly List<UaModelReference> _references = new();
    /// <summary>事件身份按所属代次索引，字节身份转换为固定长度大写十六进制键。</summary>
    private readonly Dictionary<string, UaConditionBranch> _events = new(StringComparer.Ordinal);
    /// <summary>只保存仍需确认或复核的历史代次，完成后连同全部身份一起释放。</summary>
    private readonly List<UaConditionBranch> _branches = new();
    /// <summary>当前分支始终使用标准空BranchId，重新激活时替换对象以隔离旧身份。</summary>
    private UaConditionBranch _current;
    /// <summary>条件启用和告警运行控制属于实例，历史分支报告采用当前启用状态。</summary>
    private bool _enabled = true, _inputActive, _suppressed, _outOfService, _silenced;
    /// <summary>人工抑制和各引擎的贡献分别保存，解除一个来源不能覆盖其他仍有效的来源。</summary>
    private bool _manualSuppressed, _firstInGroup;
    /// <summary>仅在实际启用自动抑制时分配来源集合，默认条件没有额外目录成本。</summary>
    private HashSet<object>? _suppressionSources, _firstInGroupSources;
    /// <summary>启用状态实际改变时刻，不随无关注释或确认重写。</summary>
    private DateTime _enabledTime;
    /// <summary>空身份表示未搁置，另外两种状态使用标准具名节点。</summary>
    private UaNodeId _shelvingState = UaNodeIds.ShelvedStateMachineTypeUnshelved;
    /// <summary>搁置开始及持续时间分别保存，避免墙钟回拨或时间戳加法溢出。</summary>
    private long _shelvingStart;
    /// <summary>当前搁置的实际时长，仅搁置状态有效，单位毫秒。</summary>
    private double _shelvingDuration;
    /// <summary>动态剩余时间的独立不可变期限；订阅采样不能在持有订阅锁时进入条件目录。</summary>
    private UaShelvingDeadline? _shelvingDeadline;
    /// <summary>变化率使用上一次成功采纳的输入与单调时间，首次输入只建立基线。</summary>
    private double _lastInput;
    /// <summary>变化率基线的单调时间及是否已经取得有效输入。</summary>
    private long _lastInputTime;
    /// <summary>未取得输入时不得计算跨任意起点的变化率。</summary>
    private bool _hasInput;
    /// <summary>声音正文在安装或实际更新时复制，其他事件复用内部只读正文并由事件冻结自己的快照。</summary>
    private ReadOnlyMemory<byte> _audibleSound;
    /// <summary>证书更新保持完整独占合同，历史事件沿用已冻结的旧正文与期限。</summary>
    private UaCertificateAlarmOptions? _certificateAlarm;
    /// <summary>信任列表更新和活动位一起提交，历史事件保留自己已冻结的标准元数据。</summary>
    private UaTrustListAlarmOptions? _trustListAlarm;
    /// <summary>偏差连续计时只属于同一目标，目标改变或恢复容差内时重新建立基线。</summary>
    private bool _hasDiscrepancy;
    /// <summary>重复的单范围判断只保存最后查询身份，完整通知图仍由地址空间的有界目录拥有。</summary>
    private UaNodeId _metricNotifier;
    /// <summary>最后查询的局部范围结果随模型结构变化失效，不持有通知图。</summary>
    private bool _metricNotifierIncluded;
    /// <summary>来源存在性与最近范围判断共用代次，Server范围无需遍历或复制局部图。</summary>
    private bool _metricSourceExists;
    /// <summary>批次提交版本参与失效，整批替换不能继续使用旧范围判断。</summary>
    private long _metricSourceVersion = -1;
    /// <summary>低层节点与引用修改也参与失效，直接构建模型不会沿用已删除来源的结果。</summary>
    private long _metricSourceMutation = -1;
    /// <summary>本次目标偏差开始的单调时刻，不因墙钟校正提前或推迟。</summary>
    private long _discrepancyStart;
    /// <summary>上一次成功采纳的目标用于识别新命令，失败评估不覆盖原目标。</summary>
    private double _discrepancyTarget;
    /// <summary>对话提示、选项及状态属于当前实例，不借用宿主数组。</summary>
    private UaLocalizedText _prompt;
    /// <summary>对话选项有界复制，空闲实例共享空数组。</summary>
    private UaLocalizedText[] _responses = Array.Empty<UaLocalizedText>();
    /// <summary>对话索引按标准Int32保存，未配置和未回应均保持具名负一标记。</summary>
    private int _defaultResponse = NoResponse, _okResponse = NoResponse, _cancelResponse = NoResponse, _lastResponse = NoResponse;
    /// <summary>只有活动对话接受Respond，重复回应不会再次触发副作用。</summary>
    private bool _dialogActive;
    /// <summary>审批及宿主导入提交期间禁止本实例的重入写入，读取仍可观察最后完整状态。</summary>
    private bool _approvingOperation;

    /// <summary>构造私有节点清单和初始快照，不报告事件或提前修改地址空间。</summary>
    internal UaCondition(UaConditionManager manager, UaConditionOptions options, UaCertificateGroupAlarmLayout? standardLayout = null, Action? requireOwnership = null)
    {
        _manager = manager;
        _options = options;
        _standardLayout = standardLayout;
        _requireStandardOwnership = requireOwnership;
        _standardDuration = options.CertificateAlarm?.ExpirationLimit.TotalMilliseconds ?? options.TrustListAlarm?.UpdateFrequency.TotalMilliseconds ?? 0;
        _audibleSound = options.AudibleSound?.Data ?? ReadOnlyMemory<byte>.Empty;
        _certificateAlarm = options.CertificateAlarm;
        _trustListAlarm = options.TrustListAlarm;
        _alarm = manager.Server.AddressSpace.IsSubtypeOf(options.EventType, UaNodeIds.AlarmConditionType);
        _acknowledgeable = manager.Server.AddressSpace.IsSubtypeOf(options.EventType, UaNodeIds.AcknowledgeableConditionType);
        _enabledTime = Now;
        var fields = new List<UaConditionField>();
        foreach (var field in UaConditionDeclarations.Fields)
            if (!field.TypeOnly && manager.Server.AddressSpace.IsSubtypeOf(options.EventType, field.Owner)
                && (options.SupportsConfirmation || field.Path != "ConfirmedState" && !field.Path.StartsWith("ConfirmedState/", StringComparison.Ordinal))
                && (standardLayout == null || standardLayout.Members.ContainsKey(field.Path))) fields.Add(field);
        _fields = fields.ToArray();
        foreach (var field in _fields)
            if (field.TypeDefinition == UaNodeIds.TwoStateVariableType) _statePaths.Add(field.Path, _statePaths.Count);
        _sharedStates = new UaConditionStateValue[_statePaths.Count];
        _current = NewBranch();
        Node = new UaNode(options.NodeId, NodeClass.Object, new UaQualifiedName(options.NodeId.NamespaceIndex, options.Name), new UaLocalizedText(options.Name),
            typeDefinition: options.EventType, options: options.SupportsFilteredRetain
                ? (options.NodeOptions ?? new UaNodeOptions()) with { ConditionFilteredRetain = true } : options.NodeOptions);
        _nodes.Add(Node);
        if (standardLayout == null || standardLayout.Instance)
            _references.Add(new(options.ConditionSourceNode.IsNull ? options.SourceNode : options.ConditionSourceNode, UaNodeIds.HasCondition, options.NodeId));
        _references.Add(new(options.ParentNode.IsNull ? options.SourceNode : options.ParentNode, UaNodeIds.HasComponent, options.NodeId));
        if (standardLayout is { Instance: false }) _references.Add(new(options.NodeId, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
        foreach (var field in _fields)
        {
            var fieldOptions = UaFileModel.ReadOnlyOptions(options.NodeOptions);
            if (field.Path == "ShelvingState/UnshelveTime" && standardLayout is not { Instance: false })
                fieldOptions = (fieldOptions ?? new UaNodeOptions()) with { ValueReader = ReadUnshelveTime };
            var writable = standardLayout is { Instance: true } && field.Path is "ExpirationLimit" or "UpdateFrequency";
            if (writable) fieldOptions = (fieldOptions ?? new UaNodeOptions()) with
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite,
                UserAccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite,
                ContextValueWriter = WriteStandardDuration
            };
            var node = new UaNode(FieldId(field.Path), field.Class, new UaQualifiedName(0, field.Name), new UaLocalizedText(field.Name),
                field.Class == NodeClass.Variable ? field.DataType : default, valueRank: field.Rank,
                typeDefinition: field.TypeDefinition, writable: writable, options: fieldOptions);
            _nodes.Add(node);
            if (field.Class == NodeClass.Variable) _variables.Add(field.Path, node);
            var slash = field.Path.LastIndexOf('/');
            _references.Add(new(slash < 0 ? NodeId : FieldId(field.Path[..slash]), field.Reference, node.NodeId));
        }
        AddEventVariables();
        foreach (var group in options.Groups!) _references.Add(new(group, UaNodeIds.AlarmGroupMember, NodeId));
        foreach (var method in manager.Methods)
        {
            if (method.Id == UaNodeIds.ConditionTypeConditionRefresh || method.Id == UaNodeIds.ConditionTypeConditionRefresh2) continue;
            if (!options.SupportsConfirmation && method.Id == UaNodeIds.AcknowledgeableConditionTypeConfirm) continue;
            if (standardLayout != null && !standardLayout.Members.ContainsKey(StandardMethodPath(method))) continue;
            if (method.Owner == UaNodeIds.ShelvedStateMachineType)
            {
                if (IsAlarm) AddMethod(ShelvingStateId, method);
            }
            else if (manager.Server.AddressSpace.IsSubtypeOf(options.EventType, method.Owner)) AddMethod(NodeId, method);
        }
        _current.LastEvent = CreateEvent(_current);
        PublishVariables(_current.LastEvent);
    }

    /// <summary>当前实例在地址空间中的稳定身份。</summary>
    public UaNodeId NodeId => _options.NodeId;
    /// <summary>客户端搁置操作必须使用此对象，而不是条件根节点。</summary>
    public UaNodeId ShelvingStateId => FieldId("ShelvingState");
    /// <summary>标准首发组组织本告警激活时应被抑制的其他告警，成员可以在运行中修改。</summary>
    public UaAlarmGroup FirstInGroup
    {
        get { lock (_manager.Gate) { RequireAlarmControl(); return _manager.GetGroup(FieldId("FirstInGroup")); } }
    }
    /// <summary>实际绑定的节点对象用于删除重建识别，旧条件不自动绑定同身份的新节点。</summary>
    internal UaNode Node { get; }
    /// <summary>当前源生成模型中全部实例节点，移除事务保持完整所有权。</summary>
    internal IReadOnlyList<UaNode> ModelNodes => _nodes;
    /// <summary>当前事件类型是否具有告警控制状态，创建时类型图已经完整验证。</summary>
    private bool IsAlarm => _alarm;
    /// <summary>来源时刻只读取所属宿主，测试与真实时间采用同一边界。</summary>
    private DateTime Now => _manager.Server.TimeProvider.GetUtcNow().UtcDateTime;

    /// <summary>原子读取当前状态及独占事件身份，不触发新的EventId或重复事件报告。</summary>
    public UaConditionSnapshot Current
    {
        get { lock (_manager.Gate) { _manager.Require(this); return Snapshot(_current); } }
    }

    /// <summary>按已发布事件身份读取其所属分支的当前快照；身份过期或实例退场时明确拒绝。</summary>
    public UaConditionSnapshot GetSnapshot(ReadOnlySpan<byte> eventId)
    {
        lock (_manager.Gate) { _manager.Require(this); return Snapshot(EventBranch(eventId)); }
    }

    /// <summary>配置正的重新告警间隔表示宿主启用了策略，实际计时与触发仍由宿主拥有。</summary>
    public bool IsReAlarmEnabled => _options.ReAlarmTime > TimeSpan.Zero;

    /// <summary>当前代次的重新告警次数，历史分支保持自己的原计数。</summary>
    public short ReAlarmRepeatCount
    {
        get { lock (_manager.Gate) { _manager.Require(this); return _current.ReAlarmRepeatCount; } }
    }

    /// <summary>宿主显式触发活动且启用告警的再次报告，强制未确认并解除静音；计数到Int16上限时原子拒绝，必须先复位。</summary>
    public UaConditionSnapshot ProcessReAlarm()
    {
        lock (_manager.Gate)
        {
            RequireMutation();
            if (!IsAlarm) throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Re-alarming requires an AlarmConditionType instance.");
            if (!_enabled || !_current.Active) return Snapshot(_current);
            if (_current.ReAlarmRepeatCount == short.MaxValue) throw Failure(UaStatusCodes.BadOutOfRange);
            _current.ReAlarmRepeatCount++;
            _current.Acked = false;
            _silenced = false;
            Report(_current);
            return Snapshot(_current);
        }
    }

    /// <summary>宿主在确认或恢复正常后复位当前计数，只更新实际变量，不生成新EventId或补发条件事件。</summary>
    public void ResetReAlarmRepeatCount()
    {
        lock (_manager.Gate)
        {
            RequireMutation();
            if (!IsAlarm) throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Re-alarm reset requires an AlarmConditionType instance.");
            if (_current.ReAlarmRepeatCount == 0) return;
            _current.ReAlarmRepeatCount = 0;
            _variables["ReAlarmRepeatCount"].UpdateValue(new UaDataValue(UaVariant.FromInt16(0), SourceTimestamp: Now));
        }
    }

    /// <summary>宿主在声音已启用的活动输入上可替换正文并清除静音，空参数保留声音，空正文可显式清除。</summary>
    public UaConditionSnapshot UpdateAudibleState(bool active, ReadOnlyMemory<byte>? soundData = null)
    {
        lock (_manager.Gate)
        {
            RequireAlarmControl();
            if (!active || !_options.AudibleEnabled) return Snapshot(_current);
            if (soundData?.Length > MaximumBinaryFieldLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The alarm sound exceeds the binary field capacity.");
            var soundChanged = soundData is { } data && !data.Span.SequenceEqual(_audibleSound.Span);
            var changed = soundChanged || _silenced;
            if (soundChanged) _audibleSound = soundData!.Value.ToArray();
            _silenced = false;
            if (changed) Report(_current, _enabled);
            return Snapshot(_current);
        }
    }

    /// <summary>更换受监测证书时原子发布全套元数据，实际证书验证与信任配置不属于此告警更新。</summary>
    public UaConditionSnapshot UpdateCertificate(UaCertificateAlarmOptions certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var copy = certificate.Copy();
        lock (_manager.Gate)
        {
            RequireAlarmControl();
            if (!_manager.Server.AddressSpace.IsSubtypeOf(_options.EventType, UaNodeIds.CertificateExpirationAlarmType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Certificate metadata requires a CertificateExpirationAlarmType instance.");
            _certificateAlarm = copy;
            Report(_current, _enabled);
            return Snapshot(_current);
        }
    }

    /// <summary>宿主显式评估当前证书预告窗口，阈值相等时激活，不在驱动中启动额外证书轮询。</summary>
    public UaConditionSnapshot EvaluateCertificate(UaLocalizedText message = default, ushort? severity = null)
    {
        ValidateText(message);
        ValidateSeverity(severity);
        lock (_manager.Gate)
        {
            RequireAlarmControl();
            if (!_manager.Server.AddressSpace.IsSubtypeOf(_options.EventType, UaNodeIds.CertificateExpirationAlarmType) || _certificateAlarm is not { } certificate)
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Certificate evaluation requires configured expiration metadata.");
            var threshold = certificate.ExpirationDate.Ticks < certificate.ExpirationLimit.Ticks ? DateTime.MinValue
                : certificate.ExpirationDate.Subtract(certificate.ExpirationLimit);
            SetActiveCore(Now >= threshold, message, severity, UaStatusCodes.Good);
            return Snapshot(_current);
        }
    }

    /// <summary>提交最新信任列表元数据并立即重新评估，更新后恢复正常无需等待下一轮调度；预算失败保持原事件与元数据。</summary>
    public UaConditionSnapshot UpdateTrustList(UaTrustListAlarmOptions trustList)
    {
        ArgumentNullException.ThrowIfNull(trustList);
        var copy = trustList.Copy();
        lock (_manager.Gate)
        {
            RequireAlarmControl();
            if (!_manager.Server.AddressSpace.IsSubtypeOf(_options.EventType, UaNodeIds.TrustListOutOfDateAlarmType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Trust list metadata requires a TrustListOutOfDateAlarmType instance.");
            var active = TrustListStale(copy);
            EnsureActivationBudget(active);
            var changed = copy != _trustListAlarm;
            _trustListAlarm = copy;
            SetActiveCore(active, default, null, UaStatusCodes.Good, changed);
            return Snapshot(_current);
        }
    }

    /// <summary>宿主按自己的周期显式评估UTC更新期限，频率相等时激活，未来更新及非正频率均保持正常输入。</summary>
    public UaConditionSnapshot EvaluateTrustList(UaLocalizedText message = default, ushort? severity = null)
    {
        ValidateText(message);
        ValidateSeverity(severity);
        lock (_manager.Gate)
        {
            RequireAlarmControl();
            if (!_manager.Server.AddressSpace.IsSubtypeOf(_options.EventType, UaNodeIds.TrustListOutOfDateAlarmType) || _trustListAlarm is not { } trustList)
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Trust list evaluation requires configured update metadata.");
            SetActiveCore(TrustListStale(trustList), message, severity, UaStatusCodes.Good);
            return Snapshot(_current);
        }
    }

    /// <summary>比较UTC差值而不相加DateTime期限，合法极大频率和时刻上下界均不溢出。</summary>
    private bool TrustListStale(UaTrustListAlarmOptions trustList)
        => trustList.UpdateFrequency > TimeSpan.Zero && Now.Ticks - trustList.LastUpdateTime.Ticks >= trustList.UpdateFrequency.Ticks;

    /// <summary>同一目标连续偏差达到ExpectedTime才激活；新目标或容差内输入取消旧基线，采集频率由宿主决定。</summary>
    public UaConditionSnapshot EvaluateDiscrepancy(double actual, double target, UaLocalizedText message = default, ushort? severity = null)
    {
        if (!double.IsFinite(actual) || !double.IsFinite(target)) throw new ArgumentOutOfRangeException(nameof(actual));
        ValidateText(message);
        ValidateSeverity(severity);
        lock (_manager.Gate)
        {
            RequireAlarmControl();
            if (!_manager.Server.AddressSpace.IsSubtypeOf(_options.EventType, UaNodeIds.DiscrepancyAlarmType) || _options.DiscrepancyAlarm is not { } discrepancy)
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Discrepancy evaluation requires configured target metadata.");
            var mismatch = Math.Abs(actual - target) > discrepancy.Tolerance;
            var now = _manager.Server.TimeProvider.GetTimestamp();
            var start = !_hasDiscrepancy || _discrepancyTarget != target ? now : _discrepancyStart;
            var active = mismatch && _manager.Server.TimeProvider.GetElapsedTime(start, now) >= discrepancy.ExpectedTime;
            SetActiveCore(active, message, severity, UaStatusCodes.Good);
            _hasDiscrepancy = mismatch;
            _discrepancyStart = start;
            _discrepancyTarget = target;
            return Snapshot(_current);
        }
    }

    /// <summary>更新离散激活状态；新激活先为尚未完成的上一代次保留独立历史分支。</summary>
    public UaConditionSnapshot SetActive(bool active, UaLocalizedText message = default, ushort? severity = null, uint quality = UaStatusCodes.Good)
    {
        ValidateText(message);
        ValidateSeverity(severity);
        lock (_manager.Gate)
        {
            RequireMutation();
            if (!IsAlarm) throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Activation requires an AlarmConditionType instance.");
            SetActiveCore(active, message, severity, quality);
            return Snapshot(_current);
        }
    }

    /// <summary>原子导入宿主完整告警状态。空EventId更新当前输入并允许新激活；已有EventId只更新其原代次，不能重新激活已恢复的代次。取消只在提交前生效。</summary>
    public UaConditionSnapshot ImportState(UaConditionUpdate update, ReadOnlySpan<byte> eventId = default, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(update.SourceName);
        ValidateText(update.Message);
        ValidateText(update.Comment);
        ValidateSeverity(update.Severity);
        if (update.SourceName.Length > MaximumTextLength || update.Time.Kind != DateTimeKind.Utc || update.ReceiveTime.Kind != DateTimeKind.Utc)
            throw Failure(UaStatusCodes.BadInvalidArgument);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_manager.Gate)
            lock (_manager.Server.EventReportGate)
            {
                _manager.Server.RequireEventReports();
                RequireAlarmControl();
                var branch = eventId.IsEmpty ? _current : EventBranch(eventId);
                var current = ReferenceEquals(branch, _current);
                if (update.Active && (!current || !eventId.IsEmpty && !branch.Active)) throw Failure(UaStatusCodes.BadInvalidState);
                var confirmed = update.Confirmed ?? !_options.RequiresConfirmation;
                if (!_options.RequiresConfirmation && !confirmed)
                    throw Failure(UaStatusCodes.BadInvalidState);
                var starting = current && eventId.IsEmpty && update.Active && !_inputActive;
                var latched = (!starting && branch.Latched) || update.Active && _options.Latching;
                var requiredRetention = update.Active || !update.Acked || !confirmed || current && latched;
                if (!update.Retain && requiredRetention) throw Failure(UaStatusCodes.BadInvalidState);
                var preservePrevious = !_current.Acked || !_current.Confirmed || _current.ManualRetain;
                if (starting) EnsureActivationBudget(true);
                var space = _manager.Server.AddressSpace;
                if (!space.TryGetNode(_options.SourceNode, out _)) throw Failure(UaStatusCodes.BadNodeIdUnknown);
                if (!space.TryGetNode(_options.EventType, out var type) || type!.NodeClass != NodeClass.ObjectType
                    || !space.IsSubtypeOf(_options.EventType, UaNodeIds.BaseEventType)) throw Failure(UaStatusCodes.BadTypeDefinitionInvalid);
                cancellationToken.ThrowIfCancellationRequested();
                _approvingOperation = true;
                try
                {
                    var previous = starting ? StartActivation(preservePrevious, false) : null;
                    if (starting) branch = _current;
                    if (current) _inputActive = update.Active;
                    branch.Active = update.Active;
                    branch.Acked = update.Acked;
                    branch.Confirmed = confirmed;
                    branch.Latched = latched;
                    branch.ManualRetain = update.Retain && !requiredRetention;
                    branch.SourceName = update.SourceName;
                    branch.Message = update.Message;
                    if (starting || branch.Comment != update.Comment) branch.CommentTime = update.Time;
                    branch.Comment = update.Comment;
                    if (starting || branch.Quality != update.Quality) branch.QualityTime = update.Time;
                    branch.Quality = update.Quality;
                    if (branch.Severity != update.Severity) branch.LastSeverity = branch.Severity;
                    if (starting || branch.Severity != update.Severity) branch.SeverityTime = update.Time;
                    branch.Severity = update.Severity;
                    if (current && !update.Active) ClearOneShot();
                    var value = CaptureReport(branch, eventTime: update.Time, receiveTime: update.ReceiveTime);
                    if (previous != null) Report(previous, _enabled);
                    if (_enabled) _manager.Server.ReportEvent(value);
                    var snapshot = Snapshot(branch);
                    if (!current && !NeedsRetention(branch)) RemoveBranch(branch);
                    return snapshot;
                }
                finally { _approvingOperation = false; }
            }
    }

    /// <summary>更新普通条件或可确认条件的保留周期，纯条件不伪造告警ActiveState；对话使用独立BeginDialog。</summary>
    public UaConditionSnapshot SetRetained(bool retained, UaLocalizedText message = default, ushort? severity = null, uint quality = UaStatusCodes.Good)
    {
        ValidateText(message);
        ValidateSeverity(severity);
        lock (_manager.Gate)
        {
            RequireMutation();
            if (IsAlarm || _manager.Server.AddressSpace.IsSubtypeOf(_options.EventType, UaNodeIds.DialogConditionType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Alarms and dialogs use their specific activation operations.");
            SetActiveCore(retained, message, severity, quality, alarm: false);
            return Snapshot(_current);
        }
    }

    /// <summary>按具体类型计算数值、偏差或每秒变化率；阈值等值保持在正常侧，首次变化率输入仅建立基线。</summary>
    public UaConditionSnapshot Evaluate(double value, double? setpoint = null, UaLocalizedText message = default, ushort? severity = null)
    {
        if (!double.IsFinite(value) || setpoint is { } target && !double.IsFinite(target)) throw new ArgumentOutOfRangeException(nameof(value));
        ValidateText(message);
        ValidateSeverity(severity);
        lock (_manager.Gate)
        {
            RequireMutation();
            var space = _manager.Server.AddressSpace;
            if (!space.IsSubtypeOf(_options.EventType, UaNodeIds.LimitAlarmType) || _options.Limits is not { } limits)
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Numeric evaluation requires a configured limit alarm.");
            var evaluated = value;
            var now = _manager.Server.TimeProvider.GetTimestamp();
            var rate = space.IsSubtypeOf(_options.EventType, UaNodeIds.ExclusiveRateOfChangeAlarmType)
                || space.IsSubtypeOf(_options.EventType, UaNodeIds.NonExclusiveRateOfChangeAlarmType);
            if (rate)
            {
                if (!_hasInput) { _lastInput = value; _lastInputTime = now; _hasInput = true; return Snapshot(_current); }
                var elapsed = _manager.Server.TimeProvider.GetElapsedTime(_lastInputTime, now).TotalSeconds;
                if (elapsed <= 0) throw new UaException(UaStatusCodes.BadInvalidState, "Rate evaluation requires a later monotonic timestamp.");
                evaluated = (value - _lastInput) / elapsed;
            }
            if (space.IsSubtypeOf(_options.EventType, UaNodeIds.ExclusiveDeviationAlarmType)
                || space.IsSubtypeOf(_options.EventType, UaNodeIds.NonExclusiveDeviationAlarmType))
            {
                if (setpoint == null) throw new ArgumentException("Deviation evaluation requires a finite setpoint.", nameof(setpoint));
                evaluated -= setpoint.Value;
            }
            if (!double.IsFinite(evaluated)) throw new UaException(UaStatusCodes.BadOutOfRange, "The evaluated alarm input is not finite.");
            var hh = limits.HighHigh is { } highHigh && evaluated > highHigh;
            var high = limits.High is { } highLimit && evaluated > highLimit;
            var low = limits.Low is { } lowLimit && evaluated < lowLimit;
            var ll = limits.LowLow is { } lowLow && evaluated < lowLow;
            var active = hh || high || low || ll;
            EnsureActivationBudget(active);
            var state = new UaConditionLimitState(hh, high, low, ll);
            SetActiveCore(active, message, severity, UaStatusCodes.Good, state != _current.Limits, state);
            _lastInput = value;
            _lastInputTime = now;
            _hasInput = true;
            return Snapshot(_current);
        }
    }

    /// <summary>显式发布一轮有界标准对话，选项索引在整个活动周期内保持稳定。</summary>
    public UaConditionSnapshot BeginDialog(UaLocalizedText prompt, ReadOnlySpan<UaLocalizedText> responses,
        int defaultResponse = NoResponse, int okResponse = NoResponse, int cancelResponse = NoResponse)
    {
        ValidateText(prompt);
        if (responses.Length is < 1 or > MaximumDialogOptions) throw new ArgumentOutOfRangeException(nameof(responses));
        foreach (var response in responses) ValidateText(response);
        if (!ValidResponse(defaultResponse, responses.Length, true) || !ValidResponse(okResponse, responses.Length, true)
            || !ValidResponse(cancelResponse, responses.Length, true)) throw new ArgumentOutOfRangeException(nameof(defaultResponse));
        lock (_manager.Gate)
        {
            RequireMutation();
            if (!_manager.Server.AddressSpace.IsSubtypeOf(_options.EventType, UaNodeIds.DialogConditionType))
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Dialog activation requires a DialogConditionType instance.");
            if (!_enabled) throw Failure(UaStatusCodes.BadConditionDisabled);
            if (_dialogActive) throw Failure(UaStatusCodes.BadInvalidState);
            _prompt = prompt;
            _responses = responses.ToArray();
            (_defaultResponse, _okResponse, _cancelResponse, _lastResponse) = (defaultResponse, okResponse, cancelResponse, NoResponse);
            _dialogActive = true;
            Report(_current);
            return Snapshot(_current);
        }
    }

    /// <summary>向原子模型事务提交独占清单，构造后的节点不在失败路径中提前发布。</summary>
    internal UaAddressSpaceUpdate CreateModel() => new(_nodes, addedReferences: _references);

    /// <summary>标准类型调用及实例覆盖共用唯一处理器，参数已由UaMethod按源生成签名验证。</summary>
    internal CallMethodResult Execute(UaNodeId method, UaMethodContext context, CancellationToken cancellationToken = default)
    {
        RequireMutation();
        var inputs = context.InputArguments.Span;
        var commentInput = !inputs.IsEmpty && inputs[^1].Type == UaBuiltInType.LocalizedText
            ? (UaLocalizedText?)inputs[^1].Value! : null;
        if (method == UaNodeIds.ConditionTypeEnable || method == UaNodeIds.ConditionTypeDisable)
        {
            var enabled = method == UaNodeIds.ConditionTypeEnable;
            if (_enabled == enabled) throw Failure(enabled ? UaStatusCodes.BadConditionAlreadyEnabled : UaStatusCodes.BadConditionAlreadyDisabled);
            ApproveOperation(method, context, cancellationToken);
            _enabled = enabled;
            _enabledTime = Now;
            Report(_current, countActivation: false);
            foreach (var branch in _branches) Report(branch, countActivation: false);
            return new CallMethodResult();
        }
        if (!_enabled) throw Failure(UaStatusCodes.BadConditionDisabled);
        if (method == UaNodeIds.ConditionTypeAddComment || method == UaNodeIds.AcknowledgeableConditionTypeAcknowledge
            || method == UaNodeIds.AcknowledgeableConditionTypeConfirm)
        {
            var branch = EventBranch(inputs[0]);
            var comment = (UaLocalizedText)inputs[1].Value!;
            ValidateText(comment);
            if (method == UaNodeIds.AcknowledgeableConditionTypeAcknowledge)
            {
                if (branch.Acked) throw Failure(UaStatusCodes.BadConditionBranchAlreadyAcked);
            }
            if (method == UaNodeIds.AcknowledgeableConditionTypeConfirm)
            {
                if (branch.Confirmed) throw Failure(UaStatusCodes.BadConditionBranchAlreadyConfirmed);
                if (!branch.Acked) throw Failure(UaStatusCodes.BadInvalidState);
            }
            ApproveOperation(method, context, cancellationToken);
            if (method == UaNodeIds.AcknowledgeableConditionTypeAcknowledge)
            {
                branch.Acked = true;
                branch.Confirmed = !_options.RequiresConfirmation;
            }
            if (method == UaNodeIds.AcknowledgeableConditionTypeConfirm) branch.Confirmed = true;
            Comment(branch, comment, context.User);
            Report(branch);
            if (!ReferenceEquals(branch, _current) && !Retain(branch)) RemoveBranch(branch);
            return new CallMethodResult();
        }
        if (method == UaNodeIds.AlarmConditionTypeGetGroupMemberships)
            return new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.NodeId, GetGroupMemberships(), true) } };
        if (method == UaNodeIds.DialogConditionTypeRespond || method == UaNodeIds.DialogConditionTypeRespond2)
        {
            if (!_dialogActive) throw Failure(UaStatusCodes.BadDialogNotActive);
            var response = inputs[0].GetInt32();
            if (!ValidResponse(response, _responses.Length, false)) throw Failure(UaStatusCodes.BadDialogResponseInvalid);
            if (inputs.Length == 2) ValidateText((UaLocalizedText)inputs[1].Value!);
            ApproveOperation(method, context, cancellationToken);
            _lastResponse = response;
            _dialogActive = false;
        }
        else if (method == UaNodeIds.ShelvedStateMachineTypeTimedShelve || method == UaNodeIds.ShelvedStateMachineTypeTimedShelve2
            || method == UaNodeIds.ShelvedStateMachineTypeOneShotShelve || method == UaNodeIds.ShelvedStateMachineTypeOneShotShelve2)
        {
            var timed = method == UaNodeIds.ShelvedStateMachineTypeTimedShelve || method == UaNodeIds.ShelvedStateMachineTypeTimedShelve2;
            var target = timed ? UaNodeIds.ShelvedStateMachineTypeTimedShelved : UaNodeIds.ShelvedStateMachineTypeOneShotShelved;
            if (_shelvingState == target) throw Failure(UaStatusCodes.BadConditionAlreadyShelved);
            var duration = timed ? inputs[0].GetDouble() : _options.MaximumShelvingTime.TotalMilliseconds;
            if (!double.IsFinite(duration) || duration <= 0 || duration > _options.MaximumShelvingTime.TotalMilliseconds)
                throw Failure(UaStatusCodes.BadShelvingTimeOutOfRange);
            ValidateOptionalComment(inputs);
            ApproveOperation(method, context, cancellationToken);
            _shelvingStart = _manager.Server.TimeProvider.GetTimestamp();
            _shelvingDuration = duration;
            _shelvingState = target;
            Volatile.Write(ref _shelvingDeadline, new UaShelvingDeadline(_shelvingStart, duration));
            _manager.Schedule();
        }
        else if (method == UaNodeIds.ShelvedStateMachineTypeUnshelve || method == UaNodeIds.ShelvedStateMachineTypeUnshelve2)
        {
            if (_shelvingState == UaNodeIds.ShelvedStateMachineTypeUnshelved) throw Failure(UaStatusCodes.BadConditionNotShelved);
            ValidateOptionalComment(inputs);
            ApproveOperation(method, context, cancellationToken);
            _shelvingState = UaNodeIds.ShelvedStateMachineTypeUnshelved;
            Volatile.Write(ref _shelvingDeadline, null);
            _manager.Schedule();
        }
        else
        {
            ValidateOptionalComment(inputs);
            var reset = method == UaNodeIds.AlarmConditionTypeReset || method == UaNodeIds.AlarmConditionTypeReset2;
            if (reset && (!_current.Latched || _current.Active || !_current.Acked || !_current.Confirmed)) throw Failure(UaStatusCodes.BadInvalidState);
            if (!reset && method != UaNodeIds.AlarmConditionTypeSilence
                && method != UaNodeIds.AlarmConditionTypeSuppress && method != UaNodeIds.AlarmConditionTypeSuppress2
                && method != UaNodeIds.AlarmConditionTypeUnsuppress && method != UaNodeIds.AlarmConditionTypeUnsuppress2
                && method != UaNodeIds.AlarmConditionTypeRemoveFromService && method != UaNodeIds.AlarmConditionTypeRemoveFromService2
                && method != UaNodeIds.AlarmConditionTypePlaceInService && method != UaNodeIds.AlarmConditionTypePlaceInService2)
                throw Failure(UaStatusCodes.BadMethodInvalid);
            ApproveOperation(method, context, cancellationToken);
            if (method == UaNodeIds.AlarmConditionTypeSilence) _silenced = true;
            else if (method == UaNodeIds.AlarmConditionTypeSuppress || method == UaNodeIds.AlarmConditionTypeSuppress2) _manualSuppressed = _suppressed = true;
            else if (method == UaNodeIds.AlarmConditionTypeUnsuppress || method == UaNodeIds.AlarmConditionTypeUnsuppress2)
            {
                _manualSuppressed = false;
                _suppressed = _suppressionSources is { Count: > 0 };
            }
            else if (method == UaNodeIds.AlarmConditionTypeRemoveFromService || method == UaNodeIds.AlarmConditionTypeRemoveFromService2) _outOfService = true;
            else if (method == UaNodeIds.AlarmConditionTypePlaceInService || method == UaNodeIds.AlarmConditionTypePlaceInService2) _outOfService = false;
            else if (method == UaNodeIds.AlarmConditionTypeReset || method == UaNodeIds.AlarmConditionTypeReset2)
            {
                _current.Latched = false;
                _current.Active = false;
                ClearOneShot();
            }
            else throw Failure(UaStatusCodes.BadMethodInvalid);
        }
        if (commentInput is { } operationComment) Comment(_current, operationComment, context.User);
        else _current.ClientUserId = context.User?.Subject;
        Report(_current);
        return new CallMethodResult();
    }

    /// <summary>审批只在已验证操作即将提交时执行；否决、取消、删除和期限推进均不得覆盖已改变的状态。</summary>
    private void ApproveOperation(UaNodeId method, UaMethodContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_options.OperationHandler is not { } handler) return;
        var before = _current.LastEvent;
        uint status;
        _approvingOperation = true;
        try { status = handler(new UaConditionOperation(this, method, context), cancellationToken); }
        finally { _approvingOperation = false; }
        cancellationToken.ThrowIfCancellationRequested();
        _manager.Require(this);
        if (!ReferenceEquals(before, _current.LastEvent)) throw Failure(UaStatusCodes.BadInvalidState);
        if ((status & UaStatusCodeMasks.BadSeverity) != 0) throw Failure(status);
    }

    /// <summary>同一条件的宿主输入与标准方法共用写入准入，审批回调不能递归改变待提交状态。</summary>
    private void RequireMutation()
    {
        if (_approvingOperation) throw Failure(UaStatusCodes.BadInvalidState);
        _requireStandardOwnership?.Invoke();
        _manager.Require(this);
    }

    /// <summary>宿主和标准方法共用真实逆向引用查询，动态成员增删和抑制组子引用都进入结果。</summary>
    public UaNodeId[] GetGroupMemberships()
    {
        lock (_manager.Gate)
        {
            _manager.Require(this);
            var space = _manager.Server.AddressSpace;
            var groups = new HashSet<UaNodeId>();
            foreach (var reference in space.Browse(new BrowseDescription
            {
                NodeId = NodeId,
                BrowseDirection = BrowseDirection.Inverse,
                ReferenceTypeId = UaNodeIds.AlarmGroupMember,
                IncludeSubtypes = true,
                ResultMask = UaBrowseResultMasks.All
            }))
                if (reference.NodeId.ServerIndex == 0 && reference.NodeId.NamespaceUri == null && reference.NodeClass == NodeClass.Object
                    && space.IsSubtypeOf(reference.TypeDefinition.NodeId, UaNodeIds.AlarmGroupType)) groups.Add(reference.NodeId.NodeId);
            var result = new UaNodeId[groups.Count];
            groups.CopyTo(result);
            return result;
        }
    }

    /// <summary>自动控制在整体评估提交之前检查同条件审批重入、真实归属及告警类型。</summary>
    internal void RequireAlarmControl()
    {
        RequireMutation();
        if (!IsAlarm) throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Alarm control requires an AlarmConditionType instance.");
    }

    /// <summary>只改变指定引擎的贡献；有效OR未变化时不生成EventId或重写转换时刻，停机和退役只回收引用。</summary>
    internal void ApplyEngineControl(object engine, bool suppressed, bool first, bool deliver)
    {
        if (suppressed) (_suppressionSources ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(engine);
        else _suppressionSources?.Remove(engine);
        if (first) (_firstInGroupSources ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(engine);
        else _firstInGroupSources?.Remove(engine);
        var effectiveSuppressed = _manualSuppressed || _suppressionSources is { Count: > 0 };
        var effectiveFirst = _firstInGroupSources is { Count: > 0 };
        if (_suppressed == effectiveSuppressed && _firstInGroup == effectiveFirst) return;
        _suppressed = effectiveSuppressed;
        _firstInGroup = effectiveFirst;
        if (deliver) Report(_current, _enabled);
    }

    /// <summary>刷新只包含仍保留的原事件，禁用条件不进入保留目录。</summary>
    internal void AppendRetained(List<UaEvent> result)
    {
        if (Retain(_current) && _current.LastEvent != null) result.Add(_current.LastEvent);
        foreach (var branch in _branches) if (Retain(branch) && branch.LastEvent != null) result.Add(branch.LastEvent);
    }

    /// <summary>指标初始化与模型更新采纳现有各分支，历史状态不被误计为新发生告警。</summary>
    internal void SeedMetrics(UaAlarmMetrics metrics)
    {
        metrics.Observe(this, _current, countActivation: false);
        foreach (var branch in _branches) metrics.Observe(this, branch, countActivation: false);
    }

    /// <summary>汇总直接采纳各分支的最后事件，历史确认及复核不能被当前分支覆盖。</summary>
    internal void SeedSummary(UaAlarmSummary summary)
    {
        summary.Observe(this, _current);
        foreach (var branch in _branches) summary.Observe(this, branch);
    }

    /// <summary>汇总只包含启用且来源仍存在的真实告警，Server范围覆盖全目录，局部范围使用模型更新时固定的层级集合。</summary>
    internal bool InSummaryScope(UaNodeId parent, HashSet<UaNodeId>? sources)
        => _alarm && _enabled && !Node.IsDeleted && _manager.Server.AddressSpace.TryGetNode(_options.SourceNode, out _)
            && (parent == UaNodeIds.Server || sources?.Contains(_options.SourceNode) == true);

    /// <summary>指标拥有按通知对象收集的来源集合，条件只判断来源身份和当前启用状态。</summary>
    internal bool InMetricsScope(UaNodeId notifier, HashSet<UaNodeId>? sources)
        => _enabled && HasAlarmSource()
            && (notifier == UaNodeIds.Server || sources?.Contains(_options.SourceNode) == true);

    /// <summary>转换的Enable效果覆盖已禁用告警；Server接收有效来源，局部通知范围按模型代次复用。</summary>
    internal bool InAlarmNotifierScope(UaNodeId notifier)
    {
        if (!HasAlarmSource()) return false;
        if (notifier == UaNodeIds.Server) return true;
        if (_metricNotifier != notifier)
        {
            _metricNotifierIncluded = _manager.Server.AddressSpace.EventNotifiers(_options.SourceNode).Contains(notifier);
            _metricNotifier = notifier;
        }
        return _metricNotifierIncluded;
    }

    /// <summary>同一模型代次只查询一次来源存在性，统计范围和状态机效果共用失效依据。</summary>
    private bool HasAlarmSource()
    {
        if (!_alarm || Node.IsDeleted) return false;
        var space = _manager.Server.AddressSpace;
        var version = space.ModelVersion;
        var mutation = space.ModelMutationStamp;
        if (_metricSourceVersion != version || _metricSourceMutation != mutation)
        {
            _metricNotifier = default;
            _metricNotifierIncluded = false;
            _metricSourceExists = space.TryGetNode(_options.SourceNode, out _);
            _metricSourceVersion = version;
            _metricSourceMutation = mutation;
        }
        return _metricSourceExists;
    }

    /// <summary>整批效果提交前验证实际告警和来源，审批中的同实例不能通过状态机效果重入写入。</summary>
    internal void RequireTransitionControl()
    {
        RequireAlarmControl();
        if (!_manager.Server.AddressSpace.IsSubtypeOf(Node.TypeDefinition, UaNodeIds.AlarmConditionType))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The alarm effect target no longer has an alarm type definition.");
        if (!_manager.Server.AddressSpace.TryGetNode(_options.SourceNode, out _))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm effect source no longer exists.");
    }

    /// <summary>转换指令与显式运行控制共用状态位；启用仅恢复基线，重复指令不报告，自动抑制来源仍保持OR贡献。</summary>
    internal bool ApplyTransitionControl(bool? enabled, bool? suppressed)
    {
        var enabledChanged = enabled.HasValue && enabled.Value != _enabled;
        if (enabledChanged) { _enabled = enabled!.Value; _enabledTime = Now; }
        if (suppressed.HasValue) _manualSuppressed = suppressed.Value;
        var effectiveSuppressed = _manualSuppressed || _suppressionSources is { Count: > 0 };
        var suppressionChanged = _suppressed != effectiveSuppressed;
        _suppressed = effectiveSuppressed;
        if (!enabledChanged && !suppressionChanged) return false;
        Report(_current, enabledChanged || _enabled, countActivation: false);
        if (enabledChanged) foreach (var branch in _branches) Report(branch, countActivation: false);
        return true;
    }

    /// <summary>干扰告警仅从区间速率排除，不丢弃其激活总数、持续时间或重新告警峰值。</summary>
    internal bool IncludeInAlarmRate => !_options.ExcludeFromAlarmRate;

    /// <summary>到期解除使用单调时间的精确边界，状态改变后只报告一次。</summary>
    internal void ExpireShelving(long now)
    {
        if (RemainingShelving(now) > 0 || _shelvingState == UaNodeIds.ShelvedStateMachineTypeUnshelved) return;
        _shelvingState = UaNodeIds.ShelvedStateMachineTypeUnshelved;
        Volatile.Write(ref _shelvingDeadline, null);
        Report(_current, _enabled);
    }

    /// <summary>空闲条件返回正无穷以退出定时目录，搁置时始终以同一来源计算剩余毫秒。</summary>
    internal double RemainingShelving(long now) => _shelvingState == UaNodeIds.ShelvedStateMachineTypeUnshelved
        ? double.PositiveInfinity : Math.Max(0, _shelvingDuration - _manager.Server.TimeProvider.GetElapsedTime(_shelvingStart, now).TotalMilliseconds);

    /// <summary>直接按已发布的单调期限计算剩余毫秒，到期先返回零，状态转换仍由目录访问或TimerX推进，避免订阅采样反向取得目录锁。</summary>
    private UaDataValue ReadUnshelveTime()
    {
        if (Node.IsDeleted) return new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown);
        var deadline = Volatile.Read(ref _shelvingDeadline);
        var remaining = deadline == null ? 0 : Math.Max(0, deadline.Milliseconds
            - _manager.Server.TimeProvider.GetElapsedTime(deadline.Started, _manager.Server.TimeProvider.GetTimestamp()).TotalMilliseconds);
        return new UaDataValue(UaVariant.FromDouble(remaining), SourceTimestamp: Now);
    }

    /// <summary>移除时报告全部保留分支的最终禁用状态，完成或失败后均解除事件与通知图缓存。</summary>
    internal void Retire()
    {
        _enabled = false;
        _enabledTime = Now;
        try
        {
            Report(_current, completedRemoval: true);
            foreach (var branch in _branches) Report(branch, completedRemoval: true);
        }
        finally
        {
            _events.Clear();
            _metricNotifier = default;
            _metricNotifierIncluded = false;
            _metricSourceExists = false;
        }
    }

    /// <summary>私有实例身份使用完整NodeId和固定路径，字符串分隔符不会混淆数值、GUID或字节身份。</summary>
    private UaNodeId FieldId(string path) => _standardLayout != null ? _standardLayout.Members[path] : new("Condition/" + NodeId + "/" + path, NodeId.NamespaceIndex);

    /// <summary>搁置方法属于嵌套状态机，其余方法属于条件根；路径只用于编译期生成的身份索引。</summary>
    private static string StandardMethodPath(UaConditionMethod method) => (method.Owner == UaNodeIds.ShelvedStateMachineType ? "ShelvingState/" : string.Empty) + method.Name;

    /// <summary>业务实例和标准实例共享方法执行，身份分别沿原业务合同及标准清单解析。</summary>
    private UaNodeId MethodId(UaConditionMethod method, string suffix = "") => FieldId(_standardLayout == null
        ? "Methods/" + method.Owner + "/" + method.Name + suffix : StandardMethodPath(method) + suffix);

    /// <summary>配置监视器持有模型门后提交独占输入；元数据更新不报告重复事件，状态及严重度变化继续走通用引擎。</summary>
    internal void EvaluateConfiguration(UaCertificateAlarmOptions? certificate, UaTrustListAlarmOptions? trustList)
    {
        var state = ConfigurationState(_standardDuration, certificate, trustList);
        EnsureActivationBudget(state.Active);
        var changed = !ReferenceEquals(_certificateAlarm, certificate) || !ReferenceEquals(_trustListAlarm, trustList);
        _certificateAlarm = certificate; _trustListAlarm = trustList;
        if (changed) RefreshConfigurationMetadata();
        if (_current.Active != state.Active || _current.Severity != state.Severity)
            SetActiveCore(state.Active, new(state.Message), state.Severity, UaStatusCodes.Good);
    }

    /// <summary>标准证书窗口包含相等阈值，信任列表严格超过期限；饱和毫秒换算避免极大合法Duration溢出。</summary>
    private (bool Active, ushort Severity, string Message) ConfigurationState(double duration, UaCertificateAlarmOptions? certificate, UaTrustListAlarmOptions? trustList)
    {
        var now = Now;
        if (certificate != null)
        {
            var expiration = certificate.ExpirationDate;
            var limit = duration <= 0 ? UaCertificateGroupAlarmMonitor.DefaultExpirationLimit.TotalMilliseconds : duration;
            var threshold = limit >= expiration.Ticks / (double)TimeSpan.TicksPerMillisecond ? DateTime.MinValue
                : expiration.AddTicks(-(long)(limit * TimeSpan.TicksPerMillisecond));
            var active = expiration != DateTime.MaxValue && now >= threshold;
            var expired = active && now >= expiration;
            return (active, !active ? UaEvent.MinimumSeverity : expired ? UaCertificateGroupAlarmMonitor.ExpiredSeverity : UaCertificateGroupAlarmMonitor.WarningSeverity,
                !active ? "The certificate is valid." : expired ? "The certificate has expired." : "The certificate is approaching expiration.");
        }
        var stale = trustList != null && duration > 0 && now > trustList.LastUpdateTime
            && duration < TimeSpan.MaxValue.Ticks / (double)TimeSpan.TicksPerMillisecond
            && (now - trustList.LastUpdateTime).Ticks > (long)(duration * TimeSpan.TicksPerMillisecond);
        return (stale, stale ? UaCertificateGroupAlarmMonitor.WarningSeverity : UaEvent.MinimumSeverity,
            stale ? "The TrustList is out of date." : "The TrustList is up to date.");
    }

    /// <summary>受控标准Duration只接受有限标量，复用原管理权限和模型所有权；容量不足时不修改窗口。</summary>
    private uint WriteStandardDuration(UaVariant value, UaAuthorizationContext? authorization)
    {
        lock (_manager.Gate)
        {
            RequireAlarmControl();
            var duration = value.GetDouble();
            if (!double.IsFinite(duration)) return UaStatusCodes.BadOutOfRange;
            if (authorization != null)
            {
                uint status;
                _approvingOperation = true;
                try { status = authorization.Check(_variables[_certificateAlarm != null ? "ExpirationLimit" : "UpdateFrequency"], PermissionType.Write); }
                finally { _approvingOperation = false; }
                if (status != UaStatusCodes.Good) return status;
                RequireAlarmControl();
            }
            var state = ConfigurationState(duration, _certificateAlarm, _trustListAlarm);
            EnsureActivationBudget(state.Active);
            if (_standardDuration == duration) return UaStatusCodes.Good;
            _standardDuration = duration;
            RefreshConfigurationMetadata();
            if (_current.Active != state.Active || _current.Severity != state.Severity)
                SetActiveCore(state.Active, new(state.Message), state.Severity, UaStatusCodes.Good);
            return UaStatusCodes.Good;
        }
    }

    /// <summary>真实变量及Refresh快照采用相同的新元数据，不更新EventId，也不串改历史分支或已发送正文。</summary>
    private void RefreshConfigurationMetadata()
    {
        var fields = new List<UaEventField>();
        foreach (var field in _fields)
            if (field.Path is "ExpirationDate" or "ExpirationLimit" or "CertificateType" or "Certificate" or "TrustListId" or "LastUpdateTime" or "UpdateFrequency")
            {
                var value = Value(field.Path, _current, copyBinary: true);
                _variables[field.Path].UpdateValue(new(value, SourceTimestamp: Now));
                fields.Add(new(field.BrowsePath, value));
            }
        _current.LastEvent = _current.LastEvent!.WithConfigurationFields(CollectionsMarshal.AsSpan(fields));
        _manager.InvalidateRetained();
    }

    /// <summary>配置实例当前分支的固定别名预算，安装事务预先整体核对后再登记。</summary>
    internal int EventIdCapacity => _options.MaximumEventIdsPerBranch;

    /// <summary>标准基础事件字段也是真实可读变量，事件本身仍由UaEvent保证身份及时间不被额外字段覆盖。</summary>
    private void AddEventVariables()
    {
        foreach (var item in new (string Name, UaNodeId Type)[]
        {
            ("EventId", UaNodeIds.ByteString), ("EventType", UaNodeIds.NodeId), ("SourceNode", UaNodeIds.NodeId),
            ("SourceName", UaNodeIds.String), ("Time", UaNodeIds.DateTime), ("ReceiveTime", UaNodeIds.DateTime),
            ("Message", UaNodeIds.LocalizedText), ("Severity", UaNodeIds.UInt16)
        })
        {
            var node = new UaNode(FieldId(item.Name), NodeClass.Variable, new UaQualifiedName(0, item.Name), new UaLocalizedText(item.Name), item.Type,
                typeDefinition: UaNodeIds.PropertyType, options: UaFileModel.ReadOnlyOptions(_options.NodeOptions));
            _nodes.Add(node);
            _variables.Add(item.Name, node);
            _references.Add(new(NodeId, UaNodeIds.HasProperty, node.NodeId));
        }
    }

    /// <summary>为实际实例安装独立方法权限及参数节点，标准方法身份通过静态闭包绑定而不做名称分派。</summary>
    private void AddMethod(UaNodeId owner, UaConditionMethod descriptor)
    {
        var id = MethodId(descriptor);
        var declaration = _standardLayout is { Instance: false };
        var method = new UaMethod(descriptor.Inputs, descriptor.Outputs, declaration
            ? static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }) : (context, cancellation) =>
        {
            cancellation.ThrowIfCancellationRequested();
            lock (_manager.Gate) return ValueTask.FromResult(Execute(descriptor.Id, context, cancellation));
        })
        { Executable = !declaration };
        var options = UaFileModel.ReadOnlyOptions(_options.NodeOptions);
        _nodes.Add(new UaNode(id, NodeClass.Method, new UaQualifiedName(0, descriptor.Name), new UaLocalizedText(descriptor.Name), method: method, options: options));
        _references.Add(new(owner, UaNodeIds.HasComponent, id));
        if (descriptor.Inputs.Length != 0)
        {
            var input = MethodId(descriptor, "/InputArguments");
            _nodes.Add(method.CreateArgumentsNode(input, true));
            _references.Add(new(id, UaNodeIds.HasProperty, input));
        }
        if (descriptor.Outputs.Length != 0)
        {
            var output = MethodId(descriptor, "/OutputArguments");
            _nodes.Add(method.CreateArgumentsNode(output, false));
            _references.Add(new(id, UaNodeIds.HasProperty, output));
        }
    }

    /// <summary>标准声明身份和真实实例方法都能归属同一审计合同，未安装方法及刷新不伪装为条件实例操作。</summary>
    internal bool TryResolveAuditMethod(UaNodeId requested, out UaConditionMethod method)
    {
        foreach (var descriptor in _manager.Methods)
        {
            if (descriptor.Id == UaNodeIds.ConditionTypeConditionRefresh || descriptor.Id == UaNodeIds.ConditionTypeConditionRefresh2) continue;
            if (_standardLayout != null && !_standardLayout.Members.ContainsKey(StandardMethodPath(descriptor))) continue;
            var applies = descriptor.Owner == UaNodeIds.ShelvedStateMachineType ? IsAlarm
                : _manager.Server.AddressSpace.IsSubtypeOf(_options.EventType, descriptor.Owner);
            if (applies && (requested == descriptor.Id || requested == MethodId(descriptor)))
            {
                method = descriptor;
                return true;
            }
        }
        method = default;
        return false;
    }

    /// <summary>有界分支准入发生在任何输入、限值位或注释修改之前，满载不静默丢弃未确认状态。</summary>
    private void EnsureActivationBudget(bool active)
    {
        if (!active || _inputActive || _current.Acked && _current.Confirmed && !_current.ManualRetain) return;
        if (_branches.Count >= _options.MaximumBranches) throw Failure(UaStatusCodes.BadResourceUnavailable);
        _manager.CheckBranchBudget(_options.MaximumEventIdsPerBranch);
    }

    /// <summary>激活代次先退出旧分支再建立新对象，所有旧EventId继续指向原对象。</summary>
    private void SetActiveCore(bool active, UaLocalizedText message, ushort? severity, uint quality, bool changed = false,
        UaConditionLimitState? limits = null, bool alarm = true)
    {
        var preservePrevious = !_current.Acked || !_current.Confirmed || _current.ManualRetain;
        EnsureActivationBudget(active);
        if (active && !_inputActive)
        {
            StartActivation(preservePrevious);
            changed = true;
        }
        changed |= _inputActive != active || _current.Quality != quality || severity.HasValue && severity.Value != _current.Severity
            || message.Text != null && message != _current.Message;
        _inputActive = active;
        if (limits.HasValue) _current.Limits = limits.Value;
        if (alarm && active && _options.Latching) _current.Latched = true;
        _current.Active = alarm && active;
        _current.ManualRetain = !alarm && !_acknowledgeable && active;
        if (message.Text != null) _current.Message = message;
        if (severity.HasValue && severity.Value != _current.Severity)
        {
            _current.LastSeverity = _current.Severity;
            _current.Severity = severity.Value;
            _current.SeverityTime = Now;
        }
        if (_current.Quality != quality) { _current.Quality = quality; _current.QualityTime = Now; }
        if (!_current.Active) ClearOneShot();
        if (changed) Report(_current, _enabled);
    }

    /// <summary>全部激活入口共用原分支身份及预算；导入可延后报告，使重入读取只看见完整的新状态。</summary>
    private UaConditionBranch? StartActivation(bool preservePrevious, bool reportPrevious = true)
    {
        UaConditionBranch? previous = null;
        if (preservePrevious)
        {
            _manager.ReserveBranch(_options.MaximumEventIdsPerBranch);
            _current.Id = new UaNodeId(Guid.NewGuid(), NodeId.NamespaceIndex);
            _branches.Add(_current);
            previous = _current;
            if (reportPrevious) Report(previous, _enabled);
        }
        else ForgetEvents(_current);
        _current = NewBranch();
        _current.Acked = !_acknowledgeable;
        _current.Confirmed = !_acknowledgeable || !_options.RequiresConfirmation;
        _silenced = false;
        return previous;
    }

    /// <summary>每个新代次从一致的空闲品质和时间开始，不继承上一轮的用户注释或确认。</summary>
    private UaConditionBranch NewBranch() => new()
    {
        Severity = _options.Severity,
        LastSeverity = _options.Severity,
        Message = new UaLocalizedText(_options.Name),
        QualityTime = Now,
        SeverityTime = Now,
        CommentTime = Now,
        StateValues = new UaConditionStateValue[_statePaths.Count]
    };

    /// <summary>单次搁置在实际ActiveState恢复正常时解除，不等待独立锁存状态复位。</summary>
    private void ClearOneShot()
    {
        if (_shelvingState != UaNodeIds.ShelvedStateMachineTypeOneShotShelved) return;
        _shelvingState = UaNodeIds.ShelvedStateMachineTypeUnshelved;
        Volatile.Write(ref _shelvingDeadline, null);
        _manager.Schedule();
    }

    /// <summary>身份只有准确16字节且位于本实例的有界目录中才有效，不能使用其他条件事件冒充。</summary>
    private UaConditionBranch EventBranch(UaVariant value)
    {
        if (value.Value is not byte[] bytes) throw Failure(UaStatusCodes.BadEventIdUnknown);
        return EventBranch(bytes);
    }

    /// <summary>宿主延迟更新和标准方法按相同事件目录定位，错误长度及已淘汰身份均明确拒绝。</summary>
    private UaConditionBranch EventBranch(ReadOnlySpan<byte> eventId)
        => eventId.Length == EventIdBytes && _events.TryGetValue(Convert.ToHexString(eventId), out var branch)
            ? branch : throw Failure(UaStatusCodes.BadEventIdUnknown);

    /// <summary>当前激活、活动对话和未完成确认均需要保留；历史分支只由其确认状态决定。</summary>
    private bool Retain(UaConditionBranch branch) => _enabled && NeedsRetention(branch);

    /// <summary>禁用只改变对外Retain，不能释放尚未完成确认的旧代次或绕过分支容量。</summary>
    private bool NeedsRetention(UaConditionBranch branch) => branch.ManualRetain || !branch.Acked || !branch.Confirmed
        || ReferenceEquals(branch, _current) && (branch.Active || branch.Latched || _dialogActive);

    /// <summary>报告先固定快照再更新变量及指标；启用范围变化只重建基线，不能算作新的物理激活，历史分支不修改当前变量。</summary>
    private void Report(UaConditionBranch branch, bool deliver = true, bool completedRemoval = false, bool countActivation = true)
    {
        var value = CaptureReport(branch, completedRemoval, countActivation);
        if (deliver) _manager.Server.ReportEvent(value);
    }

    /// <summary>先提交完整事件、变量和统计，再允许订阅授权回调观察；事件投递仍沿原报告路径执行。</summary>
    private UaEvent CaptureReport(UaConditionBranch branch, bool completedRemoval = false, bool countActivation = true,
        DateTime? eventTime = null, DateTime? receiveTime = null)
    {
        var value = CreateEvent(branch, completedRemoval, eventTime, receiveTime);
        _manager.InvalidateRetained();
        branch.LastEvent = value;
        if (ReferenceEquals(branch, _current)) PublishVariables(value);
        _manager.ObserveMetrics(this, branch, countActivation);
        _manager.ObserveSummaries(this, branch);
        return value;
    }

    /// <summary>事件选择路径全部来自源生成声明，刷新复用本快照而不重新生成身份。</summary>
    private UaEvent CreateEvent(UaConditionBranch branch, bool completedRemoval = false, DateTime? eventTime = null, DateTime? receiveTime = null)
    {
        var time = eventTime ?? Now;
        ObserveStateMetadata(branch);
        var fields = new List<UaEventField>(_fields.Length);
        foreach (var field in _fields)
            if (field.Class == NodeClass.Variable) fields.Add(new(field.BrowsePath, Value(field.Path, branch)));
        var value = new UaEvent(Node, _options.EventType, _options.SourceNode, branch.SourceName ?? _standardLayout?.SourceName ?? _options.Name, time, branch.Message, branch.Severity,
            fields.ToArray(), completedRemoval, receiveTime, _options.AllowZeroSeverity);
        var id = (byte[])value.Read(UaEvent.FieldKey(new[] { new UaQualifiedName(0, "EventId") }, UaAttributeIds.Value)).Value!;
        var key = Convert.ToHexString(id);
        if (branch.EventIds.Count == _options.MaximumEventIdsPerBranch) _events.Remove(branch.EventIds.Dequeue());
        branch.EventIds.Enqueue(key);
        _events.Add(key, branch);
        return value;
    }

    /// <summary>真实变量和事件正文具有相同值，事件身份、消息和时刻从已经冻结的标准字段读取。</summary>
    private void PublishVariables(UaEvent value)
    {
        foreach (var field in _fields)
            if (field.Class == NodeClass.Variable)
                _variables[field.Path].UpdateValue(new UaDataValue(Value(field.Path, _current, copyBinary: true), FieldStatus(field.Path, _current), SourceTimestamp: Now));
        foreach (var item in _variables)
            if (!item.Key.Contains('/', StringComparison.Ordinal) && item.Key is "EventId" or "EventType" or "SourceNode" or "SourceName" or "Time" or "ReceiveTime" or "Message" or "Severity")
                item.Value.UpdateValue(new UaDataValue(value.Read(UaEvent.FieldKey(new[] { new UaQualifiedName(0, item.Key) }, UaAttributeIds.Value)), SourceTimestamp: Now));
    }

    /// <summary>固定路径映射不解析类型或反射属性；事件构造会冻结正文，真实变量则必须先复制，避免本地读取污染内部输入。</summary>
    private UaVariant Value(string path, UaConditionBranch branch, bool copyBinary = false)
    {
        if (TryStateMetadata(path, branch, out var stateValue)) return stateValue;
        if (path.StartsWith("ShelvingState/", StringComparison.Ordinal) && path != "ShelvingState/UnshelveTime")
            return _shelvingMachine.Read(UaNodeIds.ShelvedStateMachineType, path.AsSpan("ShelvingState/".Length));
        if (path.StartsWith("LimitState/", StringComparison.Ordinal))
            return branch.LimitMachine.Read(UaNodeIds.ExclusiveLimitStateMachineType, path.AsSpan("LimitState/".Length));
        return path switch
        {
            "ConditionName" => new(UaBuiltInType.String, _options.Name),
            "ConditionClassId" => new(UaBuiltInType.NodeId, _options.ConditionClassId),
            "ConditionClassName" => new(UaBuiltInType.LocalizedText, _options.ConditionClassName),
            "BranchId" => new(UaBuiltInType.NodeId, branch.Id),
            "Retain" => UaVariant.FromBoolean(Retain(branch)),
            "EnabledState" => Text(_enabled, "Enabled", "Disabled"),
            "EnabledState/Id" => UaVariant.FromBoolean(_enabled),
            "EnabledState/TransitionTime" => UaVariant.FromDateTime(_enabledTime),
            "EnabledState/TrueState" => new(UaBuiltInType.LocalizedText, new UaLocalizedText("Enabled")),
            "EnabledState/FalseState" => new(UaBuiltInType.LocalizedText, new UaLocalizedText("Disabled")),
            "Quality" => new(UaBuiltInType.StatusCode, branch.Quality),
            "Quality/SourceTimestamp" => UaVariant.FromDateTime(branch.QualityTime),
            "LastSeverity" => UaVariant.FromUInt16(branch.LastSeverity),
            "LastSeverity/SourceTimestamp" => UaVariant.FromDateTime(branch.SeverityTime),
            "Comment" => new(UaBuiltInType.LocalizedText, branch.Comment),
            "Comment/SourceTimestamp" => UaVariant.FromDateTime(branch.CommentTime),
            "ClientUserId" => new(UaBuiltInType.String, branch.ClientUserId),
            "AckedState" => Text(branch.Acked, "Acknowledged", "Unacknowledged"),
            "AckedState/Id" => UaVariant.FromBoolean(branch.Acked),
            "ConfirmedState" => Text(branch.Confirmed, "Confirmed", "Unconfirmed"),
            "ConfirmedState/Id" => UaVariant.FromBoolean(branch.Confirmed),
            "ActiveState" => Text(branch.Active, "Active", "Inactive"),
            "ActiveState/Id" => UaVariant.FromBoolean(branch.Active),
            "SuppressedState" => Text(_suppressed, "Suppressed", "Unsuppressed"),
            "SuppressedState/Id" => UaVariant.FromBoolean(_suppressed),
            "OutOfServiceState" => Text(_outOfService, "Out of service", "In service"),
            "OutOfServiceState/Id" => UaVariant.FromBoolean(_outOfService),
            "SilenceState" => Text(_silenced, "Silenced", "Unsilenced"),
            "SilenceState/Id" => UaVariant.FromBoolean(_silenced),
            "LatchedState" => Text(branch.Latched, "Latched", "Unlatched"),
            "LatchedState/Id" => UaVariant.FromBoolean(branch.Latched),
            "SuppressedOrShelved" => UaVariant.FromBoolean(_suppressed || _outOfService || _shelvingState != UaNodeIds.ShelvedStateMachineTypeUnshelved),
            "ShelvingState/UnshelveTime" => UaVariant.FromDouble(_shelvingState == UaNodeIds.ShelvedStateMachineTypeUnshelved ? 0 : RemainingShelving(_manager.Server.TimeProvider.GetTimestamp())),
            "MaxTimeShelved" => UaVariant.FromDouble(_options.MaximumShelvingTime.TotalMilliseconds),
            "AudibleEnabled" => UaVariant.FromBoolean(_options.AudibleEnabled),
            "AudibleSound" => BinaryValue(_audibleSound, copyBinary),
            "AudibleSound/ListId" => new(UaBuiltInType.String, _options.AudibleSound?.ListId),
            "AudibleSound/AgencyId" => new(UaBuiltInType.String, _options.AudibleSound?.AgencyId),
            "AudibleSound/VersionId" => new(UaBuiltInType.String, _options.AudibleSound?.VersionId),
            "OnDelay" => UaVariant.FromDouble(_options.OnDelay.TotalMilliseconds),
            "OffDelay" => UaVariant.FromDouble(_options.OffDelay.TotalMilliseconds),
            "ExpirationDate" => UaVariant.FromDateTime(_certificateAlarm?.ExpirationDate ?? DateTime.MinValue),
            "ExpirationLimit" => UaVariant.FromDouble(_standardLayout != null ? _standardDuration : _certificateAlarm?.ExpirationLimit.TotalMilliseconds ?? 0),
            "CertificateType" => new(UaBuiltInType.NodeId, _certificateAlarm?.CertificateType ?? default),
            "TrustListId" => new(UaBuiltInType.NodeId, _trustListAlarm?.TrustListId ?? default),
            "LastUpdateTime" => UaVariant.FromDateTime(_trustListAlarm?.LastUpdateTime ?? DateTime.MinValue),
            "UpdateFrequency" => UaVariant.FromDouble(_standardLayout != null ? _standardDuration : _trustListAlarm?.UpdateFrequency.TotalMilliseconds ?? 0),
            "Certificate" => BinaryValue(_certificateAlarm?.Certificate ?? ReadOnlyMemory<byte>.Empty, copyBinary),
            "TargetValueNode" => new(UaBuiltInType.NodeId, _options.DiscrepancyAlarm?.TargetValueNode ?? default),
            "ExpectedTime" => UaVariant.FromDouble(_options.DiscrepancyAlarm?.ExpectedTime.TotalMilliseconds ?? 0),
            "Tolerance" => UaVariant.FromDouble(_options.DiscrepancyAlarm?.Tolerance ?? 0),
            "FirstInGroupFlag" => UaVariant.FromBoolean(_firstInGroup),
            "ReAlarmTime" => UaVariant.FromDouble(_options.ReAlarmTime.TotalMilliseconds),
            "ReAlarmRepeatCount" => UaVariant.FromInt16(branch.ReAlarmRepeatCount),
            "InputNode" => new(UaBuiltInType.NodeId, _options.InputNode),
            "HighHighLimit" => UaVariant.FromDouble(_options.Limits?.HighHigh ?? double.NaN),
            "HighLimit" => UaVariant.FromDouble(_options.Limits?.High ?? double.NaN),
            "LowLimit" => UaVariant.FromDouble(_options.Limits?.Low ?? double.NaN),
            "LowLowLimit" => UaVariant.FromDouble(_options.Limits?.LowLow ?? double.NaN),
            "HighHighState" => Text(branch.Limits.HighHigh, "HighHigh active", "HighHigh inactive"),
            "HighHighState/Id" => UaVariant.FromBoolean(branch.Limits.HighHigh),
            "HighState" => Text(branch.Limits.High, "High active", "High inactive"),
            "HighState/Id" => UaVariant.FromBoolean(branch.Limits.High),
            "LowState" => Text(branch.Limits.Low, "Low active", "Low inactive"),
            "LowState/Id" => UaVariant.FromBoolean(branch.Limits.Low),
            "LowLowState" => Text(branch.Limits.LowLow, "LowLow active", "LowLow inactive"),
            "LowLowState/Id" => UaVariant.FromBoolean(branch.Limits.LowLow),
            "SetpointNode" => new(UaBuiltInType.NodeId, _options.SetpointNode),
            "NormalState" => new(UaBuiltInType.NodeId, _options.NormalStateNode),
            "DialogState" => Text(_dialogActive, "Active", "Inactive"),
            "DialogState/Id" => UaVariant.FromBoolean(_dialogActive),
            "Prompt" => new(UaBuiltInType.LocalizedText, _prompt),
            "ResponseOptionSet" => new(UaBuiltInType.LocalizedText, _responses, true),
            "DefaultResponse" => UaVariant.FromInt32(_defaultResponse),
            "OkResponse" => UaVariant.FromInt32(_okResponse),
            "CancelResponse" => UaVariant.FromInt32(_cancelResponse),
            "LastResponse" => UaVariant.FromInt32(_lastResponse),
            _ => default
        };
    }

    /// <summary>事件冻结前可借用安装时取得的完整独占数组，节点公开读取必须复制；非数组内存仍保留正确回退。</summary>
    private static UaVariant BinaryValue(ReadOnlyMemory<byte> value, bool copy)
    {
        var bytes = !copy && MemoryMarshal.TryGetArray(value, out var segment) && segment.Array is { } owned
            && segment.Offset == 0 && segment.Count == owned.Length ? owned : value.ToArray();
        return new UaVariant(UaBuiltInType.ByteString, bytes);
    }

    /// <summary>在固定快照前采纳真实边沿，分支数组不在报告时扩容，共享状态仅记录其首次真实改变。</summary>
    private void ObserveStateMetadata(UaConditionBranch branch)
    {
        var now = Now;
        var changed = false;
        foreach (var pair in _statePaths)
        {
            var state = StateIdentity(pair.Key, branch);
            var shared = pair.Key is "EnabledState" or "SuppressedState" or "OutOfServiceState" or "SilenceState" or "DialogState";
            ref var metadata = ref (shared ? ref _sharedStates[pair.Value] : ref branch.StateValues[pair.Value]);
            changed |= metadata.Observe(state, now);
        }
        if (branch.EffectiveTime == default || changed && _enabled || branch.EffectiveTime < _enabledTime)
        {
            branch.EffectiveTime = now;
            branch.EffectiveText = new UaLocalizedText(!_enabled ? "Disabled" : branch.Active ? "Active" : branch.Latched ? "Latched"
                : !branch.Acked ? "Unacknowledged" : !branch.Confirmed ? "Unconfirmed" : _dialogActive ? "Dialog active" : "Enabled");
        }
        _shelvingMachine.Observe(UaNodeIds.ShelvedStateMachineType, _shelvingState, now);
        branch.LimitMachine.Observe(UaNodeIds.ExclusiveLimitStateMachineType, branch.Limits.HighHigh ? UaNodeIds.ExclusiveLimitStateMachineTypeHighHigh
            : branch.Limits.High ? UaNodeIds.ExclusiveLimitStateMachineTypeHigh : branch.Limits.LowLow ? UaNodeIds.ExclusiveLimitStateMachineTypeLowLow
            : branch.Limits.Low ? UaNodeIds.ExclusiveLimitStateMachineTypeLow : default, now);
    }

    /// <summary>两态Id直接读取其实际所有者，不从最后报告的正文反推新状态。</summary>
    private bool StateIdentity(string path, UaConditionBranch branch) => path switch
    {
        "EnabledState" => _enabled,
        "AckedState" => branch.Acked,
        "ConfirmedState" => branch.Confirmed,
        "ActiveState" => branch.Active,
        "LatchedState" => branch.Latched,
        "SuppressedState" => _suppressed,
        "OutOfServiceState" => _outOfService,
        "SilenceState" => _silenced,
        "DialogState" => _dialogActive,
        "HighHighState" => branch.Limits.HighHigh,
        "HighState" => branch.Limits.High,
        "LowState" => branch.Limits.Low,
        "LowLowState" => branch.Limits.LowLow,
        _ => false
    };

    /// <summary>只处理生成目录中真实两态的属性，路径切片使用跨度，事件报告不创建临时名称字符串。</summary>
    private bool TryStateMetadata(string path, UaConditionBranch branch, out UaVariant value)
    {
        value = default;
        var slash = path.IndexOf('/');
        if (slash < 0 || !_statePaths.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(path.AsSpan(0, slash), out var rootPath, out var index)) return false;
        var root = path.AsSpan(0, slash);
        var property = path.AsSpan(slash + 1);
        var shared = root is "EnabledState" or "SuppressedState" or "OutOfServiceState" or "SilenceState" or "DialogState";
        var metadata = shared ? _sharedStates[index] : branch.StateValues[index];
        if (property.SequenceEqual("Name")) value = new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(0, ((UaLocalizedText)Value(rootPath, branch).Value!).Text));
        else if (property.SequenceEqual("Number")) value = UaVariant.FromUInt32(metadata.Value ? 1u : 0u);
        else if (property.SequenceEqual("TransitionTime")) value = UaVariant.FromDateTime(metadata.TransitionTime);
        else if (property.SequenceEqual("EffectiveTransitionTime")) value = UaVariant.FromDateTime(root.SequenceEqual("EnabledState") ? branch.EffectiveTime : metadata.TransitionTime);
        else if (property.SequenceEqual("EffectiveDisplayName")) value = root.SequenceEqual("EnabledState") ? new UaVariant(UaBuiltInType.LocalizedText, branch.EffectiveText)
            : Value(rootPath, branch);
        else if (property.SequenceEqual("TrueState") || property.SequenceEqual("FalseState"))
        {
            var labels = root switch
            {
                "EnabledState" => ("Enabled", "Disabled"),
                "AckedState" => ("Acknowledged", "Unacknowledged"),
                "ConfirmedState" => ("Confirmed", "Unconfirmed"),
                "ActiveState" or "DialogState" => ("Active", "Inactive"),
                "SuppressedState" => ("Suppressed", "Unsuppressed"),
                "OutOfServiceState" => ("Out of service", "In service"),
                "SilenceState" => ("Silenced", "Unsilenced"),
                "LatchedState" => ("Latched", "Unlatched"),
                "HighHighState" => ("HighHigh active", "HighHigh inactive"),
                "HighState" => ("High active", "High inactive"),
                "LowState" => ("Low active", "Low inactive"),
                "LowLowState" => ("LowLow active", "LowLow inactive"),
                _ => (string.Empty, string.Empty)
            };
            value = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(property.SequenceEqual("TrueState") ? labels.Item1 : labels.Item2));
        }
        else return false;
        return true;
    }

    /// <summary>无活动有限状态和尚无最近转换返回标准BadStateNotActive，原始值仍可被事件投影安全读取。</summary>
    private uint FieldStatus(string path, UaConditionBranch branch)
    {
        if (path.StartsWith("ShelvingState/", StringComparison.Ordinal) && path != "ShelvingState/UnshelveTime")
            return _shelvingMachine.IsAvailable(path.AsSpan("ShelvingState/".Length)) ? UaStatusCodes.Good : UaStatusCodes.BadStateNotActive;
        if (path.StartsWith("LimitState/", StringComparison.Ordinal))
            return branch.LimitMachine.IsAvailable(path.AsSpan("LimitState/".Length)) ? UaStatusCodes.Good : UaStatusCodes.BadStateNotActive;
        return UaStatusCodes.Good;
    }

    /// <summary>公开快照独占事件身份，不将内部不可变事件中的数组作为可改写内存暴露。</summary>
    private UaConditionSnapshot Snapshot(UaConditionBranch branch)
    {
        var value = branch.LastEvent!;
        var id = (byte[])value.Read(UaEvent.FieldKey(new[] { new UaQualifiedName(0, "EventId") }, UaAttributeIds.Value)).Value!;
        return new(id.AsSpan().ToArray(), branch.Id, _enabled, branch.Active, branch.Acked, branch.Confirmed, Retain(branch),
            _suppressed, _outOfService, branch.Latched, _shelvingState, branch.Comment, branch.Severity, branch.Quality, value);
    }

    /// <summary>注释与用户身份只写入目标代次，旧分支确认不污染当前条件。</summary>
    private void Comment(UaConditionBranch branch, UaLocalizedText text, UaAuthenticatedUser? user)
    {
        branch.Comment = text;
        branch.CommentTime = Now;
        branch.ClientUserId = user?.Subject;
    }

    /// <summary>完成的历史分支同时释放正文及全部别名，防止事件索引在分支退休后继续增长。</summary>
    private void RemoveBranch(UaConditionBranch branch)
    {
        ForgetEvents(branch);
        _branches.Remove(branch);
        _manager.ReleaseBranches(1, _options.MaximumEventIdsPerBranch);
    }

    /// <summary>目录仅在成功移除本实例时调用一次，归还当前和全部历史分支的预留预算。</summary>
    internal void ReleaseBudget() => _manager.ReleaseBranches(_branches.Count + 1, _options.MaximumEventIdsPerBranch);

    /// <summary>淘汰与退休均使用保存的准确键，不扫描整个条件身份目录。</summary>
    private void ForgetEvents(UaConditionBranch branch)
    {
        foreach (var key in branch.EventIds) _events.Remove(key);
        branch.EventIds.Clear();
    }

    /// <summary>注释尾参数必须先校验，不能在失败后留下已搁置或已抑制的部分副作用。</summary>
    private static void ValidateOptionalComment(ReadOnlySpan<UaVariant> inputs)
    {
        if (!inputs.IsEmpty && inputs[^1].Type == UaBuiltInType.LocalizedText) ValidateText((UaLocalizedText)inputs[^1].Value!);
    }

    /// <summary>本地化文本预算同时约束正文和语言标记，不让远端注释放大所有事件快照。</summary>
    private static void ValidateText(UaLocalizedText text)
    {
        if (text.Text?.Length > MaximumTextLength || text.Locale?.Length > 64) throw Failure(UaStatusCodes.BadOutOfRange);
    }

    /// <summary>严重程度只在标准闭区间内采纳，非法输入在状态改变前失败。</summary>
    private void ValidateSeverity(ushort? severity)
    {
        if (severity > UaEvent.MaximumSeverity || severity == 0 && !_options.AllowZeroSeverity) throw Failure(UaStatusCodes.BadOutOfRange);
    }

    /// <summary>对话配置允许负一表示无对应按钮，实际回应只能是存在的零基索引。</summary>
    private static bool ValidResponse(int response, int count, bool allowNone) => allowNone && response == NoResponse || (uint)response < (uint)count;

    /// <summary>双态显示文本与布尔身份分别编码，客户端无需猜测本地化显示字符串。</summary>
    private static UaVariant Text(bool value, string whenTrue, string whenFalse) => new(UaBuiltInType.LocalizedText, new UaLocalizedText(value ? whenTrue : whenFalse));

    /// <summary>状态机失败以准确协议码返回，不把未知事件或重复确认归并为泛化异常。</summary>
    private static UaException Failure(uint status) => new(status, "The condition operation is not valid for the current state.");
}
