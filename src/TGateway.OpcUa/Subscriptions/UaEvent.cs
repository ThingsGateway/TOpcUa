using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// 独立事件快照，字段按完整限定路径和属性区分，调用方后续修改数组不会改变排队或历史事件。
/// </summary>
public sealed class UaEvent
{
    /// <summary>
    /// 标准事件严重程度的有效下界和上界，业务验证与溢出事件共用同一合同。
    /// </summary>
    public const ushort MinimumSeverity = 1, MaximumSeverity = 1000;
    /// <summary>
    /// 随机事件身份的字节数，不使用时间戳代替唯一身份。
    /// </summary>
    private const int EventIdSize = 16;
    /// <summary>
    /// 每个事件固定保存的标准字段数，与检查点的最小字段数量共用。
    /// </summary>
    private const int StandardFieldCount = 8;
    /// <summary>
    /// 每个事件允许的业务字段数，防止单次报告构造无界字段目录。
    /// </summary>
    internal const int MaximumFields = 256;
    /// <summary>标准字段的限定路径固定，构造、检查点和条件跟踪共用这些不可变键。</summary>
    private static readonly string EventIdKey = FieldKey(new[] { new UaQualifiedName(0, "EventId") }, UaAttributeIds.Value),
        EventTypeKey = FieldKey(new[] { new UaQualifiedName(0, "EventType") }, UaAttributeIds.Value),
        SourceNodeKey = FieldKey(new[] { new UaQualifiedName(0, "SourceNode") }, UaAttributeIds.Value),
        SourceNameKey = FieldKey(new[] { new UaQualifiedName(0, "SourceName") }, UaAttributeIds.Value),
        TimeKey = FieldKey(new[] { new UaQualifiedName(0, "Time") }, UaAttributeIds.Value),
        ReceiveTimeKey = FieldKey(new[] { new UaQualifiedName(0, "ReceiveTime") }, UaAttributeIds.Value),
        MessageKey = FieldKey(new[] { new UaQualifiedName(0, "Message") }, UaAttributeIds.Value),
        SeverityKey = FieldKey(new[] { new UaQualifiedName(0, "Severity") }, UaAttributeIds.Value),
        BranchKey = FieldKey(new[] { new UaQualifiedName(0, "BranchId") }, UaAttributeIds.Value),
        RetainKey = FieldKey(new[] { new UaQualifiedName(0, "Retain") }, UaAttributeIds.Value);
    /// <summary>
    /// 只在构造时写入的独占字段，不向外暴露可变值。
    /// </summary>
    private readonly Dictionary<string, UaVariant> _fields;

    /// <summary>
    /// 实际事件类型必须属于服务器的 BaseEventType 层级。
    /// </summary>
    public UaNodeId EventType { get; }
    /// <summary>
    /// 事件路由从来源节点沿反向 HasEventSource/HasNotifier 传播。
    /// </summary>
    public UaNodeId SourceNode { get; }
    /// <summary>
    /// 条件等有地址空间身份的事件实例；普通瞬态事件可为空。
    /// </summary>
    public UaNodeId InstanceId { get; }

    /// <summary>条件事件绑定原实例及删除完成资格，不让替代节点继承旧正文的授权。</summary>
    internal UaNotificationAccess? InstanceAccess { get; }

    /// <summary>
    /// 固定标准字段与额外字段。严重程度通常为 1 到 1000，显式启用 allowZeroSeverity 时也接受 0。
    /// </summary>
    public UaEvent(UaNodeId eventType, UaNodeId sourceNode, string sourceName, DateTime time,
        UaLocalizedText message, ushort severity, ReadOnlySpan<UaEventField> fields = default,
        UaNodeId instanceId = default, DateTime? receiveTime = null, ReadOnlySpan<byte> eventId = default, bool allowZeroSeverity = false)
        : this(eventType, sourceNode, sourceName, time, message, severity, fields, instanceId, receiveTime, eventId, allowZeroSeverity, default)
    {
    }

    /// <summary>固定布局的键在类型初始化时按标准路径生成；值与动态扩展字段在本次构造时一并独占。</summary>
    private UaEvent(UaNodeId eventType, UaNodeId sourceNode, string sourceName, DateTime time,
        UaLocalizedText message, ushort severity, ReadOnlySpan<UaEventField> fields, UaNodeId instanceId,
        DateTime? receiveTime, ReadOnlySpan<byte> eventId, bool allowZeroSeverity, ReadOnlySpan<KeyValuePair<string, UaVariant>> fixedFields)
    {
        if (eventType.IsNull || sourceNode.IsNull)
            throw new ArgumentException("Events require a type and a source node.");
        ArgumentNullException.ThrowIfNull(sourceName);
        if (severity > MaximumSeverity || severity == 0 && !allowZeroSeverity)
            throw new ArgumentOutOfRangeException(nameof(severity), "Invalid event severity.");
        if (fixedFields.Length > MaximumFields - fields.Length)
            throw new ArgumentOutOfRangeException(nameof(fields), "The event field count limit was exceeded.");
        _fields = new(StandardFieldCount + fixedFields.Length + fields.Length, StringComparer.Ordinal);
        EventType = eventType;
        SourceNode = sourceNode;
        InstanceId = instanceId;
        _fields.Add(EventIdKey, new UaVariant(UaBuiltInType.ByteString, eventId.IsEmpty ? RandomNumberGenerator.GetBytes(EventIdSize) : eventId.ToArray()));
        _fields.Add(EventTypeKey, new UaVariant(UaBuiltInType.NodeId, eventType));
        _fields.Add(SourceNodeKey, new UaVariant(UaBuiltInType.NodeId, sourceNode));
        _fields.Add(SourceNameKey, new UaVariant(UaBuiltInType.String, sourceName));
        _fields.Add(TimeKey, UaVariant.FromDateTime(time));
        _fields.Add(ReceiveTimeKey, UaVariant.FromDateTime(receiveTime ?? time));
        _fields.Add(MessageKey, new UaVariant(UaBuiltInType.LocalizedText, message));
        _fields.Add(SeverityKey, UaVariant.FromUInt16(severity));
        foreach (var field in fixedFields)
            _fields.Add(field.Key, UaValueOperations.Clone(field.Value));
        foreach (var field in fields)
        {
            if (field.BrowsePath == null || field.BrowsePath.Length == 0)
                throw new ArgumentException("An event field requires a nonempty qualified path.", nameof(fields));
            var key = FieldKey(field.BrowsePath, field.AttributeId);
            if (!_fields.TryAdd(key, UaValueOperations.Clone(field.Value)))
                throw new ArgumentException("An event field is duplicated or replaces a standard field.", nameof(fields));
        }
    }

    /// <summary>标准对象目录创建带原实例授权的事件，外部瞬态事件不能自行豁免节点删除。</summary>
    internal UaEvent(UaNode condition, UaNodeId eventType, UaNodeId source, string name, DateTime time, UaLocalizedText message, ushort severity,
        ReadOnlySpan<UaEventField> fields, bool completedRemoval, DateTime? receiveTime = null, bool allowZeroSeverity = false,
        ReadOnlySpan<KeyValuePair<string, UaVariant>> fixedFields = default)
        : this(eventType, source, name, time, message, severity, fields, condition.NodeId, receiveTime, default, allowZeroSeverity, fixedFields)
    {
        InstanceAccess = new UaNotificationAccess(condition, Protocol.PermissionType.ReceiveEvents, CompletedRemoval: completedRemoval);
    }

    /// <summary>配置输入安静刷新时保留事件身份、时刻和原授权，独立替换元数据；已排队的旧快照不受影响。</summary>
    internal UaEvent WithConfigurationFields(ReadOnlySpan<UaEventField> fields)
    {
        var result = new UaEvent(EventType, SourceNode, InstanceId, InstanceAccess);
        result._fields.EnsureCapacity(_fields.Count);
        foreach (var pair in _fields) result._fields.Add(pair.Key, pair.Value);
        foreach (var field in fields)
        {
            var key = FieldKey(field.BrowsePath, field.AttributeId);
            if (!result._fields.ContainsKey(key)) throw new ArgumentException("The configuration event field does not exist.", nameof(fields));
            result._fields[key] = UaValueOperations.Clone(field.Value);
        }
        return result;
    }

    /// <summary>入队及发送前共用原实例检查；普通宿主事件仍按当前模型验证其显式实例身份。</summary>
    internal uint CheckInstance(UaAuthorizationContext? authorization, UaAddressSpace space)
    {
        if (InstanceAccess is { } access) return access.Check(authorization);
        if (InstanceId.IsNull) return UaStatusCodes.Good;
        return space.TryGetNode(InstanceId, out var node)
            ? new UaNotificationAccess(node!, Protocol.PermissionType.ReceiveEvents).Check(authorization) : UaStatusCodes.BadNodeIdUnknown;
    }

    /// <summary>来源就是已完成删除的原事件实例时沿用同一权限对象，仍执行动态角色及凭据复核。</summary>
    internal uint CheckSource(UaAuthorizationContext? authorization, UaAddressSpace space)
        => CaptureSource(space) is { } access ? access.Check(authorization) : UaStatusCodes.BadNodeIdUnknown;

    /// <summary>原实例权限只能豁免它自身的完成删除，不允许事件借此豁免无关来源或同身份替代节点。</summary>
    internal UaNotificationAccess? CaptureSource(UaAddressSpace space)
    {
        if (InstanceAccess is { CompletedRemoval: true } completed && completed.Node.NodeId == SourceNode) return completed;
        return space.TryGetNode(SourceNode, out var source) ? new UaNotificationAccess(source!, Protocol.PermissionType.ReceiveEvents) : null;
    }

    /// <summary>
    /// 长度前缀保留名称中的分隔符，属性和 namespace 均参与身份；仅在计划或事件构造时分配。
    /// </summary>
    internal static string FieldKey(ReadOnlySpan<UaQualifiedName> path, uint attribute)
    {
        if (path.Length == 1)
        {
            var name = path[0];
            if (string.IsNullOrEmpty(name.Name))
                throw new ArgumentException("Qualified event field names cannot be empty.", nameof(path));
            return string.Create(CultureInfo.InvariantCulture, $"{attribute}/{(int)name.NamespaceIndex}:{name.Name.Length}:{name.Name}");
        }
        foreach (var name in path)
            if (string.IsNullOrEmpty(name.Name))
                throw new ArgumentException("Qualified event field names cannot be empty.", nameof(path));
        var text = new DefaultInterpolatedStringHandler(0, 0, CultureInfo.InvariantCulture, stackalloc char[128]);
        try
        {
            text.AppendFormatted(attribute);
            foreach (var name in path)
            {
                text.AppendLiteral("/");
                text.AppendFormatted((int)name.NamespaceIndex);
                text.AppendLiteral(":");
                text.AppendFormatted(name.Name!.Length);
                text.AppendLiteral(":");
                text.AppendFormatted(name.Name);
            }
            return text.ToString();
        }
        finally
        {
            text.Clear();
        }
    }

    /// <summary>
    /// 内部过滤器只借用不可变快照；放入监控队列前另行复制选择结果。
    /// </summary>
    internal UaVariant Read(string key)
    {
        return _fields.TryGetValue(key, out var value) ? value : default;
    }

    /// <summary>仅目录实际安装且显式启用的条件能进入过滤范围，普通瞬态事件的自报InstanceId不能启用此策略。</summary>
    internal bool TryGetConditionScope(out UaConditionScopeKey key)
    {
        if (InstanceAccess is { Node.ConditionFilteredRetain: true } access && Read(BranchKey) is { Type: UaBuiltInType.NodeId, IsArray: false, Value: UaNodeId branch })
        {
            key = new UaConditionScopeKey(access.Node, branch);
            return true;
        }
        key = default;
        return false;
    }

    /// <summary>退出通知保留原EventId及原授权，只复制字段目录并覆写Retain；内部不可变正文仍共享，其他客户端不受影响。</summary>
    internal UaEvent WithFilteredRetain()
    {
        var result = new UaEvent(EventType, SourceNode, InstanceId, InstanceAccess);
        result._fields.EnsureCapacity(_fields.Count);
        foreach (var field in _fields) result._fields.Add(field.Key, field.Value);
        result._fields[RetainKey] = UaVariant.FromBoolean(false);
        return result;
    }

    /// <summary>
    /// 恢复过程接管已经解码的独占字段，只用于完整校验后的事件，不生成替代EventId或接收时刻。
    /// </summary>
    private UaEvent(UaNodeId eventType, UaNodeId sourceNode, UaNodeId instanceId, UaNotificationAccess? access)
    {
        _fields = new(StringComparer.Ordinal);
        EventType = eventType;
        SourceNode = sourceNode;
        InstanceId = instanceId;
        InstanceAccess = access;
    }

    /// <summary>
    /// 接管已校验归档独占解码的完整字段目录，过滤与投影只读借用，交付结果仍由选择器独立复制。
    /// </summary>
    internal UaEvent(UaNodeId eventType, UaNodeId sourceNode, Dictionary<string, UaVariant> fields)
    {
        EventType = eventType;
        SourceNode = sourceNode;
        _fields = fields;
    }

    /// <summary>
    /// 检查点保留全部限定字段键和原始身份，不以选择结果代替完整事件，恢复后仍能按原计划投影。
    /// </summary>
    internal void WriteCheckpoint(ref UaBinaryWriter writer)
    {
        writer.WriteNodeId(EventType);
        writer.WriteNodeId(SourceNode);
        writer.WriteNodeId(InstanceId);
        writer.WriteBoolean(InstanceAccess != null);
        if (InstanceAccess is { } access) access.WriteCheckpoint(ref writer);
        writer.WriteInt32(_fields.Count);
        foreach (var field in _fields)
        {
            writer.WriteString(field.Key);
            writer.WriteVariant(field.Value);
        }
    }

    /// <summary>
    /// 验证字段数量、标准标量类型及地址空间身份，恢复构造时已接纳的严重程度，包括显式允许的零值。
    /// </summary>
    internal static UaEvent ReadCheckpoint(ref UaBinaryReader reader, UaAddressSpace space)
    {
        var type = reader.ReadNodeId();
        var source = reader.ReadNodeId();
        var instance = reader.ReadNodeId();
        if (type.IsNull || source.IsNull || !space.TryGetNode(source, out _) || !space.IsSubtypeOf(type, UaNodeIds.BaseEventType))
            throw UaSubscriptionSnapshot.Invalid();
        UaNotificationAccess? access = reader.ReadBoolean() ? UaNotificationAccess.ReadCheckpoint(ref reader, space) : null;
        if (access is { } entry && (entry.Node.NodeId != instance || entry.Permission != Protocol.PermissionType.ReceiveEvents
            || entry.Events != default)) throw UaSubscriptionSnapshot.Invalid();
        var result = new UaEvent(type, source, instance, access);
        var count = UaSubscriptionSnapshot.ReadCount(ref reader, MaximumFields + StandardFieldCount);
        if (count < StandardFieldCount) throw UaSubscriptionSnapshot.Invalid();
        result._fields.EnsureCapacity(count);
        for (var index = 0; index < count; index++)
        {
            var key = reader.ReadString();
            var value = reader.ReadVariant();
            if (string.IsNullOrEmpty(key) || !result._fields.TryAdd(key, value)) throw UaSubscriptionSnapshot.Invalid();
        }
        if (result.Standard(EventIdKey, UaBuiltInType.ByteString).Value is not byte[] { Length: > 0 }
            || result.Standard(EventTypeKey, UaBuiltInType.NodeId).Value is not UaNodeId actualType || actualType != type
            || result.Standard(SourceNodeKey, UaBuiltInType.NodeId).Value is not UaNodeId actualSource || actualSource != source
            || result.Standard(SourceNameKey, UaBuiltInType.String).Value is not string
            || result.Standard(MessageKey, UaBuiltInType.LocalizedText).Value is not UaLocalizedText
            || result.Standard(SeverityKey, UaBuiltInType.UInt16).GetUInt16() > MaximumSeverity)
            throw UaSubscriptionSnapshot.Invalid();
        _ = result.Standard(TimeKey, UaBuiltInType.DateTime).GetDateTime();
        _ = result.Standard(ReceiveTimeKey, UaBuiltInType.DateTime).GetDateTime();
        if (access is { CompletedRemoval: true } completed)
        {
            var condition = space.IsSubtypeOf(type, UaNodeIds.ConditionType) && !result.Standard(RetainKey, UaBuiltInType.Boolean).GetBoolean()
                && !result.Read(FieldKey(new[] { new UaQualifiedName(0, "EnabledState"), new UaQualifiedName(0, "Id") }, UaAttributeIds.Value)).GetBoolean();
            var program = space.IsSubtypeOf(completed.Node.TypeDefinition, UaNodeIds.ProgramStateMachineType) && source == instance
                && (space.IsSubtypeOf(type, UaNodeIds.ProgramTransitionEventType) || space.IsSubtypeOf(type, UaNodeIds.AuditProgramTransitionEventType));
            if (!condition && !program) throw UaSubscriptionSnapshot.Invalid();
        }
        return result;
    }

    /// <summary>
    /// 标准事件字段不得缺失、变为数组或借用业务命名空间同名字段冒充身份。
    /// </summary>
    private UaVariant Standard(string key, UaBuiltInType type)
    {
        var value = Read(key);
        if (value.Type != type || value.IsArray || value.Dimensions != null || value.Value == null)
            throw UaSubscriptionSnapshot.Invalid();
        return value;
    }
}

/// <summary>
/// 事件业务字段的完整路径及属性；构造 UaEvent 后不再借用路径或值数组。
/// </summary>
/// <param name="BrowsePath">包含命名空间的相对字段路径。</param>
/// <param name="Value">字段值，保留标量、数组、矩阵和空值形状。</param>
/// <param name="AttributeId">通常为 Value，也可描述事件实例的其他属性。</param>
public readonly record struct UaEventField(UaQualifiedName[] BrowsePath, UaVariant Value, uint AttributeId = UaAttributeIds.Value);
