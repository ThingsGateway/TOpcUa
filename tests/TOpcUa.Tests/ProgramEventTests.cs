using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>程序最终事件经过真实订阅队列、检查点和重传，原权限不能由同身份宽权限替代对象覆盖。</summary>
public sealed class ProgramEventTests
{
    /// <summary>测试主体、接管会话和业务角色有独立身份，便于动态撤权验证。</summary>
    private static readonly UaNodeId Session = new("program-event-session"), Target = new("program-event-target"), Operator = new("program-event-operator", 1);
    /// <summary>持久订阅所有者使用稳定用户主体，原会话令牌不作为恢复凭据。</summary>
    private static readonly UaSubscriptionOwner Owner = new(UserTokenType.UserName, "program-operator", true);

    /// <summary>一个边沿的多个程序转换及审计效果全部报告，默认标准效果同样保留，不按最后一个声明覆盖。</summary>
    [Test]
    public async Task EveryDeclaredConcreteEffectIsReportedWithItsProgramFields()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { Auditing = true };
        var program = server.Programs.Create(new UaProgramOptions { NodeId = new("many-effects", 1), Name = "Effects", TransitionHandler = ProgramTestModel.Results });
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        for (var index = 0; index < 4; index++)
        {
            var id = new UaNodeId("program-effect/" + index, 1);
            nodes.Add(new UaNode(id, NodeClass.ObjectType, new(1, "Effect" + index), default));
            references.Add(new(index < 2 ? UaNodeIds.ProgramTransitionEventType : UaNodeIds.AuditProgramTransitionEventType, UaNodeIds.HasSubtype, id));
            references.Add(new(UaNodeIds.ProgramStateMachineType, UaNodeIds.GeneratesEvent, id));
            references.Add(new(UaNodeIds.ProgramStateMachineTypeReadyToRunning, UaNodeIds.HasEffect, id));
        }
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        var manager = server.Subscriptions; var subscription = Subscribe(manager);
        Monitor(manager, subscription);
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var events = Events(await Publish(manager, clock, Session));
        Assert.That(events, Has.Length.EqualTo(6));
        var types = events.Select(item => (UaNodeId)item.EventFields![0].Value!).ToArray();
        Assert.That(types.Distinct().Count(), Is.EqualTo(6));
        Assert.That(types, Is.SupersetOf(nodes.Select(item => item.NodeId)));
        foreach (var item in events)
            if (server.AddressSpace.IsSubtypeOf((UaNodeId)item.EventFields![0].Value!, UaNodeIds.ProgramTransitionEventType))
                Assert.That(item.EventFields[3].GetUInt32(), Is.EqualTo(37u));
            else Assert.That(item.EventFields[4].GetBoolean(), Is.True);
    }

    /// <summary>真实自动删除事件的排队正文和已发送缓存均可恢复，EventId不变且重传时继续执行原动态权限。</summary>
    [TestCase(false, TestName = "ProgramCheckpoint_QueuedFinalEvent")]
    [TestCase(true, TestName = "ProgramCheckpoint_SentFinalEvent")]
    public async Task CompletedRemovalSurvivesCheckpointAndRechecksOriginalPermissions(bool sent)
    {
        var clock = new HandshakeClock(); var roles = new[] { Operator };
        var store = new UaMemoryDurableSubscriptionStore();
        var durable = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue };
        await using var server = new UaServer(timeProvider: clock) { DurableSubscriptions = durable };
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("checkpoint-program", 1),
            Name = "Checkpoint",
            AutoDelete = true,
            NodeOptions = new UaNodeOptions
            {
                RolePermissions = new[] { new RolePermissionType { RoleId = Operator,
                Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Call | PermissionType.ReceiveEvents } }
            }
        });
        var manager = server.Subscriptions; await manager.RestoreAsync();
        var subscription = Subscribe(manager, Authorization(server.AddressSpace, clock, Session, _ => Volatile.Read(ref roles)));
        Assert.That(manager.SetDurable(Session, subscription, 1), Is.EqualTo(1));
        Monitor(manager, subscription, UaNodeIds.ProgramTransitionEventType);
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.AddressSpace.TryGetNode(program.NodeId, out _), Is.False);
        server.AddressSpace.AddNode(new UaNode(program.NodeId, NodeClass.Object, new(1, "WideReplacement"), default, typeDefinition: UaNodeIds.BaseObjectType));
        PublishResponse? original = sent ? await Publish(manager, clock, Session) : null;
        await manager.SaveCheckpointAsync();
        original ??= await Publish(manager, clock, Session);
        var expected = Events(original).Single();
        Assert.That(expected.EventFields![1].Value, Is.EqualTo(program.NodeId));
        Assert.That(((byte[])expected.EventFields[2].Value!), Is.Not.Empty);
        using var restored = new UaSubscriptionManager(server.AddressSpace, clock, new UaSubscriptionOptions(), durableOptions: durable);
        await restored.RestoreAsync();
        Assert.That(restored.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = new() { AuthenticationToken = Target },
            SubscriptionIds = new[] { subscription }
        }, Owner, Authorization(server.AddressSpace, clock, Target, _ => Volatile.Read(ref roles))).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var response = sent ? null : await Publish(restored, clock, Target);
        var sequence = response?.NotificationMessage.SequenceNumber ?? original.NotificationMessage.SequenceNumber;
        var replay = Replay(restored, subscription, sequence);
        var actual = Events(replay.NotificationMessage).Single();
        Assert.That(actual.EventFields![2].Value, Is.EqualTo(expected.EventFields[2].Value));
        Assert.That(actual.EventFields[1].Value, Is.EqualTo(program.NodeId));
        Volatile.Write(ref roles, Array.Empty<UaNodeId>());
        ProgramTestModel.Reject(() => Replay(restored, subscription, sequence), UaStatusCodes.BadUserAccessDenied);
        Volatile.Write(ref roles, new[] { Operator });
        ProgramTestModel.Reject(() => Replay(restored, subscription, sequence), UaStatusCodes.BadMessageNotAvailable);
    }

    /// <summary>正常订阅和持久模式都从同一标准创建服务进入，不能直接写队列。</summary>
    private static uint Subscribe(UaSubscriptionManager manager, UaAuthorizationContext? authorization = null)
        => manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }, Owner, authorization).SubscriptionId;

    /// <summary>恢复后的会话仍在每次发送时解析业务角色，不把检查点中的历史准入当作永久许可。</summary>
    private static UaAuthorizationContext Authorization(UaAddressSpace space, TimeProvider clock, UaNodeId session,
        Func<UaAuthenticatedUser, ReadOnlyMemory<UaNodeId>> roles) => new(space,
            new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = roles }),
            new UaAuthenticatedUser(UserTokenType.UserName, "program-operator", "urn:program-event-client", session), MessageSecurityMode.SignAndEncrypt, clock);

    /// <summary>投影选择包括真实类型、来源、唯一事件身份及专属程序字段，队列不截断完整效果集。</summary>
    private static void Monitor(UaSubscriptionManager manager, uint subscription, UaNodeId eventType = default)
    {
        var result = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            SubscriptionId = subscription,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = 37, QueueSize = 16, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(new EventFilter { WhereClause = eventType.IsNull ? ProgramEffects() : new ContentFilter { Elements = new[] {
                        new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(
                            new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, eventType) }) } } } },
                        SelectClauses = new[] { Field(UaNodeIds.BaseEventType, "EventType"),
                        Field(UaNodeIds.BaseEventType, "SourceNode"), Field(UaNodeIds.BaseEventType, "EventId"),
                        Field(UaNodeIds.ProgramTransitionEventType, "IntermediateResult"), Field(UaNodeIds.AuditEventType, "Status") } }) } } }
        });
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>按真实类型及其派生筛选程序和审计效果，诊断目录的合法模型变更不混入程序通知集合。</summary>
    private static ContentFilter ProgramEffects() => new()
    {
        Elements = new[] {
        new ContentFilterElement { FilterOperator = FilterOperator.Or, FilterOperands = new[] {
            UaMessageEncoding.EncodeExtension(new ElementOperand { Index = 1 }),
            UaMessageEncoding.EncodeExtension(new ElementOperand { Index = 2 }) } },
        new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] {
            UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.ProgramTransitionEventType) }) } },
        new ContentFilterElement { FilterOperator = FilterOperator.OfType, FilterOperands = new[] {
            UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.AuditProgramTransitionEventType) }) } }
    }
    };

    /// <summary>字段路径使用真实标准限定名，过滤器由生产编译器校验。</summary>
    private static SimpleAttributeOperand Field(UaNodeId type, string name) => new()
    { TypeDefinitionId = type, AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, name) } };
    /// <summary>显式推进单调时钟，不以墙钟延时控制调度交错。</summary>
    private static async Task<PublishResponse> Publish(UaSubscriptionManager manager, HandshakeClock clock, UaNodeId session)
    {
        clock.Advance(TimeSpan.FromMilliseconds(20)); manager.ProcessDueWork();
        return await manager.Publish(new PublishRequest { RequestHeader = new() { AuthenticationToken = session } }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
    /// <summary>普通发布和重传使用同一个通知解码过程，保活不能充当最终事件。</summary>
    private static EventFieldList[] Events(PublishResponse response) => Events(response.NotificationMessage);
    /// <summary>最终事件必须为真实EventNotificationList中的独占字段正文。</summary>
    private static EventFieldList[] Events(NotificationMessage message) => message.NotificationData!.Select(value => UaMessageEncoding.DecodeExtension(value))
        .OfType<EventNotificationList>().SelectMany(item => item.Events!).ToArray();
    /// <summary>原序号重传继续走生产授权缓存，不访问其内部字典。</summary>
    private static RepublishResponse Replay(UaSubscriptionManager manager, uint subscription, uint sequence)
        => manager.Republish(new RepublishRequest { RequestHeader = new() { AuthenticationToken = Target }, SubscriptionId = subscription, RetransmitSequenceNumber = sequence });
}
