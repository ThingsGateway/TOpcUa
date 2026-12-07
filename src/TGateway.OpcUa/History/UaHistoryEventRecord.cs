using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 标准源生成正文用于持久化，独占事件用于重复查询；两种快照在提交前完成且不向调用方暴露。
/// </summary>
internal sealed class UaHistoryEventRecord
{
    /// <summary>
    /// 固定预算覆盖事件、字典和数组头；逐字段预算覆盖字典备用容量、键对象头及对齐。
    /// </summary>
    private const int CachedFieldBytes = 128, CachedEventBytes = 256;

    /// <summary>
    /// 标准基础字段的路径键在进程内只构造一次，业务命名空间同名字段仍保持独立。
    /// </summary>
    private static readonly Dictionary<string, string> BaseKeys = CreateBaseKeys();

    /// <summary>
    /// 标准缺省类型与空消息均不可变，批量归档时共用固定值，避免逐行构造相同装箱对象。
    /// </summary>
    private static readonly UaVariant DefaultEventType = new(UaBuiltInType.NodeId, UaNodeIds.BaseEventType),
        DefaultMessage = new(UaBuiltInType.LocalizedText, new UaLocalizedText(string.Empty));

    /// <summary>
    /// 已规范化的完整事件正文，后继日志、页与修改版本均借用此不可变快照。
    /// </summary>
    private readonly UaExtensionObject _body;

    /// <summary>
    /// 已校验正文只解码一次，过滤器只读借用；选择结果仍由过滤计划复制后交付。
    /// </summary>
    private readonly UaEvent _event;

    /// <summary>
    /// 时间和完整EventId共同构成有序索引，EventId本身是修改和删除的唯一身份。
    /// </summary>
    internal DateTime Timestamp { get; }

    /// <summary>
    /// 十六进制键保持EventId字节身份，不使用数组引用相等或时间去重。
    /// </summary>
    internal string IdKey { get; }

    /// <summary>
    /// 正文与轻量身份的保守字节数，旧版本与当前事件分别计入预算。
    /// </summary>
    internal long EncodedBytes => _body.Body!.LongLength + IdKey.Length * sizeof(char) + 64;

    /// <summary>
    /// 游标同时保留编码正文及事件对象图，数组按实际元素宽度和嵌套引用计入预算。
    /// </summary>
    internal long RetainedBytes { get; }

    /// <summary>
    /// 被替换或删除的旧事件附带作者和操作；当前事件没有修改记录。
    /// </summary>
    internal UaHistoryUpdateContext? Modification { get; }

    /// <summary>
    /// 修改历史按该次操作报告准确原因，不改写旧事件的Time字段。
    /// </summary>
    internal HistoryUpdateType UpdateType { get; }

    /// <summary>
    /// 先合并字段并规范化标准身份，再编码接管所有权；任何失败都发生在存储提交之前。
    /// </summary>
    internal UaHistoryEventRecord(UaNodeId notifier, UaHistoryEventSchema schema, HistoryEventFieldList incoming, byte[] eventId, string idKey,
        UaHistoryEventRecord? previous, UaHistoryUpdateContext context, UaAddressSpace? addressSpace)
    {
        var prior = previous?.Decode();
        var capacity = Math.Max(schema.Keys.Length, BaseKeys.Count);
        if (prior != null) capacity = Math.Max(capacity, prior.Filter.SelectClauses!.Length);
        var fields = new Dictionary<string, UaHistoryEventField>(capacity, StringComparer.Ordinal);
        if (prior != null)
        {
            for (var index = 0; index < prior.Filter.SelectClauses!.Length; index++)
            {
                var clause = prior.Filter.SelectClauses[index];
                fields.Add(UaEvent.FieldKey(clause.BrowsePath!, clause.AttributeId), new UaHistoryEventField(clause, prior.EventData![0].EventFields![index]));
            }
        }
        for (var index = 0; index < schema.Keys.Length; index++)
        {
            var key = schema.Keys[index];
            var clause = schema.Filter.SelectClauses![index];
            var value = incoming.EventFields![index];
            if (!string.IsNullOrEmpty(clause.IndexRange))
            {
                if (!fields.TryGetValue(key, out var original))
                    throw new UaException(UaStatusCodes.BadIndexRangeNoData, "The archived event has no field for the replacement range.");
                value = UaNumericRange.Parse(clause.IndexRange).Replace(original.Value, value);
            }
            fields[key] = new UaHistoryEventField(new SimpleAttributeOperand { TypeDefinitionId = clause.TypeDefinitionId,
                BrowsePath = clause.BrowsePath, AttributeId = clause.AttributeId }, value);
        }
        Set(fields, "EventId", new UaVariant(UaBuiltInType.ByteString, eventId));
        var eventType = Standard(fields, "EventType", DefaultEventType);
        var time = Standard(fields, "Time", UaVariant.FromDateTime(context.ModificationTime));
        var source = Standard(fields, "SourceNode", new UaVariant(UaBuiltInType.NodeId, notifier));
        Standard(fields, "SourceName", new UaVariant(UaBuiltInType.String, string.Empty));
        Standard(fields, "ReceiveTime", time);
        Standard(fields, "Message", DefaultMessage);
        var severity = Standard(fields, "Severity", UaVariant.FromUInt16(UaEvent.MinimumSeverity));
        if (fields.Count > UaEvent.MaximumFields)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The complete historical event exceeds its field limit.");
        Timestamp = time.GetDateTime();
        if (Timestamp <= DateTime.FromFileTimeUtc(0) || Timestamp.Kind == DateTimeKind.Local)
            throw new UaException(UaStatusCodes.BadInvalidTimestamp, "Historical events require a valid UTC Time field.");
        if (eventType.Value is not UaNodeId type || type.IsNull || source.Value is not UaNodeId sourceId || sourceId.IsNull
            || severity.GetUInt16() is < UaEvent.MinimumSeverity or > UaEvent.MaximumSeverity)
            throw new UaException(UaStatusCodes.BadInvalidArgument, "A historical event has an invalid type, source or severity.");
        var clauses = new SimpleAttributeOperand[fields.Count];
        var values = new UaVariant[fields.Count];
        var position = 0;
        foreach (var field in fields.Values)
        {
            if (addressSpace != null)
            {
                var declarationType = field.Clause.TypeDefinitionId.IsNull ? UaNodeIds.BaseEventType : field.Clause.TypeDefinitionId;
                var declaration = addressSpace.ResolveEventDeclaration(declarationType, field.Clause.BrowsePath!);
                if (!addressSpace.IsSubtypeOf(type, declarationType) || declaration == null
                    || !addressSpace.MatchesValue(field.Value, declaration.DataType, declaration.ValueRank, declaration.DimensionLimits, 0))
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "A historical event field does not match its declared type and shape.");
            }
            clauses[position] = field.Clause;
            values[position++] = field.Value;
        }
        if (addressSpace != null && (!addressSpace.IsSubtypeOf(type, UaNodeIds.BaseEventType) || !addressSpace.TryGetNode(sourceId, out _)))
            throw new UaException(UaStatusCodes.BadSourceNodeIdInvalid, "The historical event type or source is not available in the current model.");
        _body = UaMessageEncoding.EncodeExtension(new UpdateEventDetails { NodeId = notifier, PerformInsertReplace = PerformUpdateType.Insert,
            Filter = new EventFilter { SelectClauses = clauses }, EventData = new[] { new HistoryEventFieldList { EventFields = values } } });
        IdKey = idKey;
        _event = DecodeEvent(out var fieldBytes);
        RetainedBytes = checked(EncodedBytes + fieldBytes + CachedEventBytes);
    }

    /// <summary>
    /// 修改档案复用不可变正文，作者和操作仅属于此旧版本，不影响其他游标。
    /// </summary>
    internal UaHistoryEventRecord(UaHistoryEventRecord record, UaHistoryUpdateContext context, HistoryUpdateType updateType)
    {
        _body = record._body;
        _event = record._event;
        Timestamp = record.Timestamp;
        IdKey = record.IdKey;
        RetainedBytes = record.RetainedBytes;
        Modification = context;
        UpdateType = updateType;
    }

    /// <summary>
    /// 日志使用已经捕获的完整行，重放不依赖原调用方数组或当前时间。
    /// </summary>
    internal UpdateEventDetails Decode() => (UpdateEventDetails)UaMessageEncoding.DecodeExtension(_body)!;

    /// <summary>
    /// 返回只供内部过滤读取的不可变事件，多个查询不重复构造字段图。
    /// </summary>
    internal UaEvent ToEvent() => _event;

    /// <summary>
    /// 首次独占解码直接交接完整字段，Time 沿用索引时刻，标准路径复用固定键且不重复克隆值。
    /// </summary>
    private UaEvent DecodeEvent(out long retainedBytes)
    {
        var details = Decode();
        var clauses = details.Filter.SelectClauses!;
        var fields = new Dictionary<string, UaVariant>(clauses.Length, StringComparer.Ordinal);
        retainedBytes = 0;
        for (var index = 0; index < clauses.Length; index++)
        {
            var clause = clauses[index];
            var value = details.EventData![0].EventFields![index];
            var key = clause.AttributeId == UaAttributeIds.Value && clause.BrowsePath is { Length: 1 } path
                && path[0].NamespaceIndex == 0 && BaseKeys.TryGetValue(path[0].Name!, out var standardKey)
                    ? standardKey : UaEvent.FieldKey(clause.BrowsePath!, clause.AttributeId);
            fields.Add(key, value);
            retainedBytes = checked(retainedBytes + CachedFieldBytes + (long)key.Length * sizeof(char) + UaValueOperations.RetainedBytes(value));
        }
        fields[BaseKeys["Time"]] = UaVariant.FromDateTime(Timestamp);
        return new UaEvent((UaNodeId)fields[BaseKeys["EventType"]].Value!, (UaNodeId)fields[BaseKeys["SourceNode"]].Value!, fields);
    }

    /// <summary>
    /// 基础字段保留准确内置类型；空值按明确默认规则补齐，不能把错误类型转换成成功。
    /// </summary>
    private static UaVariant Standard(Dictionary<string, UaHistoryEventField> fields, string name, UaVariant fallback)
    {
        var key = BaseKeys[name];
        if (!fields.TryGetValue(key, out var field) || UaFilterOperations.IsNull(field.Value))
        {
            Set(fields, name, fallback);
            return fallback;
        }
        if (field.Value.Type != fallback.Type || field.Value.IsArray)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "A historical event base field has an invalid scalar type.");
        return field.Value;
    }

    /// <summary>
    /// 标准默认字段声明来自BaseEventType，避免将业务同名字段写入标准身份位置。
    /// </summary>
    private static void Set(Dictionary<string, UaHistoryEventField> fields, string name, UaVariant value)
    {
        fields[BaseKeys[name]] = new UaHistoryEventField(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
            BrowsePath = new[] { new UaQualifiedName(0, name) }, AttributeId = UaAttributeIds.Value }, value);
    }

    /// <summary>
    /// 有限的基础字段键共享于规范化与快照构造，调用时不反复构造标准路径字符串。
    /// </summary>
    private static Dictionary<string, string> CreateBaseKeys()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "EventId", "EventType", "Time", "SourceNode", "SourceName", "ReceiveTime", "Message", "Severity" })
            result.Add(name, UaEvent.FieldKey(new[] { new UaQualifiedName(0, name) }, UaAttributeIds.Value));
        return result;
    }
}

/// <summary>
/// 合并阶段的字段声明和值保持一一对应，编码后不再由存储保留此临时图。
/// </summary>
internal readonly record struct UaHistoryEventField(SimpleAttributeOperand Clause, UaVariant Value);
