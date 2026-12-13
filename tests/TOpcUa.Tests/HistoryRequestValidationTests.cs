using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>整体历史校验与单节点错误具有不同故障范围，并保留既有续点和后继合法请求。</summary>
public sealed class HistoryRequestValidationTests
{
    /// <summary>测试节点与拒绝节点使用各自稳定业务身份。</summary>
    private static readonly UaNodeId Accepted = new("external-accepted", 1), Denied = new("external-denied", 1);

    /// <summary>合法多节点请求有单项失败时保留成功项；整体无效不创建游标也不消费旧续点。</summary>
    [Test]
    public async Task WholeRequestFailurePreservesItemErrorsAndExistingContinuations()
    {
        using var inner = new UaMemoryHistoryStore();
        await Insert(inner);
        var provider = new ValidatingHistoryStore(inner) { Denied = Denied };
        await using var server = Server(provider);
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        var first = await history.ReadAsync(Request(false, null, true), default);
        Assert.That(provider.Validations, Is.EqualTo(1));
        Assert.That(first.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadNotReadable));
        Assert.That(first.Results[0].ContinuationPoint, Is.Not.Empty);
        var token = first.Results[0].ContinuationPoint;
        var before = provider.Opened;
        var invalid = Request(true);
        var error = await Assert.ThrowsAsync<UaException>(async () => await history.ReadAsync(invalid, default));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationInvalid));
        Assert.That(provider.Opened, Is.EqualTo(before));
        var next = await history.ReadAsync(Request(false, token), default);
        Assert.That(provider.Validations, Is.EqualTo(2));
        Assert.That(next.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(((HistoryData)UaMessageEncoding.DecodeExtension(next.Results[0].HistoryData)!).DataValues![0].Value!.Value.GetInt32(), Is.EqualTo(1));
        var release = new HistoryReadRequest
        {
            ReleaseContinuationPoints = true,
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = [new() { NodeId = Accepted, ContinuationPoint = next.Results[0].ContinuationPoint }]
        };
        await history.ReadAsync(release, default);
        Assert.That(provider.Validations, Is.EqualTo(2));
        Assert.That((await history.ReadAsync(Request(false), default)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>同一行为经过真实TCP返回ServiceFault，随后合法业务仍可运行。</summary>
    [Test]
    public async Task ValidationAppearsAsServiceFaultOnRealTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var inner = new UaMemoryHistoryStore();
        await Insert(inner);
        var provider = new ValidatingHistoryStore(inner) { Denied = Denied };
        await using var server = Server(provider);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = "opc.tcp://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.HistoryReadAsync(Request(true), timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationInvalid));
        var good = await client.HistoryReadAsync(Request(false, null, true), timeout.Token);
        Assert.That(good.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(good.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(good.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadNotReadable));
    }

    /// <summary>校验取消发生在新游标分配之前，已有会话状态保持可退出。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationDuringValidationCreatesNoCursor(bool suppressCancellation)
    {
        using var inner = new UaMemoryHistoryStore();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ValidatingHistoryStore(inner)
        {
            WaitForCancellation = true,
            ValidationStarted = started,
            SuppressCancellation = suppressCancellation
        };
        await using var server = Server(provider);
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        using var cancellation = new CancellationTokenSource();
        var operation = history.ReadAsync(Request(false), cancellation.Token).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        if (suppressCancellation) await Assert.ThrowsAsync<OperationCanceledException>(async () => await operation);
        else await Assert.ThrowsAsync<TaskCanceledException>(async () => await operation);
        Assert.That(provider.Opened, Is.Zero);
    }

    /// <summary>已关闭会话不再调用外部校验，关闭在校验期间发生时同样不能打开新节点。</summary>
    [Test]
    public async Task ClosedSessionDoesNotReenterExternalValidation()
    {
        using var inner = new UaMemoryHistoryStore();
        var provider = new ValidatingHistoryStore(inner);
        await using var server = Server(provider);
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        history.Dispose();
        var error = await Assert.ThrowsAsync<UaException>(async () => await history.ReadAsync(Request(false), default));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(provider.Validations, Is.Zero);
        Assert.That(provider.Opened, Is.Zero);
    }

    /// <summary>真实历史节点具有既有访问位，拒绝来自provider而非节点权限。</summary>
    private static UaServer Server(IUaHistoryStore store)
    {
        var server = new UaServer { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = 1 } };
        foreach (var id in new[] { Accepted, Denied })
            server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new(1, id.StringIdentifier), default,
                UaNodeIds.Int32, new(UaVariant.FromInt32(0)), options: new UaNodeOptions
                { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead, Historizing = true }));
        return server;
    }
    /// <summary>创建带实际续页的三条归档记录。</summary>
    private static async Task Insert(UaMemoryHistoryStore store)
    {
        var response = await store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = Accepted,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 3).Select(static index => ExternalHistoryProcessingTests.Value(index, index)).ToArray()
        },
            new("validation-test", ExternalHistoryProcessingTests.Origin.AddDays(1)));
        Assert.That(response.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
    }
    /// <summary>非法请求只扩大业务跨度，其他会话和协议字段保持相同。</summary>
    private static HistoryReadRequest Request(bool invalid, byte[]? token = null, bool two = false) => new()
    {
        TimestampsToReturn = TimestampsToReturn.Both,
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadRawModifiedDetails
        {
            StartTime = ExternalHistoryProcessingTests.Origin,
            EndTime = ExternalHistoryProcessingTests.Origin.AddSeconds(invalid ? 100 : 10)
        }),
        NodesToRead = two ? [new() { NodeId = Accepted }, new() { NodeId = Denied }]
            : [new() { NodeId = Accepted, ContinuationPoint = token }]
    };
}
