using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过条件方法、实际标准变量和事件验证声音配置与宿主驱动的重新告警。</summary>
public sealed class AlarmReminderTests
{
    /// <summary>每例使用单调可推进时钟和独立的实际标准模型。</summary>
    private HandshakeClock _clock = null!;
    /// <summary>条件、事件源和标准方法仅由本例服务器拥有。</summary>
    private UaServer _server = null!;

    /// <summary>为每个用例创建使用可控时钟的服务器，以便推进提醒期限。</summary>
    [SetUp]
    public void CreateServer() { _clock = new HandshakeClock(); _server = new UaServer(timeProvider: _clock); }

    /// <summary>释放真实目录及其所有后台调度资源。</summary>
    [TearDown]
    public async Task ReleaseServer() => await _server.DisposeAsync();

    /// <summary>静音属于独立状态，不能把声音能力配置改成false并误导客户端认为声音已被禁用。</summary>
    [Test]
    public async Task SilencingDoesNotChangeTheAudibleEnabledConfiguration()
    {
        var condition = _server.Conditions.Create(new UaConditionOptions { NodeId = new("audible-alarm", 1), Name = "audible-alarm" });
        condition.SetActive(true);
        Assert.That(Read(condition, "AudibleEnabled").Value!.Value.GetBoolean(), Is.True);
        Assert.That((await Call(condition, UaNodeIds.AlarmConditionTypeSilence)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Read(condition, "SilenceState", "Id").Value!.Value.GetBoolean(), Is.True);
        Assert.That(Read(condition, "AudibleEnabled").Value!.Value.GetBoolean(), Is.True);
    }

    /// <summary>宿主提醒重新报告活动告警并解除静音，确认与复核保持各自独立，声音配置不随运行状态改变。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReminderForcesAcknowledgementClearsSilenceAndPreservesTheSoundConfiguration(bool audible)
    {
        var condition = Alarm(audible: audible);
        var active = condition.SetActive(true);
        Assert.That((await Call(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(active))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, Arguments(active))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(condition, UaNodeIds.AlarmConditionTypeSilence)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var before = condition.Current;
        _clock.Advance(TimeSpan.FromSeconds(1));
        var reminder = condition.ProcessReAlarm();
        Assert.That(reminder.EventId.ToArray(), Is.Not.EqualTo(before.EventId.ToArray()));
        Assert.That(reminder.Active && reminder.Retain && reminder.Confirmed, Is.True);
        Assert.That(reminder.Acked, Is.False);
        Assert.That(reminder.BranchId.IsNull, Is.True);
        Assert.That(condition.ReAlarmRepeatCount, Is.EqualTo(1));
        Assert.That(Read(condition, "ReAlarmRepeatCount").Value!.Value.GetInt16(), Is.EqualTo(1));
        Assert.That(EventValue(reminder.Event, "ReAlarmRepeatCount").GetInt16(), Is.EqualTo(1));
        Assert.That(Read(condition, "SilenceState", "Id").Value!.Value.GetBoolean(), Is.False);
        Assert.That(Read(condition, "AudibleEnabled").Value!.Value.GetBoolean(), Is.EqualTo(audible));
        Assert.That((await Call(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(reminder))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>活动和启用资格缺一时显式提醒不生成新身份，不改变计数、确认或声音状态。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task InactiveOrDisabledRemindersLeaveTheLastReportedStateIntact(bool disabled)
    {
        var condition = Alarm();
        if (disabled)
        {
            condition.SetActive(true);
            await Call(condition, UaNodeIds.AlarmConditionTypeSilence);
            Assert.That((await Call(condition, UaNodeIds.ConditionTypeDisable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
        var before = condition.Current;
        var silence = Read(condition, "SilenceState", "Id");
        var after = condition.ProcessReAlarm();
        Assert.That(after.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(after.Acked, Is.EqualTo(before.Acked));
        Assert.That(condition.ReAlarmRepeatCount, Is.Zero);
        Assert.That(Read(condition, "SilenceState", "Id"), Is.EqualTo(silence));
        Assert.That(condition.IsReAlarmEnabled, Is.True);
    }

    /// <summary>计数复位仅更新当前变量与时标，最后报告的不可变事件和EventId必须保持原值。</summary>
    [Test]
    public void CounterResetDoesNotRewriteOrPublishTheLastEvent()
    {
        var condition = Alarm();
        condition.SetActive(true);
        var reminder = condition.ProcessReAlarm();
        _clock.Advance(TimeSpan.FromMilliseconds(5));
        condition.ResetReAlarmRepeatCount();
        var reset = Read(condition, "ReAlarmRepeatCount");
        Assert.That(reset.Value!.Value.GetInt16(), Is.Zero);
        Assert.That(reset.SourceTimestamp, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
        Assert.That(condition.ReAlarmRepeatCount, Is.Zero);
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(reminder.EventId.ToArray()));
        Assert.That(EventValue(reminder.Event, "ReAlarmRepeatCount").GetInt16(), Is.EqualTo(1));
        _clock.Advance(TimeSpan.FromMilliseconds(5));
        condition.ResetReAlarmRepeatCount();
        Assert.That(Read(condition, "ReAlarmRepeatCount"), Is.EqualTo(reset));
        Assert.That(condition.ProcessReAlarm().Acked, Is.False);
        Assert.That(condition.ReAlarmRepeatCount, Is.EqualTo(1));
    }

    /// <summary>历史代次保持原重复计数，重新激活与旧EventId确认都不能串改当前计数。</summary>
    [Test]
    public async Task HistoricalReminderCountsStayWithTheirOriginalBranch()
    {
        var condition = Alarm();
        var old = condition.SetActive(true);
        condition.ProcessReAlarm();
        condition.ProcessReAlarm();
        condition.SetActive(false);
        condition.SetActive(true);
        var history = _server.Conditions.RetainedEvents().Single(value => !((UaNodeId)EventValue(value, "BranchId").Value!).IsNull);
        Assert.That(EventValue(history, "ReAlarmRepeatCount").GetInt16(), Is.EqualTo(2));
        Assert.That(condition.ReAlarmRepeatCount, Is.Zero);
        condition.ProcessReAlarm();
        condition.ResetReAlarmRepeatCount();
        Assert.That(EventValue(history, "ReAlarmRepeatCount").GetInt16(), Is.EqualTo(2));
        condition.ProcessReAlarm();
        Assert.That((await Call(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(old))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.ReAlarmRepeatCount, Is.EqualTo(1));
        Assert.That(EventValue(condition.Current.Event, "ReAlarmRepeatCount").GetInt16(), Is.EqualTo(1));
        Assert.That(EventValue(history, "ReAlarmRepeatCount").GetInt16(), Is.EqualTo(2));
    }

    /// <summary>并发宿主提醒在同一代次串行提交，计数不丢失、EventId不复用，容量内旧别名仍能确认原分支。</summary>
    [Test]
    public async Task ConcurrentHostRemindersCommitDistinctEventsWithoutLosingCountsOrAliases()
    {
        var condition = Alarm();
        var active = condition.SetActive(true);
        var events = new ConcurrentBag<UaConditionSnapshot>();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var index = 0; index < 20; index++) events.Add(condition.ProcessReAlarm());
        })));
        Assert.That(condition.ReAlarmRepeatCount, Is.EqualTo(80));
        Assert.That(events.Select(value => Convert.ToHexString(value.EventId.Span)).Distinct().Count(), Is.EqualTo(80));
        Assert.That(events.Select(value => EventValue(value.Event, "ReAlarmRepeatCount").GetInt16()).Order(),
            Is.EqualTo(Enumerable.Range(1, 80).Select(value => (short)value)));
        Assert.That((await Call(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(active))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Acked, Is.True);
        Assert.That(condition.ReAlarmRepeatCount, Is.EqualTo(80));
    }

    /// <summary>零间隔只表示没有自动策略，宿主仍可明确要求再次报告活动告警，不能把元数据误作方法权限。</summary>
    [Test]
    public void ExplicitHostReminderDoesNotRequireAnEnabledIntervalPolicy()
    {
        var condition = _server.Conditions.Create(new UaConditionOptions { NodeId = new("manual-reminder", 1), Name = "manual-reminder" });
        Assert.That(condition.IsReAlarmEnabled, Is.False);
        var active = condition.SetActive(true);
        Assert.That(condition.ProcessReAlarm().EventId.ToArray(), Is.Not.EqualTo(active.EventId.ToArray()));
        Assert.That(condition.ReAlarmRepeatCount, Is.EqualTo(1));
    }

    /// <summary>Int16计数上限明确拒绝而不回绕，失败保持静音、确认和事件身份，复位后能正常继续。</summary>
    [Test]
    public async Task CounterCapacityRejectsBeforeAnyStateMutationAndRecoversAfterReset()
    {
        var condition = Alarm();
        condition.SetActive(true);
        for (var index = 0; index < short.MaxValue; index++) condition.ProcessReAlarm();
        Assert.That(condition.ReAlarmRepeatCount, Is.EqualTo(short.MaxValue));
        Assert.That((await Call(condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, Arguments(condition.Current))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Call(condition, UaNodeIds.AlarmConditionTypeSilence)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var before = condition.Current;
        Assert.That(Assert.Throws<UaException>(() => condition.ProcessReAlarm())!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(condition.Current.Acked, Is.True);
        Assert.That(Read(condition, "SilenceState", "Id").Value!.Value.GetBoolean(), Is.True);
        Assert.That(Read(condition, "ReAlarmRepeatCount").Value!.Value.GetInt16(), Is.EqualTo(short.MaxValue));
        condition.ResetReAlarmRepeatCount();
        Assert.That(condition.ProcessReAlarm().Acked, Is.False);
        Assert.That(condition.ReAlarmRepeatCount, Is.EqualTo(1));
    }

    /// <summary>配置间隔只声明策略，不产生隐藏定时器；单调时钟跨越多轮间隔后仍须宿主显式触发。</summary>
    [Test]
    public async Task ConfiguredIntervalIsMetadataAndTheHostOwnsReminderSchedulingOverTcp()
    {
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
        var condition = Alarm();
        var active = condition.SetActive(true);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(active.EventId.ToArray()));
        Assert.That(condition.ReAlarmRepeatCount, Is.Zero);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = Field(condition, "ReAlarmTime").NodeId, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = Field(condition, "ReAlarmRepeatCount").NodeId, AttributeId = UaAttributeIds.Value }
        }
        };
        var first = (await client.ReadAsync(request, timeout.Token)).Results!;
        Assert.That(first.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(first[0].Value!.Value.GetDouble(), Is.EqualTo(1000));
        Assert.That(first[1].Value!.Value.GetInt16(), Is.Zero);
        condition.ProcessReAlarm();
        var next = (await client.ReadAsync(request, timeout.Token)).Results!;
        Assert.That(next[1].Value!.Value.GetInt16(), Is.EqualTo(1));
        Assert.That(next[1].SourceTimestamp, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
    }

    /// <summary>无效间隔在安装模型和占用目录前拒绝，修正后同一身份可以正常创建。</summary>
    [TestCase(-1)]
    [TestCase(366)]
    public void InvalidReminderIntervalsCannotLeaveAPartialCondition(int days)
    {
        var options = new UaConditionOptions { NodeId = new("invalid-reminder", 1), Name = "invalid-reminder", ReAlarmTime = TimeSpan.FromDays(days) };
        Assert.Throws<ArgumentOutOfRangeException>(() => _server.Conditions.Create(options));
        Assert.That(_server.Conditions.Count, Is.Zero);
        Assert.That(_server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        Assert.That(_server.Conditions.Create(options with { ReAlarmTime = TimeSpan.Zero }).IsReAlarmEnabled, Is.False);
    }

    /// <summary>普通条件不具备告警提醒状态，配置和实际操作均返回准确类型错误且不污染目录。</summary>
    [Test]
    public void NonAlarmConditionsCannotConfigureOrExecuteReminders()
    {
        var options = new UaConditionOptions
        {
            NodeId = new("non-alarm-reminder", 1),
            Name = "non-alarm-reminder",
            EventType = UaNodeIds.AcknowledgeableConditionType,
            ReAlarmTime = TimeSpan.FromSeconds(1)
        };
        Assert.That(Assert.Throws<UaException>(() => _server.Conditions.Create(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(_server.Conditions.Count, Is.Zero);
        var condition = _server.Conditions.Create(options with { ReAlarmTime = TimeSpan.Zero });
        var before = condition.Current;
        Assert.That(Assert.Throws<UaException>(() => condition.ProcessReAlarm())!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(Assert.Throws<UaException>(() => condition.ResetReAlarmRepeatCount())!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
    }

    /// <summary>一个实际告警支持独立确认与复核，间隔只作为宿主策略声明。</summary>
    private UaCondition Alarm(bool audible = true) => _server.Conditions.Create(new UaConditionOptions
    {
        NodeId = new("reminder-alarm", 1),
        Name = "reminder-alarm",
        RequiresConfirmation = true,
        AudibleEnabled = audible,
        ReAlarmTime = TimeSpan.FromSeconds(1)
    });

    /// <summary>确认参数使用真实事件身份和准确的标准类型，不通过内部确认位模拟方法结果。</summary>
    private static UaVariant[] Arguments(UaConditionSnapshot snapshot) => new[]
        { new UaVariant(UaBuiltInType.ByteString, snapshot.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)) };

    /// <summary>事件断言读取报告的不可变字段，不能用当前变量替代历史事件正文。</summary>
    private static UaVariant EventValue(UaEvent value, string path)
        => value.Read(UaEvent.FieldKey(new[] { new UaQualifiedName(0, path) }, UaAttributeIds.Value));

    /// <summary>按完整浏览路径读取实际模型，不能在夹具中用状态字段伪造变量结果。</summary>
    private UaDataValue Read(UaCondition condition, params string[] path) => Field(condition, path).Read(UaAttributeIds.Value);

    /// <summary>本机读取和TCP请求使用同一个真实路径解析，不假定条件内部字符串身份的构造规则。</summary>
    private UaNode Field(UaCondition condition, params string[] path)
    {
        var id = condition.NodeId;
        foreach (var segment in path)
            id = _server.AddressSpace.Browse(new BrowseDescription
            {
                NodeId = id,
                BrowseDirection = BrowseDirection.Forward,
                ResultMask = UaBrowseResultMasks.All
            }).Single(value => value.BrowseName.Name == segment).NodeId.NodeId;
        Assert.That(_server.AddressSpace.TryGetNode(id, out var node), Is.True);
        return node!;
    }

    /// <summary>运行控制通过正式地址空间调用，参数与业务状态验证沿用实际标准方法。</summary>
    private ValueTask<CallMethodResult> Call(UaCondition condition, UaNodeId method, params UaVariant[] inputs)
        => _server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = condition.NodeId, MethodId = method, InputArguments = inputs });
}
