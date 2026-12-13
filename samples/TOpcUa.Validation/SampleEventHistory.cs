using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Validation;

/// <summary>
/// 实际事件历史示例，内存与跨进程文件宿主均通过标准生成消息写入、修改、删除和验证事件。
/// </summary>
internal static class SampleEventHistory
{
    /// <summary>
    /// 事件通知对象属于示例业务命名空间，与变量历史流保持独立身份。
    /// </summary>
    private static readonly UaNodeId NotifierId = new("HistoryEventNotifier", 1);

    /// <summary>
    /// 来源时间固定便于独立读取进程验证，提交时间仍由真实服务器提供。
    /// </summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// 历史读写能力由通知对象的EventNotifier明确公布，不复用变量AccessLevel。
    /// </summary>
    internal static void Install(UaServer server) => server.AddressSpace.AddNode(new UaNode(NotifierId, NodeClass.Object,
        new UaQualifiedName(1, "HistoryEventNotifier"), new UaLocalizedText("HistoryEventNotifier"),
        eventNotifier: EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite));

    /// <summary>
    /// 三条事件中修改一条、删除一条，后续验证同时核对当前字段与旧版本操作。
    /// </summary>
    internal static async Task WriteAsync(UaClient client, CancellationToken cancellationToken)
    {
        var inserted = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaMessageEncoding.EncodeExtension(new UpdateEventDetails { NodeId = NotifierId, PerformInsertReplace = PerformUpdateType.Insert,
                Filter = Filter(), EventData = new[] { Row(1, 0, "started"), Row(2, 10, "original"), Row(3, 15, "removed") } })
        }
        }, cancellationToken);
        Require(inserted, UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted);
        var replaced = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaMessageEncoding.EncodeExtension(new UpdateEventDetails { NodeId = NotifierId, PerformInsertReplace = PerformUpdateType.Replace,
                Filter = new EventFilter { SelectClauses = new[] { Field("EventId"), Field("Message") } }, EventData = new[]
                { new HistoryEventFieldList { EventFields = new[] { new UaVariant(UaBuiltInType.ByteString, new byte[] { 2 }),
                    new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("corrected")) } } } })
        }
        }, cancellationToken);
        Require(replaced, UaStatusCodes.GoodEntryReplaced);
        var deleted = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaMessageEncoding.EncodeExtension(new DeleteEventDetails { NodeId = NotifierId, EventIds = new[] { new byte[] { 3 } } })
        }
        }, cancellationToken);
        Require(deleted, UaStatusCodes.Good);
    }

    /// <summary>
    /// 原始事件与修改事件使用不同生成正文，逐字段和逐操作验证，不能用连接成功代替历史恢复。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var currentBody = await ReadAsync(client, new ReadEventDetails { StartTime = Origin, EndTime = Origin.AddSeconds(20), Filter = Filter() }, cancellationToken);
        var current = UaMessageEncoding.DecodeExtension(currentBody);
        if (current is not HistoryEvent { Events: { Length: 2 } events } || Message(events[0]) != "started" || Message(events[1]) != "corrected"
            || events[0].EventFields![1].GetDateTime() != Origin || events[1].EventFields![1].GetDateTime() != Origin.AddSeconds(10)
            || events[1].EventFields![2].GetUInt16() != 500)
            throw new InvalidOperationException("Event history current values, times or preserved severity are incorrect.");
        var rows = UaProtocolCodec.ReadHistoryEventSequence(currentBody, (index, isNull, fields) =>
        {
            if (isNull || fields.Length != 6 || index > 1
                || fields[1].GetDateTime() != Origin.AddSeconds(index * 10)
                || fields[2].GetUInt16() != 500
                || fields[3].GetLocalizedText().Text != (index == 0 ? "started" : "corrected"))
                throw new InvalidOperationException("Event history sequential fields are incorrect.");
        }, cancellationToken: cancellationToken);
        if (rows != 2) throw new InvalidOperationException("Event history sequential row count is incorrect.");
        var modified = UaMessageEncoding.DecodeExtension(await ReadAsync(client, new ReadEventDetails2
        { StartTime = Origin, EndTime = Origin.AddSeconds(20), Filter = Filter(), ReadModified = true }, cancellationToken));
        if (modified is not HistoryModifiedEvent { Events: { Length: 2 } prior, ModificationInfos: { Length: 2 } changes }
            || Message(prior[0]) != "original" || Message(prior[1]) != "removed"
            || changes[0].UpdateType != HistoryUpdateType.Replace || changes[1].UpdateType != HistoryUpdateType.Delete
            || changes[0].ModificationTime <= Origin || changes[1].ModificationTime < changes[0].ModificationTime)
            throw new InvalidOperationException("Event history modification values, operations or commit times are incorrect.");
    }

    /// <summary>
    /// 六个基础字段按明确顺序编码，未选SourceName和ReceiveTime由服务器规范化后持久保存。
    /// </summary>
    private static EventFilter Filter() => new()
    {
        SelectClauses = new[] { Field("EventId"), Field("Time"), Field("Severity"),
        Field("Message"), Field("SourceNode"), Field("EventType") }
    };

    /// <summary>
    /// 所有标准字段通过具名类型和属性标识选择，业务路径不使用裸协议数字。
    /// </summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>
    /// 固定业务EventId与来源时刻分别参与身份和排序，正文由实际生成Variant路径编码。
    /// </summary>
    private static HistoryEventFieldList Row(byte id, int second, string message) => new()
    {
        EventFields = new[]
    {
        new UaVariant(UaBuiltInType.ByteString, new byte[] { id }), UaVariant.FromDateTime(Origin.AddSeconds(second)), UaVariant.FromUInt16(500),
        new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(message)), new UaVariant(UaBuiltInType.NodeId, NotifierId),
        new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType)
    }
    };

    /// <summary>
    /// 服务级及逐事件状态逐项比较，插入和替换的Good子状态不能被笼统成功掩盖。
    /// </summary>
    private static void Require(HistoryUpdateResponse response, params uint[] expected)
    {
        if (response.Results is not { Length: 1 } results || results[0].StatusCode != UaStatusCodes.Good
            || results[0].OperationResults is not { } actual || !actual.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("Event history update results are incorrect.");
    }

    /// <summary>
    /// 事件Time由选择字段返回，Neither合法；此示例页长足以完成当前和修改两条记录。
    /// </summary>
    private static async Task<UaExtensionObject> ReadAsync(UaClient client, ReadEventDetails details, CancellationToken cancellationToken)
    {
        var response = await client.HistoryReadAsync(new HistoryReadRequest
        {
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(details),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new HistoryReadValueId { NodeId = NotifierId } }
        }, cancellationToken);
        if (response.Results is not { Length: 1 } results || results[0].StatusCode != UaStatusCodes.Good || results[0].ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("Event history read did not return the complete expected page.");
        return results[0].HistoryData;
    }

    /// <summary>
    /// Message字段以LocalizedText正文核对，保留明确的选择字段顺序。
    /// </summary>
    private static string? Message(HistoryEventFieldList value) => ((UaLocalizedText)value.EventFields![3].Value!).Text;
}
