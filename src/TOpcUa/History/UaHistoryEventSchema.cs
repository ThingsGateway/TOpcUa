using System;
using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 一批事件更新的独占字段计划，标准字段位置和组合路径只解析一次，拒绝含糊身份或写入条件。
/// </summary>
internal sealed class UaHistoryEventSchema
{
    /// <summary>
    /// 字段路径的模型遍历预算与服务器生成的随机事件身份长度，均不取决于输入数组规模。
    /// </summary>
    private const int MaximumPathDepth = 100, GeneratedEventIdBytes = 16;

    /// <summary>
    /// 源生成编解码后的过滤快照，存储不借用调用方后续可改的路径数组。
    /// </summary>
    internal EventFilter Filter { get; }

    /// <summary>归档字段声明在整批内共享；范围仅用于合并输入，完整快照的声明不再携带范围。</summary>
    internal SimpleAttributeOperand[] StoredClauses { get; }

    /// <summary>
    /// 与选择子句逐项对应的完整路径身份，属性和命名空间均参与键。
    /// </summary>
    internal string[] Keys { get; }

    /// <summary>
    /// EventId可在插入时生成，Replace则必须由请求提供明确身份。
    /// </summary>
    internal int EventIdIndex { get; }

    /// <summary>
    /// 同一批次固定字段合同，独立provider与协议入口使用相同的基本验证。
    /// </summary>
    internal UaHistoryEventSchema(EventFilter? filter, PerformUpdateType mode, UaAddressSpace? addressSpace = null)
    {
        if (mode is not (PerformUpdateType.Insert or PerformUpdateType.Replace or PerformUpdateType.Update))
            throw new UaException(UaStatusCodes.BadInvalidArgument, "The event history update mode is invalid.");
        if (filter?.SelectClauses is not { Length: > 0 } clauses || clauses.Length > UaEvent.MaximumFields
            || filter.WhereClause?.Elements is { Length: > 0 })
            throw new UaException(UaStatusCodes.BadEventFilterInvalid, "Event updates require bounded select clauses and an empty where clause.");
        Filter = (EventFilter)UaMessageEncoding.DecodeExtension(UaMessageEncoding.EncodeExtension(filter))!;
        clauses = Filter.SelectClauses!;
        Keys = new string[clauses.Length];
        StoredClauses = new SimpleAttributeOperand[clauses.Length];
        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < clauses.Length; index++)
        {
            var clause = clauses[index];
            if (clause?.BrowsePath is not { Length: > 0 } path || path.Length > MaximumPathDepth || clause.AttributeId != UaAttributeIds.Value)
                throw new UaException(UaStatusCodes.BadEventFilterInvalid, "An event update requires a bounded value field path.");
            Keys[index] = UaEvent.FieldKey(path, clause.AttributeId);
            if (!unique.Add(Keys[index]))
                throw new UaException(UaStatusCodes.BadEventFilterInvalid, "An event update field is duplicated.");
            if (!string.IsNullOrEmpty(clause.IndexRange) && mode != PerformUpdateType.Replace)
                throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "Only event replacement accepts an index range.");
            StoredClauses[index] = clause.IndexRange == null ? clause : new SimpleAttributeOperand
            {
                TypeDefinitionId = clause.TypeDefinitionId,
                BrowsePath = clause.BrowsePath,
                AttributeId = clause.AttributeId
            };
        }
        EventIdIndex = Find("EventId");
        if (mode == PerformUpdateType.Replace && EventIdIndex < 0
            || mode != PerformUpdateType.Replace && (Find("EventType") < 0 || Find("Time") < 0))
            throw new UaException(UaStatusCodes.BadArgumentsMissing, "The event update is missing its mandatory identity or time fields.");
        if (EventIdIndex >= 0 && !string.IsNullOrEmpty(clauses[EventIdIndex].IndexRange))
            throw new UaException(UaStatusCodes.BadIndexRangeInvalid, "EventId cannot be updated through an index range.");
        if (addressSpace != null)
        {
            var plan = new UaEventFilterPlan(Filter, addressSpace);
            if (plan.Status != UaStatusCodes.Good)
                throw new UaException(plan.Status, "The event update filter is invalid for the current model.");
            foreach (var status in plan.Result.SelectClauseResults ?? Array.Empty<uint>())
                if (status != UaStatusCodes.Good)
                    throw new UaException(UaStatusCodes.BadEventFilterInvalid, "An event update field is not declared by the current model.");
        }
    }

    /// <summary>
    /// 标准字段必须使用namespace0的单层Value路径，业务同名字段不会冒充事件身份。
    /// </summary>
    internal int Find(string name)
    {
        var clauses = Filter.SelectClauses!;
        for (var index = 0; index < clauses.Length; index++)
            if (clauses[index].BrowsePath is { Length: 1 } path && path[0].NamespaceIndex == 0 && path[0].Name == name)
                return index;
        return -1;
    }

    /// <summary>
    /// 行长与字段合同严格对应；空EventId只在非Replace模式生成，旧身份始终按完整字节匹配。
    /// </summary>
    internal byte[] EventId(HistoryEventFieldList? row, PerformUpdateType mode)
    {
        if (row?.EventFields is not { } values || values.Length != Keys.Length)
            throw new UaException(row?.EventFields?.Length < Keys.Length ? UaStatusCodes.BadArgumentsMissing : UaStatusCodes.BadInvalidArgument,
                "The event field count does not match its select clauses.");
        if (EventIdIndex >= 0 && !UaFilterOperations.IsNull(values[EventIdIndex]))
        {
            var value = values[EventIdIndex];
            if (value.Type != UaBuiltInType.ByteString || value.IsArray || value.Value is not byte[] id)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "EventId requires a scalar ByteString.");
            if (id.Length > 0) return id.AsSpan().ToArray();
        }
        if (mode == PerformUpdateType.Replace)
            throw new UaException(UaStatusCodes.BadInvalidArgument, "Event replacement requires a nonempty EventId.");
        return System.Security.Cryptography.RandomNumberGenerator.GetBytes(GeneratedEventIdBytes);
    }
}
