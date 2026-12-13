using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.InteropReference;

/// <summary>官方Client直接验证新Server原始历史、真实更新、会话分页、修改旧值及删除，不使用新驱动类型。</summary>
internal sealed class OfficialHistoryVerification
{
    /// <summary>三个历史来源时间均独立于当前服务器墙钟。</summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    /// <summary>单个服务的五秒期限与外层总取消分开控制。</summary>
    private const uint ServiceTimeoutMilliseconds = 5000;
    /// <summary>已认证且明确验证证书的官方物理通道。</summary>
    private readonly ITransportChannel _channel;
    /// <summary>全部游标及修改请求均归原始Session。</summary>
    private readonly NodeId _token;
    /// <summary>场景统一使用调用方预算，不启动隐式后台任务。</summary>
    private readonly CancellationToken _cancellationToken;
    /// <summary>真实请求句柄由当前流程独占递增。</summary>
    private uint _handle;

    /// <summary>只借用真实协议上下文，不安装进程内适配器或生产测试入口。</summary>
    private OfficialHistoryVerification(ITransportChannel channel, NodeId token, CancellationToken cancellationToken)
    {
        _channel = channel; _token = token; _cancellationToken = cancellationToken;
    }

    /// <summary>节点身份由调用方已知的业务命名空间传入，不猜测标准数字编号。</summary>
    internal static Task VerifyAsync(ITransportChannel channel, NodeId token, NodeId nodeId, CancellationToken cancellationToken)
        => new OfficialHistoryVerification(channel, token, cancellationToken).RunAsync(nodeId);

    /// <summary>每次更新只提交一次，以后继读取验证副作用和历史与当前值分离。</summary>
    private async Task RunAsync(NodeId nodeId)
    {
        var inserted = await SendAsync<HistoryUpdateResponse>(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] {
            new ExtensionObject(new UpdateDataDetails { NodeId = nodeId, PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = new[] { Value(0, -10.25), Value(10, 17.5), Value(20, 25) } }),
            new ExtensionObject(new UpdateDataDetails { NodeId = new NodeId("Unknown", nodeId.NamespaceIndex),
                PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = new[] { Value(0, 999) } }) }
        });
        if (inserted.Results.Count != 2 || inserted.Results[0].StatusCode != StatusCodes.Good || inserted.Results[1].StatusCode != StatusCodes.BadNodeIdUnknown)
            throw new InvalidOperationException("The independent history insert did not preserve per-node results.");
        RequireOperations(inserted.Results[0], StatusCodes.Good, StatusCodes.Good, StatusCodes.Good);
        await VerifyCalculatedAsync(nodeId);
        var forwardDomain = await ReadAsync(nodeId, Range(0, 20));
        RequireValues(forwardDomain, (0, -10.25), (10, 17.5));
        var reverseDomain = await ReadAsync(nodeId, Range(20, 0));
        RequireValues(reverseDomain, (20, 25), (10, 17.5));
        if (!forwardDomain.ContinuationPoint.IsEmpty || !reverseDomain.ContinuationPoint.IsEmpty)
            throw new InvalidOperationException("The independent history time domain included its excluded end sample.");
        var range = Range(0, 30);
        var first = await ReadAsync(nodeId, range, includeUnknown: true);
        RequireValues(first, (0, -10.25), (10, 17.5));
        var point = first.ContinuationPoint;
        if (point.IsEmpty) throw new InvalidOperationException("The independent raw history did not retain its remaining page.");
        var last = await ReadAsync(nodeId, range, point);
        RequireValues(last, (20, 25));
        if (!last.ContinuationPoint.IsEmpty) throw new InvalidOperationException("The independent raw history did not terminate its last page.");
        await ReadAsync(nodeId, range, point, expected: StatusCodes.BadContinuationPointInvalid);
        var reverseRange = Range(20, -10);
        var reverse = await ReadAsync(nodeId, reverseRange);
        RequireValues(reverse, (20, 25), (10, 17.5));
        if (reverse.ContinuationPoint.IsEmpty) throw new InvalidOperationException("The independent reverse history lost its remaining page.");
        await ReadAsync(nodeId, reverseRange, reverse.ContinuationPoint, release: true);
        await ReadAsync(nodeId, reverseRange, reverse.ContinuationPoint, expected: StatusCodes.BadContinuationPointInvalid);
        var duplicate = await UpdateAsync(new UpdateDataDetails
        {
            NodeId = nodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { Value(10, 999) }
        });
        RequireOperations(duplicate, StatusCodes.BadEntryExists);
        var changed = await UpdateAsync(new UpdateDataDetails
        {
            NodeId = nodeId,
            PerformInsertReplace = PerformUpdateType.Replace,
            UpdateValues = new[] { Value(10, 18.5), Value(30, 999) }
        });
        RequireOperations(changed, StatusCodes.Good, StatusCodes.BadNoEntryExists);
        var modified = await ReadAsync(nodeId, new ReadRawModifiedDetails
        {
            StartTime = Origin,
            EndTime = Origin.AddSeconds(20),
            NumValuesPerNode = 2,
            IsReadModified = true
        });
        if (!modified.ContinuationPoint.IsEmpty || !modified.HistoryData.TryGetValue<HistoryModifiedData>(out var prior)
            || prior.DataValues.Count != 1 || prior.ModificationInfos.Count != 1
            || prior.DataValues[0].SourceTimestamp != Origin.AddSeconds(10) || prior.DataValues[0].WrappedValue.GetDouble() != 17.5
            || prior.ModificationInfos[0].UpdateType != HistoryUpdateType.Replace || prior.ModificationInfos[0].ModificationTime == default)
            throw new InvalidOperationException("The independent modified history lost its exact prior value or modification metadata.");
        var deleted = await UpdateAsync(new DeleteAtTimeDetails
        {
            NodeId = nodeId,
            ReqTimes = new DateTimeUtc[] { Origin, Origin.AddSeconds(30) }
        });
        RequireOperations(deleted, StatusCodes.Good, StatusCodes.BadNoEntryExists);
        var remaining = await ReadAsync(nodeId, Range(0, 30));
        RequireValues(remaining, (10, 18.5), (20, 25));
        if (!remaining.ContinuationPoint.IsEmpty) throw new InvalidOperationException("The independent deleted history retained an extra page.");
        var current = await SendAsync<ReadResponse>(new ReadRequest
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value } }
        });
        if (current.Results.Count != 1 || current.Results[0].StatusCode != StatusCodes.Good || current.Results[0].WrappedValue.GetDouble() != 0)
            throw new InvalidOperationException("The independent historical update changed the current variable value.");
        await VerifyEventsAsync(new NodeId("HistoryEvents", nodeId.NamespaceIndex));
        Console.WriteLine("HistoryServiceVerification: official client; update errors, raw and reverse paging, cursor release, prior modified value and deletion passed.");
    }

    /// <summary>分页沿用相同节点和详情；未知节点与错误游标均在同批准确返回，不由连接错误替代。</summary>
    private async Task<HistoryReadResult> ReadAsync(NodeId nodeId, HistoryReadDetails details, ByteString point = default,
        bool release = false, bool includeUnknown = false, StatusCode? expected = null, TimestampsToReturn timestamps = TimestampsToReturn.Both)
    {
        var node = new HistoryReadValueId { NodeId = nodeId, ContinuationPoint = point };
        var response = await SendAsync<HistoryReadResponse>(new HistoryReadRequest
        {
            HistoryReadDetails = new ExtensionObject(details),
            TimestampsToReturn = timestamps,
            ReleaseContinuationPoints = release,
            NodesToRead = includeUnknown ? new[] { node, new HistoryReadValueId { NodeId = new NodeId("Unknown", nodeId.NamespaceIndex) } } : new[] { node }
        });
        if (response.Results.Count != (includeUnknown ? 2 : 1) || response.Results[0].StatusCode != (expected ?? StatusCodes.Good)
            || (includeUnknown && response.Results[1].StatusCode != StatusCodes.BadNodeIdUnknown))
            throw new InvalidOperationException("The independent history read returned incorrect per-node or continuation results.");
        return response.Results[0];
    }

    /// <summary>指定时刻准确保留请求顺序和重复，平均聚合用两个区间区分算术与按时间加权结果。</summary>
    private async Task VerifyCalculatedAsync(NodeId nodeId)
    {
        var atTime = await ReadAsync(nodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = true,
            ReqTimes = new DateTimeUtc[] { Origin.AddSeconds(10), Origin.AddSeconds(5), Origin.AddSeconds(10) }
        });
        var interpolated = StatusCodes.Good.WithAggregateBits(AggregateBits.Interpolated);
        RequireCalculated(atTime, (10, 17.5, StatusCodes.Good), (5, 3.625, interpolated), (10, 17.5, StatusCodes.Good));
        foreach (var timeAverage in new[] { false, true })
        {
            var result = await ReadAsync(nodeId, new ReadProcessedDetails
            {
                StartTime = Origin,
                EndTime = Origin.AddSeconds(20),
                ProcessingInterval = 10000,
                AggregateType = new[] { timeAverage ? ObjectIds.AggregateFunction_TimeAverage : ObjectIds.AggregateFunction_Average },
                AggregateConfiguration = new AggregateConfiguration
                {
                    UseServerCapabilitiesDefaults = false,
                    TreatUncertainAsBad = true,
                    PercentDataBad = 100,
                    PercentDataGood = 100
                }
            });
            var calculated = StatusCodes.Good.WithAggregateBits(AggregateBits.Calculated);
            RequireCalculated(result, (0, timeAverage ? 3.625 : -10.25, calculated), (10, timeAverage ? 21.25 : 17.5, calculated));
        }
        Console.WriteLine("HistoryCalculationVerification: official client; ordered duplicate at-time interpolation and two-window average calculations passed.");
    }

    /// <summary>结果必须是无续点终页，并逐项精确核对Double、来源时间和计算信息位。</summary>
    private static void RequireCalculated(HistoryReadResult result, params (int Second, double Value, StatusCode Status)[] expected)
    {
        if (!result.ContinuationPoint.IsEmpty || !result.HistoryData.TryGetValue<HistoryData>(out var data) || data.DataValues.Count != expected.Length)
            throw new InvalidOperationException("The independent calculated history returned an unexpected page or body.");
        for (var index = 0; index < expected.Length; index++)
        {
            var value = data.DataValues[index];
            if (value.SourceTimestamp != Origin.AddSeconds(expected[index].Second) || value.StatusCode != expected[index].Status
                || value.WrappedValue.GetDouble() != expected[index].Value)
                throw new InvalidOperationException("The independent calculated history lost its exact value, order, timestamp or quality.");
        }
    }

    /// <summary>历史事件从标准更新服务写入，逐条检查过滤分页、部分替换、释放及删除后的完整字段。</summary>
    private async Task VerifyEventsAsync(NodeId notifier)
    {
        var firstId = ByteString.From(Guid.NewGuid().ToByteArray());
        var secondId = ByteString.From(Guid.NewGuid().ToByteArray());
        var thirdId = ByteString.From(Guid.NewGuid().ToByteArray());
        var unknownId = ByteString.From(Guid.NewGuid().ToByteArray());
        var filter = EventFields();
        var inserted = await UpdateAsync(new UpdateEventDetails
        {
            NodeId = notifier,
            Filter = filter,
            PerformInsertReplace = PerformUpdateType.Insert,
            EventData = new[] { EventRow(notifier, firstId, 0, 500, "first"),
                EventRow(notifier, secondId, 10, 800, "second"), EventRow(notifier, thirdId, 20, 900, "third") }
        });
        RequireOperations(inserted, StatusCodes.GoodEntryInserted, StatusCodes.GoodEntryInserted, StatusCodes.GoodEntryInserted);
        var duplicate = await UpdateAsync(new UpdateEventDetails
        {
            NodeId = notifier,
            Filter = filter,
            PerformInsertReplace = PerformUpdateType.Insert,
            EventData = new[] { EventRow(notifier, firstId, 0, 999, "wrong") }
        });
        RequireOperations(duplicate, StatusCodes.BadEntryExists);
        var selected = EventFields();
        selected.WhereClause = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement {
            FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[] { new ExtensionObject(EventField("Severity")),
                new ExtensionObject(new LiteralOperand { Value = Variant.From((ushort)700) }) } } }
        };
        var details = new ReadEventDetails { StartTime = Origin, EndTime = Origin.AddSeconds(30), NumValuesPerNode = 1, Filter = selected };
        var first = await ReadAsync(notifier, details, timestamps: TimestampsToReturn.Neither);
        RequireEvent(first, notifier, secondId, 10, 800, "second");
        var point = first.ContinuationPoint;
        if (point.IsEmpty) throw new InvalidOperationException("The independent historical event filter lost its remaining page.");
        var next = await ReadAsync(notifier, details, point, timestamps: TimestampsToReturn.Neither);
        RequireEvent(next, notifier, thirdId, 20, 900, "third");
        if (!next.ContinuationPoint.IsEmpty) throw new InvalidOperationException("The independent historical event filter returned an extra page.");
        await ReadAsync(notifier, details, point, expected: StatusCodes.BadContinuationPointInvalid, timestamps: TimestampsToReturn.Neither);
        var replaced = await UpdateAsync(new UpdateEventDetails
        {
            NodeId = notifier,
            PerformInsertReplace = PerformUpdateType.Replace,
            Filter = new EventFilter { SelectClauses = new[] { EventField("EventId"), EventField("Message") } },
            EventData = new[] {
                new HistoryEventFieldList { EventFields = new[] { Variant.From(secondId), Variant.From(new LocalizedText("corrected")) } },
                new HistoryEventFieldList { EventFields = new[] { Variant.From(unknownId), Variant.From(new LocalizedText("missing")) } } }
        });
        RequireOperations(replaced, StatusCodes.GoodEntryReplaced, StatusCodes.BadNoEntryExists);
        var changed = await ReadAsync(notifier, details, timestamps: TimestampsToReturn.Neither);
        RequireEvent(changed, notifier, secondId, 10, 800, "corrected");
        if (changed.ContinuationPoint.IsEmpty) throw new InvalidOperationException("The independent historical event replacement lost a later event.");
        await ReadAsync(notifier, details, changed.ContinuationPoint, release: true, timestamps: TimestampsToReturn.Neither);
        await ReadAsync(notifier, details, changed.ContinuationPoint, expected: StatusCodes.BadContinuationPointInvalid,
            timestamps: TimestampsToReturn.Neither);
        var deleted = await UpdateAsync(new DeleteEventDetails { NodeId = notifier, EventIds = new[] { firstId, unknownId } });
        RequireOperations(deleted, StatusCodes.Good, StatusCodes.BadNoEntryExists);
        var all = new ReadEventDetails { StartTime = Origin, EndTime = Origin.AddSeconds(30), NumValuesPerNode = 1, Filter = filter };
        var retained = await ReadAsync(notifier, all, timestamps: TimestampsToReturn.Neither);
        RequireEvent(retained, notifier, secondId, 10, 800, "corrected");
        if (retained.ContinuationPoint.IsEmpty) throw new InvalidOperationException("The independent historical event deletion lost a retained event.");
        var final = await ReadAsync(notifier, all, retained.ContinuationPoint, timestamps: TimestampsToReturn.Neither);
        RequireEvent(final, notifier, thirdId, 20, 900, "third");
        if (!final.ContinuationPoint.IsEmpty) throw new InvalidOperationException("The independent historical event deletion retained an extra event.");
        Console.WriteLine("HistoryEventVerification: official client; exact fields, filtering, pagination, partial replacement, cursor release and deletion passed.");
    }

    /// <summary>六个字段在更新和读取中采用同一显式顺序，事件类型保持原生NodeId。</summary>
    private static EventFilter EventFields() => new()
    {
        SelectClauses = new[] { EventField("EventId"), EventField("EventType"),
        EventField("SourceNode"), EventField("Time"), EventField("Message"), EventField("Severity") }
    };

    /// <summary>标准属性与事件类型使用官方具名常量，路径按标准零命名空间编码。</summary>
    private static SimpleAttributeOperand EventField(string name) => new()
    {
        TypeDefinitionId = ObjectTypeIds.BaseEventType,
        AttributeId = Attributes.Value,
        BrowsePath = new[] { new QualifiedName(name) }
    };

    /// <summary>随机事件身份与固定来源时间分离，更新正文全由官方Variant构造。</summary>
    private static HistoryEventFieldList EventRow(NodeId notifier, ByteString id, int second, ushort severity, string text) => new()
    {
        EventFields = new[] { Variant.From(id), Variant.From(ObjectTypeIds.BaseEventType), Variant.From(notifier),
            Variant.From((DateTimeUtc)Origin.AddSeconds(second)), Variant.From(new LocalizedText(text)), Variant.From(severity) }
    };

    /// <summary>逐字段检查精确单条事件，来源、时间、品质字段不能被替换成格式化文本。</summary>
    private static void RequireEvent(HistoryReadResult result, NodeId notifier, ByteString id, int second, ushort severity, string text)
    {
        if (!result.HistoryData.TryGetValue<HistoryEvent>(out var data) || data.Events.Count != 1)
            throw new InvalidOperationException("The independent historical event returned an unexpected body or count.");
        var fields = data.Events[0].EventFields;
        if (fields.Count != 6 || !fields[0].GetByteString().Span.SequenceEqual(id.Span) || fields[1].GetNodeId() != ObjectTypeIds.BaseEventType
            || fields[2].GetNodeId() != notifier || fields[3].GetDateTime() != Origin.AddSeconds(second)
            || fields[4].GetLocalizedText().Text != text || fields[5].GetUInt16() != severity)
            throw new InvalidOperationException("The independent historical event lost its exact projected fields.");
    }

    /// <summary>准确Double、来源时间、双时标和顺序不可丢失；可选ExtraData只表明存在修改记录。</summary>
    private static void RequireValues(HistoryReadResult result, params (int Second, double Value)[] expected)
    {
        if (!result.HistoryData.TryGetValue<HistoryData>(out var data) || data.DataValues.Count != expected.Length)
            throw new InvalidOperationException("The independent raw history returned an unexpected data body or count.");
        var extra = StatusCodes.Good.WithAggregateBits(AggregateBits.ExtraData);
        for (var index = 0; index < expected.Length; index++)
        {
            var value = data.DataValues[index];
            if ((value.StatusCode != StatusCodes.Good && value.StatusCode != extra) || value.SourceTimestamp != Origin.AddSeconds(expected[index].Second)
                || value.ServerTimestamp == default || value.WrappedValue.GetDouble() != expected[index].Value)
                throw new InvalidOperationException("The independent raw history lost its value, quality, order or timestamps.");
        }
    }

    /// <summary>服务成功后再检查唯一节点结果，部分失败必须由OperationResults精确表达。</summary>
    private async Task<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details)
    {
        var response = await SendAsync<HistoryUpdateResponse>(new HistoryUpdateRequest { HistoryUpdateDetails = new[] { new ExtensionObject(details) } });
        if (response.Results.Count != 1 || response.Results[0].StatusCode != StatusCodes.Good)
            throw new InvalidOperationException("The independent history update returned an incorrect node result.");
        return response.Results[0];
    }

    /// <summary>精确检查逐值结果数量及顺序，重复或缺失都不能被Good节点结果掩盖。</summary>
    private static void RequireOperations(HistoryUpdateResult result, params StatusCode[] expected)
    {
        if (result.OperationResults.Count != expected.Length)
            throw new InvalidOperationException("The independent history update returned an incorrect operation result count.");
        for (var index = 0; index < expected.Length; index++)
            if (result.OperationResults[index] != expected[index])
                throw new InvalidOperationException("The independent history update did not preserve exact per-value results.");
    }

    /// <summary>每页两个值且包含两端，正反向必须由真实范围决定。</summary>
    private static ReadRawModifiedDetails Range(int start, int end) => new()
    {
        StartTime = Origin.AddSeconds(start),
        EndTime = Origin.AddSeconds(end),
        NumValuesPerNode = 2
    };

    /// <summary>输入双时标均为固定值，源时间定义归档身份，不能在客户端编码中被当前时间替换。</summary>
    private static DataValue Value(int second, double value) => new(Variant.From(value), StatusCodes.Good,
        Origin.AddSeconds(second), Origin.AddSeconds(second).AddMilliseconds(10));

    /// <summary>只经官方真实传输发送标准对象，每个请求独立认证、关联并核对服务结果。</summary>
    private async Task<T> SendAsync<T>(IServiceRequest request) where T : class, IServiceResponse
    {
        request.RequestHeader = new RequestHeader
        {
            AuthenticationToken = _token,
            RequestHandle = ++_handle,
            Timestamp = DateTimeUtc.Now,
            TimeoutHint = ServiceTimeoutMilliseconds
        };
        var response = await _channel.SendRequestAsync(request, _cancellationToken);
        if (response.ResponseHeader.ServiceResult != StatusCodes.Good) throw new ServiceResultException(response.ResponseHeader.ServiceResult);
        return response as T ?? throw new InvalidOperationException("The independent history service returned an unexpected response type.");
    }
}
