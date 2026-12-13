using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 真实 Foundation TCP 历史服务验收，检查逐项结果、精确历史值和会话游标生命周期。
/// </summary>
public sealed class HistoryTransportTests
{
    /// <summary>
    /// 无历史权限的合法业务节点，用于证明请求抵达服务器且按权限拒绝。
    /// </summary>
    private static readonly UaNodeId DeniedId = new("NoHistory", 1);

    /// <summary>
    /// 混合类型和节点错误保持逐项结果，后继读取证明合法值已提交且非法值没有覆盖历史。
    /// </summary>
    [Test]
    public async Task NetworkUpdatesPreservePerValueErrorsAndRawModifiedResults()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await using var server = CreateServer(store, new UaHistoryOptions { PageSize = 2 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        var insert = new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20), HistoryStoreTests.Value(3, 30) }
        };
        var first = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaMessageEncoding.EncodeExtension(insert),
            UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = DeniedId, PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = new[] { HistoryStoreTests.Value(1, 99) } }),
            UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = new UaNodeId("Unknown", 1),
                PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = new[] { HistoryStoreTests.Value(1, 99) } })
        }
        }, timeout.Token);
        Assert.That(first.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good,
            UaStatusCodes.BadUserAccessDenied, UaStatusCodes.BadNodeIdUnknown }));
        Assert.That(first.Results![0].OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good }));
        var modify = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = HistoryStoreTests.NodeId, PerformInsertReplace = PerformUpdateType.Replace,
                UpdateValues = new[] { HistoryStoreTests.Value(2, 22), HistoryStoreTests.Value(1, 99) with
                    { Value = new UaVariant(UaBuiltInType.String, "wrong") }, new UaDataValue(UaVariant.FromInt32(88)) } })
        }
        }, timeout.Token);
        Assert.That(modify.Results![0].OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch, UaStatusCodes.BadInvalidTimestamp }));
        var request = ReadRequest(HistoryStoreTests.Range(0, 4));
        request.NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId },
            new HistoryReadValueId { NodeId = DeniedId }, new HistoryReadValueId { NodeId = new UaNodeId("Unknown", 1) } };
        var firstPage = await client.HistoryReadAsync(request, timeout.Token);
        Assert.That(firstPage.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good,
            UaStatusCodes.BadUserAccessDenied, UaStatusCodes.BadNodeIdUnknown }));
        var values = Decode(firstPage.Results![0]);
        Assert.That(values.DataValues!.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10, 22 }));
        Assert.That(values.DataValues!.Select(item => item.SourceTimestamp), Is.EqualTo(new[] { HistoryStoreTests.Origin.AddSeconds(1), HistoryStoreTests.Origin.AddSeconds(2) }));
        Assert.That(values.DataValues!.Select(item => item.ServerTimestamp), Is.All.Not.Null);
        var final = await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4), firstPage.Results[0].ContinuationPoint), timeout.Token);
        Assert.That(Decode(final.Results![0]).DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(30));
        Assert.That(final.Results[0].ContinuationPoint, Is.Null.Or.Empty);
        var history = await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4, modified: true)), timeout.Token);
        var modified = (HistoryModifiedData)Decode(history.Results![0]);
        Assert.That(modified.DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(20));
        Assert.That(modified.ModificationInfos!.Single().UpdateType, Is.EqualTo(HistoryUpdateType.Replace));
        Assert.That(modified.ModificationInfos![0].ModificationTime, Is.GreaterThan(HistoryStoreTests.Origin));
    }

    /// <summary>
    /// 页快照稳定，Token 不能跨会话、重复消费或绕过游标数限制；显式释放后资源可再次取得。
    /// </summary>
    [Test]
    public async Task ContinuationsEnforceSingleUseOwnershipQuotaAndStableSnapshots()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20), HistoryStoreTests.Value(3, 30));
        await using var server = CreateServer(store, new UaHistoryOptions { PageSize = 1, MaximumContinuationPoints = 1 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        await using var other = await OpenClient(endpoint, timeout.Token);
        var first = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4)), timeout.Token)).Results![0];
        Assert.That(Decode(first).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        var capacity = await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4)), timeout.Token);
        Assert.That(capacity.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        var stolen = await other.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4), first.ContinuationPoint), timeout.Token);
        Assert.That(stolen.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, HistoryStoreTests.Value(2, 222));
        var racing = await Task.WhenAll(client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4), first.ContinuationPoint), timeout.Token).AsTask(),
            client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4), first.ContinuationPoint), timeout.Token).AsTask());
        Assert.That(racing.Select(item => item.Results![0].StatusCode), Is.EquivalentTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadContinuationPointInvalid }));
        var second = racing.Single(item => item.Results![0].StatusCode == UaStatusCodes.Good).Results![0];
        Assert.That(Decode(second).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(20));
        var release = ReadRequest(new HistoryReadDetails(), second.ContinuationPoint);
        release.HistoryReadDetails = default;
        release.ReleaseContinuationPoints = true;
        Assert.That((await client.HistoryReadAsync(release, timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4), second.ContinuationPoint), timeout.Token)).Results![0].StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var fresh = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(1, 4)), timeout.Token)).Results![0];
        Assert.That(fresh.ContinuationPoint, Has.Length.EqualTo(16));
        var freshSecond = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(1, 4), fresh.ContinuationPoint), timeout.Token)).Results![0];
        Assert.That(Decode(freshSecond).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(222));
        Assert.That(freshSecond.ContinuationPoint, Has.Length.EqualTo(16));
        await client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var closed = await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4), freshSecond.ContinuationPoint), timeout.Token);
        Assert.That(closed.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That((await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 4)), timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 游标空闲期限使用单调时钟，精确到期时回收预算而不是等待下一次实际延迟。
    /// </summary>
    [TestCase(999, false)]
    [TestCase(1000, true)]
    [TestCase(1001, true)]
    public async Task ContinuationExpiryHasAnExactMonotonicBoundary(int elapsedMilliseconds, bool expired)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20));
        var clock = new HandshakeClock();
        await using var server = CreateServer(store, new UaHistoryOptions { PageSize = 1, ContinuationLifetimeSeconds = 1 }, clock);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        var first = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 3)), timeout.Token)).Results![0];
        clock.Advance(TimeSpan.FromMilliseconds(elapsedMilliseconds));
        var next = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 3), first.ContinuationPoint), timeout.Token)).Results![0];
        Assert.That(next.StatusCode, Is.EqualTo(expired ? UaStatusCodes.BadContinuationPointInvalid : UaStatusCodes.Good));
        if (!expired) Assert.That(Decode(next).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(20));
        var recovered = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 3)), timeout.Token)).Results![0];
        Assert.That(recovered.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Decode(recovered).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 关闭后迟到的 provider 结果不得交付，旧请求失败也不能清除已经创建的新会话认证。
    /// </summary>
    [Test]
    public async Task ClosingDuringProviderOpenDisposesLateReadersAndPreservesTheNewSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        var probe = new HistoryProviderProbe(store, pauseFirstOpen: true);
        await using var server = CreateServer(probe, new UaHistoryOptions { PageSize = 1, MaximumContinuationPoints = 1 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        var oldRead = client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 2)), timeout.Token).AsTask();
        await probe.Entered.WaitAsync(timeout.Token);
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.Zero);
        var oldToken = client.AuthenticationToken;
        await client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var currentToken = client.AuthenticationToken;
        Assert.That(currentToken, Is.Not.EqualTo(oldToken));
        probe.Resume();
        var failure = await Assert.ThrowsAsync<UaException>(async () => await oldRead);
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(probe.Released, Is.EqualTo(1));
        Assert.That(client.AuthenticationToken, Is.EqualTo(currentToken));
        var next = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 2)), timeout.Token)).Results![0];
        Assert.That(Decode(next).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 快照预算拒绝发生在真实 provider 打开后，释放资源且不耗尽后继空区间的游标名额。
    /// </summary>
    [Test]
    public async Task SnapshotBudgetRejectionReleasesTheOpenedReaderExactlyOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        var probe = new HistoryProviderProbe(store);
        await using var server = CreateServer(probe, new UaHistoryOptions { MaximumRetainedBytesPerSession = 1, MaximumContinuationPoints = 1 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        var refused = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 2)), timeout.Token)).Results![0];
        Assert.That(refused.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.EqualTo(1));
        var empty = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(3, 4)), timeout.Token)).Results![0];
        Assert.That(empty.StatusCode, Is.EqualTo(UaStatusCodes.GoodNoData));
        Assert.That(((HistoryData)UaMessageEncoding.DecodeExtension(empty.HistoryData)!).DataValues, Is.Empty);
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>真实修改历史读取必须计入独立审计存储，预算拒绝后仍可在同会话读取空范围。</summary>
    [TestCase(1)]
    [TestCase(16)]
    public async Task ModifiedSnapshotAuditBudgetRejectsAndReleases(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(1, count).Select(static index => HistoryStoreTests.Value(index, index)).ToArray();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        using var raw = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, count + 1));
        var budget = raw.RetainedBytes + (HistoryStoreTests.Context.UserName?.Length ?? 0) * sizeof(char);
        await store.UpdateAsync(new DeleteAtTimeDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            ReqTimes = values.Select(static value => value.SourceTimestamp!.Value).ToArray()
        }, HistoryStoreTests.Context);
        var probe = new HistoryProviderProbe(store);
        await using var server = CreateServer(probe, new UaHistoryOptions
        {
            PageSize = 1,
            MaximumContinuationPoints = 1,
            MaximumRetainedBytesPerSession = budget
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        var refused = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, count + 1, modified: true)), timeout.Token)).Results![0];
        Assert.That(refused.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(probe.Released, Is.EqualTo(1));
        var empty = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(count + 2, count + 3)), timeout.Token)).Results![0];
        Assert.That(empty.StatusCode, Is.EqualTo(UaStatusCodes.GoodNoData));
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 已经准入的页读取故障也必须归还名额和预算，同会话后继正常读取不能被永久阻塞。
    /// </summary>
    [Test]
    public async Task ProviderReadFailureReleasesItsLeaseAndKeepsTheSessionUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        var probe = new HistoryProviderProbe(store, failFirstRead: true);
        await using var server = CreateServer(probe, new UaHistoryOptions { MaximumContinuationPoints = 1 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = await OpenClient(endpoint, timeout.Token);
        var failed = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 2)), timeout.Token)).Results![0];
        Assert.That(failed.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        Assert.That(probe.Released, Is.EqualTo(1));
        var next = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 2)), timeout.Token)).Results![0];
        Assert.That(Decode(next).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 内建直接编码与外部provider独占页均须保留范围、逐值错误、皮秒和修改元数据的真实TCP合同。
    /// </summary>
    [TestCase(false, TimestampsToReturn.Source)]
    [TestCase(false, TimestampsToReturn.Server)]
    [TestCase(false, TimestampsToReturn.Both)]
    [TestCase(true, TimestampsToReturn.Source)]
    [TestCase(true, TimestampsToReturn.Server)]
    [TestCase(true, TimestampsToReturn.Both)]
    public async Task DataPageEncodingPreservesReadOptions(bool modified, TimestampsToReturn timestamps)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(1, 3).Select(static index => HistoryStoreTests.Value(index, index) with
        {
            Value = new UaVariant(UaBuiltInType.Int32, new[] { index * 10, index * 10 + 1, index * 10 + 2 }, true),
            SourcePicoseconds = (ushort)(index + 1),
            ServerPicoseconds = (ushort)(index + 2)
        }).ToArray();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        if (modified) await HistoryStoreTests.Update(store, PerformUpdateType.Replace, values);
        foreach (var external in new[] { false, true })
        {
            IUaHistoryStore provider = external ? new HistoryProviderProbe(store) : store;
            await using var server = new UaServer { HistoryStore = provider, HistoryOptions = new UaHistoryOptions { PageSize = 2 } };
            server.AddressSpace.AddNode(new UaNode(HistoryStoreTests.NodeId, NodeClass.Variable, new UaQualifiedName(1, "HistoryArray"),
                new UaLocalizedText("HistoryArray"), UaNodeIds.Int32, values[0], valueRank: UaValueRanks.OneDimension,
                options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead, Historizing = true }));
            var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
            await server.StartAsync(endpoint, timeout.Token);
            await using var client = await OpenClient(endpoint, timeout.Token);
            var request = ReadRequest(HistoryStoreTests.Range(0, 4, modified: modified));
            request.TimestampsToReturn = timestamps;
            request.NodesToRead = new[]
            {
                new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId, IndexRange = "1:2" },
                new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId, IndexRange = "9" },
                new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId, DataEncoding = new UaQualifiedName(1, "Unsupported") }
            };
            var response = await client.HistoryReadAsync(request, timeout.Token);
            var results = response.Results!;
            Assert.That(results.Select(static result => result.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
            var first = Decode(results[0]);
            Assert.That(first.DataValues, Has.Length.EqualTo(2));
            Assert.That((int[])first.DataValues![0].Value!.Value.Value!, Is.EqualTo(new[] { 11, 12 }));
            Assert.That((int[])first.DataValues[1].Value!.Value.Value!, Is.EqualTo(new[] { 21, 22 }));
            Assert.That(first.DataValues[0].SourceTimestamp, Is.EqualTo(timestamps == TimestampsToReturn.Server ? null : values[0].SourceTimestamp));
            Assert.That(first.DataValues[0].ServerTimestamp, Is.EqualTo(timestamps == TimestampsToReturn.Source ? null : values[0].ServerTimestamp));
            Assert.That(first.DataValues[0].SourcePicoseconds, Is.EqualTo(timestamps == TimestampsToReturn.Server ? 0 : values[0].SourcePicoseconds));
            Assert.That(first.DataValues[0].ServerPicoseconds, Is.EqualTo(timestamps == TimestampsToReturn.Source ? 0 : values[0].ServerPicoseconds));
            Assert.That(Decode(results[1]).DataValues!.Select(static value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.BadIndexRangeNoData));
            Assert.That(Decode(results[2]).DataValues!.Select(static value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.BadDataEncodingUnsupported));
            var next = ReadRequest(HistoryStoreTests.Range(0, 4, modified: modified), results[0].ContinuationPoint);
            next.TimestampsToReturn = timestamps;
            next.NodesToRead![0].IndexRange = "1:2";
            var last = (await client.HistoryReadAsync(next, timeout.Token)).Results![0];
            Assert.That((int[])Decode(last).DataValues!.Single().Value!.Value.Value!, Is.EqualTo(new[] { 31, 32 }));
            Assert.That(last.ContinuationPoint, Is.Null.Or.Empty);
            Assert.That((int[])first.DataValues[0].Value!.Value.Value!, Is.EqualTo(new[] { 11, 12 }));
            if (modified)
            {
                var changes = ((HistoryModifiedData)first).ModificationInfos!;
                Assert.That(changes.Select(static change => change.UserName), Is.All.EqualTo(HistoryStoreTests.Context.UserName));
                Assert.That(changes.Select(static change => change.ModificationTime), Is.All.EqualTo(HistoryStoreTests.Context.ModificationTime));
                Assert.That(changes.Select(static change => change.UpdateType), Is.All.EqualTo(HistoryUpdateType.Replace));
            }
        }
    }

    /// <summary>
    /// 超过单段的大历史页通过真实TCP传输后，关闭连接和后续存储更新均不能覆盖已交付字节串。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task LargeHistoryPagesRemainOwnedAfterConnectionCloses(bool modified)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        const int payloadLength = 48 * 1024;
        var values = Enumerable.Range(1, 4).Select(static index => HistoryStoreTests.Value(index, index) with
        { Value = new UaVariant(UaBuiltInType.ByteString, Enumerable.Repeat((byte)index, payloadLength).ToArray()) }).ToArray();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        if (modified) await HistoryStoreTests.Update(store, PerformUpdateType.Replace, values);
        await using var server = new UaServer { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = 2 } };
        server.AddressSpace.AddNode(new UaNode(HistoryStoreTests.NodeId, NodeClass.Variable, new UaQualifiedName(1, "HistoryBytes"),
            new UaLocalizedText("HistoryBytes"), UaNodeIds.ByteString, values[0],
            options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead, Historizing = true }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        UaHistoryValues retained;
        await using (var client = await OpenClient(endpoint, timeout.Token))
        {
            var first = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 5, modified: modified)), timeout.Token)).Results![0];
            retained = Decode(first).DataValues!;
            var last = (await client.HistoryReadAsync(ReadRequest(HistoryStoreTests.Range(0, 5, modified: modified), first.ContinuationPoint), timeout.Token)).Results![0];
            Assert.That(Decode(last).DataValues, Has.Length.EqualTo(2));
            Assert.That(last.ContinuationPoint, Is.Null.Or.Empty);
        }
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, values.Select(static value => value with
        { Value = new UaVariant(UaBuiltInType.ByteString, new byte[payloadLength]) }).ToArray());
        Assert.That(retained, Has.Length.EqualTo(2));
        for (var index = 0; index < retained.Length; index++)
        {
            var bytes = (byte[])retained[index].Value!.Value.Value!;
            Assert.That(bytes, Has.Length.EqualTo(payloadLength));
            Assert.That(bytes, Is.All.EqualTo((byte)(index + 1)));
        }
    }

    /// <summary>同一修改历史页的私有快照可复用，关闭会话后两份响应仍能各自发布、修改和重读原始字节。</summary>
    [Test]
    public async Task RepeatedModifiedPageSharesPrivateBytesAndPublishesIndependentBodies()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var store = new UaMemoryHistoryStore();
        var values = Enumerable.Range(1, 512).Select(static index => HistoryStoreTests.Value(index, index)).ToArray();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace, values);
        await using var server = CreateServer(store, new UaHistoryOptions { PageSize = 2048 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        UaExtensionObject first, second;
        await using (var client = await OpenClient(endpoint, timeout.Token))
        {
            var request = ReadRequest(HistoryStoreTests.Range(0, 513, modified: true));
            first = (await client.HistoryReadAsync(request, timeout.Token)).Results![0].HistoryData;
            second = (await client.HistoryReadAsync(request, timeout.Token)).Results![0].HistoryData;
        }
        Assert.That(second.EncodedBody!.Value.Equals(first.EncodedBody!.Value), Is.True, "The identical page should share private wire storage.");
        var model = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(first)!;
        Assert.That(model.DataValues, Has.Length.EqualTo(values.Length));
        var original = model.DataValues![0];
        model.DataValues[0] = original with { Value = UaVariant.FromInt32(-37) };
        var changed = UaMessageEncoding.EncodeExtension(model).Body!;
        Assert.That(first.Body, Is.Not.SameAs(second.Body));
        Assert.That(first.Body, Is.EqualTo(second.Body));
        var shallow = first;
        changed.CopyTo(first.Body!, 0);
        Assert.That(shallow.Body, Is.SameAs(first.Body));
        Assert.That(((HistoryModifiedData)UaMessageEncoding.DecodeExtension(shallow)!).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(-37));
        Assert.That(((HistoryModifiedData)UaMessageEncoding.DecodeExtension(second)!).DataValues![0], Is.EqualTo(original));
    }

    /// <summary>
    /// 建立真实业务节点并显式启用历史位；当前值访问能力与归档能力分别配置。
    /// </summary>
    private static UaServer CreateServer(IUaHistoryStore store, UaHistoryOptions options, TimeProvider? timeProvider = null)
    {
        var server = new UaServer(timeProvider: timeProvider) { HistoryStore = store, HistoryOptions = options };
        server.AddressSpace.AddNode(new UaNode(HistoryStoreTests.NodeId, NodeClass.Variable, new UaQualifiedName(1, "HistoryValue"),
            new UaLocalizedText("HistoryValue"), UaNodeIds.Int32, HistoryStoreTests.Value(0, 0), options: new UaNodeOptions
            { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite, Historizing = true }));
        server.AddressSpace.AddNode(new UaNode(DeniedId, NodeClass.Variable, new UaQualifiedName(1, "NoHistory"),
            new UaLocalizedText("NoHistory"), UaNodeIds.Int32, HistoryStoreTests.Value(0, 0)));
        return server;
    }

    /// <summary>
    /// 客户端资源在握手失败时也归本测试回收，不将半初始化连接留给后继测试。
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
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 通过标准 HistoryReadDetails 扩展编码发起读取，不绕过实际客户端分派。
    /// </summary>
    private static HistoryReadRequest ReadRequest(HistoryReadDetails details, byte[]? token = null) => new()
    {
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(details),
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId, ContinuationPoint = token } }
    };

    /// <summary>
    /// 正文经静态生成 codec 解码，错误状态不能被当作空数组继续通过。
    /// </summary>
    private static HistoryData Decode(HistoryReadResult result)
    {
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return (HistoryData)UaMessageEncoding.DecodeExtension(result.HistoryData)!;
    }
}
