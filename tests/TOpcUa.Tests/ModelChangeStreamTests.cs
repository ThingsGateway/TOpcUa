using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 验证模型变化通知、重传和订阅释放对类型目录的影响。
/// </summary>
public sealed class ModelChangeStreamTests
{
    /// <summary>
    /// 测试订阅、句柄及数据类型采用固定业务身份，与标准编号分别声明。
    /// </summary>
    private const uint Subscription = 17, OtherSubscription = 18, Handle = 0, OtherHandle = 1;

    /// <summary>
    /// 注册表中的可观察定义用来判断目录是否被正确保留或退役。
    /// </summary>
    private static readonly UaNodeId TypeId = new("Watched", 1);

    /// <summary>
    /// 无关订阅和句柄保持目录，匹配通知及重传在交付前失效，重复旧序号不重复清除新目录，溢出要求全量重载。
    /// </summary>
    [Test]
    public async Task HandlesDuplicatesRecoveryAndOverflowPreserveModelOwnership()
    {
        var responses = new Queue<PublishResponse>(new[]
        {
            Response(Subscription, 1, OtherHandle), Response(OtherSubscription, 1, Handle),
            Response(Subscription, 2, Handle), Response(Subscription, 2, Handle),
            Response(Subscription, 3, OtherHandle), Response(Subscription, 5, OtherHandle),
            Response(Subscription, 6, Handle, UaNodeIds.EventQueueOverflowEventType)
        });
        var replays = new List<uint>();
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            if (request is RepublishRequest replay)
            {
                replays.Add(replay.RetransmitSequenceNumber);
                return Task.FromResult<IUaServiceResponse>(new RepublishResponse
                { NotificationMessage = Response(Subscription, 4, Handle).NotificationMessage });
            }
            var publish = (PublishRequest)request;
            var response = responses.Dequeue();
            response.Results = Enumerable.Repeat(UaStatusCodes.Good, publish.SubscriptionAcknowledgements!.Length).ToArray();
            return Task.FromResult<IUaServiceResponse>(response);
        });
        using var loader = new UaComplexTypeLoader(transport);
        using var other = new UaComplexTypeLoader(transport);
        Seed(loader);
        Seed(other);
        var stream = new UaPublishStream(transport);
        stream.WatchModelChanges(Subscription, Handle, loader);
        stream.WatchModelChanges(OtherSubscription, OtherHandle, other);
        await using var reader = stream.ReadAllAsync().GetAsyncEnumerator();
        for (var index = 0; index < 2; index++)
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That(loader.Registry.TryGet(TypeId, out _), Is.True);
            Assert.That(other.Registry.TryGet(TypeId, out _), Is.True);
        }
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(2));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Seed(loader);
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(3));
        Assert.That(loader.Registry.TryGet(TypeId, out _), Is.True);
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.Republished, Is.True);
        Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(4));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Seed(loader);
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(5));
        Assert.That(loader.Registry.TryGet(TypeId, out _), Is.True);
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(6));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.That(other.Registry.TryGet(TypeId, out _), Is.True);
        Assert.That(replays, Is.EqualTo(new uint[] { 4 }));
    }

    /// <summary>
    /// 缺失、坏类型、数组形状、空身份及截断正文均先清除目录再失败；未确认消息可由新读取器重新交付。
    /// </summary>
    [TestCase("missing", TestName = "ModelEvent_MissingFirstField")]
    [TestCase("type", TestName = "ModelEvent_WrongFieldType")]
    [TestCase("array", TestName = "ModelEvent_ArrayEventType")]
    [TestCase("null", TestName = "ModelEvent_NullEventType")]
    [TestCase("body", TestName = "ModelEvent_TruncatedBody")]
    public async Task InvalidEventsInvalidateWithoutAdvancingOrAcknowledging(string failure)
    {
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            var publish = (PublishRequest)request;
            Assert.That(publish.SubscriptionAcknowledgements, Is.Empty);
            var response = Response(Subscription, 1, calls++ == 0 ? Handle : OtherHandle);
            if (calls == 1)
            {
                var fields = failure switch
                {
                    "missing" => Array.Empty<UaVariant>(),
                    "type" => new[] { UaVariant.FromInt32(7) },
                    "array" => new[] { new UaVariant(UaBuiltInType.NodeId, new[] { UaNodeIds.GeneralModelChangeEventType }, true) },
                    _ => new[] { new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)) }
                };
                var body = UaMessageEncoding.EncodeExtension(new EventNotificationList
                {
                    Events = new[]
                    { new EventFieldList { ClientHandle = Handle, EventFields = fields } }
                });
                response.NotificationMessage.NotificationData = new[] { failure == "body" ? body with { Body = new byte[] { 1 } } : body };
            }
            return Task.FromResult<IUaServiceResponse>(response);
        });
        using var loader = new UaComplexTypeLoader(transport);
        Seed(loader);
        var stream = new UaPublishStream(transport);
        stream.WatchModelChanges(Subscription, Handle, loader);
        await using (var reader = stream.ReadAllAsync().GetAsyncEnumerator())
        {
            var exception = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
            Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        }
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(1));
        Seed(loader);
        await using var recovered = stream.ReadAllAsync().GetAsyncEnumerator();
        Assert.That(await recovered.MoveNextAsync(), Is.True);
        Assert.That(recovered.Current.Message.SequenceNumber, Is.EqualTo(1));
        Assert.That(loader.Registry.TryGet(TypeId, out _), Is.True);
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>
    /// 消息已失或缺口超预算时没有正文可用于判断丢失事件，仍须使该订阅的模型目录失效。
    /// </summary>
    [TestCase(false, UaStatusCodes.BadMessageNotAvailable, TestName = "ModelGap_MissingMessageInvalidates")]
    [TestCase(true, UaStatusCodes.BadSequenceNumberInvalid, TestName = "ModelGap_ExceededBudgetInvalidates")]
    public async Task LostNotificationsRetireTheAffectedModel(bool exceededBudget, uint expectedStatus)
    {
        var transport = new UaTypeDiscoveryTransport((request, token) => request is PublishRequest
            ? Task.FromResult<IUaServiceResponse>(Response(Subscription, 3, OtherHandle))
            : throw new UaException(UaStatusCodes.BadMessageNotAvailable, "The retained notification has expired."));
        using var loader = new UaComplexTypeLoader(transport);
        Seed(loader);
        var stream = new UaPublishStream(transport, maximumRecoverableGap: exceededBudget ? 1 : 3);
        stream.WatchModelChanges(Subscription, Handle, loader);
        await using var reader = stream.ReadAllAsync().GetAsyncEnumerator();
        var exception = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
        Assert.That(exception!.StatusCode, Is.EqualTo(expectedStatus));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(1));
    }

    /// <summary>
    /// 注册拒绝跨传输或活动读期间修改；释放订阅后相同通知不再持有装载器，新的订阅可复用预算。
    /// </summary>
    [Test]
    public async Task MonitorOwnershipCapacityAndForgetRemainRecoverable()
    {
        var sequence = 0u;
        var subscription = Subscription;
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            var publish = (PublishRequest)request;
            var response = Response(subscription, ++sequence, Handle);
            response.Results = Enumerable.Repeat(UaStatusCodes.Good, publish.SubscriptionAcknowledgements!.Length).ToArray();
            return Task.FromResult<IUaServiceResponse>(response);
        });
        using var loader = new UaComplexTypeLoader(transport);
        using var wrong = new UaComplexTypeLoader(new UaTypeDiscoveryTransport((request, token) => throw new InvalidOperationException()));
        var stream = new UaPublishStream(transport, maximumSubscriptions: 1);
        Assert.Throws<ArgumentException>(() => stream.WatchModelChanges(Subscription, Handle, wrong));
        stream.Track(Subscription, 42);
        stream.WatchModelChanges(Subscription, Handle, loader);
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(42u));
        sequence = 41;
        Assert.That(Assert.Throws<UaException>(() => stream.WatchModelChanges(Subscription, OtherHandle, loader))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTooManyMonitoredItems));
        await using (var reader = stream.ReadAllAsync().GetAsyncEnumerator())
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(42u));
            Assert.Throws<InvalidOperationException>(() => stream.WatchModelChanges(Subscription, Handle, loader));
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That(reader.Current.Message.SequenceNumber, Is.EqualTo(43u));
        }
        stream.WatchModelChanges(Subscription, Handle, loader);
        Assert.That(stream.GetNextSequence(Subscription), Is.EqualTo(43u));
        stream.Forget(Subscription);
        Seed(loader);
        stream.Track(Subscription, sequence + 1);
        await using (var reader = stream.ReadAllAsync().GetAsyncEnumerator())
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That(loader.Registry.TryGet(TypeId, out _), Is.True);
        }
        stream.Forget(Subscription);
        stream.WatchModelChanges(OtherSubscription, Handle, loader);
        subscription = OtherSubscription;
        sequence = 0;
        loader.Dispose();
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        await using var disposedReader = stream.ReadAllAsync().GetAsyncEnumerator();
        Assert.That(await disposedReader.MoveNextAsync(), Is.True);
        Assert.That(disposedReader.Current.SubscriptionId, Is.EqualTo(OtherSubscription));
    }

    /// <summary>忘记已登记的组后，两个原句柄都停止刷新模型，其他订阅的同名句柄和游标继续生效。</summary>
    [Test]
    public async Task ForgetReleasesAllHandlesForOneSubscriptionAndKeepsTheOther()
    {
        var responses = new Queue<PublishResponse>([Response(Subscription, 1, Handle),
            Response(Subscription, 2, OtherHandle), Response(OtherSubscription, 7, Handle)]);
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is CreateSubscriptionRequest)
                return Task.FromResult<IUaServiceResponse>(new CreateSubscriptionResponse { ResponseHeader = new(), SubscriptionId = Subscription });
            var publish = (PublishRequest)request;
            var response = responses.Dequeue();
            response.Results = new uint[publish.SubscriptionAcknowledgements!.Length];
            return Task.FromResult<IUaServiceResponse>(response);
        });
        using var removed = new UaComplexTypeLoader(transport);
        using var retained = new UaComplexTypeLoader(transport);
        Seed(removed);
        Seed(retained);
        var stream = new UaPublishStream(transport);
        var group = await stream.CreateSubscriptionAsync(new(), []);
        stream.WatchModelChanges(group.SubscriptionId, Handle, removed);
        stream.WatchModelChanges(group.SubscriptionId, OtherHandle, removed);
        stream.WatchModelChanges(OtherSubscription, Handle, retained);
        stream.Track(group.SubscriptionId, 17);
        stream.Track(OtherSubscription, 7);

        stream.Forget(group.SubscriptionId);
        Assert.That(stream.GetNextSequence(group.SubscriptionId), Is.EqualTo(1u));
        Assert.That(stream.GetNextSequence(OtherSubscription), Is.EqualTo(7u));
        var error = await Assert.ThrowsAsync<UaException>(async () => await stream.RetryMissingItemsAsync(group.SubscriptionId));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));

        await using var reader = stream.ReadAllAsync().GetAsyncEnumerator();
        foreach (var (subscription, sequence) in new[] { (Subscription, 1u), (Subscription, 2u), (OtherSubscription, 7u) })
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That((reader.Current.SubscriptionId, reader.Current.Message.SequenceNumber), Is.EqualTo((subscription, sequence)));
            Assert.That(removed.Registry.TryGet(TypeId, out _), Is.True);
            Assert.That(retained.Registry.TryGet(TypeId, out _), Is.EqualTo(subscription != OtherSubscription));
        }
    }

    /// <summary>
    /// 清除后安装同身份的新描述器，重复旧消息若误清除将破坏此可观察目录。
    /// </summary>
    private static void Seed(UaComplexTypeLoader loader) => loader.Registry.Register(new[]
        { new UaTypeDescriptor(TypeId, default, "Watched", UaTypeKind.Enumeration) });

    /// <summary>
    /// 每个事件包含首字段 EventType，正文由真实生成 codec 编码而不是把 CLR 对象直接交给被测流。
    /// </summary>
    private static PublishResponse Response(uint subscription, uint sequence, uint handle, UaNodeId eventType = default) => new()
    {
        SubscriptionId = subscription,
        Results = Array.Empty<uint>(),
        NotificationMessage = new NotificationMessage
        {
            SequenceNumber = sequence,
            NotificationData = new[] { UaMessageEncoding.EncodeExtension(new EventNotificationList
            {
                Events = new[] { new EventFieldList { ClientHandle = handle, EventFields = new[]
                    { new UaVariant(UaBuiltInType.NodeId, eventType.IsNull ? UaNodeIds.GeneralModelChangeEventType : eventType) } } }
            }) }
        }
    };
}
