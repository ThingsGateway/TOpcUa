using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过事件存储验证标准缺省值的补齐、部分替换和交付所有权，防止共享固定值改变归档语义。
/// </summary>
public sealed class HistoryEventNormalizationTests
{
    /// <summary>
    /// 省略的可选字段和显式空字段都按本条记录补齐，替换只影响指定字段，后续读取保持独占身份。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StandardDefaultsAndPartialReplacementKeepOwnedRecord(bool includeNullFields)
    {
        using var store = new UaMemoryHistoryStore();
        await using var server = HistoryEventTests.Server(store);
        var names = new[] { "EventId", "EventType", "Time", "SourceNode", "SourceName", "ReceiveTime", "Message", "Severity" };
        var selection = names.Select(static name => HistoryEventTests.Field(name)).ToArray();
        var supplied = includeNullFields ? selection : selection[..3];
        var values = new UaVariant[supplied.Length];
        values[0] = HistoryEventTests.Id(1);
        var inserted = await store.UpdateEventsAsync(new UpdateEventDetails
        {
            NodeId = HistoryEventTests.NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = new EventFilter { SelectClauses = supplied },
            EventData = new[] { new HistoryEventFieldList { EventFields = values } }
        }, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(inserted.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(inserted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted }));
        var query = new ReadEventDetails
        {
            StartTime = HistoryStoreTests.Context.ModificationTime.AddSeconds(-1),
            EndTime = HistoryStoreTests.Context.ModificationTime.AddSeconds(1),
            Filter = new EventFilter { SelectClauses = selection }
        };
        using var originalReader = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, query, server.AddressSpace);
        var original = (await originalReader.ReadAsync(1)).Events!.Single().EventFields!;
        Assert.That(original[0].Value, Is.EqualTo(new byte[] { 1 }));
        Assert.That(original[1].Value, Is.EqualTo(UaNodeIds.BaseEventType));
        Assert.That(original[2].GetDateTime(), Is.EqualTo(HistoryStoreTests.Context.ModificationTime));
        Assert.That(original[3].Value, Is.EqualTo(HistoryEventTests.NotifierId));
        Assert.That(original[4].Value, Is.EqualTo(string.Empty));
        Assert.That(original[5].GetDateTime(), Is.EqualTo(HistoryStoreTests.Context.ModificationTime));
        Assert.That(original[6].Value, Is.EqualTo(new UaLocalizedText(string.Empty)));
        Assert.That(original[7].GetUInt16(), Is.EqualTo(UaEvent.MinimumSeverity));
        ((byte[])original[0].Value!)[0] = byte.MaxValue;
        var replaced = await store.UpdateEventsAsync(new UpdateEventDetails
        {
            NodeId = HistoryEventTests.NotifierId,
            PerformInsertReplace = PerformUpdateType.Replace,
            Filter = new EventFilter { SelectClauses = new[] { selection[0], selection[6] } },
            EventData = new[] { new HistoryEventFieldList { EventFields = new[]
            {
                HistoryEventTests.Id(1), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("replaced", "en"))
            } } }
        }, HistoryStoreTests.Context, server.AddressSpace);
        Assert.That(replaced.OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryReplaced }));
        using var currentReader = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, query, server.AddressSpace);
        var current = (await currentReader.ReadAsync(1)).Events!.Single().EventFields!;
        Assert.That(current[0].Value, Is.EqualTo(new byte[] { 1 }));
        Assert.That(current[1].Value, Is.EqualTo(UaNodeIds.BaseEventType));
        Assert.That(current[2].GetDateTime(), Is.EqualTo(HistoryStoreTests.Context.ModificationTime));
        Assert.That(current[3].Value, Is.EqualTo(HistoryEventTests.NotifierId));
        Assert.That(current[6].Value, Is.EqualTo(new UaLocalizedText("replaced", "en")));
        Assert.That(original[6].Value, Is.EqualTo(new UaLocalizedText(string.Empty)));
    }
}
