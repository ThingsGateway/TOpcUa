using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TCP覆盖对象和视图事件历史能力的动态撤回、在途快照、续点释放和恢复。</summary>
public sealed class NodeEventHistoryAttributeTests
{
    /// <summary>业务历史源独立于标准命名空间，所有行使用同一个真实SourceNode。</summary>
    private static readonly UaNodeId Source = new("mutable-history-events", 1);

    /// <summary>历史读写能力必须分别生效，清除写位不撤回合法读取，旧续点不能在恢复后复活。</summary>
    [TestCase(NodeClass.Object)]
    [TestCase(NodeClass.View)]
    public async Task EventHistoryCapabilitiesControlReadsUpdatesAndContinuations(NodeClass nodeClass)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var store = new UaMemoryHistoryStore();
        var probe = new HistoryProviderProbe(store);
        await using var server = CreateServer(probe, nodeClass);
        await Seed(store, server, 1, 2);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var first = await Read(client, timeout.Token);
        Assert.That(Messages(first), Is.EqualTo(new[] { "event-1" }));
        Assert.That(first.ContinuationPoint, Is.Not.Null.And.Not.Empty);
        Assert.That(probe.Released, Is.Zero);
        await SetCapabilities(client, EventNotifierType.HistoryWrite, timeout.Token);
        var denied = await Read(client, timeout.Token, first.ContinuationPoint);
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationUnsupported));
        Assert.That(denied.HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(denied.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(probe.Released, Is.EqualTo(1));
        Assert.That((await Read(client, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationUnsupported));
        Assert.That(probe.Opened, Is.EqualTo(1));
        await SetCapabilities(client, EventNotifierType.HistoryRead, timeout.Token);
        Assert.That((await Read(client, timeout.Token, first.ContinuationPoint)).StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var update = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
            { UaMessageEncoding.EncodeExtension(Update(3)) }
        }, timeout.Token);
        Assert.That(update.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationUnsupported));
        using (var unchanged = await store.OpenEventReaderAsync(Source, HistoryEventTests.Details(), server.AddressSpace, timeout.Token))
            Assert.That((await unchanged.ReadAsync(10, timeout.Token)).Events!.Select(HistoryEventTests.Message), Is.EqualTo(new[] { "event-1", "event-2" }));
        await SetCapabilities(client, EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite, timeout.Token);
        update = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
            { UaMessageEncoding.EncodeExtension(Update(3)) }
        }, timeout.Token);
        Assert.That(update.Results!.Single().OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted }));
        var restored = await Read(client, timeout.Token);
        Assert.That(Messages(restored), Is.EqualTo(new[] { "event-1" }));
        var second = await Read(client, timeout.Token, restored.ContinuationPoint);
        Assert.That(Messages(second), Is.EqualTo(new[] { "event-2" }));
        var third = await Read(client, timeout.Token, second.ContinuationPoint);
        Assert.That(Messages(third), Is.EqualTo(new[] { "event-3" }));
        Assert.That(third.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>底层真实快照或页面取得后撤回能力，迟到数据被丢弃且释放；恢复仍能重新读取完整事件。</summary>
    [TestCase(NodeClass.Object, false)]
    [TestCase(NodeClass.Object, true)]
    [TestCase(NodeClass.View, false)]
    [TestCase(NodeClass.View, true)]
    public async Task EventHistoryRevocationRejectsAndReleasesLateSnapshots(NodeClass nodeClass, bool page)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var store = new UaMemoryHistoryStore();
        var probe = new HistoryProviderProbe(store, pauseFirstOpen: !page, pauseFirstRead: page);
        await using var server = CreateServer(probe, nodeClass);
        await Seed(store, server, 1);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var pending = Read(client, timeout.Token);
        await probe.Entered.WaitAsync(timeout.Token);
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.Zero);
        await SetCapabilities(client, default, timeout.Token);
        probe.Resume();
        var rejected = await pending;
        Assert.That(rejected.StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationUnsupported));
        Assert.That(rejected.HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(rejected.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(probe.Released, Is.EqualTo(1));
        await SetCapabilities(client, EventNotifierType.HistoryRead, timeout.Token);
        Assert.That(Messages(await Read(client, timeout.Token)), Is.EqualTo(new[] { "event-1" }));
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>本夹具没有角色授权上下文，静态事件能力仍必须在所有交付边界生效。</summary>
    private static UaServer CreateServer(IUaHistoryStore store, NodeClass nodeClass)
    {
        var server = new UaServer { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = 1 } };
        server.AddressSpace.AddNode(new UaNode(Source, nodeClass, new UaQualifiedName(1, "Events"), default,
            eventNotifier: EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite,
            options: new UaNodeOptions { WriteMask = (uint)AttributeWriteMask.EventNotifier, UserWriteMask = (uint)AttributeWriteMask.EventNotifier }));
        return server;
    }

    /// <summary>预置数据也使用生产事件校验和实际归档，不以固定页面代替底层行为。</summary>
    private static async Task Seed(UaMemoryHistoryStore store, UaServer server, params byte[] ids)
    {
        foreach (var id in ids)
            Assert.That((await store.UpdateEventsAsync(Update(id), HistoryStoreTests.Context, server.AddressSpace)).OperationResults,
                Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted }));
    }

    /// <summary>每次修改拥有独立行，SourceNode准确指向本用例的对象或视图。</summary>
    private static UpdateEventDetails Update(byte id)
    {
        var row = HistoryEventTests.Row(id, id, 100, "event-" + id);
        row.EventFields![4] = new UaVariant(UaBuiltInType.NodeId, Source);
        return new UpdateEventDetails
        {
            NodeId = Source,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = HistoryEventTests.Filter(),
            EventData = new[] { row }
        };
    }

    /// <summary>能力修改经真实标准Write服务确认成功，不直接替换生产节点状态。</summary>
    private static async Task SetCapabilities(UaClient client, EventNotifierType capabilities, CancellationToken cancellationToken)
        => Assert.That((await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
            { NodeId = Source, AttributeId = UaAttributeIds.EventNotifier, Value = new UaDataValue(UaVariant.FromByte((byte)capabilities)) } }
        },
            cancellationToken)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));

    /// <summary>首次读取和续点均经过线上历史服务，相同的过滤与时标合同使Token身份可验证。</summary>
    private static async Task<HistoryReadResult> Read(UaClient client, CancellationToken cancellationToken, byte[]? continuation = null)
        => (await client.HistoryReadAsync(new HistoryReadRequest
        {
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryEventTests.Details()),
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new HistoryReadValueId { NodeId = Source, ContinuationPoint = continuation } }
        },
            cancellationToken)).Results!.Single();

    /// <summary>期望消息取自标准HistoryEvent正文，先核对逐项状态以免空结果掩盖服务拒绝。</summary>
    private static string?[] Messages(HistoryReadResult result)
    {
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return ((HistoryEvent)UaMessageEncoding.DecodeExtension(result.HistoryData)!).Events!.Select(HistoryEventTests.Message).ToArray();
    }
}
