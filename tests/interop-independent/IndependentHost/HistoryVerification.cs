using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>新Client对官方内存历史服务验证真实修改、双向分页、游标释放、旧值审计与删除。</summary>
internal static class HistoryVerification
{
    /// <summary>来源时间固定且不依赖服务进程当前时钟；官方夹具显式关闭基于时间的淘汰。</summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>所有历史操作都经线上服务提交，当前变量值不应被历史更新改变。</summary>
    internal static async Task VerifyAsync(UaClient client, ushort namespaceIndex, CancellationToken cancellationToken)
    {
        var nodeId = new UaNodeId("History", namespaceIndex);
        var inserted = await client.HistoryUpdateAsync(new()
        {
            HistoryUpdateDetails = new[] {
            UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = nodeId, PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = new[] { Value(0, -10.25), Value(10, 17.5), Value(20, 25) } }),
            UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = new UaNodeId("Unknown", namespaceIndex),
                PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = new[] { Value(0, 999) } }) }
        }, cancellationToken);
        RequireGood(inserted.ResponseHeader.ServiceResult);
        if (inserted.Results is not { Length: 2 } || inserted.Results[0].StatusCode != UaStatusCodes.Good
            || inserted.Results[1].StatusCode != UaStatusCodes.BadNodeIdUnknown)
            throw new InvalidOperationException("The official history insert did not preserve per-node results.");
        RequireOperations(inserted.Results[0], UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted);
        await VerifyCalculatedAsync(client, nodeId, cancellationToken);
        var forwardDomain = await ReadAsync(client, nodeId, Range(0, 20), cancellationToken);
        RequireValues(forwardDomain, (0, -10.25), (10, 17.5));
        var reverseDomain = await ReadAsync(client, nodeId, Range(20, 0), cancellationToken);
        RequireValues(reverseDomain, (20, 25), (10, 17.5));
        if (forwardDomain.ContinuationPoint is { Length: > 0 } || reverseDomain.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The official history time domain included its excluded end sample.");
        var range = Range(0, 30);
        var first = await ReadAsync(client, nodeId, range, cancellationToken, includeUnknown: true);
        RequireValues(first, (0, -10.25), (10, 17.5));
        if (first.ContinuationPoint is not { Length: > 0 } point)
            throw new InvalidOperationException("The official raw history did not return its remaining-page cursor.");
        var last = await ReadAsync(client, nodeId, range, cancellationToken, point);
        RequireValues(last, (20, 25));
        if (last.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The official raw history did not terminate its final page.");
        await ReadAsync(client, nodeId, range, cancellationToken, point, expected: UaStatusCodes.BadContinuationPointInvalid);
        var reverseRange = Range(20, -10);
        var reverse = await ReadAsync(client, nodeId, reverseRange, cancellationToken);
        RequireValues(reverse, (20, 25), (10, 17.5));
        if (reverse.ContinuationPoint is not { Length: > 0 } reversePoint)
            throw new InvalidOperationException("The official reverse history did not retain its remaining page.");
        await ReadAsync(client, nodeId, reverseRange, cancellationToken, reversePoint, release: true);
        await ReadAsync(client, nodeId, reverseRange, cancellationToken, reversePoint, expected: UaStatusCodes.BadContinuationPointInvalid);
        var duplicate = await UpdateAsync(client, new UpdateDataDetails
        {
            NodeId = nodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { Value(10, 999) }
        }, cancellationToken, expected: UaStatusCodes.BadEntryExists);
        RequireOperations(duplicate, UaStatusCodes.BadEntryExists);
        var changed = await UpdateAsync(client, new UpdateDataDetails
        {
            NodeId = nodeId,
            PerformInsertReplace = PerformUpdateType.Replace,
            UpdateValues = new[] { Value(10, 18.5), Value(30, 999) }
        }, cancellationToken);
        RequireOperations(changed, UaStatusCodes.GoodEntryReplaced, UaStatusCodes.BadNoEntryExists);
        await RequireModifiedAsync(client, nodeId, cancellationToken);
        var deleted = await UpdateAsync(client, new DeleteAtTimeDetails
        {
            NodeId = nodeId,
            ReqTimes = new[] { Origin, Origin.AddSeconds(30) }
        }, cancellationToken);
        RequireOperations(deleted, UaStatusCodes.Good, UaStatusCodes.BadNoEntryExists);
        var remaining = await ReadAsync(client, nodeId, Range(0, 30), cancellationToken);
        RequireValues(remaining, (10, 18.5), (20, 25));
        if (remaining.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The official deleted history retained an unexpected extra page.");
        var current = await client.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        RequireGood(current.ResponseHeader.ServiceResult);
        if (current.Results is not { Length: 1 } || current.Results[0].StatusCode != UaStatusCodes.Good
            || current.Results[0].Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.GetDouble() != 0)
            throw new InvalidOperationException("The official historical update changed the current variable value.");
        await VerifyEventsAsync(client, new UaNodeId("HistoryEvents", namespaceIndex), cancellationToken);
        Console.WriteLine("HistoryServiceVerification: independent client; update errors, raw and reverse paging, cursor release, prior modified value and deletion passed.");
    }

    /// <summary>分页保留相同节点、详情和时标选择，错误节点在同一请求中独立返回准确状态。</summary>
    private static async Task<HistoryReadResult> ReadAsync(UaClient client, UaNodeId nodeId, HistoryReadDetails details,
        CancellationToken cancellationToken, byte[]? point = null, bool release = false, bool includeUnknown = false, uint expected = UaStatusCodes.Good,
        TimestampsToReturn timestamps = TimestampsToReturn.Both)
    {
        var node = new HistoryReadValueId { NodeId = nodeId, ContinuationPoint = point };
        var response = await client.HistoryReadAsync(new()
        {
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(details),
            TimestampsToReturn = timestamps,
            ReleaseContinuationPoints = release,
            NodesToRead = includeUnknown ? new[] { node, new HistoryReadValueId { NodeId = new UaNodeId("Unknown", nodeId.NamespaceIndex) } } : new[] { node }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results == null || response.Results.Length != (includeUnknown ? 2 : 1) || response.Results[0].StatusCode != expected
            || (includeUnknown && response.Results[1].StatusCode != UaStatusCodes.BadNodeIdUnknown))
            throw new InvalidOperationException("The official history read returned incorrect per-node or continuation results.");
        return response.Results[0];
    }

    /// <summary>指定时刻保留乱序及重复，处理历史独立核对两个区间的算术平均和时间加权平均。</summary>
    private static async Task VerifyCalculatedAsync(UaClient client, UaNodeId nodeId, CancellationToken cancellationToken)
    {
        var atTime = await ReadAsync(client, nodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = true,
            ReqTimes = new[] { Origin.AddSeconds(10), Origin.AddSeconds(5), Origin.AddSeconds(10) }
        }, cancellationToken);
        var interpolated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated;
        var raw = UaStatusCodeMasks.DataValueInfoType;
        RequireCalculated(atTime, (10, 17.5, raw), (5, 3.625, interpolated), (10, 17.5, raw));
        foreach (var timeAverage in new[] { false, true })
        {
            var result = await ReadAsync(client, nodeId, new ReadProcessedDetails
            {
                StartTime = Origin,
                EndTime = Origin.AddSeconds(20),
                ProcessingInterval = 10000,
                AggregateType = new[] { timeAverage ? UaNodeIds.AggregateFunctionTimeAverage : UaNodeIds.AggregateFunctionAverage },
                AggregateConfiguration = new AggregateConfiguration
                {
                    UseServerCapabilitiesDefaults = false,
                    TreatUncertainAsBad = true,
                    PercentDataBad = 100,
                    PercentDataGood = 100
                }
            }, cancellationToken);
            var calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;
            RequireCalculated(result, (0, timeAverage ? 3.625 : -10.25, calculated), (10, timeAverage ? 21.25 : 17.5, calculated));
        }
        Console.WriteLine("HistoryCalculationVerification: independent client; ordered duplicate at-time interpolation and two-window average calculations passed.");
    }

    /// <summary>计算值、来源时间、精确计算品质及终页共同核对，禁止将任意非Bad品质视为正确。</summary>
    private static void RequireCalculated(HistoryReadResult result, params (int Second, double Value, uint Status)[] expected)
    {
        if (result.ContinuationPoint is { Length: > 0 } || UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryData
            {
                DataValues: { } values
            } || values.Length != expected.Length)
            throw new InvalidOperationException("The official calculated history returned an unexpected page or body.");
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if (value.SourceTimestamp != Origin.AddSeconds(expected[index].Second) || value.StatusCode != expected[index].Status
                || value.Value is not { Type: UaBuiltInType.Double, IsArray: false } scalar || scalar.GetDouble() != expected[index].Value)
                throw new InvalidOperationException($"The official calculated history lost its exact result at index {index}; "
                    + $"actual={value.Value}; status={value.StatusCode:X8}; source={value.SourceTimestamp:O}; "
                    + $"expected={expected[index].Value}; status={expected[index].Status:X8}; source={Origin.AddSeconds(expected[index].Second):O}.");
        }
    }

    /// <summary>历史事件经真实更新进入归档，过滤分页、部分替换及删除均以完整独立字段检查。</summary>
    private static async Task VerifyEventsAsync(UaClient client, UaNodeId notifier, CancellationToken cancellationToken)
    {
        var firstId = Guid.NewGuid().ToByteArray();
        var secondId = Guid.NewGuid().ToByteArray();
        var thirdId = Guid.NewGuid().ToByteArray();
        var unknownId = Guid.NewGuid().ToByteArray();
        var filter = EventFields();
        var inserted = await UpdateAsync(client, new UpdateEventDetails
        {
            NodeId = notifier,
            Filter = filter,
            PerformInsertReplace = PerformUpdateType.Insert,
            EventData = new[] {
                EventRow(notifier, firstId, 0, 500, "first"), EventRow(notifier, secondId, 10, 800, "second"),
                EventRow(notifier, thirdId, 20, 900, "third") }
        }, cancellationToken);
        RequireOperations(inserted, UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted);
        var duplicate = await UpdateAsync(client, new UpdateEventDetails
        {
            NodeId = notifier,
            Filter = filter,
            PerformInsertReplace = PerformUpdateType.Insert,
            EventData = new[] { EventRow(notifier, firstId, 0, 999, "wrong") }
        }, cancellationToken,
            expected: UaStatusCodes.BadEntryExists);
        RequireOperations(duplicate, UaStatusCodes.BadEntryExists);
        var selected = EventFields();
        selected.WhereClause = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement {
            FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(EventField("Severity")),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(700) }) } } }
        };
        var details = new ReadEventDetails { StartTime = Origin, EndTime = Origin.AddSeconds(30), NumValuesPerNode = 1, Filter = selected };
        var first = await ReadEventPageAsync(client, notifier, details, cancellationToken);
        RequireEvent(first, notifier, secondId, 10, 800, "second");
        if (first.ContinuationPoint is not { Length: > 0 } point)
            throw new InvalidOperationException("The official historical event filter did not retain its remaining page.");
        var next = await ReadEventPageAsync(client, notifier, details, cancellationToken, point);
        RequireEvent(next, notifier, thirdId, 20, 900, "third");
        if (next.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The official historical event filter returned an unexpected tail page.");
        await ReadAsync(client, notifier, details, cancellationToken, point, expected: UaStatusCodes.BadContinuationPointInvalid,
            timestamps: TimestampsToReturn.Neither);
        var replace = await UpdateAsync(client, new UpdateEventDetails
        {
            NodeId = notifier,
            PerformInsertReplace = PerformUpdateType.Replace,
            Filter = new EventFilter { SelectClauses = new[] { EventField("EventId"), EventField("Message") } },
            EventData = new[] {
                new HistoryEventFieldList { EventFields = new[] { new UaVariant(UaBuiltInType.ByteString, secondId),
                    new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("corrected")) } },
                new HistoryEventFieldList { EventFields = new[] { new UaVariant(UaBuiltInType.ByteString, unknownId),
                    new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("missing")) } } }
        }, cancellationToken);
        RequireOperations(replace, UaStatusCodes.GoodEntryReplaced, UaStatusCodes.BadNoEntryExists);
        var changed = await ReadEventPageAsync(client, notifier, details, cancellationToken);
        RequireEvent(changed, notifier, secondId, 10, 800, "corrected");
        if (changed.ContinuationPoint is not { Length: > 0 } changedPoint)
            throw new InvalidOperationException("The official historical event replacement lost the later event.");
        await ReadAsync(client, notifier, details, cancellationToken, changedPoint, release: true, timestamps: TimestampsToReturn.Neither);
        await ReadAsync(client, notifier, details, cancellationToken, changedPoint, expected: UaStatusCodes.BadContinuationPointInvalid,
            timestamps: TimestampsToReturn.Neither);
        var deleted = await UpdateAsync(client, new DeleteEventDetails { NodeId = notifier, EventIds = new[] { firstId, unknownId } }, cancellationToken);
        RequireOperations(deleted, UaStatusCodes.Good, UaStatusCodes.BadNoEntryExists);
        var all = new ReadEventDetails { StartTime = Origin, EndTime = Origin.AddSeconds(30), NumValuesPerNode = 1, Filter = filter };
        var retained = await ReadEventPageAsync(client, notifier, all, cancellationToken);
        RequireEvent(retained, notifier, secondId, 10, 800, "corrected");
        if (retained.ContinuationPoint is not { Length: > 0 } retainedPoint)
            throw new InvalidOperationException("The official historical event deletion lost a retained event.");
        var final = await ReadEventPageAsync(client, notifier, all, cancellationToken, retainedPoint);
        RequireEvent(final, notifier, thirdId, 20, 900, "third");
        if (final.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The official historical event deletion retained an unexpected extra event.");
        Console.WriteLine("HistoryEventVerification: independent client; exact fields, filtering, pagination, partial replacement, cursor release and deletion passed.");
    }

    /// <summary>官方provider先分页后过滤，空匹配页仍可携带合法续点；只越过空页，非空页仍由调用方逐字段精确核对。</summary>
    private static async Task<HistoryReadResult> ReadEventPageAsync(UaClient client, UaNodeId notifier, ReadEventDetails details,
        CancellationToken cancellationToken, byte[]? point = null)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var result = await ReadAsync(client, notifier, details, cancellationToken, point, timestamps: TimestampsToReturn.Neither);
            if (UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryEvent { Events: null or { Length: 0 } }
                || result.ContinuationPoint is not { Length: > 0 } next)
                return result;
            point = next;
        }
        throw new InvalidOperationException("The official filtered event history exceeded the bounded empty-page budget.");
    }

    /// <summary>事件投影顺序同时定义历史更新的线上字段合同，标量不转换为字符串。</summary>
    private static EventFilter EventFields() => new()
    {
        SelectClauses = new[] { EventField("EventId"), EventField("EventType"),
        EventField("SourceNode"), EventField("Time"), EventField("Message"), EventField("Severity") }
    };

    /// <summary>标准事件字段属于BaseEventType，使用具名节点与属性常量。</summary>
    private static SimpleAttributeOperand EventField(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>事件身份独立于时间，类型与来源均为真实线上NodeId。</summary>
    private static HistoryEventFieldList EventRow(UaNodeId notifier, byte[] id, int second, ushort severity, string text) => new()
    {
        EventFields = new[] { new UaVariant(UaBuiltInType.ByteString, id), new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType),
            new UaVariant(UaBuiltInType.NodeId, notifier), UaVariant.FromDateTime(Origin.AddSeconds(second)),
            new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(text)), UaVariant.FromUInt16(severity) }
    };

    /// <summary>历史事件必须逐字段保留原身份、类型、来源、时间、文本与严重度，不能接受普通数据历史正文。</summary>
    private static void RequireEvent(HistoryReadResult result, UaNodeId notifier, byte[] id, int second, ushort severity, string text)
    {
        var decoded = UaMessageEncoding.DecodeExtension(result.HistoryData);
        if (decoded is not HistoryEvent { Events: { Length: 1 } events } || events[0].EventFields is not { Length: 6 } fields)
            throw new InvalidOperationException($"The official historical event returned body={decoded?.GetType().Name}, "
                + $"events={(decoded as HistoryEvent)?.Events?.Length}, continuation={result.ContinuationPoint?.Length ?? 0}.");
        if (fields[0].Value is not byte[] actualId || !actualId.AsSpan().SequenceEqual(id)
            || fields[1].Value is not UaNodeId type || type != UaNodeIds.BaseEventType
            || fields[2].Value is not UaNodeId source || source != notifier || fields[3].GetDateTime() != Origin.AddSeconds(second)
            || fields[4].Value is not UaLocalizedText message || message.Text != text || fields[5].GetUInt16() != severity)
            throw new InvalidOperationException("The official historical event lost its exact projected fields: "
                + string.Join("; ", Array.ConvertAll(fields, field => $"{field.Type}:{field.Value}")));
    }

    /// <summary>逐项来源时间与准确Double保留；仅允许标准Good及可选的HistorianExtraData信息位。</summary>
    private static void RequireValues(HistoryReadResult result, params (int Second, double Value)[] expected)
    {
        if (UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryData { DataValues: { } values } || values.Length != expected.Length)
            throw new InvalidOperationException("The official raw history returned an unexpected data body or count.");
        for (var index = 0; index < values.Length; index++)
        {
            var item = values[index];
            var extra = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianExtraData;
            if ((item.StatusCode != UaStatusCodes.Good && item.StatusCode != extra)
                || item.SourceTimestamp != Origin.AddSeconds(expected[index].Second) || !item.ServerTimestamp.HasValue
                || item.Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.GetDouble() != expected[index].Value)
                throw new InvalidOperationException("The official raw history lost its value, quality, order or timestamps.");
        }
    }

    /// <summary>官方provider还记录插入审计；完整遍历修改分页并准确找到唯一被替换的旧值，不把新值当旧值。</summary>
    private static async Task RequireModifiedAsync(UaClient client, UaNodeId nodeId, CancellationToken cancellationToken)
    {
        var details = Range(0, 20);
        details.IsReadModified = true;
        byte[]? point = null;
        var replacements = 0;
        for (var page = 0; page < 8; page++)
        {
            var result = await ReadAsync(client, nodeId, details, cancellationToken, point);
            if (UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryModifiedData
                {
                    DataValues: { } values, ModificationInfos: { } infos
                } || values.Length != infos.Length)
                throw new InvalidOperationException("The official modified history lost its paired modification metadata.");
            for (var index = 0; index < values.Length; index++)
            {
                if (infos[index].ModificationTime == default || infos[index].UpdateType is not (HistoryUpdateType.Insert or HistoryUpdateType.Replace))
                    throw new InvalidOperationException("The official modified history returned an unexpected modification.");
                if (infos[index].UpdateType != HistoryUpdateType.Replace) continue;
                if (values[index].SourceTimestamp != Origin.AddSeconds(10) || values[index].Value is not
                    {
                        Type: UaBuiltInType.Double, IsArray: false
                    } prior || prior.GetDouble() != 17.5)
                    throw new InvalidOperationException("The official modified history did not preserve the exact replaced value.");
                replacements++;
            }
            point = result.ContinuationPoint;
            if (point is not { Length: > 0 })
            {
                if (replacements != 1) throw new InvalidOperationException("The official modified history lost or duplicated the prior replacement.");
                return;
            }
        }
        throw new InvalidOperationException("The official modified history exceeded the bounded paging budget.");
    }

    /// <summary>官方将全坏逐值结果汇总为节点错误，节点状态和完整逐值状态分别精确检查，每次修改只提交一次。</summary>
    private static async Task<HistoryUpdateResult> UpdateAsync(UaClient client, HistoryUpdateDetails details, CancellationToken cancellationToken,
        uint expected = UaStatusCodes.Good)
    {
        var response = await client.HistoryUpdateAsync(new() { HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(details) } }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 })
            throw new InvalidOperationException("The official history update returned an unexpected result count.");
        if (response.Results[0].StatusCode != expected)
            throw new InvalidOperationException($"The official history update returned node status={response.Results[0].StatusCode:X8}; expected={expected:X8}.");
        return response.Results[0];
    }

    /// <summary>逐值状态顺序及数量均为精确合同，服务级Good不能掩盖部分失败。</summary>
    private static void RequireOperations(HistoryUpdateResult result, params uint[] expected)
    {
        if (result.OperationResults == null || !result.OperationResults.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("The official history update did not preserve exact per-value results.");
    }

    /// <summary>请求两端均明确、每页两个值，正反顺序由真实时间范围决定。</summary>
    private static ReadRawModifiedDetails Range(int start, int end) => new()
    {
        StartTime = Origin.AddSeconds(start),
        EndTime = Origin.AddSeconds(end),
        NumValuesPerNode = 2
    };

    /// <summary>双时标显式输入，来源时刻是归档身份，服务器时标不与当前墙钟混用。</summary>
    private static UaDataValue Value(int second, double value) => new(UaVariant.FromDouble(value), SourceTimestamp: Origin.AddSeconds(second),
        ServerTimestamp: Origin.AddSeconds(second).AddMilliseconds(10));

    /// <summary>服务头必须准确Good，不吞掉服务级拒绝。</summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "The official history service did not succeed.");
    }
}
