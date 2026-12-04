using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 使用标准源生成UpdateEventDetails保存事件独占快照，当前索引只保留编码正文和必要身份。
/// </summary>
internal sealed class UaHistoryEventRecord
{
    /// <summary>
    /// 标准基础字段的路径键在进程内只构造一次，业务命名空间同名字段仍保持独立。
    /// </summary>
    private static readonly Dictionary<string, string> BaseKeys = CreateBaseKeys();

    /// <summary>
    /// 已规范化的完整事件正文，后继日志、页与修改版本均借用此不可变快照。
    /// </summary>
    private readonly UaExtensionObject _body;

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
        var fields = new Dictionary<string, UaHistoryEventField>(StringComparer.Ordinal);
        if (previous != null)
        {
            var prior = previous.Decode();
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
        var eventType = Standard(fields, "EventType", new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType));
        var time = Standard(fields, "Time", UaVariant.FromDateTime(context.ModificationTime));
        var source = Standard(fields, "SourceNode", new UaVariant(UaBuiltInType.NodeId, notifier));
        Standard(fields, "SourceName", new UaVariant(UaBuiltInType.String, string.Empty));
        Standard(fields, "ReceiveTime", time);
        Standard(fields, "Message", new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(string.Empty)));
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
    }

    /// <summary>
    /// 修改档案复用不可变正文，作者和操作仅属于此旧版本，不影响其他游标。
    /// </summary>
    internal UaHistoryEventRecord(UaHistoryEventRecord record, UaHistoryUpdateContext context, HistoryUpdateType updateType)
    {
        _body = record._body;
        Timestamp = record.Timestamp;
        IdKey = record.IdKey;
        Modification = context;
        UpdateType = updateType;
    }

    /// <summary>
    /// 日志使用已经捕获的完整行，重放不依赖原调用方数组或当前时间。
    /// </summary>
    internal UpdateEventDetails Decode() => (UpdateEventDetails)UaMessageEncoding.DecodeExtension(_body)!;

    /// <summary>
    /// 只在实际过滤或交付时解码，生成的Variant操作保留业务数组与扩展正文的完整形状。
    /// </summary>
    internal UaEvent ToEvent()
    {
        var details = Decode();
        var standard = new Dictionary<string, UaVariant>(StringComparer.Ordinal);
        var extra = new List<UaEventField>();
        for (var index = 0; index < details.Filter.SelectClauses!.Length; index++)
        {
            var clause = details.Filter.SelectClauses[index];
            var value = details.EventData![0].EventFields![index];
            if (clause.BrowsePath is { Length: 1 } path && path[0].NamespaceIndex == 0 && BaseKeys.ContainsKey(path[0].Name!))
                standard.Add(path[0].Name!, value);
            else extra.Add(new UaEventField(clause.BrowsePath!, value, clause.AttributeId));
        }
        return new UaEvent((UaNodeId)standard["EventType"].Value!, (UaNodeId)standard["SourceNode"].Value!,
            (string)standard["SourceName"].Value!, Timestamp, (UaLocalizedText)standard["Message"].Value!, standard["Severity"].GetUInt16(),
            extra.ToArray(), receiveTime: standard["ReceiveTime"].GetDateTime(), eventId: (byte[])standard["EventId"].Value!);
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
    /// 有限的基础字段键共享于规范化与懒解码，调用时不反复构造标准路径字符串。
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
