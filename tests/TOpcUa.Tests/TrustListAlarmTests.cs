using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>信任列表告警验证真实过期边界、更新恢复及分支预算原子性，宿主无需修改任何PKI或机器配置。</summary>
public sealed class TrustListAlarmTests
{
    /// <summary>更新期限之前、相等和之后一刻度分别判断，静态属性和事件正文必须具有相同标准值。</summary>
    [TestCase(-1, false, TestName = "TrustListAlarm_BeforeDeadline")]
    [TestCase(0, true, TestName = "TrustListAlarm_AtDeadline")]
    [TestCase(1, true, TestName = "TrustListAlarm_AfterDeadline")]
    public async Task UpdateDeadlineIncludesItsExactUtcBoundary(long offset, bool active)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metadata = Metadata(clock);
        var alarm = Create(server, metadata);
        clock.Advance(metadata.UpdateFrequency.Add(TimeSpan.FromTicks(offset)));
        var snapshot = alarm.EvaluateTrustList();
        Assert.That(snapshot.Active, Is.EqualTo(active));
        Assert.That(snapshot.Retain, Is.EqualTo(active));
        Assert.That(AlarmTypeTestModel.Read(server, alarm, "TrustListId").Value, Is.EqualTo(metadata.TrustListId));
        Assert.That(AlarmTypeTestModel.Read(server, alarm, "LastUpdateTime").GetDateTime(), Is.EqualTo(metadata.LastUpdateTime));
        Assert.That(AlarmTypeTestModel.Read(server, alarm, "UpdateFrequency").GetDouble(), Is.EqualTo(metadata.UpdateFrequency.TotalMilliseconds));
        if (active) Assert.That(AlarmTypeTestModel.EventValue(snapshot, "LastUpdateTime").GetDateTime(), Is.EqualTo(metadata.LastUpdateTime));
    }

    /// <summary>更新时间立即清除活动输入但保留未确认动作；同值评估和同值更新不重发事件，下一次过期保留旧分支。</summary>
    [Test]
    public async Task UpdatingTheTrustListRecoversImmediatelyAndKeepsPendingAcknowledgements()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metadata = Metadata(clock);
        var alarm = Create(server, metadata);
        var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions { NodeId = new("trust-summary", 1), Name = "trust-summary" });
        clock.Advance(metadata.UpdateFrequency);
        var expired = alarm.EvaluateTrustList();
        Assert.That(expired.Active && expired.Retain && !expired.Acked, Is.True);
        Assert.That(alarm.EvaluateTrustList().EventId.ToArray(), Is.EqualTo(expired.EventId.ToArray()));
        var updated = metadata with { LastUpdateTime = clock.GetUtcNow().UtcDateTime };
        var recovered = alarm.UpdateTrustList(updated);
        Assert.That(!recovered.Active && recovered.Retain && !recovered.Acked, Is.True);
        Assert.That(alarm.EvaluateTrustList().EventId.ToArray(), Is.EqualTo(recovered.EventId.ToArray()));
        Assert.That(alarm.UpdateTrustList(updated).EventId.ToArray(), Is.EqualTo(recovered.EventId.ToArray()));
        Assert.That(summary.Current.ActiveCount, Is.Zero);
        Assert.That(summary.Current.UnacknowledgedCount, Is.EqualTo(1));
        clock.Advance(metadata.UpdateFrequency);
        var next = alarm.EvaluateTrustList();
        Assert.That(next.Active, Is.True);
        Assert.That(summary.Current.UnacknowledgedCount, Is.EqualTo(2));
        var confirmed = await AlarmTypeTestModel.Call(server, alarm, UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            new UaVariant(UaBuiltInType.ByteString, expired.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)));
        Assert.That(confirmed.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(alarm.Current.Active && !alarm.Current.Acked, Is.True);
        Assert.That(summary.Current.UnacknowledgedCount, Is.EqualTo(1));
    }

    /// <summary>非正频率关闭过期判断并恢复输入，但不能把标准EnabledState误改为Disabled或丢弃待确认动作。</summary>
    [TestCase(0, TestName = "TrustListAlarm_ZeroFrequency")]
    [TestCase(-1, TestName = "TrustListAlarm_NegativeFrequency")]
    public async Task NonPositiveFrequenciesDisableOnlyTheStalenessCheck(long ticks)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metadata = Metadata(clock);
        var alarm = Create(server, metadata);
        clock.Advance(metadata.UpdateFrequency);
        Assert.That(alarm.EvaluateTrustList().Active, Is.True);
        var disabled = alarm.UpdateTrustList(metadata with { UpdateFrequency = TimeSpan.FromTicks(ticks) });
        Assert.That(disabled.Enabled && !disabled.Active && disabled.Retain, Is.True);
        clock.Advance(TimeSpan.FromDays(10));
        Assert.That(alarm.EvaluateTrustList().Active, Is.False);
        Assert.That(AlarmTypeTestModel.Read(server, alarm, "UpdateFrequency").GetDouble(), Is.EqualTo(TimeSpan.FromTicks(ticks).TotalMilliseconds));
        Assert.That(alarm.UpdateTrustList(metadata).Active, Is.True);
    }

    /// <summary>未来更新时间及超出DateTime可相加范围的频率均不提前激活；上下界差值比较保持合法。</summary>
    [Test]
    public async Task FutureUpdatesAndExtremeDurationsCannotOverflowTheDeadline()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var alarm = Create(server, Metadata(clock) with { LastUpdateTime = DateTime.MaxValue, UpdateFrequency = TimeSpan.MaxValue });
        Assert.That(alarm.EvaluateTrustList().Active, Is.False);
        Assert.That(alarm.UpdateTrustList(Metadata(clock) with { LastUpdateTime = DateTime.MinValue, UpdateFrequency = TimeSpan.MaxValue }).Active, Is.False);
        Assert.That(alarm.UpdateTrustList(Metadata(clock) with { LastUpdateTime = DateTime.MinValue, UpdateFrequency = TimeSpan.FromTicks(1) }).Active, Is.True);
        Assert.That(alarm.UpdateTrustList(Metadata(clock) with { LastUpdateTime = DateTime.MaxValue, UpdateFrequency = TimeSpan.FromTicks(1) }).Active, Is.False);
    }

    /// <summary>三种DateTime标记统一到同一UTC时刻，不能受机器当前时区改变而修改告警期限。</summary>
    [TestCase(DateTimeKind.Utc)]
    [TestCase(DateTimeKind.Local)]
    [TestCase(DateTimeKind.Unspecified)]
    public async Task UpdateMetadataNormalizesUtcWithoutChangingItsInstant(DateTimeKind kind)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var expected = clock.GetUtcNow().UtcDateTime;
        var input = kind == DateTimeKind.Local ? expected.ToLocalTime() : DateTime.SpecifyKind(expected, kind);
        var alarm = Create(server, Metadata(clock) with { LastUpdateTime = input });
        var read = AlarmTypeTestModel.Read(server, alarm, "LastUpdateTime").GetDateTime();
        Assert.That(read, Is.EqualTo(expected));
        Assert.That(read.Kind, Is.EqualTo(DateTimeKind.Utc));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(alarm.EvaluateTrustList().Active, Is.True);
    }

    /// <summary>新元数据触发分支满载时，旧元数据、事件及汇总都保持原值；确认释放后同一更新可正常提交。</summary>
    [Test]
    public async Task BranchCapacityFailureCannotPartiallyCommitTrustListMetadata()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metadata = Metadata(clock);
        var alarm = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("trust-capacity", 1),
            Name = "trust-capacity",
            EventType = UaNodeIds.TrustListOutOfDateAlarmType,
            TrustListAlarm = metadata,
            MaximumBranches = 1
        });
        clock.Advance(metadata.UpdateFrequency);
        var first = alarm.EvaluateTrustList();
        var fresh = metadata with { LastUpdateTime = clock.GetUtcNow().UtcDateTime };
        alarm.UpdateTrustList(fresh);
        alarm.UpdateTrustList(metadata);
        fresh = fresh with { LastUpdateTime = fresh.LastUpdateTime.AddSeconds(1) };
        var before = alarm.UpdateTrustList(fresh);
        var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions { NodeId = new("capacity-summary", 1), Name = "capacity-summary" });
        var rejected = metadata with { TrustListId = new UaNodeId("other-trust-list", 1) };
        Assert.That(Assert.Throws<UaException>(() => alarm.UpdateTrustList(rejected))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(AlarmTypeTestModel.Read(server, alarm, "TrustListId").Value, Is.EqualTo(fresh.TrustListId));
        Assert.That(AlarmTypeTestModel.Read(server, alarm, "LastUpdateTime").GetDateTime(), Is.EqualTo(fresh.LastUpdateTime));
        Assert.That(summary.Current.ActiveCount, Is.Zero);
        Assert.That(summary.Current.UnacknowledgedCount, Is.EqualTo(2));
        Assert.That((await AlarmTypeTestModel.Call(server, alarm, UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            new UaVariant(UaBuiltInType.ByteString, first.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(alarm.UpdateTrustList(rejected).Active, Is.True);
        Assert.That(AlarmTypeTestModel.Read(server, alarm, "TrustListId").Value, Is.EqualTo(rejected.TrustListId));
    }

    /// <summary>不匹配类型、缺少监测配置和空列表身份都明确拒绝，失败不安装半份条件或覆盖原事件。</summary>
    [Test]
    public async Task InvalidIdentityAndTypeContractsPreserveTheExistingCondition()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metadata = Metadata(clock);
        var options = new UaConditionOptions { NodeId = new("invalid-trust", 1), Name = "invalid-trust", TrustListAlarm = metadata };
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        var ordinary = server.Conditions.Create(options with { TrustListAlarm = null });
        Assert.That(Assert.Throws<UaException>(() => ordinary.UpdateTrustList(metadata))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(Assert.Throws<UaException>(() => ordinary.EvaluateTrustList())!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        var unconfigured = server.Conditions.Create(options with
        {
            NodeId = new("unconfigured-trust", 1),
            Name = "unconfigured-trust",
            EventType = UaNodeIds.TrustListOutOfDateAlarmType,
            TrustListAlarm = null
        });
        Assert.That(Assert.Throws<UaException>(() => unconfigured.EvaluateTrustList())!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.Throws<ArgumentException>(() => Create(server, metadata with { TrustListId = default }));
        Assert.That(server.AddressSpace.TryGetNode(new UaNodeId("trust-alarm", 1), out _), Is.False);
        var alarm = Create(server, metadata);
        var before = alarm.Current;
        Assert.Throws<ArgumentException>(() => alarm.UpdateTrustList(metadata with { TrustListId = default }));
        Assert.That(alarm.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(unconfigured.UpdateTrustList(metadata).Active, Is.False);
        clock.Advance(metadata.UpdateFrequency);
        Assert.That(alarm.EvaluateTrustList().Active, Is.True);
    }

    /// <summary>类型与实例字段经真实TCP保留UtcTime/Duration，按顺序消费合法保活后的三次状态事件，确认不改变活动输入。</summary>
    [Test]
    public async Task TypedPropertiesAndRecoveryEventsRoundTripOverTheActualProtocol()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var metadata = Metadata(clock);
        var alarm = Create(server, metadata);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var fields = new[] { "TrustListId", "LastUpdateTime", "UpdateFrequency" }
            .Select(name => AlarmTypeTestModel.Resolve(server, alarm.NodeId, name)).ToArray();
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = fields.SelectMany(id => new[]
            { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.DataType }, new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } }).ToArray()
        }, timeout.Token);
        Assert.That(read.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Select(item => item.Value!.Value.Value), Is.EqualTo(new object[]
            { UaNodeIds.NodeId, metadata.TrustListId, UaNodeIds.UtcTime, metadata.LastUpdateTime, UaNodeIds.Duration, metadata.UpdateFrequency.TotalMilliseconds }));
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 3000,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, timeout.Token);
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("ActiveState", "Id"), Field("TrustListId"), Field("LastUpdateTime"), Field("UpdateFrequency") },
            WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[]
                { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.TrustListOutOfDateAlarmType) }) } } }
            }
        };
        var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[]
        { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
            MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = 8,
                DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) } } }
        }, timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(metadata.UpdateFrequency);
        var expired = alarm.EvaluateTrustList();
        var now = clock.GetUtcNow().UtcDateTime;
        alarm.UpdateTrustList(metadata with { LastUpdateTime = now });
        await new UaConditionClient(client).AcknowledgeAsync(alarm.NodeId, expired.EventId.ToArray(), default, timeout.Token);
        Assert.That(!alarm.Current.Active && alarm.Current.Acked && !alarm.Current.Retain, Is.True);
        var values = new List<UaEventFields>(); SubscriptionAcknowledgement[]? acknowledgements = null;
        while (values.Count < 3)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            var events = await client.PublishAsync(new PublishRequest { SubscriptionAcknowledgements = acknowledgements }, timeout.Token);
            Assert.That(events.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            var notifications = events.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>();
            values.AddRange(notifications.Select(item => UaMessageEncoding.DecodeExtension(item))
                .OfType<EventNotificationList>().SelectMany(item => item.Events!).Select(item => item.EventFields!));
            acknowledgements = notifications.Length == 0 ? null : new[] { new SubscriptionAcknowledgement {
                SubscriptionId = subscription.SubscriptionId, SequenceNumber = events.NotificationMessage.SequenceNumber } };
        }
        Assert.That(values, Has.Count.EqualTo(3));
        Assert.That(values.Select(item => item[0].GetBoolean()), Is.EqualTo(new[] { true, false, false }));
        Assert.That(values.Select(item => item[1].Value), Is.All.EqualTo(metadata.TrustListId));
        Assert.That(values.Select(item => item[2].GetDateTime()), Is.EqualTo(new[] { metadata.LastUpdateTime, now, now }));
        Assert.That(values.Select(item => item[3].GetDouble()), Is.All.EqualTo(metadata.UpdateFrequency.TotalMilliseconds));
    }

    /// <summary>每个测试配置相同的明确期限，不读取真实证书存储或机器PKI。</summary>
    private static UaTrustListAlarmOptions Metadata(HandshakeClock clock) => new()
    { TrustListId = new UaNodeId("trust-list", 1), LastUpdateTime = clock.GetUtcNow().UtcDateTime, UpdateFrequency = TimeSpan.FromSeconds(10) };

    /// <summary>正式创建入口同时安装标准字段与继承方法，不能把测试状态直接写入条件内部。</summary>
    private static UaCondition Create(UaServer server, UaTrustListAlarmOptions metadata)
        => server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("trust-alarm", 1),
            Name = "trust-alarm",
            EventType = UaNodeIds.TrustListOutOfDateAlarmType,
            TrustListAlarm = metadata
        });

    /// <summary>事件选择沿真实告警继承图解析，所有限定名均使用标准命名空间。</summary>
    private static SimpleAttributeOperand Field(params string[] path) => new()
    { TypeDefinitionId = UaNodeIds.TrustListOutOfDateAlarmType, AttributeId = UaAttributeIds.Value, BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray() };
}
