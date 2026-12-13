using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 用明确服务响应模拟丢包、重传与断线边界，核对客户端实际请求的确认位置和公开恢复游标。
/// </summary>
public sealed class PublishStreamTests
{
    /// <summary>
    /// 测试会话拥有的业务订阅身份，与标准 NodeId 和服务类型编号无关。
    /// </summary>
    private const uint Subscription = 17, OtherSubscription = 18;

    /// <summary>
    /// 缺口按序恢复、重复通知只确认一次业务交付、保活不产生业务值，确认始终在消费之后提交。
    /// </summary>
    [Test]
    public async Task GapsDuplicatesAndKeepAlivesPreserveDeliveryOrder()
    {
        var responses = new Queue<PublishResponse>(new[] { Response(1), Response(4), Response(4), Response(5, false), Response(5) });
        var acknowledgements = new List<uint[]>();
        var republished = new List<uint>();
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (request is PublishRequest publish)
            {
                acknowledgements.Add(publish.SubscriptionAcknowledgements!.Select(item => item.SequenceNumber).ToArray());
                var response = responses.Dequeue();
                response.Results = Enumerable.Repeat(UaStatusCodes.Good, publish.SubscriptionAcknowledgements!.Length).ToArray();
                return Task.FromResult<IUaServiceResponse>(response);
            }
            var replay = (RepublishRequest)request;
            Assert.That(replay.SubscriptionId, Is.EqualTo(Subscription));
            republished.Add(replay.RetransmitSequenceNumber);
            return Task.FromResult<IUaServiceResponse>(new RepublishResponse { NotificationMessage = Response(replay.RetransmitSequenceNumber).NotificationMessage });
        });
        var stream = new UaPublishStream(transport);
        stream.Track(Subscription);
        await using var reader = stream.ReadAllAsync().GetAsyncEnumerator();
        var values = new List<uint>();
        var recovery = new List<bool>();
        for (var index = 0; index < 5; index++)
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            values.Add(reader.Current.Message.SequenceNumber);
            recovery.Add(reader.Current.Republished);
            Assert.That(reader.Current.SubscriptionId, Is.EqualTo(Subscription));
            var data = (DataChangeNotification)UaMessageEncoding.DecodeExtension(reader.Current.Message.NotificationData!.Single())!;
            Assert.That(data.MonitoredItems!.Single().Value.Value!.Value.GetUInt32(), Is.EqualTo(reader.Current.Message.SequenceNumber));
        }
        Assert.That(values, Is.EqualTo(new uint[] { 1, 2, 3, 4, 5 }));
        Assert.That(recovery, Is.EqualTo(new[] { false, true, true, false, false }));
        Assert.That(republished, Is.EqualTo(new uint[] { 2, 3 }));
        Assert.That(acknowledgements, Has.Count.EqualTo(5));
        Assert.That(acknowledgements[0], Is.Empty);
        Assert.That(acknowledgements[1], Is.EqualTo(new uint[] { 1 }));
        Assert.That(acknowledgements[2], Is.EqualTo(new uint[] { 2, 3, 4 }));
        Assert.That(acknowledgements[3], Is.EqualTo(new uint[] { 4 }));
        Assert.That(acknowledgements[4], Is.Empty);
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(5));
    }

    /// <summary>
    /// 通知序号回绕跳过零，跨回绕的缺口仍使用完整无符号身份恢复并交付。
    /// </summary>
    [Test]
    public async Task SequenceRolloverRecoversTheLastNonzeroSequence()
    {
        var transport = new UaTypeDiscoveryTransport((request, token) => Task.FromResult<IUaServiceResponse>(request switch
        {
            PublishRequest => Response(1),
            RepublishRequest replay when replay.RetransmitSequenceNumber == uint.MaxValue => new RepublishResponse { NotificationMessage = Response(uint.MaxValue).NotificationMessage },
            _ => throw new InvalidOperationException("Unexpected recovery request.")
        }));
        var stream = new UaPublishStream(transport);
        stream.Track(Subscription, uint.MaxValue);
        await using var reader = stream.ReadAllAsync().GetAsyncEnumerator();
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(uint.MaxValue));
        Assert.That(reader.Current.Republished, Is.True);
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(1));
        Assert.That(reader.Current.Republished, Is.False);
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(1));
    }

    /// <summary>
    /// 不可恢复、错误正文和超出预算的缺口必须明确失败，游标不能越过未交付通知，也不能确认当前远端消息。
    /// </summary>
    [TestCase("missing", UaStatusCodes.BadMessageNotAvailable, TestName = "PublishGap_MissingMessage")]
    [TestCase("sequence", UaStatusCodes.BadDecodingError, TestName = "PublishGap_WrongRepublishSequence")]
    [TestCase("empty", UaStatusCodes.BadDecodingError, TestName = "PublishGap_EmptyRepublish")]
    [TestCase("budget", UaStatusCodes.BadSequenceNumberInvalid, TestName = "PublishGap_RecoveryBudget")]
    public async Task RecoveryErrorsDoNotAdvanceTheCursor(string failure, uint status)
    {
        var requests = new List<IUaServiceRequest>();
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            requests.Add(request);
            if (request is PublishRequest publish)
            {
                Assert.That(publish.SubscriptionAcknowledgements, Is.Empty);
                return Task.FromResult<IUaServiceResponse>(Response(failure == "budget" ? 10u : 3u));
            }
            if (failure == "missing")
                throw new UaException(UaStatusCodes.BadMessageNotAvailable, "The reference message is no longer available.");
            return Task.FromResult<IUaServiceResponse>(new RepublishResponse
            {
                NotificationMessage = Response(failure == "sequence" ? 2u : 1u, failure != "empty").NotificationMessage
            });
        });
        var stream = new UaPublishStream(transport, maximumRecoverableGap: 3);
        stream.Track(Subscription);
        await using var reader = stream.ReadAllAsync().GetAsyncEnumerator();
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
        Assert.That(rejected!.StatusCode, Is.EqualTo(status));
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(1));
        Assert.That(requests, Has.Count.EqualTo(failure == "budget" ? 1 : 2));
        Assert.That(stream.UnrecoverableSubscriptionId, Is.EqualTo(failure is "budget" or "missing" ? Subscription : 0u));
        stream.Track(OtherSubscription);
    }

    /// <summary>托管流报告远端终止并保存恢复编号，逐请求消费者仍可自行处理原始状态通知。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task EndedSubscriptionReportsStatusToItsOwner(bool managed)
    {
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is CreateSubscriptionRequest)
                return Task.FromResult<IUaServiceResponse>(new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = Subscription });
            var response = Response(1);
            response.NotificationMessage.NotificationData = [UaMessageEncoding.EncodeExtension(new StatusChangeNotification { Status = UaStatusCodes.BadTimeout })];
            return Task.FromResult<IUaServiceResponse>(response);
        });
        var stream = new UaPublishStream(transport);
        if (managed) await stream.CreateSubscriptionAsync(new(), []);
        else stream.Track(Subscription);
        await using var reader = stream.ReadAllAsync().GetAsyncEnumerator();
        if (managed)
        {
            var ended = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
            Assert.That(ended!.StatusCode, Is.EqualTo(UaStatusCodes.BadTimeout));
            Assert.That(stream.UnrecoverableSubscriptionId, Is.EqualTo(Subscription));
        }
        else
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            var change = (StatusChangeNotification)UaMessageEncoding.DecodeExtension(reader.Current.Message.NotificationData![0])!;
            Assert.That(change.Status, Is.EqualTo(UaStatusCodes.BadTimeout));
            Assert.That(stream.UnrecoverableSubscriptionId, Is.Zero);
        }
    }

    /// <summary>仅保留原订阅时接续未确定的确认项；即使对端在重建时复用了编号，也必须从新序列开始。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ReplacementCarriesAcknowledgementsOnlyForRetainedRegistrations(bool retained)
    {
        var originalCalls = 0;
        var original = new UaPublishStream(new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is CreateSubscriptionRequest)
                return Task.FromResult<IUaServiceResponse>(new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = Subscription });
            if (++originalCalls == 1) return Task.FromResult<IUaServiceResponse>(Response(1));
            throw new UaException(UaStatusCodes.BadTimeout, "The acknowledgement response was lost.");
        }));
        var group = await original.CreateSubscriptionAsync(new(), []);
        await using (var reader = original.ReadAllAsync().GetAsyncEnumerator())
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
        }
        var next = new UaPublishStream(new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is CreateSubscriptionRequest)
                return Task.FromResult<IUaServiceResponse>(new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = Subscription });
            var acks = ((PublishRequest)request).SubscriptionAcknowledgements!;
            Assert.That(acks.Select(static ack => (ack.SubscriptionId, ack.SequenceNumber)),
                Is.EqualTo(retained ? new[] { (Subscription, 1u) } : Array.Empty<(uint, uint)>()));
            var response = Response(retained ? 2u : 1u);
            response.Results = retained ? [UaStatusCodes.Good] : [];
            return Task.FromResult<IUaServiceResponse>(response);
        }));
        if (retained) next.Track(group, original.GetNextSequence(Subscription));
        else group = await next.CreateSubscriptionAsync(new(), []);
        next.RestoreAcknowledgements(original, new Dictionary<uint, UaRecoverableSubscription> { [Subscription] = group });
        await using var resumed = next.ReadAllAsync().GetAsyncEnumerator();
        Assert.That(await resumed.MoveNextAsync(), Is.True);
        Assert.That(resumed.Current.Message.SequenceNumber, Is.EqualTo(retained ? 2u : 1u));
    }

    /// <summary>
    /// 网络失败后重试原确认，调用方修改已交付模型不能改变内部确认身份；新读取器继续原游标。
    /// </summary>
    [Test]
    public async Task RestartPreservesUncertainAcknowledgementsAndStableSequences()
    {
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            var publish = (PublishRequest)request;
            calls++;
            if (calls == 1)
                return Task.FromResult<IUaServiceResponse>(Response(1));
            Assert.That(publish.SubscriptionAcknowledgements!.Select(item => item.SequenceNumber), Is.EqualTo(new uint[] { 1 }));
            if (calls == 2)
                throw new UaException(UaStatusCodes.BadTimeout, "The acknowledgement response was lost.");
            var response = Response(2);
            response.Results = new[] { UaStatusCodes.BadSequenceNumberUnknown };
            return Task.FromResult<IUaServiceResponse>(response);
        });
        var stream = new UaPublishStream(transport);
        await using (var reader = stream.ReadAllAsync().GetAsyncEnumerator())
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            reader.Current.Message.SequenceNumber = 99;
            var failed = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
            Assert.That(failed!.StatusCode, Is.EqualTo(UaStatusCodes.BadTimeout));
        }
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(2));
        await using var restarted = stream.ReadAllAsync().GetAsyncEnumerator();
        Assert.That(await restarted.MoveNextAsync(), Is.True);
        Assert.That(restarted.Current.Message.SequenceNumber, Is.EqualTo(2));
        Assert.That(calls, Is.EqualTo(3));
    }

    /// <summary>
    /// 第二个消费者失败不能夺走活动读取权；取消在途网络后允许重新配置并使用新的读取器。
    /// </summary>
    [Test]
    public async Task CancellationReleasesOnlyTheOwningReader()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Response(1);
        });
        var stream = new UaPublishStream(transport);
        await using var first = stream.ReadAllAsync(cancellation.Token).GetAsyncEnumerator();
        var waiting = first.MoveNextAsync().AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        await using var second = stream.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await second.MoveNextAsync());
        Assert.Throws<InvalidOperationException>(() => stream.Track(Subscription));
        Assert.Throws<InvalidOperationException>(() => stream.Forget(Subscription));
        Assert.That(waiting.IsCompleted, Is.False);
        cancellation.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await waiting);
        stream.Track(Subscription, 3);
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(3));
        stream.Forget(Subscription);
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(1));
    }

    /// <summary>
    /// 容量和确认结果位置不匹配都由实际响应触发，不能靠连接成功或空枚举伪装为有效流。
    /// </summary>
    [TestCase(false, UaStatusCodes.BadTooManySubscriptions, TestName = "PublishStream_SubscriptionCapacity")]
    [TestCase(true, UaStatusCodes.BadDecodingError, TestName = "PublishStream_AcknowledgementCount")]
    public async Task ResponseLimitsPreserveExistingCursors(bool invalidAcknowledgements, uint status)
    {
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            var response = Response(++calls == 1 ? 1u : 2u);
            if (calls == 2)
            {
                response.SubscriptionId = OtherSubscription;
                response.Results = invalidAcknowledgements ? Array.Empty<uint>() : new[] { UaStatusCodes.Good };
            }
            return Task.FromResult<IUaServiceResponse>(response);
        });
        var stream = new UaPublishStream(transport, maximumSubscriptions: 1);
        await using var reader = stream.ReadAllAsync().GetAsyncEnumerator();
        Assert.That(await reader.MoveNextAsync(), Is.True);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
        Assert.That(rejected!.StatusCode, Is.EqualTo(status));
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(2));
        Assert.That(stream.GetNextSequence(OtherSubscription), Is.EqualTo(1));
    }

    /// <summary>
    /// 数据通知正文携带与序号相同的 UInt32 业务值，独立解码能够核对顺序与类型而不是只数通知数量。
    /// </summary>
    private static PublishResponse Response(uint sequence, bool data = true)
    {
        return new PublishResponse
        {
            SubscriptionId = Subscription,
            Results = Array.Empty<uint>(),
            NotificationMessage = new NotificationMessage
            {
                SequenceNumber = sequence,
                PublishTime = DateTime.UnixEpoch,
                NotificationData = data ? new[] { UaMessageEncoding.EncodeExtension(new DataChangeNotification
                {
                    MonitoredItems = new[] { new MonitoredItemNotification { ClientHandle = 7, Value = new UaDataValue(UaVariant.FromUInt32(sequence)) } }
                }) } : Array.Empty<UaExtensionObject>()
            }
        };
    }
}
