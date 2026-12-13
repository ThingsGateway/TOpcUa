using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实订阅目录验证过滤范围的总预算、逐项上限、释放、模式和持久恢复。</summary>
public sealed class ConditionFilteredRetainBudgetTests
{
    /// <summary>会话、角色和稳定持久主体均使用不同业务身份。</summary>
    private static readonly UaNodeId Session = new("filtered-budget-session"), Reader = new("filtered-budget-reader", 1);
    /// <summary>安全稳定用户只为持久转移提供所有权，不包含认证秘密。</summary>
    private static readonly UaSubscriptionOwner Owner = new(UserTokenType.UserName, "filtered-operator", true);

    /// <summary>全局额度只允许一个项入范围，另一个项明确溢出；删除占有项或整个订阅都必须释放额度。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SharedCapacityRecoversAfterTheOwningItemOrSubscriptionIsDeleted(bool wholeSubscription)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { SubscriptionOptions = Options(1) };
        var manager = server.Subscriptions;
        var condition = Alarm(server, "shared-alarm");
        var subscription = Subscribe(manager);
        var first = Monitor(manager, subscription, 61);
        var second = Monitor(manager, subscription, 62);
        condition.SetActive(true, severity: 800);
        var initial = await Publish(manager, clock);
        Assert.That(initial, Has.Length.EqualTo(2));
        var accepted = initial.Single(value => Type(value) == UaNodeIds.OffNormalAlarmType).ClientHandle;
        Assert.That(initial.Count(value => Type(value) == UaNodeIds.EventQueueOverflowEventType), Is.EqualTo(1));
        uint remainingHandle;
        if (wholeSubscription)
        {
            Assert.That(manager.Delete(new DeleteSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { subscription } }).Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
            subscription = Subscribe(manager);
            remainingHandle = 63;
            Monitor(manager, subscription, remainingHandle);
        }
        else
        {
            Assert.That(manager.DeleteItems(new DeleteMonitoredItemsRequest
            {
                RequestHeader = Header(),
                SubscriptionId = subscription,
                MonitoredItemIds = new[] { accepted == 61 ? first : second }
            }).Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
            remainingHandle = accepted == 61 ? 62u : 61u;
        }
        condition.SetActive(true, severity: 900);
        var next = await Publish(manager, clock);
        Assert.That(next, Has.Length.EqualTo(1));
        Assert.That(next[0].ClientHandle, Is.EqualTo(remainingHandle));
        Assert.That(Type(next[0]), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
        condition.SetActive(true, severity: 600);
        Assert.That((await Publish(manager, clock)).Single().EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
    }

    /// <summary>逐项额度满时拒绝新范围并输出标准溢出，已有范围仍可退出并将额度交还给新条件。</summary>
    [TestCase(0)]
    [TestCase(1)]
    public async Task PerItemCapacityIsBoundedAndExistingScopesCanStillExit(int maximum)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { SubscriptionOptions = Options(8, maximum) };
        var manager = server.Subscriptions;
        var first = Alarm(server, "first");
        var second = Alarm(server, "second");
        var subscription = Subscribe(manager);
        Monitor(manager, subscription, 65);
        first.SetActive(true, severity: 800);
        var accepted = await Publish(manager, clock);
        Assert.That(Type(accepted.Single()), Is.EqualTo(maximum == 0 ? UaNodeIds.EventQueueOverflowEventType : UaNodeIds.OffNormalAlarmType));
        second.SetActive(true, severity: 800);
        Assert.That(Type((await Publish(manager, clock)).Single()), Is.EqualTo(UaNodeIds.EventQueueOverflowEventType));
        if (maximum == 0) return;
        first.SetActive(true, severity: 600);
        Assert.That((await Publish(manager, clock)).Single().EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        second.SetActive(true, severity: 900);
        Assert.That(Type((await Publish(manager, clock)).Single()), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
    }

    /// <summary>刷新准备超出共享范围预算时全部目标回滚，随后单项刷新及空刷新替换可准确复用全部额度。</summary>
    [Test]
    public async Task RefreshScopeBudgetChecksAllTargetsBeforeAnyCommit()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { SubscriptionOptions = Options(2, 2) };
        Alarm(server, "refresh-first").SetActive(true, severity: 800);
        Alarm(server, "refresh-second").SetActive(true, severity: 800);
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager);
        var first = Monitor(manager, subscription, 71);
        var second = Monitor(manager, subscription, 72);
        var retained = server.Conditions.RetainedEvents();
        Assert.That(Assert.Throws<UaException>(() => manager.RefreshConditions(Session, subscription, null, retained))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(manager.RefreshConditions(Session, subscription, first, retained), Is.True);
        var selected = await Publish(manager, clock);
        Assert.That(selected, Has.Length.EqualTo(4));
        Assert.That(selected.Select(value => value.ClientHandle), Is.All.EqualTo(71));
        Assert.That(manager.RefreshConditions(Session, subscription, first, Array.Empty<UaEvent>()), Is.True);
        Assert.That(manager.RefreshConditions(Session, subscription, second, retained), Is.True);
        var replaced = await Publish(manager, clock);
        Assert.That(replaced.Count(value => value.ClientHandle == 71), Is.EqualTo(2));
        Assert.That(replaced.Count(value => value.ClientHandle == 72), Is.EqualTo(4));
    }

    /// <summary>单纯监控模式禁用保留客户端最后范围，来源撤权则清除旧身份范围；恢复后新匹配/退出仍正常。</summary>
    [TestCase("mode")]
    [TestCase("role")]
    public async Task MonitoringPausePreservesScopeWhileAuthorizationLossDiscardsIt(string pause)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var roles = new[] { Reader };
        var source = new UaNodeId("protected-filter-source", 1);
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new UaQualifiedName(1, "Protected"), default,
            eventNotifier: EventNotifierType.SubscribeToEvents, options: new UaNodeOptions
            { RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.ReceiveEvents } } }));
        var authorization = new UaAuthorizationContext(server.AddressSpace, new UaAuthorizationPolicy(new UaAuthorizationOptions
        { ResolveRoles = _ => Volatile.Read(ref roles) }), new UaAuthenticatedUser(UserTokenType.UserName, Owner.Key, "urn:filtered-client", Session),
            MessageSecurityMode.SignAndEncrypt, clock);
        var manager = server.Subscriptions;
        var condition = Alarm(server, "pause-alarm", source);
        var subscription = Subscribe(manager, authorization);
        var item = Monitor(manager, subscription, 75, source);
        condition.SetActive(true, severity: 800);
        Assert.That(Type((await Publish(manager, clock)).Single()), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
        if (pause == "mode") Assert.That(SetMode(manager, subscription, item, MonitoringMode.Disabled), Is.EqualTo(UaStatusCodes.Good));
        else { Volatile.Write(ref roles, Array.Empty<UaNodeId>()); manager.ProcessDueWork(); }
        condition.SetActive(true, severity: 600);
        if (pause == "mode") Assert.That(SetMode(manager, subscription, item, MonitoringMode.Reporting), Is.EqualTo(UaStatusCodes.Good));
        else { Volatile.Write(ref roles, new[] { Reader }); manager.ProcessDueWork(); }
        condition.SetActive(true, severity: 500);
        var after = await Publish(manager, clock);
        Assert.That(after, Has.Length.EqualTo(pause == "mode" ? 1 : 0));
        if (pause == "mode") Assert.That(after[0].EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        condition.SetActive(true, severity: 800);
        Assert.That(Type((await Publish(manager, clock)).Single()), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
        condition.SetActive(true, severity: 600);
        Assert.That((await Publish(manager, clock)).Single().EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
    }

    /// <summary>持久目录恢复和标准身份转移后，不需要再一次匹配事件就应能发送正确的客户端退出清除。</summary>
    [Test]
    public async Task DurableRestoreKeepsTheLastClientScopeAcrossOwnershipTransfer()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var store = new UaMemoryDurableSubscriptionStore();
        var durable = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue };
        var condition = Alarm(server, "durable-filter-alarm");
        using var original = new UaSubscriptionManager(server.AddressSpace, clock, Options(1), durableOptions: durable);
        await original.RestoreAsync();
        var subscription = Subscribe(original);
        original.SetDurable(Session, subscription, 1);
        Monitor(original, subscription, 79);
        original.ReportEvent(condition.SetActive(true, severity: 800).Event);
        Assert.That(Type((await Publish(original, clock)).Single()), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
        await original.SaveCheckpointAsync();
        original.Dispose();
        using var restored = new UaSubscriptionManager(server.AddressSpace, clock, Options(1), durableOptions: durable);
        await restored.RestoreAsync();
        Assert.That(restored.Transfer(new TransferSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { subscription } }, Owner).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        var outside = condition.SetActive(true, severity: 600);
        restored.ReportEvent(outside.Event);
        var clear = await Publish(restored, clock);
        Assert.That(clear, Has.Length.EqualTo(1));
        Assert.That(clear[0].ClientHandle, Is.EqualTo(79));
        Assert.That(clear[0].EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        Assert.That(clear[0].EventFields![UaConditionEventLayout.EventId].Value, Is.EqualTo(outside.EventId.ToArray()));
    }

    /// <summary>最终删除即使不能交付也应回收全部原实例范围，禁用和历史分支不能永久占有共享容量。</summary>
    [TestCase("denied")]
    [TestCase("disabled")]
    [TestCase("historical")]
    public async Task ConditionRemovalReclaimsScopesEvenWhenFinalEventsCannotBeDelivered(string removal)
    {
        var clock = new HandshakeClock();
        var capacity = removal == "historical" ? 2 : 1;
        await using var server = new UaServer(timeProvider: clock) { SubscriptionOptions = Options(capacity, capacity) };
        var roles = new[] { Reader };
        var authorization = new UaAuthorizationContext(server.AddressSpace, new UaAuthorizationPolicy(new UaAuthorizationOptions
        { ResolveRoles = _ => Volatile.Read(ref roles) }), new UaAuthenticatedUser(UserTokenType.UserName, Owner.Key, "urn:filtered-client", Session),
            MessageSecurityMode.SignAndEncrypt, clock);
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("removed-filter-alarm", 1),
            Name = "removed-filter-alarm",
            SupportsFilteredRetain = true,
            NodeOptions = new UaNodeOptions { RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.ReceiveEvents } } }
        });
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager, authorization);
        var item = Monitor(manager, subscription, 83);
        var first = condition.SetActive(true, severity: 800);
        Assert.That(Type((await Publish(manager, clock)).Single()), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
        if (removal == "historical")
        {
            condition.SetActive(false);
            condition.SetActive(true, severity: 900);
            _ = await Publish(manager, clock);
            condition.Execute(UaNodeIds.AcknowledgeableConditionTypeAcknowledge, new UaMethodContext
            {
                ObjectId = condition.NodeId,
                MethodId = UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
                InputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, first.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)) }
            });
            Assert.That((await Publish(manager, clock)).Single().EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        }
        if (removal == "denied") Volatile.Write(ref roles, Array.Empty<UaNodeId>());
        if (removal == "disabled") Assert.That(SetMode(manager, subscription, item, MonitoringMode.Disabled), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Conditions.Remove(condition.NodeId), Is.True);
        var final = await Publish(manager, clock);
        Assert.That(final, Has.Length.EqualTo(removal == "historical" ? 1 : 0));
        Volatile.Write(ref roles, new[] { Reader });
        Assert.That(SetMode(manager, subscription, item, MonitoringMode.Reporting), Is.EqualTo(UaStatusCodes.Good));
        for (var index = 0; index < capacity; index++)
        {
            Alarm(server, "replacement-" + index).SetActive(true, severity: 800);
            Assert.That(Type((await Publish(manager, clock)).Single()), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
        }
    }

    /// <summary>条件单独撤权应丢弃旧范围；重新授予权限后不能从旧匹配推导一个泄漏状态的退出通知。</summary>
    [Test]
    public async Task InstanceAuthorizationLossDiscardsTheOldFilteredScope()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { SubscriptionOptions = Options(1) };
        var roles = new[] { Reader };
        var authorization = new UaAuthorizationContext(server.AddressSpace, new UaAuthorizationPolicy(new UaAuthorizationOptions
        { ResolveRoles = _ => Volatile.Read(ref roles) }), new UaAuthenticatedUser(UserTokenType.UserName, Owner.Key, "urn:filtered-client", Session),
            MessageSecurityMode.SignAndEncrypt, clock);
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("instance-revoked-alarm", 1),
            Name = "instance-revoked-alarm",
            SupportsFilteredRetain = true,
            NodeOptions = new UaNodeOptions { RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.ReceiveEvents } } }
        });
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager, authorization);
        Monitor(manager, subscription, 85);
        condition.SetActive(true, severity: 800);
        Assert.That((await Publish(manager, clock)), Has.Length.EqualTo(1));
        Volatile.Write(ref roles, Array.Empty<UaNodeId>());
        condition.SetActive(true, severity: 600);
        Assert.That((await Publish(manager, clock)), Is.Empty);
        Volatile.Write(ref roles, new[] { Reader });
        condition.SetActive(true, severity: 500);
        Assert.That((await Publish(manager, clock)), Is.Empty);
        Alarm(server, "after-instance-revocation").SetActive(true, severity: 800);
        Assert.That(Type((await Publish(manager, clock)).Single()), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
    }

    /// <summary>客户端专属清除仍受原实例权限约束，排队、重传及同编号替换都不能放宽旧正文访问。</summary>
    [TestCase("queued")]
    [TestCase("replay")]
    [TestCase("replacement")]
    public async Task FilteredClearsKeepTheirOriginalAuthorizationAndEventIdentity(string boundary)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { SubscriptionOptions = Options(1) };
        var roles = new[] { Reader };
        var authorization = new UaAuthorizationContext(server.AddressSpace, new UaAuthorizationPolicy(new UaAuthorizationOptions
        { ResolveRoles = _ => Volatile.Read(ref roles) }), new UaAuthenticatedUser(UserTokenType.UserName, Owner.Key, "urn:filtered-client", Session),
            MessageSecurityMode.SignAndEncrypt, clock);
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("private-filtered-alarm", 1),
            Name = "private-filtered-alarm",
            SupportsFilteredRetain = true,
            NodeOptions = new UaNodeOptions { RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.ReceiveEvents } } }
        });
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager, authorization);
        Monitor(manager, subscription, 87);
        condition.SetActive(true, severity: 800);
        Assert.That((await Publish(manager, clock)), Has.Length.EqualTo(1));
        var outside = condition.SetActive(true, severity: 600);
        if (boundary == "replay")
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            manager.ProcessDueWork();
            var published = await manager.Publish(new PublishRequest { RequestHeader = Header() }, default);
            var sequence = published.NotificationMessage.SequenceNumber;
            var request = new RepublishRequest { RequestHeader = Header(), SubscriptionId = subscription, RetransmitSequenceNumber = sequence };
            var clear = ((EventNotificationList)UaMessageEncoding.DecodeExtension(manager.Republish(request).NotificationMessage.NotificationData!.Single())!).Events!.Single();
            Assert.That(clear.EventFields![UaConditionEventLayout.EventId].Value, Is.EqualTo(outside.EventId.ToArray()));
            Assert.That(clear.EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
            Volatile.Write(ref roles, Array.Empty<UaNodeId>());
            Assert.That(Assert.Throws<UaException>(() => manager.Republish(request))!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Volatile.Write(ref roles, new[] { Reader });
            Assert.That(Assert.Throws<UaException>(() => manager.Republish(request))!.StatusCode, Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
        }
        else
        {
            if (boundary == "replacement")
            {
                Assert.That(server.Conditions.Remove(condition.NodeId), Is.True);
                condition = Alarm(server, "private-filtered-alarm");
            }
            Volatile.Write(ref roles, Array.Empty<UaNodeId>());
            Assert.That((await Publish(manager, clock)), Is.Empty);
            if (boundary == "replacement")
            {
                condition.SetActive(true, severity: 600);
                Assert.That((await Publish(manager, clock)), Is.Empty);
            }
        }
        Volatile.Write(ref roles, new[] { Reader });
        var next = condition.SetActive(true, severity: 900);
        var recovered = (await Publish(manager, clock)).Single();
        Assert.That(recovered.EventFields![UaConditionEventLayout.EventId].Value, Is.EqualTo(next.EventId.ToArray()));
        Assert.That(recovered.EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.True);
    }

    /// <summary>完整目录在范围解码后才发现尾部损坏也必须回滚预算，同一管理器重试合法档案后可继续退出并接纳新条件。</summary>
    [Test]
    public async Task FailedManagerRestoreDoesNotConsumeScopeCapacityBeforeRetry()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = Alarm(server, "restore-rollback-alarm");
        var store = new UaMemoryDurableSubscriptionStore();
        var durable = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue };
        uint subscription;
        using (var original = new UaSubscriptionManager(server.AddressSpace, clock, Options(1), durableOptions: durable))
        {
            await original.RestoreAsync();
            subscription = Subscribe(original);
            original.SetDurable(Session, subscription, 1);
            Monitor(original, subscription, 89);
            original.ReportEvent(condition.SetActive(true, severity: 800).Event);
            Assert.That((await Publish(original, clock)), Has.Length.EqualTo(1));
            await original.SaveCheckpointAsync();
        }
        var valid = await store.LoadAsync(default);
        var corrupt = new byte[valid.Length + 1];
        valid.Span.CopyTo(corrupt);
        await store.SaveAsync(corrupt, default);
        using var restored = new UaSubscriptionManager(server.AddressSpace, clock, Options(1), durableOptions: durable);
        var failure = await Assert.ThrowsAsync<UaException>(async () => await restored.RestoreAsync());
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(restored.Transfer(new TransferSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { subscription } }, Owner).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.BadSubscriptionIdInvalid));
        await store.SaveAsync(valid, default);
        await restored.RestoreAsync();
        Assert.That(restored.Transfer(new TransferSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { subscription } }, Owner).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        restored.ReportEvent(condition.SetActive(true, severity: 600).Event);
        Assert.That((await Publish(restored, clock)).Single().EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        restored.ReportEvent(Alarm(server, "after-restore-rollback").SetActive(true, severity: 800).Event);
        Assert.That(Type((await Publish(restored, clock)).Single()), Is.EqualTo(UaNodeIds.OffNormalAlarmType));
    }

    /// <summary>损坏或超量范围在完整验证前不能扣除共享额度，后继合法状态仍能建立一个范围。</summary>
    [TestCase("duplicate")]
    [TestCase("unknown")]
    [TestCase("disabled")]
    [TestCase("per-item")]
    [TestCase("global")]
    [TestCase("truncated")]
    public async Task InvalidScopeCheckpointsCannotConsumeTheSharedBudget(string invalid)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var first = Alarm(server, "checkpoint-first");
        var second = Alarm(server, "checkpoint-second");
        var disabled = server.Conditions.Create(new UaConditionOptions { NodeId = new("checkpoint-disabled", 1), Name = "checkpoint-disabled" });
        var options = Options(invalid == "global" ? 1 : 4, invalid == "per-item" ? 1 : 4);
        var budget = new UaConditionScopeBudget(options.MaximumFilteredRetainEntries);
        var state = new UaEventMonitoredItemState(server.AddressSpace, UaNodeIds.Server, clock, budget);
        state.Configure(Parameters(81), options);
        var original = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(original);
        state.WriteCheckpoint(ref writer);
        var corrupt = new ArrayBufferWriter<byte>();
        original.WrittenSpan[..^sizeof(int)].CopyTo(corrupt.GetSpan(original.WrittenCount));
        corrupt.Advance(original.WrittenCount - sizeof(int));
        var changed = new UaBinaryWriter(corrupt);
        var pair = invalid is "duplicate" or "per-item" or "global";
        changed.WriteInt32(pair ? 2 : 1);
        changed.WriteNodeId(invalid == "unknown" ? new UaNodeId("absent-condition", 1) : invalid == "disabled" ? disabled.NodeId : first.NodeId);
        if (invalid != "truncated") changed.WriteNodeId(default);
        if (pair) { changed.WriteNodeId(invalid == "duplicate" ? first.NodeId : second.NodeId); changed.WriteNodeId(default); }
        Assert.That(Assert.Throws<UaException>(() => ReadState(state, corrupt.WrittenMemory))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(state.Enqueue(first.SetActive(true, severity: 800).Event), Is.True);
        Assert.That(state.Take(81).EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.True);
    }

    /// <summary>真实恢复调用保留ref reader的栈生命周期，异常断言不捕获ref struct或通过反射调用私有方法。</summary>
    private static void ReadState(UaEventMonitoredItemState state, ReadOnlyMemory<byte> bytes)
    {
        var reader = new UaBinaryReader(bytes.Span);
        state.ReadCheckpoint(ref reader, 10);
        reader.EnsureEnd();
    }

    /// <summary>容量在创建前固定，普通环足够保存本例完整序列，溢出只能由被测范围预算触发。</summary>
    private static UaSubscriptionOptions Options(int total, int perItem = 1)
        => new() { MaximumFilteredRetainEntries = total, MaximumFilteredRetainEntriesPerItem = perItem };

    /// <summary>每个条件由目录创建，全部事件保留其原实例授权身份。</summary>
    private static UaCondition Alarm(UaServer server, string name, UaNodeId source = default) => server.Conditions.Create(new UaConditionOptions
    { NodeId = new(name, 1), Name = name, SupportsFilteredRetain = true, SourceNode = source.IsNull ? UaNodeIds.Server : source });

    /// <summary>绑定稳定主体和实际会话，KeepAlive为一使空队列也能在精确下一周期完成检查。</summary>
    private static uint Subscribe(UaSubscriptionManager manager, UaAuthorizationContext? authorization = null)
        => manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, Owner, authorization).SubscriptionId;

    /// <summary>监控项从正式请求创建并核对逐项结果，失败身份不能进入后续生命周期断言。</summary>
    private static uint Monitor(UaSubscriptionManager manager, uint subscription, uint handle, UaNodeId source = default)
    {
        var result = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = source.IsNull ? UaNodeIds.Server : source, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = Parameters(handle)
            } }
        }).Results!.Single();
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.MonitoredItemId;
    }

    /// <summary>正式源生成选择布局配合严重度where，退出通知必须绕过本where但保留同一选择列。</summary>
    private static MonitoringParameters Parameters(uint handle)
    {
        var filter = UaConditionCache.CreateFilter();
        filter.WhereClause = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.GreaterThanOrEqual,
            FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                    BrowsePath = new[] { new UaQualifiedName(0, "Severity") } }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(700) })
            } } }
        };
        return new MonitoringParameters { ClientHandle = handle, QueueSize = 16, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) };
    }

    /// <summary>模式改变走标准服务，不能直接写监控项的内部Mode字段。</summary>
    private static uint SetMode(UaSubscriptionManager manager, uint subscription, uint item, MonitoringMode mode)
        => manager.SetMonitoring(new SetMonitoringModeRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            MonitoringMode = mode,
            MonitoredItemIds = new[] { item }
        }).Results!.Single();

    /// <summary>共享实际时钟推进周期并解码生产通知，合法空保活单独返回空集合。</summary>
    private static async Task<EventFieldList[]> Publish(UaSubscriptionManager manager, HandshakeClock clock)
    {
        clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        var response = await manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        return response.NotificationMessage.NotificationData is { Length: > 0 } body
            ? ((EventNotificationList)UaMessageEncoding.DecodeExtension(body.Single())!).Events! : Array.Empty<EventFieldList>();
    }

    /// <summary>事件类型取实际源生成列，溢出不是读取服务状态码或数据变化品质位。</summary>
    private static UaNodeId Type(EventFieldList value) => (UaNodeId)value.EventFields![UaConditionEventLayout.EventType].Value!;
    /// <summary>每个请求独立构造头，避免多次请求共享可变身份对象。</summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Session };
}
