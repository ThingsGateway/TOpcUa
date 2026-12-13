using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实状态机和独立检查点验证寿命、授权、队列、确认及恢复原子性，不读取或改写私有运行状态。
/// </summary>
public sealed class DurableSubscriptionTests
{
    /// <summary>
    /// 原会话和接管会话身份独立，稳定用户身份只用于标准转移授权。
    /// </summary>
    private static readonly UaNodeId Session = new("durable-session"), Target = new("durable-target"), ValueId = new("durable-value", 1);
    /// <summary>
    /// 所有权不包含密码，测试匿名通道条件另有明确分支。
    /// </summary>
    private static readonly UaSubscriptionOwner Owner = new(UserTokenType.UserName, "durable-operator", true);
    /// <summary>
    /// 每例独立的单调时间与UTC时间用于精确到期边界。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 内存存储跨管理器保留正文，不借用已释放实例的对象图。
    /// </summary>
    private UaMemoryDurableSubscriptionStore _store = null!;
    /// <summary>
    /// 恢复模型使用同一应用身份，节点实时值可以与检查点时刻不同。
    /// </summary>
    private UaAddressSpace _space = null!;
    /// <summary>
    /// 当前状态机由测试拥有，重建前停止旧调度器。
    /// </summary>
    private UaSubscriptionManager _manager = null!;
    /// <summary>
    /// 源值只通过正式节点接口修改，采样仍由生产管理器驱动。
    /// </summary>
    private UaNode _value = null!;

    /// <summary>
    /// 独立恢复空存储后才接受标准持久模式方法，后台周期保持长间隔以便显式控制检查点。
    /// </summary>
    [SetUp]
    public async Task CreateState()
    {
        _clock = new HandshakeClock();
        _store = new UaMemoryDurableSubscriptionStore();
        _space = Model();
        _value = _space.TryGetNode(ValueId, out var node) ? node! : throw new InvalidOperationException("The value model is missing.");
        _manager = Manager(_space);
        await _manager.RestoreAsync();
    }

    /// <summary>
    /// 同步销毁模拟进程丢失，只撤销本例调度，不向保存点追加新内容。
    /// </summary>
    [TearDown]
    public void ReleaseState() => _manager.Dispose();

    /// <summary>
    /// 零、上限和超上限按标准修订，持久寿命超过普通订阅的周期截断边界。
    /// </summary>
    [TestCase(0u, 24u, TestName = "DurableLifetime_ZeroUsesMaximum")]
    [TestCase(1u, 1u, TestName = "DurableLifetime_OneHour")]
    [TestCase(24u, 24u, TestName = "DurableLifetime_ExactMaximum")]
    [TestCase(25u, 24u, TestName = "DurableLifetime_AboveMaximum")]
    [TestCase(uint.MaxValue, 24u, TestName = "DurableLifetime_FullWidthRequest")]
    public async Task LifetimeRevisionSurvivesCheckpointAndExpiresAtTheExactBoundary(uint requested, uint revised)
    {
        var subscription = Subscribe();
        Assert.That(_manager.SetDurable(Session, subscription, requested), Is.EqualTo(revised));
        await _manager.SaveCheckpointAsync();
        _manager.Dispose();
        _clock.Advance(TimeSpan.FromHours(revised).Subtract(TimeSpan.FromMilliseconds(1)));
        _manager = Manager(_space);
        await _manager.RestoreAsync();
        var rejected = Transfer(subscription, new UaSubscriptionOwner(UserTokenType.UserName, "another-user", true));
        Assert.That(rejected.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
    }

    /// <summary>
    /// 极大配置以无符号饱和计算寿命，最短发布周期也不会因乘法溢出变成短订阅。
    /// </summary>
    [Test]
    public async Task FullWidthLifetimeSaturatesWithoutWrappingAndKeepsThreeKeepAlivePeriods()
    {
        _manager.Dispose();
        _manager = Manager(_space, maximumHours: uint.MaxValue);
        await _manager.RestoreAsync();
        var subscription = Subscribe();
        Assert.That(_manager.SetDurable(Session, subscription, uint.MaxValue), Is.EqualTo(uint.MaxValue));
        await _manager.SaveCheckpointAsync();
        _manager.Dispose();
        _clock.Advance(TimeSpan.FromMilliseconds((double)uint.MaxValue * 20 - 1));
        _manager = Manager(_space, maximumHours: uint.MaxValue);
        await _manager.RestoreAsync();
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 请求小时数小于三个保活周期时仍保留协议下界，重启不把修订后的周期数缩回请求小时数。
    /// </summary>
    [Test]
    public async Task DurableLifetimeKeepsThreeKeepAlivePeriodsAcrossRestartAtTheExactBoundary()
    {
        var subscription = _manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = TimeSpan.FromHours(1).TotalMilliseconds,
            RequestedMaxKeepAliveCount = 3,
            RequestedLifetimeCount = 1,
            PublishingEnabled = true
        }, Owner).SubscriptionId;
        Assert.That(_manager.SetDurable(Session, subscription, 1), Is.EqualTo(1));
        await _manager.SaveCheckpointAsync();
        _manager.Dispose();
        _clock.Advance(TimeSpan.FromHours(9).Subtract(TimeSpan.FromMilliseconds(1)));
        _manager = Manager(_space);
        await _manager.RestoreAsync();
        Assert.That(Transfer(subscription, new UaSubscriptionOwner(UserTokenType.UserName, "another-user", true)).StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
    }

    /// <summary>
    /// 未知身份、其它会话、无稳定身份、未恢复和已有监控项均明确拒绝，拒绝后原订阅仍可使用。
    /// </summary>
    [Test]
    public async Task MethodPreconditionsDoNotMutateAnotherOwnerOrAnExistingMonitoredContract()
    {
        var subscription = Subscribe();
        Status(() => _manager.SetDurable(Session, 0, 1), UaStatusCodes.BadSubscriptionIdInvalid);
        Status(() => _manager.SetDurable(Target, subscription, 1), UaStatusCodes.BadUserAccessDenied);
        Monitor(subscription);
        Status(() => _manager.SetDurable(Session, subscription, 1), UaStatusCodes.BadInvalidState);
        Assert.That(_manager.GetMonitoredItems(Session, subscription).ClientHandles, Is.EqualTo(new uint[] { 17 }));
        using var ordinary = new UaSubscriptionManager(_space, _clock, new UaSubscriptionOptions());
        var normal = ordinary.Create(new CreateSubscriptionRequest { RequestHeader = Header() }, Owner).SubscriptionId;
        Status(() => ordinary.SetDurable(Session, normal, 1), UaStatusCodes.BadNotSupported);
        using var notRestored = Manager(_space);
        var fresh = notRestored.Create(new CreateSubscriptionRequest { RequestHeader = Header() }, Owner).SubscriptionId;
        Status(() => notRestored.SetDurable(Session, fresh, 1), UaStatusCodes.BadInvalidState);
        var unstable = _manager.Create(new CreateSubscriptionRequest { RequestHeader = Header() }).SubscriptionId;
        Status(() => _manager.SetDurable(Session, unstable, 1), UaStatusCodes.BadUserAccessDenied);
        await _manager.SaveCheckpointAsync();
    }

    /// <summary>
    /// 保存后新实例必须经过授权转移，未确认正文、原序号、确认结果和后继队列均保留精确身份与内容。
    /// </summary>
    [TestCase(true, TestName = "DurableRecovery_DiscardOldestQueue")]
    [TestCase(false, TestName = "DurableRecovery_ReplaceNewestQueue")]
    public async Task RecoveryPreservesRetransmissionAcknowledgementQueueOrderAndOwner(bool discardOldest)
    {
        var subscription = Durable();
        var monitored = Monitor(subscription, discardOldest: discardOldest, queue: 2);
        Tick();
        var initial = await Publish(Session);
        Assert.That(Changes(initial).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        var sequence = initial.NotificationMessage.SequenceNumber;
        foreach (var value in new[] { 20, 30, 40 }) { _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(value))); Tick(); }
        await _manager.SaveCheckpointAsync();
        await Reopen();
        Status(() => _manager.GetMonitoredItems(Session, subscription), UaStatusCodes.BadUserAccessDenied);
        Assert.That(Transfer(subscription, Owner with { Key = "foreign" }).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var transferred = Transfer(subscription);
        Assert.That(transferred.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(transferred.AvailableSequenceNumbers, Is.EqualTo(new[] { sequence }));
        Assert.That(_manager.GetMonitoredItems(Target, subscription).ServerHandles, Is.EqualTo(new[] { monitored }));
        var old = _manager.Republish(new RepublishRequest { RequestHeader = Header(Target), SubscriptionId = subscription, RetransmitSequenceNumber = sequence });
        Assert.That(old.NotificationMessage.PublishTime, Is.EqualTo(initial.NotificationMessage.PublishTime));
        Assert.That(old.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(initial.NotificationMessage.NotificationData!.Single().Body));
        var next = await Publish(Target, new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = sequence });
        Assert.That(next.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(Changes(next).Select(item => item.Value.Value!.Value.GetInt32()), Is.EqualTo(discardOldest ? new[] { 30, 40 } : new[] { 20, 40 }));
        Assert.That(next.NotificationMessage.SequenceNumber, Is.EqualTo(sequence + 1));
        Status(() => _manager.Republish(new RepublishRequest { RequestHeader = Header(Target), SubscriptionId = subscription, RetransmitSequenceNumber = sequence }),
            UaStatusCodes.BadMessageNotAvailable);
    }

    /// <summary>
    /// 普通订阅不进入检查点，已删除持久订阅的最终空检查点不会在后继重启时复活。
    /// </summary>
    [Test]
    public async Task OnlyDurableSubscriptionsRestoreAndDeletionCommitsAnEmptyDirectory()
    {
        var ordinary = Subscribe();
        var durable = Durable();
        await _manager.SaveCheckpointAsync();
        await Reopen();
        Assert.That(Transfer(ordinary).StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        Assert.That(Transfer(durable).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_manager.Delete(new DeleteSubscriptionsRequest { RequestHeader = Header(Target), SubscriptionIds = new[] { durable } }).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
        await _manager.StopAsync();
        _manager = Manager(_space);
        await _manager.RestoreAsync();
        Assert.That(Transfer(durable).StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
    }

    /// <summary>
    /// 重启待转移期间禁止采样，合法接管后按当前值继续；无Value过滤器的元数据监控也能完整恢复。
    /// </summary>
    [Test]
    public async Task AwaitingTransferDoesNotSampleAndMetadataMonitoringRestoresWithoutAnInvalidFilter()
    {
        var subscription = Durable();
        Monitor(subscription);
        Monitor(subscription, handle: 18, attribute: UaAttributeIds.DisplayName);
        Tick();
        _ = await Publish(Session);
        await _manager.SaveCheckpointAsync();
        await Reopen();
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(99)));
        Tick();
        Tick();
        await _manager.SaveCheckpointAsync();
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(77)));
        await Reopen();
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Tick();
        var values = Changes(await Publish(Target));
        Assert.That(values.Select(item => item.ClientHandle), Is.EqualTo(new uint[] { 17 }));
        Assert.That(values.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(77));
    }

    /// <summary>
    /// 完整候选末尾损坏必须拒绝且保留原正文，不能提前提交前半订阅或覆盖未成功恢复的档案。
    /// </summary>
    [Test]
    public async Task TruncationAndChangedModelRejectAtomicallyAndLeaveTheStoredCheckpointUntouched()
    {
        var first = Durable();
        Monitor(first);
        _ = Durable();
        await _manager.SaveCheckpointAsync();
        var original = (await _store.LoadAsync()).ToArray();
        await _store.SaveAsync(original.AsMemory(0, original.Length - 1));
        _manager.Dispose();
        _manager = Manager(_space);
        var error = await Assert.ThrowsAsync<UaException>(async () => await _manager.RestoreAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Transfer(first).StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        await Assert.ThrowsAsync<UaException>(async () => await _manager.SaveCheckpointAsync());
        Assert.That((await _store.LoadAsync()).ToArray(), Is.EqualTo(original[..^1]));
        await _store.SaveAsync(original);
        _manager.Dispose();
        var changed = Model();
        changed.AddNode(new UaNode(new UaNodeId("different-model", 1), NodeClass.Variable, new UaQualifiedName(1, "Changed"), default, UaNodeIds.String));
        _manager = Manager(changed);
        error = await Assert.ThrowsAsync<UaException>(async () => await _manager.RestoreAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That((await _store.LoadAsync()).ToArray(), Is.EqualTo(original));
    }

    /// <summary>
    /// 节点身份和数量不变也不能掩盖结构字段布局变化，拒绝后原布局仍能从同一正文完整恢复。
    /// </summary>
    [TestCase("width", TestName = "DurableModelLayout_FieldWidth")]
    [TestCase("name", TestName = "DurableModelLayout_FieldName")]
    [TestCase("rank", TestName = "DurableModelLayout_FieldRank")]
    public async Task SameDataTypeIdentityWithChangedLayoutRejectsWithoutOverwritingTheCheckpoint(string change)
    {
        AddStructure(_space, "unchanged");
        var subscription = Durable();
        var item = Monitor(subscription);
        await _manager.SaveCheckpointAsync();
        var original = (await _store.LoadAsync()).ToArray();
        _manager.Dispose();
        var changed = Model();
        AddStructure(changed, change);
        _manager = Manager(changed);
        var error = await Assert.ThrowsAsync<UaException>(async () => await _manager.RestoreAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        await Assert.ThrowsAsync<UaException>(async () => await _manager.SaveCheckpointAsync());
        Assert.That((await _store.LoadAsync()).ToArray(), Is.EqualTo(original));
        _manager.Dispose();
        var compatible = Model();
        AddStructure(compatible, "unchanged");
        _manager = Manager(compatible);
        await _manager.RestoreAsync();
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_manager.GetMonitoredItems(Target, subscription).ServerHandles, Is.EqualTo(new[] { item }));
    }

    /// <summary>
    /// 相同业务类型和编码身份仅改变一个字段声明，确保恢复校验观察真实结构而非目录计数。
    /// </summary>
    private static void AddStructure(UaAddressSpace space, string change)
    {
        var type = new UaNodeId("DurablePayload", 1);
        space.AddNode(new UaNode(type, NodeClass.DataType, new UaQualifiedName(1, "DurablePayload"), default,
            dataTypeDefinition: new StructureDefinition
            {
                BaseDataType = UaNodeIds.Structure,
                DefaultEncodingId = new UaNodeId("DurablePayload.Binary", 1),
                Fields = new[] { new StructureField { Name = change == "name" ? "Other" : "Payload",
                    DataType = change == "width" ? UaNodeIds.Int64 : UaNodeIds.Int32,
                    ValueRank = change == "rank" ? UaValueRanks.OneDimension : UaValueRanks.Scalar } }
            }));
        space.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, type);
    }

    /// <summary>
    /// 队列与监控项总预算在恢复前校验，较小宿主不接纳越界状态，原检查点仍可由正确配置恢复。
    /// </summary>
    [TestCase(true, TestName = "DurableCapacity_TotalQueueSlots")]
    [TestCase(false, TestName = "DurableCapacity_TotalMonitoredItems")]
    public async Task RecoveryEnforcesCurrentServerCapacityBeforeCommittingAnySubscription(bool queueLimit)
    {
        var subscription = Durable();
        Monitor(subscription, queue: 4);
        Monitor(subscription, handle: 18, queue: 4);
        await _manager.SaveCheckpointAsync();
        _manager.Dispose();
        var options = queueLimit ? new UaSubscriptionOptions { MaximumQueuedValues = 7 }
            : new UaSubscriptionOptions { MaximumMonitoredItemsPerSubscription = 1, MaximumMonitoredItems = 1 };
        _manager = Manager(_space, options);
        var error = await Assert.ThrowsAsync<UaException>(async () => await _manager.RestoreAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        await Reopen();
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_manager.GetMonitoredItems(Target, subscription).ClientHandles, Is.EqualTo(new uint[] { 17, 18 }));
    }

    /// <summary>恢复时按当前字节额度核对全部未确认消息；拒绝后的同一检查点仍可完整恢复及重传。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task RetransmissionCheckpointEnforcesCurrentByteBudget(bool serverLimit)
    {
        var subscription = Durable();
        Monitor(subscription);
        Tick();
        var message = (await Publish(Session)).NotificationMessage;
        await _manager.SaveCheckpointAsync();
        _manager.Dispose();
        _manager = Manager(_space, serverLimit ? new UaSubscriptionOptions { MaximumRetransmissionBytes = 1 }
            : new UaSubscriptionOptions { MaximumRetransmissionBytesPerSubscription = 1 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await _manager.RestoreAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        await Reopen();
        Assert.That(Transfer(subscription).AvailableSequenceNumbers, Is.EqualTo(new[] { message.SequenceNumber }));
        var replay = _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(Target),
            SubscriptionId = subscription,
            RetransmitSequenceNumber = message.SequenceNumber
        });
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(message.NotificationData!.Single().Body));
    }

    /// <summary>
    /// 调用者停止时最后一个检查点包含所有已接纳更新；停止后服务不能重启调度或取得旧目录。
    /// </summary>
    [Test]
    public async Task GracefulStopSavesTheLatestAcceptedStateAndRejectsLaterRequests()
    {
        var subscription = Durable();
        Monitor(subscription);
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(44)));
        Tick();
        await _manager.StopAsync();
        Status(() => _manager.GetMonitoredItems(Session, subscription), UaStatusCodes.BadSessionClosed);
        Assert.That(_manager.DurableStatus!.Value.LastCheckpoint, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
        _manager = Manager(_space);
        await _manager.RestoreAsync();
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Changes(await Publish(Target)).Last().Value.Value!.Value.GetInt32(), Is.EqualTo(44));
    }

    /// <summary>
    /// 已退休原节点即使以相同声明和NodeId重建，恢复也不得将旧缓存和监控资格授予新实例。
    /// </summary>
    [Test]
    public async Task ReplacedNodeIdentityCannotInheritTheRetiredMonitoredItemAfterRestart()
    {
        var subscription = Durable();
        Monitor(subscription);
        Tick();
        Assert.That(Changes(await Publish(Session)).Single().Value.Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(_space.DeleteNode(new DeleteNodesItem { NodeId = ValueId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        _space.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(99))));
        await _manager.SaveCheckpointAsync();
        await Reopen();
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
    }

    /// <summary>
    /// 恢复时保留已接纳的零严重度并恢复原队列顺序，转移前发生的事件不能进入队列。
    /// </summary>
    [Test]
    public async Task RestoredEventItemsResumeRoutingOnlyAfterAnAuthorizedTransfer()
    {
        var subscription = Durable();
        var created = _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 23, QueueSize = 4, Filter = UaMessageEncoding.EncodeExtension(new EventFilter
                {
                    SelectClauses = new[] { new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                        BrowsePath = new[] { new UaQualifiedName(0, "Severity") } } }
                }) }
            } }
        }).Results!.Single();
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_manager.ReportEvent(Event(10)), Is.EqualTo(1));
        var quiet = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "Durable", _clock.GetUtcNow().UtcDateTime,
            new UaLocalizedText("Quiet event"), 0, allowZeroSeverity: true);
        Assert.That(_manager.ReportEvent(quiet), Is.EqualTo(1));
        await _manager.SaveCheckpointAsync();
        await Reopen();
        Assert.That(_manager.ReportEvent(Event(20)), Is.Zero);
        Assert.That(Transfer(subscription).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_manager.ReportEvent(Event(30)), Is.EqualTo(1));
        Tick();
        var published = await Publish(Target);
        var events = (EventNotificationList)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!;
        Assert.That(events.Events!.Select(value => value.EventFields!.Single().GetUInt16()), Is.EqualTo(new ushort[] { 10, 0, 30 }));
    }

    /// <summary>
    /// 明确的事件业务字段用于区分保存前、等待转移及恢复后的路由结果。
    /// </summary>
    private UaEvent Event(ushort severity) => new(UaNodeIds.BaseEventType, UaNodeIds.Server, "Durable", _clock.GetUtcNow().UtcDateTime,
        new UaLocalizedText("Durable event"), severity);

    /// <summary>
    /// 固定节点声明但不固定实时值，模型签名不会错误绑定当前数据。
    /// </summary>
    private static UaAddressSpace Model()
    {
        var space = new UaAddressSpace("urn:durable-subscription-tests");
        space.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10))));
        return space;
    }

    /// <summary>
    /// 长后台周期不会影响本例主动保存，普通调度仍使用真实TimerX并共享可推进时钟。
    /// </summary>
    private UaSubscriptionManager Manager(UaAddressSpace space, UaSubscriptionOptions? options = null, uint maximumHours = 24)
        => new(space, _clock, options ?? new UaSubscriptionOptions(), durableOptions: new UaDurableSubscriptionOptions
        { Store = _store, CheckpointInterval = int.MaxValue, MaximumLifetimeInHours = maximumHours });

    /// <summary>
    /// 标准方法前保持空监控目录，以便明确区分生命周期修订和监控项创建。
    /// </summary>
    private uint Subscribe() => _manager.Create(new CreateSubscriptionRequest
    {
        RequestHeader = Header(),
        RequestedPublishingInterval = 20,
        RequestedLifetimeCount = 30,
        RequestedMaxKeepAliveCount = 2,
        PublishingEnabled = true
    }, Owner).SubscriptionId;

    /// <summary>
    /// 成功提交持久模式，后续测试只改变要验证的输入状态。
    /// </summary>
    private uint Durable()
    {
        var subscription = Subscribe();
        Assert.That(_manager.SetDurable(Session, subscription, 1), Is.EqualTo(1));
        return subscription;
    }

    /// <summary>
    /// 创建真实监控项并验证逐项状态，过滤器、队列和句柄均从正常请求进入。
    /// </summary>
    private uint Monitor(uint subscription, uint handle = 17, bool discardOldest = true, uint queue = 4, uint attribute = UaAttributeIds.Value)
    {
        var result = _manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = ValueId, AttributeId = attribute }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = handle, SamplingInterval = 20, QueueSize = queue, DiscardOldest = discardOldest }
            } }
        }).Results!.Single();
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.MonitoredItemId;
    }

    /// <summary>
    /// 不通过保存停止模拟进程丢失，再从已提交正文创建新管理器。
    /// </summary>
    private async Task Reopen()
    {
        _manager.Dispose();
        _manager = Manager(_space);
        await _manager.RestoreAsync();
    }

    /// <summary>
    /// 接管使用标准TransferSubscriptions服务，旧会话令牌不会进入恢复存储。
    /// </summary>
    private TransferResult Transfer(uint subscription, UaSubscriptionOwner? owner = null) => _manager.Transfer(new TransferSubscriptionsRequest
    { RequestHeader = Header(Target), SubscriptionIds = new[] { subscription } }, owner ?? Owner).Results!.Single();

    /// <summary>
    /// 采样和发布由同一个正式调度入口推进，避免墙钟等待造成随机多次采样。
    /// </summary>
    private void Tick()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _manager.ProcessDueWork();
    }

    /// <summary>
    /// 所有发布等待均有限，通知内容断言区分真实变化与空保活。
    /// </summary>
    private async Task<PublishResponse> Publish(UaNodeId session, params SubscriptionAcknowledgement[] acknowledgements)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await _manager.Publish(new PublishRequest { RequestHeader = Header(session), SubscriptionAcknowledgements = acknowledgements }, timeout.Token);
    }

    /// <summary>
    /// 服务头每次独立，不在不同会话或请求间共享可变身份对象。
    /// </summary>
    private static RequestHeader Header(UaNodeId? session = null) => new() { AuthenticationToken = session ?? Session };

    /// <summary>
    /// 必须从真实扩展正文解码通知，不能仅把Publish完成当成队列恢复成功。
    /// </summary>
    private static MonitoredItemNotification[] Changes(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        return ((DataChangeNotification)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).MonitoredItems!;
    }

    /// <summary>
    /// 精确状态区分实际协议拒绝与其它异常，保证失败断言命中目标业务边界。
    /// </summary>
    private static void Status(Action action, uint status) => Assert.That(Assert.Throws<UaException>(action)!.StatusCode, Is.EqualTo(status));
}
