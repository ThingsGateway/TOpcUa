using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>宿主完整状态经条件真实入口提交，验证原分支、标准方法及不可变快照的共同合同。</summary>
public sealed class ConditionImportTests
{
    /// <summary>告警、确认、恢复和完成分别只产生完整状态，业务时刻与接收时刻可不同且旧事件保持不变。</summary>
    [Test]
    public async Task CompleteStatesPreserveBusinessFieldsAndSnapshotOwnership()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-cycle", 1), Name = "import-cycle" });
        var time = clock.GetUtcNow().UtcDateTime.AddMinutes(-5);
        var input = State(time, true, false);
        var alarm = condition.ImportState(input);
        AssertState(server, condition, alarm, input);
        var identity = alarm.EventId.ToArray();
        Assert.That(MemoryMarshal.TryGetArray(alarm.EventId, out var callerStorage), Is.True);
        callerStorage.AsSpan().Fill(byte.MaxValue);
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(identity));
        var acknowledged = input with { Acked = true, Comment = new UaLocalizedText("confirmed", "en"), Time = time.AddSeconds(1) };
        AssertState(server, condition, condition.ImportState(acknowledged), acknowledged);
        var finished = acknowledged with { Active = false, Acked = false, Time = time.AddSeconds(2), Message = default };
        AssertState(server, condition, condition.ImportState(finished), finished);
        var complete = finished with { Acked = true, Retain = false, Time = time.AddSeconds(3), Comment = default };
        AssertState(server, condition, condition.ImportState(complete), complete);
        Assert.That(AlarmTypeTestModel.EventValue(alarm, "ActiveState/Id").GetBoolean(), Is.True);
        Assert.That(AlarmTypeTestModel.EventValue(alarm, "AckedState/Id").GetBoolean(), Is.False);
        Assert.That(AlarmTypeTestModel.EventValue(alarm, "Message").Value, Is.EqualTo(input.Message));
        Assert.That(AlarmTypeTestModel.EventValue(alarm, "EventId").Value, Is.EqualTo(identity));
        var restarted = condition.ImportState(input with { Time = time.AddSeconds(4) });
        Assert.That(restarted.BranchId.IsNull, Is.True);
        Assert.That(restarted.EventId.ToArray(), Is.Not.EqualTo(identity));
    }

    /// <summary>迟到状态必须显式携带原事件身份，只改变旧分支，旧分支完成后身份失效。</summary>
    [Test]
    public async Task DelayedUpdateStaysOnItsOriginalBranchAndCannotReactivateIt()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-late", 1), Name = "import-late" });
        var first = State(clock.GetUtcNow().UtcDateTime, true, false);
        var old = condition.ImportState(first);
        condition.ImportState(first with { Active = false });
        var current = condition.ImportState(first with { Time = first.Time.AddSeconds(10), SourceName = "new source" });
        var late = first with { Active = false, Time = first.Time.AddSeconds(-10), Message = new UaLocalizedText("late old state") };
        var history = condition.ImportState(late, old.EventId.Span);
        Assert.That(history.BranchId.IsNull, Is.False);
        Assert.That(AlarmTypeTestModel.EventValue(history, "Time").GetDateTime(), Is.EqualTo(late.Time));
        AssertUnchanged(current, condition.Current);
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(first, history.EventId.Span))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        var completed = condition.ImportState(late with { Acked = true, Retain = false }, history.EventId.Span);
        Assert.That(completed.Retain, Is.False);
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(late, old.EventId.Span))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEventIdUnknown));
        AssertUnchanged(current, condition.Current);
    }

    /// <summary>入口在文本、时间、状态或身份不合法时拒绝整份输入，当前事件与实际变量均保持原值。</summary>
    [TestCase("retain")]
    [TestCase("confirmation")]
    [TestCase("severity")]
    [TestCase("text")]
    [TestCase("locale")]
    [TestCase("source")]
    [TestCase("time")]
    [TestCase("receive")]
    [TestCase("identity")]
    public async Task InvalidImportDoesNotChangeTheStateOrEvent(string invalid)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-invalid", 1), Name = "import-invalid" });
        var valid = State(clock.GetUtcNow().UtcDateTime, true, false);
        var before = condition.ImportState(valid);
        var input = invalid switch
        {
            "retain" => valid with { Retain = false },
            "confirmation" => valid with { Confirmed = false },
            "severity" => valid with { Severity = 0 },
            "text" => valid with { Message = new UaLocalizedText(new string('x', 4097)) },
            "locale" => valid with { Comment = new UaLocalizedText("comment", new string('x', 65)) },
            "source" => valid with { SourceName = new string('x', 4097) },
            "time" => valid with { Time = DateTime.SpecifyKind(valid.Time, DateTimeKind.Unspecified) },
            "receive" => valid with { ReceiveTime = DateTime.SpecifyKind(valid.ReceiveTime, DateTimeKind.Local) },
            _ => valid with { Message = new UaLocalizedText("must not appear") }
        };
        Assert.Throws<UaException>(() => condition.ImportState(input, invalid == "identity" ? new byte[3] : default));
        AssertUnchanged(before, condition.Current);
        Assert.That(AlarmTypeTestModel.Read(server, condition, "Message").Value, Is.EqualTo(valid.Message));
    }

    /// <summary>显式额外保留的已确认代次也占原分支预算，满载及预先取消均不能部分建立下一代次。</summary>
    [Test]
    public async Task ManualRetentionAndCancellationUseExistingBranchBudget()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-budget", 1), Name = "import-budget", MaximumBranches = 1 });
        var state = State(clock.GetUtcNow().UtcDateTime, true, true);
        condition.ImportState(state);
        var first = condition.ImportState(state with { Active = false });
        condition.ImportState(state);
        var before = condition.ImportState(state with { Active = false });
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(state))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        AssertUnchanged(before, condition.Current);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => condition.ImportState(state, cancellationToken: cancelled.Token));
        AssertUnchanged(before, condition.Current);
        condition.ImportState(state with { Active = false, Retain = false }, first.EventId.Span);
        Assert.That(condition.ImportState(state).Active, Is.True);
    }

    /// <summary>同编号替代节点不继承旧条件的写入资格，关闭宿主后也不能再次导入状态。</summary>
    [Test]
    public async Task RemovedReplacedAndStoppedInstancesRejectImport()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var options = new UaConditionOptions { NodeId = new("import-removed", 1), Name = "import-removed" };
        var old = server.Conditions.Create(options);
        var state = State(clock.GetUtcNow().UtcDateTime, true, false);
        var snapshot = old.ImportState(state);
        Assert.That(server.Conditions.Remove(old.NodeId), Is.True);
        var replacement = server.Conditions.Create(options);
        var before = replacement.Current;
        Assert.That(Assert.Throws<UaException>(() => old.ImportState(state))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Assert.Throws<UaException>(() => replacement.ImportState(state, snapshot.EventId.Span))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEventIdUnknown));
        AssertUnchanged(before, replacement.Current);
        await server.DisposeAsync();
        Assert.That(Assert.Throws<UaException>(() => replacement.ImportState(state))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>原审批回调内导入明确拒绝，回调返回后宿主可提交完整快照；标准确认仍保留导入来源。</summary>
    [Test]
    public async Task StandardAcknowledgementRejectsReentryAndKeepsImportedSource()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var state = State(clock.GetUtcNow().UtcDateTime.AddSeconds(-2), true, false);
        var calls = 0;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("import-reentry", 1),
            Name = "import-reentry",
            OperationHandler = (operation, _) =>
            {
                calls++;
                Assert.That(operation.Condition.Current.Acked, Is.False);
                Assert.That(Assert.Throws<UaException>(() => operation.Condition.ImportState(state with { Acked = true }))!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadInvalidState));
                return UaStatusCodes.Good;
            }
        });
        var alarm = condition.ImportState(state);
        var result = await AlarmTypeTestModel.Call(server, condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            new UaVariant(UaBuiltInType.ByteString, alarm.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("operator")));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(condition.Current.Acked, Is.True);
        Assert.That(AlarmTypeTestModel.EventValue(condition.Current, "SourceName").Value, Is.EqualTo(state.SourceName));
        var committed = state with { Acked = true, Time = state.Time.AddSeconds(1), Comment = new UaLocalizedText("host confirmed") };
        AssertState(server, condition, condition.ImportState(committed), committed);
    }

    /// <summary>双阶段确认、锁存和普通条件分别服从已配置的类型合同，不能通过导入伪造不可达状态。</summary>
    [Test]
    public async Task ConfirmationAndLatchingContractsRemainEnforced()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var state = State(clock.GetUtcNow().UtcDateTime, true, false);
        var condition = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("import-confirm", 1), Name = "import-confirm", RequiresConfirmation = true });
        var first = condition.ImportState(state);
        Assert.That(first.Confirmed, Is.False);
        var reminded = condition.ImportState(state with { Confirmed = true });
        Assert.That(reminded.Confirmed, Is.True);
        Assert.That(reminded.Acked, Is.False);
        var acknowledged = condition.ImportState(state with { Acked = true });
        Assert.That(acknowledged.Confirmed, Is.False);
        var completed = condition.ImportState(state with { Active = false, Acked = true, Confirmed = true, Retain = false });
        Assert.That(completed.Retain, Is.False);
        var latched = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("import-latched", 1), Name = "import-latched", Latching = true });
        latched.ImportState(state);
        var held = latched.ImportState(state with { Active = false, Acked = true });
        Assert.That(held.Latched, Is.True);
        Assert.That(Assert.Throws<UaException>(() => latched.ImportState(state with { Active = false, Acked = true, Retain = false }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That((await AlarmTypeTestModel.Call(server, latched, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(latched.ImportState(state with { Active = false, Acked = true, Retain = false }).Retain, Is.False);
        var ordinary = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("import-ordinary", 1), Name = "import-ordinary", EventType = UaNodeIds.DialogConditionType });
        Assert.That(Assert.Throws<UaException>(() => ordinary.ImportState(state))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
    }

    /// <summary>取消在等待目录锁期间发生时，在实际提交前再次观察，不能因为最初检查成功而写入。</summary>
    [Test]
    public async Task CancellationWhileWaitingForTheConditionLockDoesNotCommit()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-wait", 1), Name = "import-wait" });
        var state = State(clock.GetUtcNow().UtcDateTime, true, false);
        var before = condition.Current;
        using var cancellation = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        Task? pending;
        lock (server.Conditions.Gate)
        {
            pending = Task.Run(() =>
            {
                entered.Set();
                condition.ImportState(state, cancellationToken: cancellation.Token);
            });
            Assert.That(entered.Wait(TimeSpan.FromSeconds(3)), Is.True);
            cancellation.Cancel();
        }
        await Assert.ThatAsync(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
        AssertUnchanged(before, condition.Current);
        Assert.That(condition.ImportState(state).Active, Is.True);
    }

    /// <summary>来源删除后不能把新的状态写入仍被宿主持有的条件；实例和先前事件保留可核对状态。</summary>
    [Test]
    public async Task MissingSourceRejectsBeforeChangingTheCondition()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var source = new UaNode(new UaNodeId("import-source", 1), NodeClass.Object, new UaQualifiedName(1, "Source"), new UaLocalizedText("Source"),
            eventNotifier: EventNotifierType.SubscribeToEvents);
        server.AddressSpace.AddNode(source);
        var condition = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("import-source-alarm", 1), Name = "import-source-alarm", SourceNode = source.NodeId });
        var state = State(clock.GetUtcNow().UtcDateTime, true, false);
        var before = condition.ImportState(state);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { source.NodeId }));
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(state with { Active = false }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        AssertUnchanged(before, condition.Current);
    }

    /// <summary>原事件身份在代次恢复后不能触发新激活，已淘汰身份和外部实例身份也无法改变当前状态。</summary>
    [Test]
    public async Task StaleAndForeignIdentitiesCannotStartAnotherCycle()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("import-identity", 1), Name = "import-identity", MaximumEventIdsPerBranch = 2 });
        var other = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-other", 1), Name = "import-other" });
        var state = State(clock.GetUtcNow().UtcDateTime, true, false);
        var first = condition.ImportState(state);
        var idle = condition.ImportState(state with { Active = false });
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(state, first.EventId.Span))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        AssertUnchanged(idle, condition.Current);
        condition.ImportState(state with { Active = false, Comment = new UaLocalizedText("next") });
        var before = condition.Current;
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(state, first.EventId.Span))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEventIdUnknown));
        var foreign = other.ImportState(state);
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(state, foreign.EventId.Span))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEventIdUnknown));
        AssertUnchanged(before, condition.Current);
    }

    /// <summary>停用期间导入仍保存宿主输入，标准启用恢复原资格；业务时间不会改写既有控制转换时钟。</summary>
    [Test]
    public async Task DisabledImportPreservesHostFieldsForStandardEnable()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-disabled", 1), Name = "import-disabled" });
        Assert.That((await AlarmTypeTestModel.Call(server, condition, UaNodeIds.ConditionTypeDisable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var state = State(clock.GetUtcNow().UtcDateTime.AddDays(-1), true, false);
        var imported = condition.ImportState(state);
        Assert.That(imported.Enabled, Is.False);
        Assert.That(imported.Retain, Is.False);
        Assert.That(imported.Active, Is.True);
        Assert.That(AlarmTypeTestModel.EventValue(imported, "Time").GetDateTime(), Is.EqualTo(state.Time));
        Assert.That(AlarmTypeTestModel.EventValue(imported, "ActiveState/TransitionTime").GetDateTime(), Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That((await AlarmTypeTestModel.Call(server, condition, UaNodeIds.ConditionTypeEnable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Retain, Is.True);
        Assert.That(AlarmTypeTestModel.EventValue(condition.Current, "SourceName").Value, Is.EqualTo(state.SourceName));
        Assert.That(AlarmTypeTestModel.EventValue(condition.Current, "Comment").Value, Is.EqualTo(state.Comment));
    }

    /// <summary>服务器总分支预算与单条件预算同样在写入前检查，释放旧分支后原请求可正常成功。</summary>
    [Test]
    public async Task ServerBranchBudgetIsReturnedAfterAnImportedBranchCompletes()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { MaximumConditionBranches = 2 };
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-total-budget", 1), Name = "import-total-budget" });
        var state = State(clock.GetUtcNow().UtcDateTime, true, false);
        var first = condition.ImportState(state);
        condition.ImportState(state with { Active = false });
        condition.ImportState(state);
        var before = condition.ImportState(state with { Active = false });
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(state))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        AssertUnchanged(before, condition.Current);
        condition.ImportState(state with { Active = false, Acked = true, Retain = false }, first.EventId.Span);
        Assert.That(condition.ImportState(state).Active, Is.True);
    }

    /// <summary>历史分支的锁存位不再控制当前输入，完成确认后必须能结束该旧分支并归还预算。</summary>
    [Test]
    public async Task HistoricalLatchingDoesNotPreventCompletingTheOriginalBranch()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("import-history-latch", 1), Name = "import-history-latch", Latching = true, MaximumBranches = 1 });
        var state = State(clock.GetUtcNow().UtcDateTime, true, false);
        var first = condition.ImportState(state);
        condition.ImportState(state with { Active = false });
        var current = condition.ImportState(state);
        var completed = condition.ImportState(state with { Active = false, Acked = true, Retain = false }, first.EventId.Span);
        Assert.That(completed.BranchId.IsNull, Is.False);
        Assert.That(completed.Latched, Is.True);
        Assert.That(completed.Retain, Is.False);
        AssertUnchanged(current, condition.Current);
        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(state, first.EventId.Span))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEventIdUnknown));
        condition.ImportState(state with { Active = false });
        Assert.That(condition.ImportState(state).Active, Is.True);
    }

    /// <summary>TCP订阅只收到完整导入状态，标准刷新重用原身份，标准确认后原来源仍可读取。</summary>
    [Test]
    public async Task TcpRefreshAndAcknowledgeUseTheImportedCompleteEvent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("import-network", 1), Name = "import-network" });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        { RequestedPublishingInterval = 20, RequestedLifetimeCount = 300, RequestedMaxKeepAliveCount = 10, PublishingEnabled = true }, timeout.Token);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 91, QueueSize = 16, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(UaConditionCache.CreateFilter()) }
            } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var input = State(clock.GetUtcNow().UtcDateTime.AddHours(-1), true, false);
        var imported = condition.ImportState(input);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var events = Events(await client.PublishAsync(new PublishRequest(), timeout.Token));
        Assert.That(events, Has.Length.EqualTo(1));
        var decoded = UaConditionEvent.Decode(events.Single());
        Assert.That(decoded.EventId.ToArray(), Is.EqualTo(imported.EventId.ToArray()));
        Assert.That(decoded.Active, Is.True);
        Assert.That(decoded.Acked, Is.False);
        Assert.That(decoded.Time, Is.EqualTo(input.Time));
        Assert.That(decoded.ReceiveTime, Is.EqualTo(input.ReceiveTime));
        Assert.That(decoded.Comment, Is.EqualTo(input.Comment));
        Assert.That(decoded.Quality, Is.EqualTo(input.Quality));
        var methods = new UaConditionClient(client);
        await methods.ConditionRefreshAsync(subscription.SubscriptionId, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var refreshed = Events(await client.PublishAsync(new PublishRequest(), timeout.Token));
        var retained = refreshed.Where(item => item.EventFields![UaConditionEventLayout.EventType].Value is UaNodeId type
            && type == condition.Current.Event.EventType).ToArray();
        Assert.That(retained, Has.Length.EqualTo(1));
        Assert.That(UaConditionEvent.Decode(retained[0]).EventId.ToArray(), Is.EqualTo(imported.EventId.ToArray()));
        await methods.AcknowledgeAsync(condition.NodeId, imported.EventId, new UaLocalizedText("tcp operator"), timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        Assert.That(UaConditionEvent.Decode(Events(await client.PublishAsync(new PublishRequest(), timeout.Token)).Single()).Acked, Is.True);
        var source = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
            { NodeId = AlarmTypeTestModel.Resolve(server, condition.NodeId, "SourceName"), AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(source.Results!.Single().Value!.Value.Value, Is.EqualTo(input.SourceName));
    }

    /// <summary>新激活需报告旧分支时，动态授权回调也只能读取完整新状态，不能观察上一代或默认字段。</summary>
    [Test]
    public async Task ReentrantAuthorizationSeesOnlyTheCompleteNewCycle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        var role = new UaNodeId("import-observer-role", 1);
        var sourceId = new UaNodeId("import-observer-source", 1);
        UaCondition? condition = null;
        UaConditionUpdate? incoming = null;
        var observerThread = 0;
        var observations = new System.Collections.Generic.List<UaConditionSnapshot>();
        await using var server = new UaServer(timeProvider: clock)
        {
            Authorization = new UaAuthorizationOptions
            {
                ResolveRoles = _ =>
                {
                    if (Environment.CurrentManagedThreadId == observerThread)
                    {
                        observations.Add(condition!.Current);
                        Assert.That(Assert.Throws<UaException>(() => condition.ImportState(incoming!))!.StatusCode,
                            Is.EqualTo(UaStatusCodes.BadInvalidState));
                    }
                    return new[] { role };
                }
            }
        };
        server.AddressSpace.AddNode(new UaNode(sourceId, NodeClass.Object, new UaQualifiedName(1, "Source"), new UaLocalizedText("Source"),
            eventNotifier: EventNotifierType.SubscribeToEvents, options: new UaNodeOptions
            {
                RolePermissions = new[]
            { new RolePermissionType { RoleId = role, Permissions = PermissionType.Browse | PermissionType.ReceiveEvents } }
            }));
        condition = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("import-observer", 1), Name = "import-observer", SourceNode = sourceId });
        var oldState = State(clock.GetUtcNow().UtcDateTime, true, false);
        condition.ImportState(oldState);
        condition.ImportState(oldState with { Active = false });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        { RequestedPublishingInterval = 20, RequestedLifetimeCount = 300, RequestedMaxKeepAliveCount = 10, PublishingEnabled = true }, timeout.Token);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = sourceId, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 72, QueueSize = 16, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(UaConditionCache.CreateFilter()) }
            } }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        incoming = oldState with
        {
            Time = oldState.Time.AddSeconds(1),
            SourceName = "new cycle source",
            Severity = 900,
            Message = new UaLocalizedText("new cycle message"),
            Comment = new UaLocalizedText("new cycle comment")
        };
        UaConditionSnapshot imported;
        observerThread = Environment.CurrentManagedThreadId;
        try { imported = condition.ImportState(incoming); }
        finally { observerThread = 0; }
        Assert.That(observations, Is.Not.Empty);
        foreach (var observed in observations)
        {
            Assert.That(observed.Event, Is.SameAs(imported.Event));
            Assert.That(observed.Active, Is.True);
            Assert.That(observed.Acked, Is.False);
            Assert.That(observed.Comment, Is.EqualTo(incoming.Comment));
            Assert.That(observed.Severity, Is.EqualTo(incoming.Severity));
            Assert.That(AlarmTypeTestModel.EventValue(observed, "SourceName").Value, Is.EqualTo(incoming.SourceName));
        }
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var events = Events(await client.PublishAsync(new PublishRequest(), timeout.Token)).Select(UaConditionEvent.Decode).ToArray();
        Assert.That(events, Has.Length.EqualTo(2));
        Assert.That(events[0].BranchId.IsNull, Is.False);
        Assert.That(events[1].EventId.ToArray(), Is.EqualTo(imported.EventId.ToArray()));
    }

    /// <summary>测试输入使用真实UTC时间和彼此不同的业务字段，防止仅校验状态位的弱断言。</summary>
    private static UaConditionUpdate State(DateTime time, bool active, bool acked) => new()
    {
        Active = active,
        Acked = acked,
        Retain = true,
        Time = time,
        ReceiveTime = time.AddSeconds(7),
        SourceName = "host pump",
        Severity = 820,
        Quality = UaStatusCodes.Uncertain,
        Message = new UaLocalizedText("pressure exceeded", "en"),
        Comment = new UaLocalizedText("host detail", "en")
    };

    /// <summary>同时核对公开快照、冻结事件及实际变量，避免字段仅在一种表示中更新。</summary>
    private static void AssertState(UaServer server, UaCondition condition, UaConditionSnapshot actual, UaConditionUpdate input)
    {
        Assert.That(actual.Active, Is.EqualTo(input.Active));
        Assert.That(actual.Acked, Is.EqualTo(input.Acked));
        Assert.That(actual.Retain, Is.EqualTo(input.Retain));
        Assert.That(actual.Comment, Is.EqualTo(input.Comment));
        Assert.That(actual.Severity, Is.EqualTo(input.Severity));
        Assert.That(actual.Quality, Is.EqualTo(input.Quality));
        Assert.That(AlarmTypeTestModel.EventValue(actual, "Time").GetDateTime(), Is.EqualTo(input.Time));
        Assert.That(AlarmTypeTestModel.EventValue(actual, "ReceiveTime").GetDateTime(), Is.EqualTo(input.ReceiveTime));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "SourceName").Value, Is.EqualTo(input.SourceName));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "Message").Value, Is.EqualTo(input.Message));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "Comment").Value, Is.EqualTo(input.Comment));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "ActiveState", "Id").GetBoolean(), Is.EqualTo(input.Active));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AckedState", "Id").GetBoolean(), Is.EqualTo(input.Acked));
    }

    /// <summary>失败不能替换事件对象或任何公开状态，身份使用内容比较而不是内存地址。</summary>
    private static void AssertUnchanged(UaConditionSnapshot before, UaConditionSnapshot after)
    {
        Assert.That(after.Event, Is.SameAs(before.Event));
        Assert.That(after.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(after.Active, Is.EqualTo(before.Active));
        Assert.That(after.Acked, Is.EqualTo(before.Acked));
        Assert.That(after.Comment, Is.EqualTo(before.Comment));
        Assert.That(after.Retain, Is.EqualTo(before.Retain));
    }

    /// <summary>提取真实Publish中的事件，保活或其他通知不能冒充目标事件。</summary>
    private static EventFieldList[] Events(PublishResponse response)
        => ((EventNotificationList)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).Events!;
}
