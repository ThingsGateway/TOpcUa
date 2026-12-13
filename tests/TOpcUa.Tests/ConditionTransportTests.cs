using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>在真实Foundation TCP和逻辑Session上验证条件标准方法、刷新所有权及动态权限。</summary>
public sealed class ConditionTransportTests
{
    /// <summary>真实独立Session的where范围互不影响，退出只保留原EventId并交付一次；关闭能力时仍遵循普通筛选。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FilteredRetainSeparatesSessionsAndSendsOneOriginalIdentityClear(bool enabled)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions
        { NodeId = new("network-filtered-alarm", 1), Name = "network-filtered-alarm", SupportsFilteredRetain = enabled });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var narrow = new UaClient();
        await using var broad = new UaClient();
        var clients = new[] { narrow, broad };
        var subscriptions = new uint[clients.Length];
        for (var index = 0; index < clients.Length; index++)
        {
            var client = clients[index];
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            subscriptions[index] = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
            {
                RequestedPublishingInterval = 20,
                RequestedLifetimeCount = 300,
                RequestedMaxKeepAliveCount = 1,
                PublishingEnabled = true
            }, timeout.Token)).SubscriptionId;
            var filter = UaConditionCache.CreateFilter();
            filter.WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement
            {
                FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
                {
                    UaMessageEncoding.EncodeExtension(Field(UaNodeIds.BaseEventType, "Severity")),
                    UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(index == 0 ? (ushort)700 : UaEvent.MinimumSeverity) })
                }
            } }
            };
            var item = Item(41);
            item.RequestedParameters.QueueSize = 8;
            item.RequestedParameters.Filter = UaMessageEncoding.EncodeExtension(filter);
            Assert.That((await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = subscriptions[index],
                TimestampsToReturn = TimestampsToReturn.Neither,
                ItemsToCreate = new[] { item }
            }, timeout.Token)).Results!.Single().StatusCode,
                Is.EqualTo(UaStatusCodes.Good));
        }
        var inside = condition.SetActive(true, severity: 800);
        foreach (var client in clients)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            server.Subscriptions.ProcessDueWork();
            var decoded = UaConditionEvent.Decode(Events(await client.PublishAsync(new PublishRequest(), timeout.Token)).Single());
            Assert.That(decoded.EventId.ToArray(), Is.EqualTo(inside.EventId.ToArray()));
            Assert.That(decoded.Retain, Is.True);
        }
        var outside = condition.SetActive(true, severity: 600);
        for (var index = 0; index < clients.Length; index++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            server.Subscriptions.ProcessDueWork();
            var response = await clients[index].PublishAsync(new PublishRequest(), timeout.Token);
            if (index == 0 && !enabled) { Assert.That(response.NotificationMessage.NotificationData, Is.Empty); continue; }
            var decoded = UaConditionEvent.Decode(Events(response).Single());
            Assert.That(decoded.EventId.ToArray(), Is.EqualTo(outside.EventId.ToArray()));
            Assert.That(decoded.Retain, Is.EqualTo(index != 0));
            Assert.That(decoded.ConditionId, Is.EqualTo(condition.NodeId));
            var replay = await clients[index].RepublishAsync(new RepublishRequest
            {
                SubscriptionId = subscriptions[index],
                RetransmitSequenceNumber = response.NotificationMessage.SequenceNumber
            }, timeout.Token);
            Assert.That(UaConditionEvent.Decode(((EventNotificationList)UaMessageEncoding.DecodeExtension(replay.NotificationMessage.NotificationData!.Single())!).Events!.Single()).Retain,
                Is.EqualTo(index != 0));
        }
        condition.SetActive(true, severity: 500);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        Assert.That((await narrow.PublishAsync(new PublishRequest(), timeout.Token)).NotificationMessage.NotificationData, Is.Empty);
        Assert.That(condition.Current.Retain, Is.True);
    }

    /// <summary>动态剩余时间在订阅创建和采样中不能取得条件锁，否则报告路径的相反锁序会让两个正常请求互相等待。</summary>
    [Test]
    public async Task RemainingShelvingSamplingDoesNotWaitForTheConditionMutationLock()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("sampled-time-alarm", 1), Name = "sampled-time-alarm" });
        var remainingId = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = condition.ShelvingStateId,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).Single(value => value.BrowseName.Name == "UnshelveTime").NodeId.NodeId;
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await new UaConditionClient(client).TimedShelveAsync(condition.ShelvingStateId, 5000, timeout.Token);
        var subscription = await Subscribe(client, timeout.Token);
        var holding = Task.Run(() =>
        {
            lock (server.Conditions.Gate)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The condition mutation barrier was not released.");
            }
        });
        try
        {
            Assert.That(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))), Is.True);
            var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = subscription,
                TimestampsToReturn = TimestampsToReturn.Both,
                ItemsToCreate = new[] { new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = remainingId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters { ClientHandle = 31, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true }
                } }
            }, timeout.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            clock.Advance(TimeSpan.FromMilliseconds(20));
            var published = await client.PublishAsync(new PublishRequest(), timeout.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var notification = (DataChangeNotification)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!;
            Assert.That(notification.MonitoredItems!.Select(value => value.ClientHandle), Is.All.EqualTo(31));
            Assert.That(notification.MonitoredItems!.Select(value => value.Value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
            Assert.That(notification.MonitoredItems!.Last().Value.Value!.Value.GetDouble(), Is.EqualTo(4980));
        }
        finally { release.Set(); await holding.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeTimedShelved));
    }

    /// <summary>提交前的真实角色回调可以重入改变条件，刷新必须重捕获；旧正文不能在新的普通事件后覆盖客户端缓存。</summary>
    [TestCase("update", 2)]
    [TestCase("update", 3)]
    [TestCase("update", 4)]
    [TestCase("disable", 2)]
    [TestCase("disable", 4)]
    [TestCase("remove", 2)]
    public async Task RefreshCommitRevalidatesTheSnapshotAfterReentrantAuthorization(string change, int atCheck)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var role = new UaNodeId("refresh-reader", 1);
        var sourceId = new UaNodeId("refresh-window-source", 1);
        var checks = 0;
        var targetThread = 0;
        var changed = false;
        UaCondition? condition = null;
        UaServer? currentServer = null;
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock)
        {
            Authorization = new UaAuthorizationOptions
            {
                ResolveRoles = _ =>
        {
            if (Environment.CurrentManagedThreadId == targetThread && Interlocked.Increment(ref checks) == atCheck)
            {
                changed = true;
                if (change == "update") condition!.SetActive(true, severity: 750);
                else if (change == "disable") condition!.Execute(UaNodeIds.ConditionTypeDisable, new UaMethodContext
                {
                    ObjectId = condition.NodeId,
                    MethodId = UaNodeIds.ConditionTypeDisable,
                    InputArguments = ReadOnlyMemory<UaVariant>.Empty
                });
                else currentServer!.Conditions.Remove(condition!.NodeId);
            }
            return new[] { role };
        }
            }
        };
        currentServer = server;
        server.AddressSpace.AddNode(new UaNode(sourceId, NodeClass.Object, new UaQualifiedName(1, "RefreshSource"), new UaLocalizedText("RefreshSource"),
            eventNotifier: EventNotifierType.SubscribeToEvents, options: new UaNodeOptions
            {
                RolePermissions = new[]
            { new RolePermissionType { RoleId = role, Permissions = PermissionType.Browse | PermissionType.ReceiveEvents } }
            }));
        condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("refresh-window-alarm", 1), Name = "refresh-window-alarm", SourceNode = sourceId });
        var old = condition.SetActive(true, severity: 600);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await Subscribe(client, timeout.Token);
        var request = Item(37);
        request.ItemToMonitor.NodeId = sourceId;
        request.RequestedParameters.QueueSize = 8;
        request.RequestedParameters.Filter = UaMessageEncoding.EncodeExtension(UaConditionCache.CreateFilter());
        Assert.That((await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { request }
        }, timeout.Token)).Results!.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        targetThread = Environment.CurrentManagedThreadId;
        try
        {
            var refresh = server.RefreshConditions(new UaMethodContext
            {
                ObjectId = UaNodeIds.ConditionType,
                MethodId = UaNodeIds.ConditionTypeConditionRefresh,
                InputArguments = new[] { UaVariant.FromUInt32(subscription) },
                User = new UaAuthenticatedUser(UserTokenType.Anonymous, "anonymous", "urn:refresh-client", client.AuthenticationToken)
            }, timeout.Token);
            Assert.That(refresh.IsCompletedSuccessfully, Is.True);
            Assert.That(refresh.Result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
        finally { targetThread = 0; }
        Assert.That(changed, Is.True);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var notification = (EventNotificationList)UaMessageEncoding.DecodeExtension((await client.PublishAsync(new PublishRequest(), timeout.Token)).NotificationMessage.NotificationData!.Single())!;
        var cache = new UaConditionCache();
        foreach (var value in notification.Events!) cache.Apply(subscription, value);
        var cached = cache.GetSnapshot(subscription, 37);
        if (change == "update")
        {
            Assert.That(cached, Has.Length.EqualTo(1));
            Assert.That(cached.Single().Severity, Is.EqualTo(750));
            Assert.That(cached.Single().EventId.ToArray(), Is.Not.EqualTo(old.EventId.ToArray()));
        }
        else Assert.That(cached, Is.Empty);
        await new UaConditionClient(client).ConditionRefreshAsync(subscription, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        Assert.That(Events(await client.PublishAsync(new PublishRequest(), timeout.Token)), Has.Length.EqualTo(change == "update" ? 3 : 2));
    }

    /// <summary>线上读取剩余搁置时间必须随单调时间递减，到期读取能推进状态，不能复用上次事件报告的时长。</summary>
    [Test]
    public async Task RemainingShelvingTimeReadsUseTheOriginalMonotonicDeadline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("remaining-time-alarm", 1), Name = "remaining-time-alarm" });
        condition.SetActive(true);
        var remainingId = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = condition.ShelvingStateId,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).Single(value => value.BrowseName.Name == "UnshelveTime").NodeId.NodeId;
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await new UaConditionClient(client).TimedShelveAsync(condition.ShelvingStateId, 5000, timeout.Token);
        var request = new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new ReadValueId { NodeId = remainingId, AttributeId = UaAttributeIds.Value } }
        };
        var initial = (await client.ReadAsync(request, timeout.Token)).Results!.Single();
        Assert.That(initial.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(initial.Value!.Value.GetDouble(), Is.EqualTo(5000));
        clock.Advance(TimeSpan.FromMilliseconds(1499));
        var next = (await client.ReadAsync(request, timeout.Token)).Results!.Single();
        Assert.That(next.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(next.Value!.Value.GetDouble(), Is.EqualTo(3501));
        Assert.That(next.SourceTimestamp, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        clock.Advance(TimeSpan.FromMilliseconds(3500));
        Assert.That((await client.ReadAsync(request, timeout.Token)).Results!.Single().Value!.Value.GetDouble(), Is.EqualTo(1));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That((await client.ReadAsync(request, timeout.Token)).Results!.Single().Value!.Value.GetDouble(), Is.Zero);
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
    }

    /// <summary>实际网络回应保持标准ConditionId、BranchId、EventId及确认位，刷新目标不能扩散到第二会话。</summary>
    [Test]
    public async Task GeneratedOperationsAndConditionFieldsRoundTripThroughRealSessions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("network-alarm", 1), Name = "network-alarm", RequiresConfirmation = true });
        var state = condition.SetActive(true, new UaLocalizedText("network alarm"), 700);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var methods = new UaConditionClient(client);
        var subscription = await Subscribe(client, timeout.Token);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { Item(17) }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var itemId = created.Results![0].MonitoredItemId;
        await using var other = new UaClient();
        await other.ConnectAsync(endpoint, timeout.Token);
        await other.OpenSessionAsync(timeout.Token);
        var denied = await Assert.ThrowsAsync<UaException>(async () => await new UaConditionClient(other).ConditionRefreshAsync(subscription, timeout.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        await methods.ConditionRefresh2Async(subscription, itemId, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var refreshed = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var events = Events(refreshed);
        Assert.That(events.Select(value => value.EventFields![0].Value), Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType }));
        var alarm = events[1].EventFields!;
        Assert.That(alarm[1].Value, Is.EqualTo(state.EventId.ToArray()));
        Assert.That(alarm[2].Value, Is.EqualTo(condition.NodeId));
        Assert.That(alarm[3].Value, Is.EqualTo(default(UaNodeId)));
        Assert.That(alarm[4].GetBoolean(), Is.True);
        Assert.That(alarm[5].GetBoolean(), Is.False);
        await methods.AcknowledgeAsync(condition.NodeId, state.EventId, new UaLocalizedText("received"), timeout.Token);
        await methods.ConfirmAsync(condition.NodeId, state.EventId, new UaLocalizedText("checked"), timeout.Token);
        Assert.That(condition.Current.Acked, Is.True);
        Assert.That(condition.Current.Confirmed, Is.True);
        await methods.Suppress2Async(condition.NodeId, new UaLocalizedText("maintenance"), timeout.Token);
        Assert.That(condition.Current.Suppressed, Is.True);
        await methods.UnsuppressAsync(condition.NodeId, timeout.Token);
        await methods.TimedShelveAsync(condition.ShelvingStateId, 1000, timeout.Token);
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeTimedShelved));
        await methods.UnshelveAsync(condition.ShelvingStateId, timeout.Token);
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That((await methods.GetGroupMembershipsAsync(condition.NodeId, timeout.Token)).IsEmpty, Is.True);
    }

    /// <summary>当前角色撤销后旧EventId也不能执行方法；重新授予权限后同一会话能正常恢复。</summary>
    [Test]
    public async Task InstanceMethodPermissionsAreRecheckedAndDoNotFallbackToTheWiderTypeDeclaration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var role = new UaNodeId("condition-operator", 1);
        var roles = new[] { role };
        await using var server = new UaServer { Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref roles) } };
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("protected-alarm", 1),
            Name = "protected-alarm",
            NodeOptions = new UaNodeOptions
            {
                RolePermissions = new[] { new RolePermissionType { RoleId = role,
                Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Call | PermissionType.ReceiveEvents } }
            }
        });
        var active = condition.SetActive(true);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var methods = new UaConditionClient(client);
        await methods.AddCommentAsync(condition.NodeId, active.EventId, new UaLocalizedText("allowed"), timeout.Token);
        Volatile.Write(ref roles, Array.Empty<UaNodeId>());
        var denied = await Assert.ThrowsAsync<UaException>(async () => await methods.AcknowledgeAsync(condition.NodeId, active.EventId, new UaLocalizedText("denied"), timeout.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(condition.Current.Acked, Is.False);
        Assert.That(condition.Current.Comment.Text, Is.EqualTo("allowed"));
        Volatile.Write(ref roles, new[] { role });
        await methods.AcknowledgeAsync(condition.NodeId, active.EventId, new UaLocalizedText("restored"), timeout.Token);
        Assert.That(condition.Current.Acked, Is.True);
        Assert.That(condition.Current.Comment.Text, Is.EqualTo("restored"));
    }

    /// <summary>真实TimerX回调在没有Current或其他条件访问的情况下解除搁置，GC不能回收当前弱引用State。</summary>
    [Test]
    public async Task ShelvingDeadlinePublishesFromTheRealTimerAfterFullCollection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var condition = server.Conditions.Create(new UaConditionOptions { NodeId = new("timer-alarm", 1), Name = "timer-alarm" });
        condition.SetActive(true);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await Subscribe(client, timeout.Token);
        var filter = new EventFilter { SelectClauses = new[] { Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.AlarmConditionType, "ShelvingState", "CurrentState", "Id") } };
        var item = Item(27);
        item.RequestedParameters.Filter = UaMessageEncoding.EncodeExtension(filter);
        item.RequestedParameters.QueueSize = 8;
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { item }
        }, timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        await new UaConditionClient(client).TimedShelveAsync(condition.ShelvingStateId, 500, timeout.Token);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var observedShelved = false;
        var observedUnshelved = false;
        while (!observedUnshelved)
        {
            var response = await client.PublishAsync(new PublishRequest(), timeout.Token);
            foreach (var extension in response.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
                if (UaMessageEncoding.DecodeExtension(extension) is EventNotificationList notification)
                    foreach (var value in notification.Events!)
                    {
                        var state = (UaNodeId)value.EventFields![1].Value!;
                        if (state == UaNodeIds.ShelvedStateMachineTypeTimedShelved) observedShelved = true;
                        if (state == UaNodeIds.ShelvedStateMachineTypeUnshelved) observedUnshelved = true;
                    }
        }
        Assert.That(observedShelved, Is.True);
        Assert.That(server.Conditions.ReportFailures, Is.Zero);
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
    }

    /// <summary>标准公开CreateSubscription响应提供后续刷新使用的真实订阅身份。</summary>
    private static async Task<uint> Subscribe(UaClient client, CancellationToken cancellationToken)
        => (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, cancellationToken)).SubscriptionId;
    /// <summary>事件项保留条件与刷新控制事件，排除其它会话产生的模型事件；容量一仍须接收完整刷新。</summary>
    private static MonitoredItemCreateRequest Item(uint handle) => new()
    {
        ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters
        {
            ClientHandle = handle,
            QueueSize = 1,
            DiscardOldest = true,
            Filter = UaMessageEncoding.EncodeExtension(new EventFilter
            {
                WhereClause = UaConditionCache.CreateFilter().WhereClause,
                SelectClauses = new[]
            {
                Field(UaNodeIds.BaseEventType, "EventType"), Field(UaNodeIds.BaseEventType, "EventId"),
                new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.ConditionType, AttributeId = UaAttributeIds.NodeId, BrowsePath = Array.Empty<UaQualifiedName>() },
                Field(UaNodeIds.ConditionType, "BranchId"), Field(UaNodeIds.ConditionType, "Retain"), Field(UaNodeIds.AcknowledgeableConditionType, "AckedState", "Id")
            }
            })
        }
    };
    /// <summary>每个嵌套字段使用完整标准限定路径，不根据显示文本猜测布尔状态。</summary>
    private static SimpleAttributeOperand Field(UaNodeId type, params string[] path) => new()
    {
        TypeDefinitionId = type,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
    /// <summary>只有解码成功的事件通知参与断言，空保活不作为收到条件事件的证据。</summary>
    private static EventFieldList[] Events(PublishResponse response)
        => ((EventNotificationList)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!).Events!;
}
