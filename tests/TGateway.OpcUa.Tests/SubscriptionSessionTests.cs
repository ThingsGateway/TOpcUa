using System;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 在多会话目录中验证订阅归属、发布完整性以及转移和孤立后的容量回收。
/// </summary>
public sealed class SubscriptionSessionTests
{
    /// <summary>
    /// 长周期排除测试期间的实际定时回调，状态推进完全使用同一可控单调时钟。
    /// </summary>
    private const int IntervalMilliseconds = 60000;

    /// <summary>
    /// 每个会话持有相同数量的订阅，逐条核对不能仅以响应总数代替完整性。
    /// </summary>
    private const int SubscriptionsPerSession = 8;

    /// <summary>
    /// 每轮各订阅仅能交付一次保活，多会话交错请求不能重复或跨会话消费。
    /// </summary>
    [TestCase(1)]
    [TestCase(16)]
    [TestCase(64)]
    [TestCase(128)]
    public async Task PublishAcrossSessionsPreservesEverySubscription(int sessionCount)
    {
        var clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:subscription-session-tests");
        using var manager = new UaSubscriptionManager(space, clock, new UaSubscriptionOptions
        {
            MinimumInterval = IntervalMilliseconds,
            MaximumSubscriptions = sessionCount * SubscriptionsPerSession,
            MaximumSubscriptionsPerSession = SubscriptionsPerSession
        });
        var headers = new RequestHeader[sessionCount];
        var identities = new uint[sessionCount, SubscriptionsPerSession];
        for (var session = 0; session < sessionCount; session++)
        {
            headers[session] = new RequestHeader { AuthenticationToken = new UaNodeId("session-" + session, 1) };
            for (var index = 0; index < SubscriptionsPerSession; index++)
                identities[session, index] = manager.Create(Create(headers[session])).SubscriptionId;
        }
        for (var cycle = 0; cycle < 3; cycle++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(IntervalMilliseconds));
            manager.ProcessDueWork();
            var seen = new bool[sessionCount, SubscriptionsPerSession];
            for (var index = 0; index < SubscriptionsPerSession; index++)
                for (var session = sessionCount - 1; session >= 0; session--)
                {
                    var response = await manager.Publish(new PublishRequest { RequestHeader = headers[session] }, default);
                    var ownedIndex = -1;
                    for (var candidate = 0; candidate < SubscriptionsPerSession; candidate++)
                        if (response.SubscriptionId == identities[session, candidate]) ownedIndex = candidate;
                    Assert.That(ownedIndex, Is.GreaterThanOrEqualTo(0), "The response belongs to another session.");
                    Assert.That(seen[session, ownedIndex], Is.False, "A subscription was selected twice in the same cycle.");
                    seen[session, ownedIndex] = true;
                    Assert.That(response.NotificationMessage.SequenceNumber, Is.EqualTo(1));
                    Assert.That(response.NotificationMessage.NotificationData, Is.Empty);
                    Assert.That(response.AvailableSequenceNumbers, Is.Empty);
                    Assert.That(response.MoreNotifications, Is.False);
                }
            foreach (var found in seen) Assert.That(found, Is.True);
        }
    }

    /// <summary>
    /// 转移失败不能改动原归属，成功转移和孤立必须立即释放旧会话配额，删除后允许再次创建。
    /// </summary>
    [Test]
    public void TransferDetachAndDeleteReleaseOnlyThePreviousSessionCapacity()
    {
        var clock = new HandshakeClock();
        using var manager = new UaSubscriptionManager(new UaAddressSpace("urn:subscription-session-capacity"), clock,
            new UaSubscriptionOptions { MinimumInterval = IntervalMilliseconds, MaximumSubscriptions = 8, MaximumSubscriptionsPerSession = 2 });
        var first = new RequestHeader { AuthenticationToken = new UaNodeId("first", 1) };
        var second = new RequestHeader { AuthenticationToken = new UaNodeId("second", 1) };
        var owner = new UaSubscriptionOwner(UserTokenType.UserName, "subscription-owner", true);
        var a = manager.Create(Create(first), owner).SubscriptionId;
        var b = manager.Create(Create(first), owner).SubscriptionId;
        var c = manager.Create(Create(second), owner).SubscriptionId;
        var moved = manager.Transfer(new TransferSubscriptionsRequest { RequestHeader = second, SubscriptionIds = new[] { a, b } }, owner);
        Assert.That(moved.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(moved.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySubscriptions));
        Assert.That(manager.CaptureSessionSummary(first.AuthenticationToken).Subscriptions, Is.EqualTo(1));
        Assert.That(manager.CaptureSessionSummary(second.AuthenticationToken).Subscriptions, Is.EqualTo(2));
        Assert.That(manager.GetMonitoredItems(first.AuthenticationToken, b).ServerHandles, Is.Empty);
        Assert.That(manager.GetMonitoredItems(second.AuthenticationToken, a).ServerHandles, Is.Empty);
        var replacement = manager.Create(Create(first), owner).SubscriptionId;
        Assert.That(replacement, Is.Not.EqualTo(a));
        Assert.That(Assert.Throws<UaException>(() => manager.Create(Create(first), owner))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTooManySubscriptions));

        manager.RemoveSession(second.AuthenticationToken, false);
        Assert.That(manager.CaptureSessionSummary(second.AuthenticationToken).Subscriptions, Is.Zero);
        Assert.That(Assert.Throws<UaException>(() => manager.GetMonitoredItems(second.AuthenticationToken, a))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var secondReplacement = manager.Create(Create(second), owner).SubscriptionId;
        var restored = manager.Transfer(new TransferSubscriptionsRequest { RequestHeader = second, SubscriptionIds = new[] { c, a } }, owner);
        Assert.That(restored.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(restored.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySubscriptions));
        var deleted = manager.Delete(new DeleteSubscriptionsRequest { RequestHeader = second, SubscriptionIds = new[] { c, c, b } });
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadSubscriptionIdInvalid, UaStatusCodes.BadSubscriptionIdInvalid }));
        Assert.That(manager.Transfer(new TransferSubscriptionsRequest { RequestHeader = second, SubscriptionIds = new[] { a } }, owner)
            .Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(manager.GetMonitoredItems(second.AuthenticationToken, secondReplacement).ServerHandles, Is.Empty);
        manager.RemoveSession(first.AuthenticationToken, true);
        Assert.That(manager.Create(Create(first), owner).SubscriptionId, Is.Not.EqualTo(b));
    }

    /// <summary>
    /// 新请求到达时已有等待者必须先按优先级获得就绪消息，直接返回路径不能插队或重复消费。
    /// </summary>
    [Test]
    public async Task ReadyResponsesCompleteOlderRequestsBeforeTheArrivingRequest()
    {
        var clock = new HandshakeClock();
        using var manager = new UaSubscriptionManager(new UaAddressSpace("urn:subscription-session-order"), clock,
            new UaSubscriptionOptions { MinimumInterval = IntervalMilliseconds, DefaultPublishTimeout = int.MaxValue });
        var header = new RequestHeader { AuthenticationToken = new UaNodeId("ordered", 1) };
        var low = manager.Create(Create(header)).SubscriptionId;
        var highRequest = Create(header);
        highRequest.Priority = 1;
        var high = manager.Create(highRequest).SubscriptionId;
        var first = manager.Publish(new PublishRequest { RequestHeader = header }, default).AsTask();
        var second = manager.Publish(new PublishRequest { RequestHeader = header }, default).AsTask();
        Assert.That(first.IsCompleted, Is.False);
        Assert.That(second.IsCompleted, Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(IntervalMilliseconds));
        var last = manager.Publish(new PublishRequest { RequestHeader = header }, default).AsTask();
        Assert.That((await first).SubscriptionId, Is.EqualTo(high));
        Assert.That((await second).SubscriptionId, Is.EqualTo(low));
        Assert.That(last.IsCompleted, Is.False);
        Assert.That(manager.CaptureSessionSummary(header.AuthenticationToken).Publishes, Is.EqualTo(1));
        clock.Advance(TimeSpan.FromMilliseconds(IntervalMilliseconds));
        manager.ProcessDueWork();
        Assert.That((await last).SubscriptionId, Is.EqualTo(high));
        Assert.That(manager.CaptureSessionSummary(header.AuthenticationToken).Publishes, Is.Zero);
    }

    /// <summary>
    /// 共享定时入口仍回收没有新请求的会话与孤立订阅，并将活动会话的到期原因仅交付一次。
    /// </summary>
    [Test]
    public async Task DueWorkExpiresIdleAndDetachedSubscriptions()
    {
        var clock = new HandshakeClock();
        using var manager = new UaSubscriptionManager(new UaAddressSpace("urn:subscription-session-expiration"), clock,
            new UaSubscriptionOptions { MinimumInterval = IntervalMilliseconds, MaximumSubscriptions = 2, MaximumSubscriptionsPerSession = 1 });
        var first = new RequestHeader { AuthenticationToken = new UaNodeId("idle", 1) };
        var second = new RequestHeader { AuthenticationToken = new UaNodeId("detached", 1) };
        var expired = manager.Create(Create(first)).SubscriptionId;
        manager.Create(Create(second));
        manager.RemoveSession(second.AuthenticationToken, false);
        clock.Advance(TimeSpan.FromMilliseconds(3 * IntervalMilliseconds));
        manager.ProcessDueWork();
        var response = await manager.Publish(new PublishRequest { RequestHeader = first }, default);
        Assert.That(response.SubscriptionId, Is.EqualTo(expired));
        var status = (StatusChangeNotification)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0])!;
        Assert.That(status.Status, Is.EqualTo(UaStatusCodes.BadTimeout));
        Assert.That(Assert.Throws<UaException>(() => manager.Publish(new PublishRequest { RequestHeader = first }, default))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNoSubscription));
        Assert.That(manager.Create(Create(first)).SubscriptionId, Is.Not.EqualTo(expired));
        Assert.That(manager.Create(Create(second)).SubscriptionId, Is.Not.EqualTo(expired));
    }

    /// <summary>
    /// 单保活与三周期寿命使边界可直接按时钟推进，发布开关不隐式改变会话身份。
    /// </summary>
    private static CreateSubscriptionRequest Create(RequestHeader header) => new()
    {
        RequestHeader = header,
        RequestedPublishingInterval = IntervalMilliseconds,
        RequestedMaxKeepAliveCount = 1,
        RequestedLifetimeCount = 3,
        PublishingEnabled = true
    };
}
