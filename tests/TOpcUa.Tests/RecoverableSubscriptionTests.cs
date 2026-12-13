using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>核验监视项的逐项回执、重试资格和创建失败后的远端清理。</summary>
public sealed class RecoverableSubscriptionTests
{
    /// <summary>已满的发布流在发送创建请求前拒绝新组，显式退订后可以复用该名额。</summary>
    [Test]
    public async Task FullStreamRejectsCreationBeforeSendingAndReusesReleasedSlot()
    {
        var requests = new List<IUaServiceRequest>();
        uint lastId = 40;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult<IUaServiceResponse>(request switch
            {
                CreateSubscriptionRequest => new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = ++lastId },
                DeleteSubscriptionsRequest => new DeleteSubscriptionsResponse { ResponseHeader = new(), Results = [UaStatusCodes.Good] },
                _ => throw new InvalidOperationException("Unexpected subscription request.")
            });
        });
        var stream = new UaPublishStream(transport, maximumSubscriptions: 1);
        var first = await stream.CreateSubscriptionAsync(new(), []);
        stream.Track(first.SubscriptionId, 17);
        var error = await Assert.ThrowsAsync<UaException>(async () => await stream.CreateSubscriptionAsync(new(), []));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySubscriptions));
        Assert.That(requests, Has.Count.EqualTo(1));
        Assert.That(stream.GetNextSequence(first.SubscriptionId), Is.EqualTo(17u));

        await stream.RemoveSubscriptionAsync(first.SubscriptionId);
        var next = await stream.CreateSubscriptionAsync(new(), []);
        Assert.That(next.SubscriptionId, Is.EqualTo(42u));
        Assert.That(requests.OfType<DeleteSubscriptionsRequest>().Single().SubscriptionIds, Is.EqualTo(new[] { first.SubscriptionId }));
    }

    /// <summary>临时缺项只重试自己的句柄，永久拒绝不重发。已成功的批次在后续服务失败后仍有效。</summary>
    [Test]
    public async Task RetriesOnlyTransientItemsAndKeepsCompletedBatches()
    {
        var calls = new List<uint>();
        var retry = false;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is CreateSubscriptionRequest) return Task.FromResult<IUaServiceResponse>(new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = 13 });
            var handle = ((CreateMonitoredItemsRequest)request).ItemsToCreate!.Single().RequestedParameters.ClientHandle;
            calls.Add(handle);
            if (retry && handle == 4 && calls.Count == 6) throw new UaException(UaStatusCodes.BadTimeout, "The service timed out.");
            var status = retry || handle == 1 ? UaStatusCodes.Good : handle == 2 ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadNodeIdUnknown;
            return Task.FromResult<IUaServiceResponse>(new CreateMonitoredItemsResponse
            {
                ResponseHeader = new(),
                Results =
                [new() { StatusCode = status, MonitoredItemId = status == UaStatusCodes.Good ? 100 + handle : 0 }]
            });
        });
        var stream = new UaPublishStream(transport);
        var items = Enumerable.Range(1, 4).Select(static index => new MonitoredItemCreateRequest
        { RequestedParameters = new() { ClientHandle = (uint)index } }).ToArray();
        var subscription = await stream.CreateSubscriptionAsync(new(), items, 1);
        Assert.That(subscription.PendingCount, Is.EqualTo(2));
        retry = true;
        var failure = await Assert.ThrowsAsync<UaException>(async () => await stream.RetryMissingItemsAsync(subscription.SubscriptionId));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadTimeout));
        Assert.That(subscription.PendingCount, Is.EqualTo(1));
        await stream.RetryMissingItemsAsync(subscription.SubscriptionId);
        await stream.RetryMissingItemsAsync(subscription.SubscriptionId);
        Assert.That(calls, Is.EqualTo(new uint[] { 1, 2, 3, 4, 3, 4, 4 }));
        Assert.That(subscription.Items.ToArray().Select(static row => row.Id), Is.EqualTo(new uint[] { 101, 0, 103, 104 }));
        Assert.That(subscription.Items.Span[1].Status, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(subscription.PendingCount, Is.Zero);
    }

    /// <summary>核实或转移被拒时保留权限结果，即使通知序列需要重启也不能创建替代订阅。</summary>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task PermissionDenialLeavesExistingSubscriptionAlone(bool sameSession, bool restart)
    {
        var requests = new List<Type>();
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            requests.Add(request.GetType());
            return Task.FromResult<IUaServiceResponse>(request switch
            {
                CreateSubscriptionRequest => new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = 21 },
                SetPublishingModeRequest => new SetPublishingModeResponse { ResponseHeader = new(), Results = [UaStatusCodes.BadUserAccessDenied] },
                TransferSubscriptionsRequest => new TransferSubscriptionsResponse { ResponseHeader = new(), Results = [new() { StatusCode = UaStatusCodes.BadUserAccessDenied }] },
                _ => throw new InvalidOperationException("Unexpected subscription mutation.")
            });
        });
        var stream = new UaPublishStream(transport);
        var group = await stream.CreateSubscriptionAsync(new(), []);
        var error = await Assert.ThrowsAsync<UaException>(async () => await group.RestoreAsync(transport, sameSession, restart, default));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(requests, Is.EqualTo(new[] { typeof(CreateSubscriptionRequest), sameSession ? typeof(SetPublishingModeRequest) : typeof(TransferSubscriptionsRequest) }));
    }

    /// <summary>新会话遇到不支持转移的服务故障或逐组回执时，用原发布参数和监视定义重建该组。</summary>
    [TestCase(UaStatusCodes.BadServiceUnsupported, true)]
    [TestCase(UaStatusCodes.BadNotSupported, false)]
    public async Task UnsupportedTransferRecreatesTheOriginalDefinition(uint status, bool serviceFault)
    {
        var requests = new List<IUaServiceRequest>();
        uint lastId = 40;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult<IUaServiceResponse>(request switch
            {
                TransferSubscriptionsRequest when serviceFault => throw new UaException(status, "TransferSubscriptions is unsupported.") { IsServiceResponse = true },
                TransferSubscriptionsRequest => new TransferSubscriptionsResponse { ResponseHeader = new(), Results = [new() { StatusCode = status }] },
                CreateSubscriptionRequest => new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = ++lastId },
                CreateMonitoredItemsRequest create => new CreateMonitoredItemsResponse
                {
                    ResponseHeader = new(),
                    Results = [new() { StatusCode = UaStatusCodes.Good, MonitoredItemId = 100 + create.SubscriptionId }]
                },
                _ => throw new InvalidOperationException("Unexpected subscription operation.")
            });
        });
        var settings = new CreateSubscriptionRequest { RequestedPublishingInterval = 125, Priority = 9, PublishingEnabled = true };
        var node = new UaNodeId("Temperature", 2);
        var stream = new UaPublishStream(transport);
        var original = await stream.CreateSubscriptionAsync(settings, [new() { ItemToMonitor = new() { NodeId = node, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = 37, SamplingInterval = 75 } }]);

        var rebuilt = await original.RestoreAsync(transport, sameSession: false, restartSequence: false, default);
        Assert.That(requests.Select(static request => request.GetType()), Is.EqualTo(new[] { typeof(CreateSubscriptionRequest),
            typeof(CreateMonitoredItemsRequest), typeof(TransferSubscriptionsRequest), typeof(CreateSubscriptionRequest), typeof(CreateMonitoredItemsRequest) }));
        Assert.That(((TransferSubscriptionsRequest)requests[2]).SubscriptionIds, Is.EqualTo(new[] { original.SubscriptionId }));
        var replay = (CreateSubscriptionRequest)requests[3];
        Assert.That((replay.RequestedPublishingInterval, replay.Priority, replay.PublishingEnabled), Is.EqualTo((125d, (byte)9, true)));
        var monitored = (CreateMonitoredItemsRequest)requests[4];
        Assert.That(monitored.SubscriptionId, Is.EqualTo(rebuilt.SubscriptionId));
        var item = monitored.ItemsToCreate!.Single();
        Assert.That((item.ItemToMonitor.NodeId, item.ItemToMonitor.AttributeId, item.MonitoringMode), Is.EqualTo((node, UaAttributeIds.Value, MonitoringMode.Reporting)));
        Assert.That((item.RequestedParameters.ClientHandle, item.RequestedParameters.SamplingInterval), Is.EqualTo((37u, 75d)));
        Assert.That(rebuilt.SubscriptionId, Is.Not.EqualTo(original.SubscriptionId));
        Assert.That(original.Items.Span[0].Id, Is.EqualTo(141u));
        Assert.That(rebuilt.Items.Span[0].Id, Is.EqualTo(142u));
    }

    /// <summary>建组进行中拒绝并发读写目录，取消后使用独立令牌删除已分配编号并归还目录。</summary>
    [Test]
    public async Task CanceledCreationReleasesSubscriptionAndStream()
    {
        using var canceled = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new List<uint>();
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            if (request is CreateSubscriptionRequest)
                return new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = 41 };
            if (request is CreateMonitoredItemsRequest)
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            var remove = (DeleteSubscriptionsRequest)request;
            token.ThrowIfCancellationRequested();
            deleted.AddRange(remove.SubscriptionIds!);
            return new DeleteSubscriptionsResponse { ResponseHeader = new(), Results = [UaStatusCodes.Good] };
        });
        var stream = new UaPublishStream(transport);
        var creating = stream.CreateSubscriptionAsync(new(), [new()], cancellationToken: canceled.Token);
        await entered.Task.WaitAsync(canceled.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await stream.RemoveSubscriptionAsync(41));
        await using (var reader = stream.ReadAllAsync(canceled.Token).GetAsyncEnumerator())
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await reader.MoveNextAsync());
        await canceled.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(async () => await creating);
        Assert.That(deleted, Is.EqualTo(new uint[] { 41 }));
        stream.Track(13, 5);
        Assert.That(stream.GetNextSequence(13), Is.EqualTo(5));
    }

    /// <summary>服务端成功响应必须携带有效监视项编号，坏响应只撤销刚创建的订阅。</summary>
    [Test]
    public async Task InvalidSuccessfulItemReleasesCreatedSubscription()
    {
        var deleted = new List<uint>();
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is DeleteSubscriptionsRequest cleanup)
            {
                deleted.AddRange(cleanup.SubscriptionIds!);
                return Task.FromResult<IUaServiceResponse>(new DeleteSubscriptionsResponse { ResponseHeader = new(), Results = [UaStatusCodes.Good] });
            }
            return Task.FromResult<IUaServiceResponse>(request is CreateSubscriptionRequest
                ? new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = 31 }
                : new CreateMonitoredItemsResponse { ResponseHeader = new(), Results = [new() { StatusCode = UaStatusCodes.Good, MonitoredItemId = 0 }] });
        });
        var stream = new UaPublishStream(transport);
        var error = await Assert.ThrowsAsync<UaException>(async () => await stream.CreateSubscriptionAsync(new(), [new()]));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(deleted, Is.EqualTo(new uint[] { 31 }));
    }
}
