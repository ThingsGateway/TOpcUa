using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>独立服务器的标准诊断入口；累计值随进程生命周期保留，读取时才创建独占协议快照。</summary>
public sealed class UaServerDiagnostics
{
    /// <summary>统计锁不获取会话锁、订阅锁或模型锁，后台采样可安全读取同一统计源。</summary>
    private readonly object _gate = new();
    /// <summary>动态节点的安装、退场和启禁串行化；统计快照不获取此锁，也不在此锁内访问逻辑会话锁。</summary>
    private readonly object _transitionGate = new();
    /// <summary>仅保留存活逻辑会话的诊断状态，数组读取不获取动态模型事务锁。</summary>
    private readonly ConcurrentDictionary<UaNodeId, UaSessionDiagnostics> _sessions = new();
    /// <summary>
    /// 每个动态订阅保留原节点实例与会话数组父节点，更新与清理不能误删宿主替换的同编号对象。
    /// </summary>
    private readonly Dictionary<UaSubscriptionState, (UaNode? Parent, List<UaNode> Nodes)> _subscriptionNodes = new();
    /// <summary>
    /// 最近一次成功提交的订阅拓扑版本，未变化的服务与调度不获取模型锁。
    /// </summary>
    private long _subscriptionVersion = -1;
    /// <summary>汇总读取只访问所属服务器，不能把多个实例的会话和订阅混在一起。</summary>
    private readonly UaServer _server;
    /// <summary>在线启禁只控制详细采集和可读性，全服务器生命周期累计值不清零。</summary>
    private bool _enabled = true;
    /// <summary>当前数量与累计数量在同一短锁内提交，重复退役不能减少两次。</summary>
    private uint _currentSessions, _cumulatedSessions, _rejectedSessions, _securityRejectedSessions;
    /// <summary>关闭原因与请求拒绝累计值使用标准UInt32计数，达到上限后饱和。</summary>
    private uint _timeouts, _aborts, _rejectedRequests, _securityRejectedRequests;

    /// <summary>在服务器构造时安装标准对象，不创建计时器、隐藏订阅或后台扫描。</summary>
    internal UaServerDiagnostics(UaServer server)
    {
        _server = server;
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        nodes.Add(new UaNode(UaNodeIds.ServerDiagnosticsType, NodeClass.ObjectType, new(0, "ServerDiagnosticsType"), new("ServerDiagnosticsType")));
        references.Add(new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.ServerDiagnosticsType));
        UaServerCapabilitiesModel.AddObject(nodes, references, UaNodeIds.ServerDiagnostics, "ServerDiagnostics", UaNodeIds.ServerDiagnosticsType, UaNodeIds.Server);
        nodes.Add(new UaNode(UaNodeIds.ServerDiagnosticsSummary, NodeClass.Variable, new(0, "ServerDiagnosticsSummary"), new("ServerDiagnosticsSummary"),
            new(UaDataTypeIds.ServerDiagnosticsSummaryDataType), typeDefinition: UaNodeIds.ServerDiagnosticsSummaryType,
            options: new UaNodeOptions { ValueReader = ReadSummary }));
        references.Add(new(UaNodeIds.ServerDiagnostics, UaNodeIds.HasComponent, UaNodeIds.ServerDiagnosticsSummary));
        foreach (var field in UaConditionDeclarations.Fields)
        {
            if (field.Owner == UaNodeIds.ServerDiagnosticsSummaryType)
            {
                var id = SummaryFieldId(field.Id); var name = field.Name;
                nodes.Add(new UaNode(id, NodeClass.Variable, new(0, name), new(name), UaNodeIds.UInt32,
                    typeDefinition: UaNodeIds.BaseDataVariableType, options: new UaNodeOptions { ValueReader = () => ReadSummaryField(name) }));
                references.Add(new(UaNodeIds.ServerDiagnosticsSummary, UaNodeIds.HasComponent, id));
            }
        }
        nodes.Add(new UaNode(UaNodeIds.ServerDiagnosticsEnabledFlag, NodeClass.Variable, new(0, "EnabledFlag"), new("EnabledFlag"), UaNodeIds.Boolean,
            new UaDataValue(UaVariant.FromBoolean(true)), writable: true, typeDefinition: UaNodeIds.PropertyType,
            options: new UaNodeOptions
            {
                ValueReader = () => new UaDataValue(UaVariant.FromBoolean(Enabled)),
                ValueWriter = value => { Enabled = value.GetBoolean(); return UaStatusCodes.Good; },
                RolePermissions = new[] {
                    new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = PermissionType.Browse | PermissionType.Read },
                    new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAuthenticatedUser, Permissions = PermissionType.Browse | PermissionType.Read },
                    new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleSecurityAdmin, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Write },
                    new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleConfigureAdmin, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Write } }
            }));
        references.Add(new(UaNodeIds.ServerDiagnostics, UaNodeIds.HasProperty, UaNodeIds.ServerDiagnosticsEnabledFlag));
        foreach (var type in new (UaNodeId Id, string Name)[] { (UaNodeIds.SessionsDiagnosticsSummaryType, "SessionsDiagnosticsSummaryType"),
            (UaNodeIds.SessionDiagnosticsObjectType, "SessionDiagnosticsObjectType") })
        {
            nodes.Add(new UaNode(type.Id, NodeClass.ObjectType, new(0, type.Name), new(type.Name)));
            references.Add(new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, type.Id));
        }
        foreach (var type in new (UaNodeId Id, string Name, UaNodeId DataType)[] {
            (UaNodeIds.SessionDiagnosticsArrayType, "SessionDiagnosticsArrayType", UaNodeIds.SessionDiagnosticsDataType),
            (UaNodeIds.SessionSecurityDiagnosticsArrayType, "SessionSecurityDiagnosticsArrayType", UaNodeIds.SessionSecurityDiagnosticsDataType) })
        {
            nodes.Add(new UaNode(type.Id, NodeClass.VariableType, new(0, type.Name), new(type.Name), type.DataType, valueRank: UaValueRanks.OneDimension));
            references.Add(new(UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype, type.Id));
        }
        UaServerCapabilitiesModel.AddObject(nodes, references, UaNodeIds.SessionsDiagnosticsSummary, "SessionsDiagnosticsSummary", UaNodeIds.SessionsDiagnosticsSummaryType, UaNodeIds.ServerDiagnostics);
        AddArray(nodes, references, false); AddArray(nodes, references, true);
        foreach (var type in new (UaNodeId Id, string Name, UaNodeId DataType)[] {
            (UaNodeIds.SubscriptionDiagnosticsArrayType, "SubscriptionDiagnosticsArrayType", UaNodeIds.SubscriptionDiagnosticsDataType),
            (UaNodeIds.SamplingIntervalDiagnosticsArrayType, "SamplingIntervalDiagnosticsArrayType", UaNodeIds.SamplingIntervalDiagnosticsDataType) })
        {
            nodes.Add(new UaNode(type.Id, NodeClass.VariableType, new(0, type.Name), new(type.Name), type.DataType, valueRank: UaValueRanks.OneDimension));
            references.Add(new(UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype, type.Id));
        }
        AddSubscriptionArray(nodes, references, UaNodeIds.SubscriptionDiagnosticsArray, UaNodeIds.ServerDiagnostics);
        nodes.Add(new UaNode(UaNodeIds.SamplingIntervalDiagnosticsArray, NodeClass.Variable, new(0, "SamplingIntervalDiagnosticsArray"), new("SamplingIntervalDiagnosticsArray"),
            UaNodeIds.SamplingIntervalDiagnosticsDataType, valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.SamplingIntervalDiagnosticsArrayType,
            options: new UaNodeOptions { ValueReader = ReadSamplingIntervals }));
        references.Add(new(UaNodeIds.ServerDiagnostics, UaNodeIds.HasComponent, UaNodeIds.SamplingIntervalDiagnosticsArray));
        foreach (var node in nodes) server.AddressSpace.AddNode(node);
        foreach (var reference in references) server.AddressSpace.AddReference(reference.Source, reference.ReferenceType, reference.Target);
    }

    /// <summary>宿主可信入口控制诊断采集，线上修改还必须通过EnabledFlag的角色和写入类型校验。</summary>
    public bool Enabled
    {
        get => Volatile.Read(ref _enabled);
        set
        {
            lock (_transitionGate)
            {
                lock (_gate)
                {
                    if (_enabled == value) return;
                    Volatile.Write(ref _enabled, false);
                }
                if (!value)
                {
                    var nodes = new List<UaNode>();
                    foreach (var entry in _sessions.Values) nodes.AddRange(entry.Nodes);
                    foreach (var entry in _subscriptionNodes.Values) nodes.AddRange(entry.Nodes);
                    _server.AddressSpace.RemoveOwnedNodes(nodes);
                    foreach (var entry in _sessions.Values) entry.Nodes.Clear();
                    _subscriptionNodes.Clear();
                    Volatile.Write(ref _subscriptionVersion, -1);
                    return;
                }
                var restored = new List<(UaSessionDiagnostics Session, int Start, int Count)>();
                var added = new List<UaNode>(); var references = new List<UaModelReference>();
                foreach (var entry in _sessions.Values)
                {
                    var start = added.Count; PrepareSession(entry, added, references);
                    restored.Add((entry, start, added.Count - start));
                }
                var subscriptions = new Dictionary<UaSubscriptionState, (UaNode? Parent, List<UaNode> Nodes)>();
                var topology = _server.ExistingSubscriptions?.CaptureDiagnosticTopology();
                if (topology.HasValue)
                    foreach (var entry in topology.Value.Items)
                    {
                        var parent = FindSessionArray(entry.Owner, added);
                        var nodes = PrepareSubscription(_server.ExistingSubscriptions!, entry.State, parent, references);
                        added.AddRange(nodes);
                        subscriptions.Add(entry.State, (parent, nodes));
                    }
                _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(added, addedReferences: references));
                foreach (var entry in restored) entry.Session.Nodes.AddRange(added.GetRange(entry.Start, entry.Count));
                foreach (var entry in subscriptions) _subscriptionNodes.Add(entry.Key, entry.Value);
                Volatile.Write(ref _subscriptionVersion, topology?.Version ?? -1);
                lock (_gate) Volatile.Write(ref _enabled, true);
            }
        }
    }

    /// <summary>返回当前汇总的独占结构；禁用时本地读取与线上Value读取均拒绝，不暴露伪零数据。</summary>
    public ServerDiagnosticsSummaryDataType Summary
    {
        get
        {
            var subscriptions = _server.CaptureSubscriptionSummary();
            var views = _server.AddressSpace.ViewCount;
            lock (_gate)
            {
                RequireEnabled();
                return new ServerDiagnosticsSummaryDataType
                {
                    ServerViewCount = views,
                    CurrentSessionCount = _currentSessions,
                    CumulatedSessionCount = _cumulatedSessions,
                    SecurityRejectedSessionCount = _securityRejectedSessions,
                    RejectedSessionCount = _rejectedSessions,
                    SessionTimeoutCount = _timeouts,
                    SessionAbortCount = _aborts,
                    CurrentSubscriptionCount = subscriptions.Current,
                    CumulatedSubscriptionCount = subscriptions.Cumulated,
                    PublishingIntervalCount = subscriptions.Intervals,
                    SecurityRejectedRequestsCount = _securityRejectedRequests,
                    RejectedRequestsCount = _rejectedRequests
                };
            }
        }
    }

    /// <summary>目录接纳成功后记录一次会话，初始化失败或被配额拒绝的候选不占当前数量。</summary>
    internal void SessionCreated()
    {
        lock (_gate) { _currentSessions = Increment(_currentSessions); _cumulatedSessions = Increment(_cumulatedSessions); }
    }

    /// <summary>目录接纳后在生命周期锁外安装，停止与启禁可并发，退役身份不能被迟到安装复活。</summary>
    internal void AddSession(UaSessionDiagnostics session)
    {
        lock (_transitionGate)
        {
            if (!_server.HasSession(session.Token)) return;
            if (!_sessions.TryAdd(session.Token, session)) return;
            try { if (Enabled) InstallSession(session); }
            catch { _sessions.TryRemove(session.Token, out _); throw; }
        }
    }

    /// <summary>移除只处理原来拥有的实例，禁用期间关闭也会从保留目录退出。</summary>
    internal void RemoveSession(UaNodeId token)
    {
        lock (_transitionGate)
            if (_sessions.TryRemove(token, out var session))
            {
                _server.AddressSpace.RemoveOwnedNodes(session.Nodes);
                session.Nodes.Clear();
            }
    }

    /// <summary>执行器在准入前关联已有诊断，计数是否采集在请求开始时固定，跨启禁完成不产生半对计数。</summary>
    internal (UaSessionDiagnostics? Session, bool Collect) BeginRequest(IUaServiceRequest request, UaServerSession? current)
    {
        var collect = Enabled;
        var session = current?.AuthenticationToken == request.RequestHeader.AuthenticationToken ? current.Diagnostics : null;
        if (session == null && request is ActivateSessionRequest)
            _sessions.TryGetValue(request.RequestHeader.AuthenticationToken, out session);
        session?.Begin(request, collect);
        return (session, collect);
    }

    /// <summary>原目录身份只退出一次；正常关闭、超时和服务器中止使用互斥原因。</summary>
    internal void SessionRetired(bool timeout, bool aborted)
    {
        lock (_gate)
        {
            if (_currentSessions != 0) _currentSessions--;
            if (timeout) _timeouts = Increment(_timeouts);
            else if (aborted) _aborts = Increment(_aborts);
        }
    }

    /// <summary>服务级结果只在执行器生成响应后记录一次，逐项操作失败不伪装为整个请求被拒绝。</summary>
    internal void RequestCompleted(IUaServiceRequest request, uint status)
    {
        if ((status & UaStatusCodeMasks.BadSeverity) == 0) return;
        var security = IsSecurityRejection(status);
        lock (_gate)
        {
            _rejectedRequests = Increment(_rejectedRequests);
            if (security) _securityRejectedRequests = Increment(_securityRejectedRequests);
            if (request is not (CreateSessionRequest or ActivateSessionRequest)) return;
            _rejectedSessions = Increment(_rejectedSessions);
            if (security) _securityRejectedSessions = Increment(_securityRejectedSessions);
        }
    }

    /// <summary>安全拒绝按具名协议状态分类，普通容量、超时与业务错误不增加安全计数。</summary>
    internal static bool IsSecurityRejection(uint status) => status is UaStatusCodes.BadSecurityChecksFailed or UaStatusCodes.BadSecurityModeInsufficient
        or UaStatusCodes.BadCertificateInvalid or UaStatusCodes.BadCertificateTimeInvalid or UaStatusCodes.BadCertificateIssuerTimeInvalid
        or UaStatusCodes.BadCertificateHostNameInvalid or UaStatusCodes.BadCertificateUriInvalid or UaStatusCodes.BadCertificateUseNotAllowed
        or UaStatusCodes.BadCertificateIssuerUseNotAllowed or UaStatusCodes.BadCertificateUntrusted or UaStatusCodes.BadCertificateRevocationUnknown
        or UaStatusCodes.BadCertificateIssuerRevocationUnknown or UaStatusCodes.BadCertificateRevoked or UaStatusCodes.BadCertificateIssuerRevoked
        or UaStatusCodes.BadUserAccessDenied or UaStatusCodes.BadIdentityTokenInvalid or UaStatusCodes.BadIdentityTokenRejected or UaStatusCodes.BadNonceInvalid;

    /// <summary>标准计数饱和而不回绕，读取不会因长时间运行突然变成零。</summary>
    internal static uint Increment(uint value) => value == uint.MaxValue ? value : value + 1;

    /// <summary>
    /// 多项通知的累计加法使用扩展精度饱和，不因批量相加而发生UInt32回绕。
    /// </summary>
    internal static uint Add(uint value, uint count) => (uint)Math.Min(uint.MaxValue, (ulong)value + count);

    /// <summary>
    /// 订阅正文只公开SessionId，认证令牌只用于内部拥有关系；已退役会话返回空身份。
    /// </summary>
    internal UaNodeId PublicSessionId(UaNodeId token) => _sessions.TryGetValue(token, out var session) ? session.SessionId : default;

    /// <summary>
    /// 原订阅锁释放后按增量变更提交节点与父引用；普通Publish只读取版本，不构造目录或节点。
    /// </summary>
    internal void SynchronizeSubscriptions()
    {
        var manager = _server.ExistingSubscriptions;
        if (!Enabled || manager == null || manager.DiagnosticVersion == Volatile.Read(ref _subscriptionVersion)) return;
        lock (_transitionGate)
        {
            if (!Enabled || manager.DiagnosticVersion == _subscriptionVersion) return;
            var topology = manager.CaptureDiagnosticTopology();
            var added = new List<UaNode>();
            var removed = new List<UaNodeId>();
            var references = new List<UaModelReference>();
            var removedReferences = new List<UaModelReference>();
            var expected = new List<UaNode>();
            var next = new Dictionary<UaSubscriptionState, (UaNode? Parent, List<UaNode> Nodes)>();
            foreach (var entry in topology.Items)
            {
                var parent = FindSessionArray(entry.Owner);
                if (_subscriptionNodes.TryGetValue(entry.State, out var current))
                {
                    if (!ReferenceEquals(parent, current.Parent))
                    {
                        if (IsCurrentNode(current.Parent))
                        {
                            removedReferences.Add(new(current.Parent!.NodeId, UaNodeIds.HasComponent, current.Nodes[0].NodeId));
                            expected.Add(current.Parent);
                        }
                        if (parent != null)
                        {
                            references.Add(new(parent.NodeId, UaNodeIds.HasComponent, current.Nodes[0].NodeId));
                            expected.Add(parent);
                        }
                        expected.Add(current.Nodes[0]);
                    }
                    next.Add(entry.State, (parent, current.Nodes));
                }
                else
                {
                    var nodes = PrepareSubscription(manager, entry.State, parent, references);
                    added.AddRange(nodes);
                    if (parent != null) expected.Add(parent);
                    next.Add(entry.State, (parent, nodes));
                }
            }
            foreach (var entry in _subscriptionNodes)
                if (!next.ContainsKey(entry.Key))
                    foreach (var node in entry.Value.Nodes)
                        if (IsCurrentNode(node)) { removed.Add(node.NodeId); expected.Add(node); }
            if (added.Count != 0 || removed.Count != 0 || references.Count != 0 || removedReferences.Count != 0)
                _server.AddressSpace.ApplyOwnedUpdate(new UaAddressSpaceUpdate(added, removed, references, removedReferences), expected);
            _subscriptionNodes.Clear();
            foreach (var entry in next) _subscriptionNodes.Add(entry.Key, entry.Value);
            Volatile.Write(ref _subscriptionVersion, topology.Version);
        }
    }

    /// <summary>
    /// 清理或移动边之前验证原节点身份，同编号的宿主替换对象不属于诊断清理范围。
    /// </summary>
    private bool IsCurrentNode(UaNode? node) => node != null && _server.AddressSpace.TryGetNode(node.NodeId, out var current) && ReferenceEquals(node, current);

    /// <summary>
    /// 恢复事务优先从尚未提交的会话候选寻找父数组，普通转移只使用诊断当前拥有的实例。
    /// </summary>
    private UaNode? FindSessionArray(UaNodeId owner, IReadOnlyList<UaNode>? prepared = null)
    {
        if (!_sessions.TryGetValue(owner, out var session)) return null;
        var id = new UaNodeId(session.NodePrefix + "/SubscriptionDiagnosticsArray", 1);
        foreach (var node in prepared ?? session.Nodes)
            if (node.NodeId == id) return node;
        return null;
    }

    /// <summary>
    /// 标准结构和所有子变量共享当前拥有者授权，字段与类型身份完全取自源生成声明。
    /// </summary>
    private List<UaNode> PrepareSubscription(UaSubscriptionManager manager, UaSubscriptionState subscription, UaNode? parent,
        List<UaModelReference> references)
    {
        const string rootName = "SubscriptionDiagnostics";
        var nodes = new List<UaNode>(UaDiagnosticProjection.SubscriptionFieldCount + 1);
        var prefix = "Diagnostics/Subscription/" + subscription.Id.ToString(CultureInfo.InvariantCulture);
        var id = new UaNodeId(prefix, 1);
        var options = new UaNodeOptions
        {
            VolatileDiagnostics = true,
            ContextAccess = (context, _) => !Enabled ? UaStatusCodes.BadNotReadable : manager.CheckDiagnosticAccess(subscription, context),
            ContextValueReader = (context, name) => ReadSubscription(manager, subscription, context, name == rootName ? null : name)
        };
        nodes.Add(new UaNode(id, NodeClass.Variable, new(0, rootName), new(rootName), UaNodeIds.SubscriptionDiagnosticsDataType,
            typeDefinition: UaNodeIds.SubscriptionDiagnosticsType, options: options));
        foreach (var field in UaConditionDeclarations.Fields)
        {
            if (field.Owner == UaNodeIds.SubscriptionDiagnosticsType)
            {
                var name = field.Name;
                var fieldId = new UaNodeId(prefix + "/" + name, 1);
                nodes.Add(new UaNode(fieldId, NodeClass.Variable, new(0, name), new(name), field.DataType, typeDefinition: field.TypeDefinition,
                    options: options));
            }
        }
        references.EnsureCapacity(references.Count + nodes.Count + (parent != null ? 1 : 0));
        references.Add(new(UaNodeIds.SubscriptionDiagnosticsArray, UaNodeIds.HasComponent, id));
        if (parent != null) references.Add(new(parent.NodeId, UaNodeIds.HasComponent, id));
        for (var index = 1; index < nodes.Count; index++)
            references.Add(new(id, UaNodeIds.HasComponent, nodes[index].NodeId));
        return nodes;
    }

    /// <summary>
    /// 读取节点不取得拓扑转换锁，在订阅原状态锁内完成拥有者复查与所需字段或完整快照。
    /// </summary>
    private UaDataValue ReadSubscription(UaSubscriptionManager manager, UaSubscriptionState subscription, UaAuthorizationContext? context, string? field)
    {
        lock (_gate) RequireEnabled();
        var value = field == null
            ? new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(manager.CaptureDiagnostic(subscription, context)))
            : manager.ReadDiagnostic(subscription, context, field);
        lock (_gate) RequireEnabled();
        return new(value);
    }

    /// <summary>
    /// 全服务器数组和会话所属数组使用同一当前目录，每次读取才为有权元素编码正文。
    /// </summary>
    private void AddSubscriptionArray(List<UaNode> nodes, List<UaModelReference> references, UaNodeId id, UaNodeId parent, UaNodeId? session = null)
    {
        nodes.Add(new UaNode(id, NodeClass.Variable, new(0, "SubscriptionDiagnosticsArray"), new("SubscriptionDiagnosticsArray"),
            UaNodeIds.SubscriptionDiagnosticsDataType, valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.SubscriptionDiagnosticsArrayType,
            options: new UaNodeOptions
            {
                VolatileDiagnostics = session.HasValue,
                ContextAccess = (context, permission) => permission == PermissionType.Read && !Enabled ? UaStatusCodes.BadNotReadable
                    : session.HasValue ? context.CheckDiagnostics(session.Value, false) : UaStatusCodes.Good,
                ContextValueReader = (context, _) => ReadSubscriptions(context, session)
            }));
        references.Add(new(parent, UaNodeIds.HasComponent, id));
    }

    /// <summary>
    /// 停采前后都检查可读性，不为读取空目录启动订阅管理器或后台任务。
    /// </summary>
    private UaDataValue ReadSubscriptions(UaAuthorizationContext? context, UaNodeId? session)
    {
        lock (_gate) RequireEnabled();
        var values = _server.ExistingSubscriptions?.CaptureDiagnosticArray(context, session) ?? Array.Empty<UaExtensionObject>();
        lock (_gate) RequireEnabled();
        return new(new UaVariant(UaBuiltInType.ExtensionObject, values, true));
    }

    /// <summary>
    /// 冻结官方基线不采集采样间隔诊断，启用时提供标准空数组，停采时准确拒绝Value读取。
    /// </summary>
    private UaDataValue ReadSamplingIntervals()
    {
        lock (_gate) RequireEnabled();
        return new(new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true));
    }

    /// <summary>结构化根变量和子变量共享源生成投影，保证字段值与Binary结构的对应关系。</summary>
    private UaDataValue ReadSummary() => new(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Summary)));
    /// <summary>子变量只读取所属统计源，跨组件数量在诊断锁外取得，最后复核采集状态。</summary>
    private UaDataValue ReadSummaryField(string name)
    {
        if (name is nameof(ServerDiagnosticsSummaryDataType.CurrentSubscriptionCount)
            or nameof(ServerDiagnosticsSummaryDataType.CumulatedSubscriptionCount) or nameof(ServerDiagnosticsSummaryDataType.PublishingIntervalCount))
        {
            var subscriptions = _server.CaptureSubscriptionSummary();
            lock (_gate)
            {
                RequireEnabled();
                return new(UaVariant.FromUInt32(name switch
                {
                    nameof(ServerDiagnosticsSummaryDataType.CurrentSubscriptionCount) => subscriptions.Current,
                    nameof(ServerDiagnosticsSummaryDataType.CumulatedSubscriptionCount) => subscriptions.Cumulated,
                    _ => subscriptions.Intervals
                }));
            }
        }
        if (name == nameof(ServerDiagnosticsSummaryDataType.ServerViewCount))
        {
            var views = _server.AddressSpace.ViewCount;
            lock (_gate)
            {
                RequireEnabled();
                return new(UaVariant.FromUInt32(views));
            }
        }
        lock (_gate)
        {
            RequireEnabled();
            return new(UaVariant.FromUInt32(name switch
            {
                nameof(ServerDiagnosticsSummaryDataType.CurrentSessionCount) => _currentSessions,
                nameof(ServerDiagnosticsSummaryDataType.CumulatedSessionCount) => _cumulatedSessions,
                nameof(ServerDiagnosticsSummaryDataType.SecurityRejectedSessionCount) => _securityRejectedSessions,
                nameof(ServerDiagnosticsSummaryDataType.RejectedSessionCount) => _rejectedSessions,
                nameof(ServerDiagnosticsSummaryDataType.SessionTimeoutCount) => _timeouts,
                nameof(ServerDiagnosticsSummaryDataType.SessionAbortCount) => _aborts,
                nameof(ServerDiagnosticsSummaryDataType.SecurityRejectedRequestsCount) => _securityRejectedRequests,
                nameof(ServerDiagnosticsSummaryDataType.RejectedRequestsCount) => _rejectedRequests,
                _ => throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "Unknown diagnostic field.")
            }));
        }
    }
    /// <summary>禁用的静态诊断变量保留其标准身份，但不继续提供采集值。</summary>
    private void RequireEnabled()
    {
        if (!_enabled) throw new UaException(UaStatusCodes.BadNotReadable, "Server diagnostics collection is disabled.");
    }

    /// <summary>静态数组的诊断身份不随采集启禁变化，安全数组所有Value入口都要求加密。</summary>
    private void AddArray(List<UaNode> nodes, List<UaModelReference> references, bool security)
    {
        var id = security ? UaNodeIds.SessionSecurityDiagnosticsArray : UaNodeIds.SessionDiagnosticsArray;
        var name = security ? "SessionSecurityDiagnosticsArray" : "SessionDiagnosticsArray";
        nodes.Add(new UaNode(id, NodeClass.Variable, new(0, name), new(name),
            security ? UaNodeIds.SessionSecurityDiagnosticsDataType : UaNodeIds.SessionDiagnosticsDataType,
            valueRank: UaValueRanks.OneDimension, typeDefinition: security ? UaNodeIds.SessionSecurityDiagnosticsArrayType : UaNodeIds.SessionDiagnosticsArrayType,
            options: new UaNodeOptions
            {
                ContextValueReader = (context, _) => ReadSessions(context, security),
                ContextAccess = (context, permission) => permission == PermissionType.Read && !Enabled ? UaStatusCodes.BadNotReadable : UaStatusCodes.Good,
                AccessRestrictions = security ? AccessRestrictionType.EncryptionRequired : null
            }));
        references.Add(new(UaNodeIds.SessionsDiagnosticsSummary, UaNodeIds.HasComponent, id));
    }

    /// <summary>先筛选拥有会话再编码，每个响应只取得其有权看到的正文，不把他人安全信息放进被隐藏的元素。</summary>
    private UaDataValue ReadSessions(UaAuthorizationContext? context, bool security)
    {
        lock (_gate) RequireEnabled();
        var values = new List<UaExtensionObject>();
        foreach (var session in _sessions.Values)
        {
            if (context != null && context.CheckDiagnostics(session.Token, security) != UaStatusCodes.Good) continue;
            values.Add(UaMessageEncoding.EncodeExtension(security ? session.CaptureSecurity() : session.Capture()));
        }
        lock (_gate) RequireEnabled();
        return new(new UaVariant(UaBuiltInType.ExtensionObject, values.ToArray(), true));
    }

    /// <summary>所有字段准备完毕后一次发布；会话根使用公开SessionId，子身份不包含认证令牌。</summary>
    private void InstallSession(UaSessionDiagnostics session)
    {
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        PrepareSession(session, nodes, references);
        _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        session.Nodes.AddRange(nodes);
    }

    /// <summary>恢复多会话时先合并完整候选，再由一个模型事务统一准入，冲突不得发布任何部分目录。</summary>
    private void PrepareSession(UaSessionDiagnostics session, List<UaNode> nodes, List<UaModelReference> references)
    {
        var root = new UaNode(session.SessionId, NodeClass.Object, new(1, session.SessionId.ToString()), new("SessionDiagnostics"),
            typeDefinition: UaNodeIds.SessionDiagnosticsObjectType, options: new UaNodeOptions
            {
                VolatileDiagnostics = true,
                ContextAccess = (context, _) => !Enabled ? UaStatusCodes.BadNotReadable : context.CheckDiagnostics(session.Token, false)
            });
        nodes.Add(root); references.Add(new(UaNodeIds.SessionsDiagnosticsSummary, UaNodeIds.HasComponent, root.NodeId));
        AddSubscriptionArray(nodes, references, new UaNodeId(session.NodePrefix + "/SubscriptionDiagnosticsArray", 1), root.NodeId, session.Token);
        foreach (var security in new[] { false, true })
        {
            var name = security ? "SessionSecurityDiagnostics" : "SessionDiagnostics";
            var id = new UaNodeId(session.NodePrefix + "/" + name, 1);
            var type = security ? UaNodeIds.SessionSecurityDiagnosticsType : UaNodeIds.SessionDiagnosticsVariableType;
            var metadata = new UaNodeOptions
            {
                VolatileDiagnostics = true,
                ContextAccess = (context, _) => !Enabled ? UaStatusCodes.BadNotReadable : context.CheckDiagnostics(session.Token, security),
                AccessRestrictions = security ? AccessRestrictionType.EncryptionRequired : null,
                ValueReader = () => ReadSessionValue(session, security, null)
            };
            nodes.Add(new UaNode(id, NodeClass.Variable, new(0, name), new(name),
                security ? UaNodeIds.SessionSecurityDiagnosticsDataType : UaNodeIds.SessionDiagnosticsDataType, typeDefinition: type, options: metadata));
            references.Add(new(root.NodeId, UaNodeIds.HasComponent, id));
            foreach (var field in UaConditionDeclarations.Fields)
            {
                if (field.Owner == type)
                {
                    var fieldName = field.Name; var fieldId = new UaNodeId(session.NodePrefix + "/" + name + "/" + fieldName, 1);
                    nodes.Add(new UaNode(fieldId, NodeClass.Variable, new(0, fieldName), new(fieldName), field.DataType,
                        typeDefinition: field.TypeDefinition, valueRank: field.Rank, options: metadata with { ValueReader = () => ReadSessionValue(session, security, fieldName) }));
                    references.Add(new(id, UaNodeIds.HasComponent, fieldId));
                }
            }
        }
    }

    /// <summary>完整结构捕获独占快照，子变量仅读取所需字段；两条路径均复核在途禁用转换。</summary>
    private UaDataValue ReadSessionValue(UaSessionDiagnostics session, bool security, string? field)
    {
        lock (_gate) RequireEnabled();
        var value = field == null
            ? new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(security ? session.CaptureSecurity() : session.Capture()))
            : security ? session.ReadSecurity(field) : session.Read(field);
        lock (_gate) RequireEnabled();
        return new(value);
    }

    /// <summary>实例与类型声明具有各自标准编号，禁止按偏移推算不连续的namespace0身份。</summary>
    private static UaNodeId SummaryFieldId(UaNodeId id)
    {
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeServerViewCount) return UaNodeIds.ServerDiagnosticsSummaryServerViewCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeCurrentSessionCount) return UaNodeIds.ServerDiagnosticsSummaryCurrentSessionCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeCumulatedSessionCount) return UaNodeIds.ServerDiagnosticsSummaryCumulatedSessionCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeSecurityRejectedSessionCount) return UaNodeIds.ServerDiagnosticsSummarySecurityRejectedSessionCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeRejectedSessionCount) return UaNodeIds.ServerDiagnosticsSummaryRejectedSessionCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeSessionTimeoutCount) return UaNodeIds.ServerDiagnosticsSummarySessionTimeoutCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeSessionAbortCount) return UaNodeIds.ServerDiagnosticsSummarySessionAbortCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeCurrentSubscriptionCount) return UaNodeIds.ServerDiagnosticsSummaryCurrentSubscriptionCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeCumulatedSubscriptionCount) return UaNodeIds.ServerDiagnosticsSummaryCumulatedSubscriptionCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypePublishingIntervalCount) return UaNodeIds.ServerDiagnosticsSummaryPublishingIntervalCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeSecurityRejectedRequestsCount) return UaNodeIds.ServerDiagnosticsSummarySecurityRejectedRequestsCount;
        if (id == UaNodeIds.ServerDiagnosticsSummaryTypeRejectedRequestsCount) return UaNodeIds.ServerDiagnosticsSummaryRejectedRequestsCount;
        throw new InvalidOperationException("A server diagnostic summary field has no instance identity.");
    }
}
