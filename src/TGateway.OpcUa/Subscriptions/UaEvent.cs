using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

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
    /// 每个事件允许的业务字段数，防止单次报告构造无界字段目录。
    /// </summary>
    internal const int MaximumFields = 256;
    /// <summary>标准条件分支与保留字段的完整键只初始化一次，逐事件跟踪不重复分词和拼接。</summary>
    private static readonly string BranchKey = FieldKey(new[] { new UaQualifiedName(0, "BranchId") }, UaAttributeIds.Value),
        RetainKey = FieldKey(new[] { new UaQualifiedName(0, "Retain") }, UaAttributeIds.Value);
    /// <summary>
    /// 只在构造时写入的独占字段，不向外暴露可变值。
    /// </summary>
    private readonly Dictionary<string, UaVariant> _fields = new(StringComparer.Ordinal);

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
    /// 固定标准字段与额外字段，严重程度遵循标准的 1 到 1000 范围，额外字段不能覆盖标准字段。
    /// </summary>
    public UaEvent(UaNodeId eventType, UaNodeId sourceNode, string sourceName, DateTime time,
        UaLocalizedText message, ushort severity, ReadOnlySpan<UaEventField> fields = default,
        UaNodeId instanceId = default, DateTime? receiveTime = null, ReadOnlySpan<byte> eventId = default)
    {
        if (eventType.IsNull || sourceNode.IsNull)
            throw new ArgumentException("Events require a type and a source node.");
        ArgumentNullException.ThrowIfNull(sourceName);
        if (severity is < MinimumSeverity or > MaximumSeverity)
            throw new ArgumentOutOfRangeException(nameof(severity), "Invalid event severity.");
        if (fields.Length > MaximumFields)
            throw new ArgumentOutOfRangeException(nameof(fields), "The event field count limit was exceeded.");
        EventType = eventType;
        SourceNode = sourceNode;
        InstanceId = instanceId;
        Add("EventId", new UaVariant(UaBuiltInType.ByteString, eventId.IsEmpty ? RandomNumberGenerator.GetBytes(EventIdSize) : eventId.ToArray()));
        Add("EventType", new UaVariant(UaBuiltInType.NodeId, eventType));
        Add("SourceNode", new UaVariant(UaBuiltInType.NodeId, sourceNode));
        Add("SourceName", new UaVariant(UaBuiltInType.String, sourceName));
        Add("Time", UaVariant.FromDateTime(time));
        Add("ReceiveTime", UaVariant.FromDateTime(receiveTime ?? time));
        Add("Message", new UaVariant(UaBuiltInType.LocalizedText, message));
        Add("Severity", UaVariant.FromUInt16(severity));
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
        ReadOnlySpan<UaEventField> fields, bool completedRemoval)
        : this(eventType, source, name, time, message, severity, fields, condition.NodeId)
    {
        InstanceAccess = new UaNotificationAccess(condition, Protocol.PermissionType.ReceiveEvents, CompletedRemoval: completedRemoval);
    }

    /// <summary>配置输入安静刷新时保留事件身份、时刻和原授权，独立替换元数据；已排队的旧快照不受影响。</summary>
    internal UaEvent WithConfigurationFields(ReadOnlySpan<UaEventField> fields)
    {
        var result = new UaEvent(EventType, SourceNode, InstanceId, InstanceAccess);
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
    /// 标准字段与客户端限定名使用同一无歧义路径编码。
    /// </summary>
    private void Add(string name, UaVariant value)
    {
        _fields.Add(FieldKey(new[] { new UaQualifiedName(0, name) }, UaAttributeIds.Value), value);
    }

    /// <summary>
    /// 长度前缀保留名称中的分隔符，属性和 namespace 均参与身份；仅在计划或事件构造时分配。
    /// </summary>
    internal static string FieldKey(ReadOnlySpan<UaQualifiedName> path, uint attribute)
    {
        var text = new StringBuilder().Append(attribute.ToString(CultureInfo.InvariantCulture));
        foreach (var name in path)
        {
            if (string.IsNullOrEmpty(name.Name))
                throw new ArgumentException("Qualified event field names cannot be empty.", nameof(path));
            text.Append('/').Append(name.NamespaceIndex.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(name.Name.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(name.Name);
        }
        return text.ToString();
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
        foreach (var field in _fields) result._fields.Add(field.Key, field.Value);
        result._fields[RetainKey] = UaVariant.FromBoolean(false);
        return result;
    }

    /// <summary>
    /// 恢复过程接管已经解码的独占字段，只用于完整校验后的事件，不生成替代EventId或接收时刻。
    /// </summary>
    private UaEvent(UaNodeId eventType, UaNodeId sourceNode, UaNodeId instanceId, UaNotificationAccess? access)
    {
        EventType = eventType;
        SourceNode = sourceNode;
        InstanceId = instanceId;
        InstanceAccess = access;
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
    /// 字段数量、标准标量类型和地址空间身份全部验证后才交付，损坏事件不能被当成新的正常通知。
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
        const int standardFields = 8;
        var count = UaSubscriptionSnapshot.ReadCount(ref reader, MaximumFields + standardFields);
        if (count < standardFields) throw UaSubscriptionSnapshot.Invalid();
        for (var index = 0; index < count; index++)
        {
            var key = reader.ReadString();
            var value = reader.ReadVariant();
            if (string.IsNullOrEmpty(key) || !result._fields.TryAdd(key, value)) throw UaSubscriptionSnapshot.Invalid();
        }
        if (result.Standard("EventId", UaBuiltInType.ByteString).Value is not byte[] { Length: > 0 }
            || result.Standard("EventType", UaBuiltInType.NodeId).Value is not UaNodeId actualType || actualType != type
            || result.Standard("SourceNode", UaBuiltInType.NodeId).Value is not UaNodeId actualSource || actualSource != source
            || result.Standard("SourceName", UaBuiltInType.String).Value is not string
            || result.Standard("Message", UaBuiltInType.LocalizedText).Value is not UaLocalizedText
            || result.Standard("Severity", UaBuiltInType.UInt16).GetUInt16() is < MinimumSeverity or > MaximumSeverity)
            throw UaSubscriptionSnapshot.Invalid();
        _ = result.Standard("Time", UaBuiltInType.DateTime).GetDateTime();
        _ = result.Standard("ReceiveTime", UaBuiltInType.DateTime).GetDateTime();
        if (access is { CompletedRemoval: true } completed)
        {
            var condition = space.IsSubtypeOf(type, UaNodeIds.ConditionType) && !result.Standard("Retain", UaBuiltInType.Boolean).GetBoolean()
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
    private UaVariant Standard(string name, UaBuiltInType type)
    {
        var value = Read(FieldKey(new[] { new UaQualifiedName(0, name) }, UaAttributeIds.Value));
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
