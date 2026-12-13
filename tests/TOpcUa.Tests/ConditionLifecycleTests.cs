using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>条件退场的最终清除通知保留原权限，删除、同编号重建和检查点不能改变旧正文的授权。</summary>
public sealed class ConditionLifecycleTests
{
    /// <summary>会话及角色使用独立业务身份，不能借用匿名标准角色取得条件权限。</summary>
    private static readonly UaNodeId Session = new("condition-lifecycle-session"), Operator = new("condition-lifecycle-role", 1);

    /// <summary>禁用后到期仅更新内部搁置状态，不能继续推送普通条件事件；再次启用必须报告已经解除的最新状态。</summary>
    [Test]
    public async Task DisabledShelvingExpiryRemainsSilentAndTheNextEnablePublishesCurrentState()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager, Context(server.AddressSpace, clock, _ => new[] { Operator }));
        Monitor(manager, subscription);
        var condition = Create(server);
        condition.SetActive(true);
        Assert.That((await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = condition.ShelvingStateId,
            MethodId = UaNodeIds.ShelvedStateMachineTypeTimedShelve,
            InputArguments = new[] { UaVariant.FromDouble(1000) }
        })).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = condition.NodeId,
            MethodId = UaNodeIds.ConditionTypeDisable
        })).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Events(await Publish(manager, clock)).Last().EventFields![1].GetBoolean(), Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That((await Publish(manager, clock)).NotificationMessage.NotificationData, Is.Empty);
        Assert.That((await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = condition.NodeId,
            MethodId = UaNodeIds.ConditionTypeEnable
        })).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Events(await Publish(manager, clock)).Single().EventFields![1].GetBoolean(), Is.True);
        Assert.That(condition.Current.Enabled, Is.True);
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
    }

    /// <summary>真实发布和重传可交付已删除条件的清除状态，但撤权后原正文必须拒绝并退休。</summary>
    [Test]
    public async Task RemovalPublishesTheFinalClearAndRechecksItsOriginalPermissionOnReplay()
    {
        var clock = new HandshakeClock();
        var roles = new[] { Operator };
        await using var server = new UaServer(timeProvider: clock);
        var manager = server.Subscriptions;
        var context = Context(server.AddressSpace, clock, _ => Volatile.Read(ref roles));
        var subscription = Subscribe(manager, context);
        Monitor(manager, subscription);
        var condition = Create(server);
        condition.SetActive(true);
        Assert.That(server.Conditions.Remove(condition.NodeId), Is.True);
        Assert.That(server.Conditions.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(condition.NodeId, out _), Is.False);
        var response = await Publish(manager, clock);
        var final = Events(response).Single();
        Assert.That(final.EventFields![0].Value, Is.EqualTo(condition.NodeId));
        Assert.That(final.EventFields[1].GetBoolean(), Is.False);
        Assert.That(final.EventFields[2].Value, Is.EqualTo(UaNodeIds.OffNormalAlarmType));
        Assert.That(Events(Replay(manager, subscription, response.NotificationMessage.SequenceNumber)).Single().EventFields![3].Value,
            Is.EqualTo(final.EventFields[3].Value));
        Volatile.Write(ref roles, Array.Empty<UaNodeId>());
        Assert.That(Assert.Throws<UaException>(() => Replay(manager, subscription, response.NotificationMessage.SequenceNumber))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Volatile.Write(ref roles, new[] { Operator });
        Assert.That(Assert.Throws<UaException>(() => Replay(manager, subscription, response.NotificationMessage.SequenceNumber))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
    }

    /// <summary>更宽权限的替代对象不能放行排队的旧清除通知；后继新条件仍能正常发送自己的事件。</summary>
    [Test]
    public async Task ReplacementCannotGrantAccessToRetiredInstancePayloads()
    {
        var clock = new HandshakeClock();
        var roles = new[] { Operator };
        await using var server = new UaServer(timeProvider: clock);
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager, Context(server.AddressSpace, clock, _ => Volatile.Read(ref roles)));
        Monitor(manager, subscription);
        var old = Create(server);
        old.SetActive(true, new UaLocalizedText("private-old"));
        server.Conditions.Remove(old.NodeId);
        Volatile.Write(ref roles, Array.Empty<UaNodeId>());
        var replacement = server.Conditions.Create(new UaConditionOptions { NodeId = old.NodeId, Name = "replacement" });
        Assert.That((await Publish(manager, clock)).NotificationMessage.NotificationData, Is.Empty);
        var next = replacement.SetActive(true);
        var value = Events(await Publish(manager, clock)).Single();
        Assert.That(value.EventFields![3].Value, Is.EqualTo(next.EventId.ToArray()));
        Assert.That(Assert.Throws<UaException>(() => old.SetActive(true))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
    }

    /// <summary>外部已删除部分字段或重建根对象时，目录退场只能删除原有节点且必须释放旧实例资格。</summary>
    [Test]
    public async Task ExternalPartialDeletionDoesNotStrandTheDirectoryOrRemoveReplacementNodes()
    {
        await using var server = new UaServer();
        var condition = Create(server);
        var field = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = condition.NodeId,
            ReferenceTypeId = UaNodeIds.HasProperty,
            BrowseDirection = BrowseDirection.Forward
        }).First().NodeId.NodeId;
        var replacement = new UaNode(condition.NodeId, NodeClass.Object, new UaQualifiedName(1, "external-replacement"), default);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: new[] { replacement }, removedNodes: new[] { field, condition.NodeId }));
        Assert.That(server.Conditions.Remove(condition.NodeId), Is.True);
        Assert.That(server.Conditions.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(condition.NodeId, out var installed), Is.True);
        Assert.That(installed, Is.SameAs(replacement));
        Assert.That(server.Conditions.Remove(condition.NodeId), Is.False);
        Assert.That(Assert.Throws<UaException>(() => condition.SetActive(true))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { condition.NodeId }));
        Assert.That(Create(server).SetActive(true).Retain, Is.True);
    }

    /// <summary>删除通知跨检查点保存原角色而非替代节点权限，动态撤权和原EventId仍在恢复后生效。</summary>
    [Test]
    public async Task CompletedRemovalCheckpointPreservesTheOriginalAuthorizationSnapshot()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = Create(server);
        condition.SetActive(true);
        condition.Retire();
        var value = condition.Current.Event;
        Assert.That(value.InstanceAccess?.CompletedRemoval, Is.True);
        server.Conditions.Remove(condition.NodeId);
        server.Conditions.Create(new UaConditionOptions { NodeId = condition.NodeId, Name = "wide-replacement" });
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        value.WriteCheckpoint(ref writer);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        var restored = UaEvent.ReadCheckpoint(ref reader, server.AddressSpace);
        reader.EnsureEnd();
        var roles = Array.Empty<UaNodeId>();
        var authorization = Context(server.AddressSpace, clock, _ => Volatile.Read(ref roles));
        Assert.That(restored.CheckInstance(authorization, server.AddressSpace), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Volatile.Write(ref roles, new[] { Operator });
        Assert.That(restored.CheckInstance(authorization, server.AddressSpace), Is.EqualTo(UaStatusCodes.Good));
        var key = UaEvent.FieldKey(new[] { new UaQualifiedName(0, "EventId") }, UaAttributeIds.Value);
        Assert.That(restored.Read(key).Value, Is.EqualTo(value.Read(key).Value));
        var accessBuffer = new ArrayBufferWriter<byte>();
        var accessWriter = new UaBinaryWriter(accessBuffer);
        value.InstanceAccess!.Value.WriteCheckpoint(ref accessWriter);
        var accessReader = new UaBinaryReader(accessBuffer.WrittenSpan);
        var replay = UaNotificationAccess.ReadCheckpoint(ref accessReader, server.AddressSpace);
        accessReader.EnsureEnd();
        Assert.That(replay.Check(authorization), Is.EqualTo(UaStatusCodes.Good));
        Volatile.Write(ref roles, Array.Empty<UaNodeId>());
        Assert.That(replay.Check(authorization), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>已经撤销事件来源权限的项不能接纳空刷新标记，恢复权限后同一项可正常完成刷新。</summary>
    [Test]
    public async Task RevokedRefreshTargetRejectsBeforeAnyMarkerIsQueued()
    {
        var clock = new HandshakeClock();
        var roles = new[] { Operator };
        await using var server = new UaServer(timeProvider: clock);
        var source = new UaNodeId("protected-refresh-source", 1);
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Object, new UaQualifiedName(1, "protected-refresh-source"), default,
            eventNotifier: EventNotifierType.SubscribeToEvents, options: Permissions()));
        var manager = server.Subscriptions;
        var subscription = Subscribe(manager, Context(server.AddressSpace, clock, _ => Volatile.Read(ref roles)));
        Monitor(manager, subscription, source);
        Volatile.Write(ref roles, Array.Empty<UaNodeId>());
        Assert.That(Assert.Throws<UaException>(() => manager.RefreshConditions(Session, subscription, null, Array.Empty<UaEvent>()))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Volatile.Write(ref roles, new[] { Operator });
        manager.RefreshConditions(Session, subscription, null, Array.Empty<UaEvent>());
        Assert.That(Events(await Publish(manager, clock)).Select(value => value.EventFields![2].Value),
            Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.RefreshEndEventType }));
    }

    /// <summary>服务器总分支或别名预算不足时拒绝新代次且不修改输入，删除及确认完成后准确释放准入。</summary>
    [TestCase(false, TestName = "ConditionBudget_GlobalBranches")]
    [TestCase(true, TestName = "ConditionBudget_GlobalEventAliases")]
    public async Task GlobalBudgetRejectsBeforeMutationAndRecoversAfterRemovalAndAcknowledgement(bool aliases)
    {
        await using var server = new UaServer { MaximumConditionBranches = aliases ? 10 : 2, MaximumConditionEventIds = aliases ? 8 : 100 };
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("budget-first", 1), Name = "budget-first", MaximumEventIdsPerBranch = 4 });
        var first = condition.SetActive(true);
        var before = condition.SetActive(false, new UaLocalizedText("preserved"), 600);
        var second = server.Conditions.Create(new UaConditionOptions { NodeId = new("budget-second", 1), Name = "budget-second", MaximumEventIdsPerBranch = 4 });
        Assert.That(Assert.Throws<UaException>(() => condition.SetActive(true, new UaLocalizedText("rejected"), 900))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(condition.Current.Severity, Is.EqualTo(600));
        Assert.That(condition.Current.Active, Is.False);
        Assert.That(server.Conditions.Remove(second.NodeId), Is.True);
        Assert.That(condition.SetActive(true).Active, Is.True);
        var acknowledged = await server.AddressSpace.CallAsync(new CallMethodRequest
        {
            ObjectId = condition.NodeId,
            MethodId = UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            InputArguments = new[]
            { new UaVariant(UaBuiltInType.ByteString, first.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)) }
        });
        Assert.That(acknowledged.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Conditions.Create(new UaConditionOptions { NodeId = second.NodeId, Name = "after-ack", MaximumEventIdsPerBranch = 4 }).Current.Retain, Is.False);
    }

    /// <summary>模型身份冲突发生在预留之后时必须回滚预算，不能让后继正常创建永久报满。</summary>
    [Test]
    public async Task FailedModelCreationReturnsItsReservedBranchCapacity()
    {
        await using var server = new UaServer { MaximumConditionBranches = 1, MaximumConditionEventIds = 4 };
        var identity = new UaNodeId("collision", 1);
        server.AddressSpace.AddNode(new UaNode(identity, NodeClass.Object, new UaQualifiedName(1, "collision"), default));
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(new UaConditionOptions
        { NodeId = identity, Name = "collision", MaximumEventIdsPerBranch = 4 }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.Conditions.Count, Is.Zero);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { identity }));
        Assert.That(server.Conditions.Create(new UaConditionOptions { NodeId = identity, Name = "valid", MaximumEventIdsPerBranch = 4 }).SetActive(true).Retain, Is.True);
        Assert.That(server.Conditions.Remove(identity), Is.True);
        Assert.That(server.Conditions.Create(new UaConditionOptions { NodeId = identity, Name = "recreated", MaximumEventIdsPerBranch = 4 }).Current.Retain, Is.False);
    }

    /// <summary>变量可以作为条件来源，语义类别必须属于真实BaseConditionClassType层级而不是任意对象类型。</summary>
    [Test]
    public async Task VariableSourcesAreSupportedAndUnrelatedConditionClassesAreRejected()
    {
        await using var server = new UaServer();
        var source = new UaNodeId("input-source", 1);
        server.AddressSpace.AddNode(new UaNode(source, NodeClass.Variable, new UaQualifiedName(1, "input-source"), default, UaNodeIds.Double));
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(new UaConditionOptions
        { NodeId = new("invalid-class", 1), Name = "invalid-class", SourceNode = source, ConditionClassId = UaNodeIds.BaseObjectType }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(server.Conditions.Count, Is.Zero);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("variable-condition", 1), Name = "variable-condition", SourceNode = source });
        var active = condition.SetActive(true);
        Assert.That(active.Event.SourceNode, Is.EqualTo(source));
        Assert.That(server.Conditions.RetainedEvents().Single().InstanceId, Is.EqualTo(condition.NodeId));
    }

    /// <summary>业务目录创建严格受限的原实例，字段及方法继承相同权限合同。</summary>
    private static UaCondition Create(UaServer server) => server.Conditions.Create(new UaConditionOptions
    { NodeId = new("retired-condition", 1), Name = "retired-condition", NodeOptions = Permissions() });
    /// <summary>只把事件与普通读取能力交给业务操作角色。</summary>
    private static UaNodeOptions Permissions() => new()
    {
        RolePermissions = new[] { new RolePermissionType
        { RoleId = Operator, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.ReceiveEvents | PermissionType.Call } }
    };
    /// <summary>按当前角色委托解析会话权限，供条件生命周期用例在两次操作间撤权。</summary>
    private static UaAuthorizationContext Context(UaAddressSpace space, TimeProvider clock, Func<UaAuthenticatedUser, ReadOnlyMemory<UaNodeId>> roles)
        => new(space, new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = roles }),
            new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:condition-lifecycle-client", Session), MessageSecurityMode.SignAndEncrypt, clock);
    /// <summary>真实订阅主体和会话归属一起注册，发布及重传复用相同准入。</summary>
    private static uint Subscribe(UaSubscriptionManager manager, UaAuthorizationContext authorization)
        => manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        },
            new UaSubscriptionOwner(UserTokenType.UserName, "operator", true), authorization).SubscriptionId;
    /// <summary>选择身份及清除状态，队列足够保存旧事件以检出发送前过滤缺陷。</summary>
    private static void Monitor(UaSubscriptionManager manager, uint subscription, UaNodeId source = default)
    {
        var result = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = source.IsNull ? UaNodeIds.Server : source, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 71, QueueSize = 8, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { WhereClause = new ContentFilter { Elements = new[] { new ContentFilterElement
                        { FilterOperator = FilterOperator.OfType, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand
                            { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.ConditionType) }) } } } }, SelectClauses = new[]
                    {
                        new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.ConditionType, AttributeId = UaAttributeIds.NodeId, BrowsePath = Array.Empty<UaQualifiedName>() },
                        Field(UaNodeIds.ConditionType, "Retain"), Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.BaseEventType, "EventId")
                    } }) }
            } }
        });
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }
    /// <summary>字段选择通过正式标准模型验证，不从显示文案推断状态。</summary>
    private static SimpleAttributeOperand Field(UaNodeId type, string name) => new()
    { TypeDefinitionId = type, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } };
    /// <summary>推进一次生产调度并给Publish设置失败期限。</summary>
    private static async Task<PublishResponse> Publish(UaSubscriptionManager manager, HandshakeClock clock)
    {
        clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        return await manager.Publish(new PublishRequest { RequestHeader = Header() }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
    /// <summary>Publish和Republish的通知使用相同解码断言。</summary>
    private static EventFieldList[] Events(PublishResponse response) => Events(response.NotificationMessage);
    /// <summary>原序号重传必须包含实际条件字段，不能接受空保活。</summary>
    private static EventFieldList[] Events(RepublishResponse response) => Events(response.NotificationMessage);
    /// <summary>独占通知扩展中必须存在真实事件列表。</summary>
    private static EventFieldList[] Events(NotificationMessage message)
        => ((EventNotificationList)UaMessageEncoding.DecodeExtension(message.NotificationData!.Single())!).Events!;
    /// <summary>重传复用生产缓存授权，不直接查看缓存字典。</summary>
    private static RepublishResponse Replay(UaSubscriptionManager manager, uint subscription, uint sequence)
        => manager.Republish(new RepublishRequest { RequestHeader = Header(), SubscriptionId = subscription, RetransmitSequenceNumber = sequence });
    /// <summary>所有服务都使用同一实际逻辑会话身份。</summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Session };
}
