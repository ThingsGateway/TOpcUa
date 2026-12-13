using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 经真实Foundation TCP核对事件历史正文、逐项结果、通知权限与会话续点，生成消息不另写旁路格式。
/// </summary>
public sealed class HistoryEventTransportTests
{
    /// <summary>
    /// 只订阅实时事件的对象用于证明历史权限按EventNotifier单独判断。
    /// </summary>
    private static readonly UaNodeId DeniedId = new("RealtimeEventsOnly", 1);

    /// <summary>
    /// 真实网络行错误不覆盖旧事件，读取使用HistoryEvent并允许Neither，旧版本使用HistoryModifiedEvent携带准确操作。
    /// </summary>
    [Test]
    public async Task GeneratedEventServicesPreservePerRowResultsPagesAndModificationPayloads()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await using var server = HistoryEventTests.Server(store);
        server.AddressSpace.AddNode(new UaNode(DeniedId, NodeClass.Object, new UaQualifiedName(1, "RealtimeEventsOnly"),
            new UaLocalizedText("RealtimeEventsOnly"), eventNotifier: EventNotifierType.SubscribeToEvents));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        var wrong = HistoryEventTests.Row(9, 1, 100, "wrong");
        wrong.EventFields![2] = UaVariant.FromInt32(100);
        var update = new UpdateEventDetails
        {
            NodeId = HistoryEventTests.NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = HistoryEventTests.Filter(),
            EventData = new[] { HistoryEventTests.Row(1, 1, 500, "one"), wrong, HistoryEventTests.Row(2, 2, 800, "two") }
        };
        var inserted = await client.HistoryUpdateAsync(new HistoryUpdateRequest { HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(update) } }, timeout.Token);
        Assert.That(inserted.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(inserted.Results[0].OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted, UaStatusCodes.BadTypeMismatch, UaStatusCodes.GoodEntryInserted }));
        var request = Request(HistoryEventTests.Details());
        var first = (await client.HistoryReadAsync(request, timeout.Token)).Results![0];
        Assert.That(first.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(HistoryEventTests.Message(((HistoryEvent)UaMessageEncoding.DecodeExtension(first.HistoryData)!).Events!.Single()), Is.EqualTo("one"));
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        await HistoryEventTests.Update(store, server, PerformUpdateType.Replace, HistoryEventTests.Row(2, 2, 800, "later"));
        request.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var second = (await client.HistoryReadAsync(request, timeout.Token)).Results![0];
        Assert.That(HistoryEventTests.Message(((HistoryEvent)UaMessageEncoding.DecodeExtension(second.HistoryData)!).Events!.Single()), Is.EqualTo("two"));
        Assert.That(second.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That((await client.HistoryReadAsync(request, timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var mixed = Request(HistoryEventTests.Details());
        mixed.NodesToRead = new[] { new HistoryReadValueId { NodeId = DeniedId }, new HistoryReadValueId { NodeId = HistoryEventTests.NotifierId } };
        var permissions = await client.HistoryReadAsync(mixed, timeout.Token);
        Assert.That(permissions.Results!.Select(result => result.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadHistoryOperationUnsupported, UaStatusCodes.Good }));
        var modified = (await client.HistoryReadAsync(Request(new ReadEventDetails2
        {
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(20),
            Filter = HistoryEventTests.Filter(),
            ReadModified = true
        }), timeout.Token)).Results![0];
        var body = (HistoryModifiedEvent)UaMessageEncoding.DecodeExtension(modified.HistoryData)!;
        Assert.That(HistoryEventTests.Message(body.Events!.Single()), Is.EqualTo("two"));
        Assert.That(body.ModificationInfos!.Single().UpdateType, Is.EqualTo(HistoryUpdateType.Replace));
        var deleted = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(
            new DeleteEventDetails { NodeId = HistoryEventTests.NotifierId, EventIds = new[] { new byte[] { 1 }, new byte[] { 77 } } }) }
        }, timeout.Token);
        Assert.That(deleted.Results![0].OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNoEntryExists }));
    }

    /// <summary>
    /// 无效过滤、跨会话Token与显式释放分别拒绝；后继合法查询必须实际交付准确事件而非仅保持连接。
    /// </summary>
    [Test]
    public async Task InvalidEventQueriesAndForeignContinuationsRecoverToAnExactFreshRead()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await using var server = HistoryEventTests.Server(store);
        await HistoryEventTests.Update(store, server, PerformUpdateType.Insert, HistoryEventTests.Row(1, 1, 500, "one"), HistoryEventTests.Row(2, 2, 900, "two"));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        await using var foreign = await OpenClient(endpoint, timeout.Token);
        var invalid = HistoryEventTests.Details();
        invalid.Filter.SelectClauses = new[] { HistoryEventTests.Field("Undeclared") };
        Assert.That((await client.HistoryReadAsync(Request(invalid), timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        var first = (await client.HistoryReadAsync(Request(HistoryEventTests.Details()), timeout.Token)).Results![0];
        var continuation = Request(HistoryEventTests.Details());
        continuation.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        Assert.That((await foreign.HistoryReadAsync(continuation, timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        continuation.ReleaseContinuationPoints = true;
        var released = (await client.HistoryReadAsync(continuation, timeout.Token)).Results![0];
        Assert.That(released.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        continuation.ReleaseContinuationPoints = false;
        Assert.That((await client.HistoryReadAsync(continuation, timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var fresh = (await client.HistoryReadAsync(Request(HistoryEventTests.Details()), timeout.Token)).Results![0];
        Assert.That(HistoryEventTests.Message(((HistoryEvent)UaMessageEncoding.DecodeExtension(fresh.HistoryData)!).Events!.Single()), Is.EqualTo("one"));
    }

    /// <summary>
    /// 事件游标预算覆盖独占字段快照，拒绝后原会话仍能读取无需历史快照的当前值。
    /// </summary>
    [Test]
    public async Task EventSnapshotBudgetRejectsBeforeDeliveryAndKeepsTheSessionUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await using var model = HistoryEventTests.Server(store);
        await HistoryEventTests.Update(store, model, PerformUpdateType.Insert, HistoryEventTests.Row(1, 1, 500, "one"));
        using var snapshot = await store.OpenEventReaderAsync(HistoryEventTests.NotifierId, HistoryEventTests.Details(), model.AddressSpace);
        await using var server = HistoryEventTests.Server(store, new UaHistoryOptions { MaximumRetainedBytesPerSession = snapshot.RetainedBytes - 1 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        var rejected = (await client.HistoryReadAsync(Request(HistoryEventTests.Details()), timeout.Token)).Results![0];
        Assert.That(rejected.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(rejected.ContinuationPoint, Is.Null.Or.Empty);
        var current = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = HistoryEventTests.NotifierId, AttributeId = UaAttributeIds.EventNotifier } }
        }, timeout.Token);
        Assert.That(current.Results, Has.Length.EqualTo(1));
        Assert.That(current.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(current.Results[0].Value!.Value.GetByte(), Is.EqualTo((byte)(EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite)));
    }

    /// <summary>
    /// 修改事件的大页跨越正文分段和TCP帧后，事件字段、平行修改信息及续点快照均保持独立有效。
    /// </summary>
    [TestCase(2)]
    [TestCase(4)]
    public async Task LargeModifiedEventPagesPreserveSnapshotAfterClose(int pageSize)
    {
        const int count = 4;
        const int messageLength = 40 * 1024;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await using var server = HistoryEventTests.Server(store, new UaHistoryOptions { PageSize = pageSize });
        var messages = Enumerable.Range(0, count).Select(static index => new string((char)('a' + index), messageLength)).ToArray();
        var originals = Enumerable.Range(0, count).Select(index => HistoryEventTests.Row((byte)(index + 1), index + 1,
            (ushort)(500 + index), messages[index])).ToArray();
        var inserted = await HistoryEventTests.Update(store, server, PerformUpdateType.Insert, originals);
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.GoodEntryInserted));
        var replacements = Enumerable.Range(0, count).Select(static index => HistoryEventTests.Row((byte)(index + 1), index + 1,
            (ushort)(600 + index), "replaced")).ToArray();
        var replaced = await HistoryEventTests.Update(store, server, PerformUpdateType.Replace, replacements);
        Assert.That(replaced.OperationResults, Is.All.EqualTo(UaStatusCodes.GoodEntryReplaced));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var retained = new List<UaExtensionObject>();
        await using (var client = await OpenClient(endpoint, timeout.Token))
        {
            var request = Request(new ReadEventDetails2
            {
                StartTime = HistoryStoreTests.Origin,
                EndTime = HistoryStoreTests.Origin.AddSeconds(20),
                Filter = HistoryEventTests.Filter(),
                ReadModified = true
            });
            var received = 0;
            while (true)
            {
                var result = (await client.HistoryReadAsync(request, timeout.Token)).Results!.Single();
                Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(result.HistoryData.EncodingId, Is.EqualTo(new UaNodeId(UaBinaryEncodingIds.HistoryModifiedEvent)));
                retained.Add(result.HistoryData);
                received += pageSize;
                if (received == count)
                {
                    Assert.That(result.ContinuationPoint, Is.Null.Or.Empty);
                    break;
                }
                Assert.That(received, Is.LessThan(count));
                Assert.That(result.ContinuationPoint, Has.Length.EqualTo(16));
                request.NodesToRead![0].ContinuationPoint = result.ContinuationPoint;
                var newer = await HistoryEventTests.Update(store, server, PerformUpdateType.Replace, replacements);
                Assert.That(newer.OperationResults, Is.All.EqualTo(UaStatusCodes.GoodEntryReplaced));
            }
        }
        var decoded = retained.Select(static body => (HistoryModifiedEvent)UaMessageEncoding.DecodeExtension(body)!).ToArray();
        Assert.That(decoded, Has.Length.EqualTo(count / pageSize));
        foreach (var page in decoded)
        {
            Assert.That(page.Events, Has.Length.EqualTo(pageSize));
            Assert.That(page.ModificationInfos, Has.Length.EqualTo(pageSize));
        }
        var rows = decoded.SelectMany(static page => page.Events!).ToArray();
        var changes = decoded.SelectMany(static page => page.ModificationInfos!).ToArray();
        Assert.That(rows, Has.Length.EqualTo(count));
        for (var index = 0; index < count; index++)
        {
            Assert.That(HistoryEventTests.Message(rows[index]), Is.EqualTo(messages[index]));
            Assert.That(rows[index].EventFields![0].Value, Is.EqualTo(new[] { (byte)(index + 1) }));
            Assert.That(rows[index].EventFields![1].GetDateTime(), Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(index + 1)));
            Assert.That(rows[index].EventFields![2].GetUInt16(), Is.EqualTo((ushort)(500 + index)));
            Assert.That(changes[index].UserName, Is.EqualTo(HistoryStoreTests.Context.UserName));
            Assert.That(changes[index].ModificationTime, Is.EqualTo(HistoryStoreTests.Context.ModificationTime));
            Assert.That(changes[index].UpdateType, Is.EqualTo(HistoryUpdateType.Replace));
        }
    }

    /// <summary>
    /// 事件时标由选择字段控制，标准TimestampsToReturn.Neither不删除Time字段，也不改变事件正文类型。
    /// </summary>
    private static HistoryReadRequest Request(ReadEventDetails details) => new()
    {
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(details),
        TimestampsToReturn = TimestampsToReturn.Neither,
        NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryEventTests.NotifierId } }
    };

    /// <summary>
    /// 只有完成真实连接与会话激活才返回，异常时释放本次客户端所属连接。
    /// </summary>
    private static async Task<UaClient> OpenClient(string endpoint, CancellationToken cancellationToken)
    {
        var client = new UaClient();
        try
        {
            await client.ConnectAsync(endpoint, cancellationToken);
            await client.OpenSessionAsync(cancellationToken);
            return client;
        }
        catch { await client.DisposeAsync(); throw; }
    }
}
