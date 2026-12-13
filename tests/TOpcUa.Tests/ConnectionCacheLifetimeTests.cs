using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>历史续点属于逻辑会话，断线后应释放物理连接及其解码缓存。</summary>
public sealed class ConnectionCacheLifetimeTests
{
    /// <summary>保留可恢复的历史页时，空缓存与大量短身份缓存均随旧连接释放。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public async Task OfflineHistoryDoesNotRetainTheClosedConnection(bool populateCache)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20));
        await using var server = new UaServer { HistoryStore = store, HistoryOptions = new() { PageSize = 1 } };
        server.AddressSpace.AddNode(new(HistoryStoreTests.NodeId, NodeClass.Variable, new(1, "History"), default,
            UaNodeIds.Int32, HistoryStoreTests.Value(0, 0), options: new()
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead,
                Historizing = true
            }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = new HistoryReadRequest
        {
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 3)),
            TimestampsToReturn = TimestampsToReturn.Source,
            NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId } }
        };
        var first = (await client.HistoryReadAsync(request, timeout.Token)).Results!.Single();
        Assert.That(first.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        if (populateCache)
        {
            var response = await client.ReadAsync(new()
            {
                NodesToRead = Enumerable.Range(0, 1000)
                .Select(static index => new ReadValueId { NodeId = new("offline-cache-" + index, 1), AttributeId = UaAttributeIds.Value }).ToArray()
            }, timeout.Token);
            Assert.That(response.Results!.Select(static value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        }
        using var recovery = client.CaptureSessionRecovery();
        var session = server.FindSession(client.AuthenticationToken);
        var connection = ObserveConnection(session);
        await client.DisposeAsync();
        while (session.Connection != null) await Task.Delay(10, timeout.Token);
        for (var attempt = 0; attempt < 10 && connection.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10, timeout.Token);
        }
        Assert.That(connection.IsAlive, Is.False);
        Assert.That(session.History, Is.Not.Null);
        Assert.That(server.HasSession(recovery.Metadata.AuthenticationToken), Is.True);
        await using var next = new UaClient();
        await next.ConnectAsync(endpoint, timeout.Token);
        await next.RecoverSessionAsync(recovery, timeout.Token);
        request.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var second = (await next.HistoryReadAsync(request, timeout.Token)).Results!.Single();
        Assert.That(second.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var data = (HistoryData)UaMessageEncoding.DecodeExtension(second.HistoryData)!;
        Assert.That(data.DataValues!.Single().Value!.Value.GetInt32(), Is.EqualTo(20));
        Assert.That(second.ContinuationPoint, Is.Null.Or.Empty);
    }

    /// <summary>弱引用创建在独立栈帧中，测试自身不延长被观察连接的寿命。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ObserveConnection(UaServerSession session) => new(session.Connection!);
}
