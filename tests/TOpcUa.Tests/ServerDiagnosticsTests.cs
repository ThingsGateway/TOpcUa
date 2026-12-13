using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>验证标准诊断由真实服务与生命周期驱动，区分逐项失败、服务拒绝、停采和动态节点所有权。</summary>
public sealed class ServerDiagnosticsTests
{
    /// <summary>
    /// View 数量只反映当前提交模型，失败或取消的暂存图、类别替换和诊断启禁不得丢失或累加数量。
    /// </summary>
    [Test]
    public async Task ViewCountFollowsCommittedTopologyAcrossReplacementRollbackAndIndependentServers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var firstId = new UaNodeId("diagnostic-view-first", 1);
        var secondId = new UaNodeId("diagnostic-view-second", 1);
        var thirdId = new UaNodeId("diagnostic-view-third", 1);
        var first = new UaNode(firstId, NodeClass.View, new(1, "FirstView"), new("FirstView"));
        Assert.That(server.Diagnostics.Summary.ServerViewCount, Is.Zero);
        server.AddressSpace.AddNode(first);
        Assert.That(server.Diagnostics.Summary.ServerViewCount, Is.EqualTo(1));
        var duplicate = Assert.Throws<UaException>(() => server.AddressSpace.AddNode(
            new UaNode(firstId, NodeClass.View, new(1, "Duplicate"), new("Duplicate"))));
        Assert.That(duplicate!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.Diagnostics.Summary.ServerViewCount, Is.EqualTo(1));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await RequireViewCountAsync(server, client, 1, timeout.Token);
        var second = new UaNode(secondId, NodeClass.View, new(1, "SecondView"), new("SecondView"));
        var third = new UaNode(thirdId, NodeClass.View, new(1, "ThirdView"), new("ThirdView"));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { second, third }));
        await RequireViewCountAsync(server, client, 3, timeout.Token);
        var rejected = Assert.Throws<UaException>(() => server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(
            new[] { new UaNode(secondId, NodeClass.View, new(1, "Rejected"), new("Rejected")) }, new[] { firstId })));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.AddressSpace.TryGetNode(firstId, out var original), Is.True);
        Assert.That(original, Is.SameAs(first));
        await RequireViewCountAsync(server, client, 3, timeout.Token);
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            Assert.Throws<OperationCanceledException>(() => server.AddressSpace.ApplyUpdate(
                new UaAddressSpaceUpdate(removedNodes: new[] { firstId, secondId }), canceled.Token));
        }
        await RequireViewCountAsync(server, client, 3, timeout.Token);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(
            new[] { new UaNode(firstId, NodeClass.Object, new(1, "ObjectReplacement"), new("ObjectReplacement")) }, new[] { firstId }));
        Assert.That(first.Read(UaAttributeIds.NodeClass).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        await RequireViewCountAsync(server, client, 2, timeout.Token);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(
            new[] { new UaNode(firstId, NodeClass.View, new(1, "ViewReplacement"), new("ViewReplacement")) }, new[] { firstId }));
        await RequireViewCountAsync(server, client, 3, timeout.Token);
        Assert.That(server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = secondId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = secondId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        await RequireViewCountAsync(server, client, 2, timeout.Token);
        server.Diagnostics.Enabled = false;
        Assert.That((await Read(client, UaNodeIds.ServerDiagnosticsSummary, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadNotReadable));
        server.Diagnostics.Enabled = true;
        await RequireViewCountAsync(server, client, 2, timeout.Token);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { firstId, thirdId }));
        await RequireViewCountAsync(server, client, 0, timeout.Token);
        await using var independent = new UaServer();
        independent.AddressSpace.AddNode(new UaNode(firstId, NodeClass.View, new(1, "IndependentView"), new("IndependentView")));
        Assert.That(independent.Diagnostics.Summary.ServerViewCount, Is.EqualTo(1));
        await RequireViewCountAsync(server, client, 0, timeout.Token);
    }

    /// <summary>成功处理逐项错误不增加服务ErrorCount，空请求的服务失败必须同时出现在会话和服务器汇总。</summary>
    [Test]
    public async Task ServiceCountersDistinguishOperationErrorsFromRejectedRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var before = Capture(server, client);
        Assert.That(before.ClientDescription.ApplicationUri, Is.EqualTo(client.ApplicationUri));
        Assert.That(before.SessionName, Is.EqualTo(client.ApplicationUri));
        Assert.That(before.SessionId, Is.Not.EqualTo(client.AuthenticationToken));
        Assert.That(before.CurrentSubscriptionsCount, Is.Zero);
        var missing = await Read(client, new UaNodeId("missing-diagnostic-target", 1), timeout.Token);
        Assert.That(missing.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var failed = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(new ReadRequest(), timeout.Token));
        Assert.That(failed!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        Assert.That((await Read(client, UaNodeIds.NamespaceArray, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var after = Capture(server, client);
        Assert.That(after.ReadCount.TotalCount, Is.EqualTo(before.ReadCount.TotalCount + 3));
        Assert.That(after.ReadCount.ErrorCount, Is.EqualTo(before.ReadCount.ErrorCount + 1));
        Assert.That(after.TotalRequestCount.TotalCount, Is.EqualTo(before.TotalRequestCount.TotalCount + 3));
        Assert.That(after.TotalRequestCount.ErrorCount, Is.EqualTo(before.TotalRequestCount.ErrorCount + 1));
        Assert.That(after.UnauthorizedRequestCount, Is.EqualTo(before.UnauthorizedRequestCount));
        Assert.That(server.Diagnostics.Summary.RejectedRequestsCount, Is.EqualTo(1));
        Assert.That(server.Diagnostics.Summary.SecurityRejectedRequestsCount, Is.Zero);
        var path = Resolve(server, after.SessionId, "SessionDiagnostics", "ReadCount");
        var count = (ServiceCounterDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)path.Read(UaAttributeIds.Value).Value!.Value.Value!)!;
        Assert.That(count.TotalCount, Is.EqualTo(after.ReadCount.TotalCount)); Assert.That(count.ErrorCount, Is.EqualTo(after.ReadCount.ErrorCount));
    }

    /// <summary>停采期间仍维护真实资源与累计数量，重新启用恢复相同身份，并保留停采前详细计数。</summary>
    [Test]
    public async Task DisabledCollectionRestoresStableIdentitiesWithoutResettingCumulativeCounts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var before = Capture(server, client); var oldRoot = Node(server, before.SessionId);
        var oldRead = Resolve(server, before.SessionId, "SessionDiagnostics", "ReadCount");
        var disabled = await client.WriteAsync(new WriteRequest { NodesToWrite = new[] { Flag(false) } }, timeout.Token);
        Assert.That(disabled.Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied })); Assert.That(server.Diagnostics.Enabled, Is.True);
        var recorded = Capture(server, client);
        server.Diagnostics.Enabled = false;
        Assert.That(server.AddressSpace.TryGetNode(before.SessionId, out _), Is.False);
        Assert.That(oldRoot.Read(UaAttributeIds.NodeClass).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(oldRead.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var unavailable = await Read(client, UaNodeIds.ServerDiagnosticsSummary, timeout.Token);
        Assert.That(unavailable.StatusCode, Is.EqualTo(UaStatusCodes.BadNotReadable)); Assert.That(unavailable.Value, Is.Null);
        Assert.That((await Read(client, UaNodeIds.SessionDiagnosticsArray, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadNotReadable));
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 100
        }, timeout.Token);
        Assert.That(subscription.SubscriptionId, Is.Not.Zero);
        server.Diagnostics.Enabled = true;
        var current = Capture(server, client);
        Assert.That(current.SessionId, Is.EqualTo(before.SessionId));
        Assert.That(current.ReadCount.TotalCount, Is.EqualTo(recorded.ReadCount.TotalCount));
        Assert.That(current.CreateSubscriptionCount.TotalCount, Is.EqualTo(recorded.CreateSubscriptionCount.TotalCount));
        Assert.That(current.CurrentSubscriptionsCount, Is.EqualTo(1));
        Assert.That(Node(server, current.SessionId), Is.Not.SameAs(oldRoot));
        Assert.That(Resolve(server, current.SessionId, "SessionDiagnostics", "ReadCount").NodeId, Is.EqualTo(oldRead.NodeId));
        var summary = server.Diagnostics.Summary;
        Assert.That(summary.CurrentSessionCount, Is.EqualTo(1)); Assert.That(summary.CumulatedSessionCount, Is.EqualTo(1));
        Assert.That(summary.CurrentSubscriptionCount, Is.EqualTo(1)); Assert.That(summary.CumulatedSubscriptionCount, Is.EqualTo(1));
        Assert.That(summary.PublishingIntervalCount, Is.EqualTo(1));
        var resumed = await Read(client, UaNodeIds.ServerDiagnosticsSummaryCurrentSessionCount, timeout.Token);
        Assert.That(resumed.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(resumed.Value?.GetUInt32(), Is.EqualTo(1));
        Assert.That(Capture(server, client).ReadCount.TotalCount, Is.EqualTo(recorded.ReadCount.TotalCount + 1));
    }

    /// <summary>订阅创建、相同和不同周期、修改与删除在服务器和会话诊断中反映真实资源。</summary>
    [Test]
    public async Task SubscriptionResourcesAndDistinctIntervalsFollowRealServiceChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var ids = new uint[3];
        for (var index = 0; index < ids.Length; index++)
            ids[index] = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
            {
                RequestedPublishingInterval = index == 2 ? 500 : 250,
                RequestedMaxKeepAliveCount = 10,
                RequestedLifetimeCount = 100
            }, timeout.Token)).SubscriptionId;
        Assert.That(server.Diagnostics.Summary.CurrentSubscriptionCount, Is.EqualTo(3));
        Assert.That(server.Diagnostics.Summary.CumulatedSubscriptionCount, Is.EqualTo(3)); Assert.That(server.Diagnostics.Summary.PublishingIntervalCount, Is.EqualTo(2));
        var monitor = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = ids[0],
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Disabled, RequestedParameters = new() { QueueSize = 1 } } }
        }, timeout.Token);
        Assert.That(monitor.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var current = Capture(server, client); Assert.That(current.CurrentSubscriptionsCount, Is.EqualTo(3)); Assert.That(current.CurrentMonitoredItemsCount, Is.EqualTo(1));
        Assert.That(current.CreateSubscriptionCount.TotalCount, Is.EqualTo(3)); Assert.That(current.CreateMonitoredItemsCount.TotalCount, Is.EqualTo(1));
        await client.ModifySubscriptionAsync(new ModifySubscriptionRequest
        {
            SubscriptionId = ids[2],
            RequestedPublishingInterval = 250,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 100
        }, timeout.Token);
        Assert.That(server.Diagnostics.Summary.PublishingIntervalCount, Is.EqualTo(1));
        var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = ids }, timeout.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(server.Diagnostics.Summary.CurrentSubscriptionCount, Is.Zero); Assert.That(server.Diagnostics.Summary.PublishingIntervalCount, Is.Zero);
        Assert.That(server.Diagnostics.Summary.CumulatedSubscriptionCount, Is.EqualTo(3)); Assert.That(Capture(server, client).CurrentMonitoredItemsCount, Is.Zero);
    }

    /// <summary>会话容量拒绝必须计入拒绝汇总，正常关闭与服务器中止使用不同累计原因且不遗留动态节点。</summary>
    [Test]
    public async Task CapacityRejectionNormalCloseAndServerAbortHaveDistinctAccounting()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer { MaximumSessions = 1 }; var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var first = new UaClient(); await first.ConnectAsync(endpoint, timeout.Token); await first.OpenSessionAsync(timeout.Token);
        var old = Capture(server, first); var root = Node(server, old.SessionId);
        await using var second = new UaClient(); await second.ConnectAsync(endpoint, timeout.Token);
        var failed = await Assert.ThrowsAsync<UaException>(async () => await second.OpenSessionAsync(timeout.Token));
        Assert.That(failed!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySessions));
        Assert.That(server.Diagnostics.Summary.RejectedSessionCount, Is.EqualTo(1)); Assert.That(server.Diagnostics.Summary.SecurityRejectedSessionCount, Is.Zero);
        Assert.That(server.Diagnostics.Summary.CurrentSessionCount, Is.EqualTo(1)); Assert.That(server.Diagnostics.Summary.CumulatedSessionCount, Is.EqualTo(1));
        await first.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
        Assert.That(root.Read(UaAttributeIds.NodeClass).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(server.Diagnostics.Summary.CurrentSessionCount, Is.Zero); Assert.That(server.Diagnostics.Summary.SessionAbortCount, Is.Zero);
        await second.OpenSessionAsync(timeout.Token);
        var remaining = Node(server, Capture(server, second).SessionId);
        await server.DisposeAsync();
        Assert.That(server.Diagnostics.Summary.CurrentSessionCount, Is.Zero); Assert.That(server.Diagnostics.Summary.CumulatedSessionCount, Is.EqualTo(2));
        Assert.That(server.Diagnostics.Summary.SessionAbortCount, Is.EqualTo(1)); Assert.That(server.Diagnostics.Summary.SessionTimeoutCount, Is.Zero);
        Assert.That(remaining.Read(UaAttributeIds.NodeClass).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
    }

    /// <summary>到期前一刻仍有效，精确到期及相邻后一刻只记一次超时，旧认证的后继请求不能再次退役。</summary>
    [TestCase(-1, TestName = "Diagnostics_TimeoutBeforeBoundary")]
    [TestCase(0, TestName = "Diagnostics_TimeoutAtBoundary")]
    [TestCase(1, TestName = "Diagnostics_TimeoutAfterBoundary")]
    public async Task TimeoutAccountingUsesTheExactMonotonicBoundary(int adjacentTicks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer(); await peer.ConnectAsync(endpoint, timeout.Token, sessionTimeout: 1000);
        var session = server.FindSession(peer.AuthenticationToken); var root = Node(server, session.SessionId);
        clock.Advance(TimeSpan.FromMilliseconds(1000).Add(TimeSpan.FromTicks(adjacentTicks)));
        var request = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } } };
        var response = await Request(peer, request, timeout.Token);
        if (adjacentTicks < 0)
        {
            Assert.That(((ReadResponse)response!).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(server.Diagnostics.Summary.SessionTimeoutCount, Is.Zero);
            clock.Advance(TimeSpan.FromMilliseconds(1000));
            response = await Request(peer, request, timeout.Token);
        }
        Assert.That(response, Is.TypeOf<ServiceFault>()); Assert.That(((ServiceFault)response!).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(server.Diagnostics.Summary.SessionTimeoutCount, Is.EqualTo(1)); Assert.That(server.Diagnostics.Summary.SessionAbortCount, Is.Zero);
        Assert.That(server.Diagnostics.Summary.CurrentSessionCount, Is.Zero); Assert.That(root.Read(UaAttributeIds.NodeClass).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var repeated = await Request(peer, request, timeout.Token);
        Assert.That(repeated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(server.Diagnostics.Summary.SessionTimeoutCount, Is.EqualTo(1));
    }

    /// <summary>返回的描述、语言、计数和证书正文均为独占快照，调用者修改后不污染后继诊断。</summary>
    [Test]
    public async Task MutableDiagnosticSnapshotsCannotCorruptTheLiveSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var session = server.FindSession(client.AuthenticationToken).Diagnostics!;
        var first = session.Capture(); var security = session.CaptureSecurity();
        first.ClientDescription.ApplicationUri = "urn:corrupted"; first.ReadCount.TotalCount = uint.MaxValue;
        if (first.LocaleIds is { Length: > 0 }) first.LocaleIds[0] = "corrupted";
        Assert.That(security.ClientUserIdHistory, Has.Length.EqualTo(1)); security.ClientUserIdHistory![0] = "corrupted";
        var second = session.Capture(); Assert.That(second.ClientDescription.ApplicationUri, Is.EqualTo(client.ApplicationUri));
        Assert.That(second.ReadCount.TotalCount, Is.Not.EqualTo(uint.MaxValue));
        Assert.That(session.CaptureSecurity().ClientUserIdHistory, Does.Not.Contain("corrupted"));
        var read = await Read(client, UaNodeIds.NamespaceArray, timeout.Token); Assert.That(read.StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>停采期间新建和关闭的会话不发布幽灵节点，重新启用只恢复仍存活的真实会话。</summary>
    [Test]
    public async Task SessionsCreatedAndClosedWhileDisabledRestoreOnlyLiveDiagnostics()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var first = new UaClient(); await first.ConnectAsync(endpoint, timeout.Token); await first.OpenSessionAsync(timeout.Token);
        var removed = Capture(server, first).SessionId; server.Diagnostics.Enabled = false;
        await first.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
        await using var second = new UaClient(); await second.ConnectAsync(endpoint, timeout.Token); await second.OpenSessionAsync(timeout.Token);
        var restored = Capture(server, second); Assert.That(restored.TotalRequestCount.TotalCount, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(restored.SessionId, out _), Is.False);
        server.Diagnostics.Enabled = true;
        Assert.That(server.AddressSpace.TryGetNode(removed, out _), Is.False); Assert.That(server.AddressSpace.TryGetNode(restored.SessionId, out _), Is.True);
        Assert.That(server.Diagnostics.Summary.CurrentSessionCount, Is.EqualTo(1)); Assert.That(server.Diagnostics.Summary.CumulatedSessionCount, Is.EqualTo(2));
        var read = await Read(second, UaNodeIds.SessionDiagnosticsArray, timeout.Token); Assert.That(read.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var entries = ((UaExtensionObject[])read.Value!.Value.Value!).Select(value => (SessionDiagnosticsDataType)UaMessageEncoding.DecodeExtension(value)!).ToArray();
        Assert.That(entries.Select(entry => entry.SessionId), Is.EqualTo(new[] { restored.SessionId }));
    }

    /// <summary>恢复时遇到被宿主占用的身份必须整体回滚本次恢复，不覆盖替代对象；排除冲突后允许正常恢复。</summary>
    [Test]
    public async Task FailedReenablePreservesForeignNodesAndRollsBackRestoredSessions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var first = new UaClient(); await first.ConnectAsync(endpoint, timeout.Token); await first.OpenSessionAsync(timeout.Token);
        await using var second = new UaClient(); await second.ConnectAsync(endpoint, timeout.Token); await second.OpenSessionAsync(timeout.Token);
        var firstId = Capture(server, first).SessionId; var secondId = Capture(server, second).SessionId;
        server.Diagnostics.Enabled = false;
        var foreign = new UaNode(firstId, NodeClass.Object, new(1, "Foreign"), new("Foreign")); server.AddressSpace.AddNode(foreign);
        var failed = Assert.Throws<UaException>(() => server.Diagnostics.Enabled = true); Assert.That(failed!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.Diagnostics.Enabled, Is.False); Assert.That(Node(server, firstId), Is.SameAs(foreign));
        Assert.That(server.AddressSpace.TryGetNode(secondId, out _), Is.False);
        Assert.That(server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = firstId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        server.Diagnostics.Enabled = true;
        Assert.That(Node(server, firstId), Is.Not.SameAs(foreign)); Assert.That(Node(server, secondId).NodeClass, Is.EqualTo(NodeClass.Object));
        Assert.That(server.Diagnostics.Summary.CurrentSessionCount, Is.EqualTo(2)); Assert.That(server.Diagnostics.Summary.CumulatedSessionCount, Is.EqualTo(2));
        Assert.That((await Read(second, UaNodeIds.NamespaceArray, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>背景采样读取诊断时并发启禁和服务操作不能形成订阅锁、模型锁与会话锁环；后继业务必须仍能前进。</summary>
    [Test]
    public async Task SamplingAndCollectionTransitionsDoNotBlockConcurrentSessionServices()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 1000,
            PublishingEnabled = true
        }, timeout.Token);
        var monitors = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.ServerDiagnosticsSummaryCurrentSessionCount, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { SamplingInterval = 5, QueueSize = 4, DiscardOldest = true } } }
        }, timeout.Token);
        Assert.That(monitors.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var initial = await client.PublishAsync(new PublishRequest(), timeout.Token);
        Assert.That(initial.NotificationMessage.NotificationData, Is.Not.Empty);
        var transitions = Task.Run(() => { for (var index = 0; index < 8; index++) { server.Diagnostics.Enabled = false; server.Diagnostics.Enabled = true; } }, timeout.Token);
        var requests = Task.Run(async () =>
        {
            for (var index = 0; index < 40; index++)
                Assert.That((await Read(client, UaNodeIds.NamespaceArray, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }, timeout.Token);
        await Task.WhenAll(transitions, requests).WaitAsync(timeout.Token);
        Assert.That(server.Diagnostics.Enabled, Is.True); Assert.That(server.Diagnostics.Summary.CurrentSessionCount, Is.EqualTo(1));
        var current = await Read(client, UaNodeIds.ServerDiagnosticsSummaryCurrentSessionCount, timeout.Token);
        Assert.That(current.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(current.Value?.GetUInt32(), Is.EqualTo(1));
        var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription.SubscriptionId } }, timeout.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good })); Assert.That(server.Diagnostics.Summary.CurrentSubscriptionCount, Is.Zero);
    }

    /// <summary>安全拒绝计入服务器与当前会话，不收集失败身份历史、不延长联系时刻，并保留旧身份继续服务。</summary>
    [Test]
    public async Task RejectedActivationCountsSecurityFailuresWithoutChangingTheAuthenticatedIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer(); await peer.ConnectAsync(endpoint, timeout.Token);
        var session = server.FindSession(peer.AuthenticationToken).Diagnostics!; var before = session.Capture(); var identity = session.CaptureSecurity();
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var rejected = await Request(peer, new ActivateSessionRequest { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "disabled-policy" }) }, timeout.Token);
        Assert.That(rejected.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(server.Diagnostics.Summary.RejectedSessionCount, Is.EqualTo(1)); Assert.That(server.Diagnostics.Summary.SecurityRejectedSessionCount, Is.EqualTo(1));
        Assert.That(server.Diagnostics.Summary.RejectedRequestsCount, Is.EqualTo(1)); Assert.That(server.Diagnostics.Summary.SecurityRejectedRequestsCount, Is.EqualTo(1));
        var after = session.Capture(); Assert.That(after.TotalRequestCount.ErrorCount, Is.EqualTo(before.TotalRequestCount.ErrorCount + 1));
        Assert.That(after.UnauthorizedRequestCount, Is.EqualTo(before.UnauthorizedRequestCount + 1)); Assert.That(after.ClientLastContactTime, Is.EqualTo(before.ClientLastContactTime));
        Assert.That(session.CaptureSecurity().ClientUserIdHistory, Is.EqualTo(identity.ClientUserIdHistory));
        var read = await Request(peer, new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(session.Capture().ClientLastContactTime, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
    }

    /// <summary>编码阶段将成功正文改为有界故障时，诊断必须记录实际交付的服务状态而不是原处理器的Good。</summary>
    [Test]
    public async Task EncodingFallbackCountsTheFaultActuallyDeliveredToTheClient()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var id = new UaNodeId("diagnostic-large-response", 1);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new(1, "LargeResponse"), new("LargeResponse"), UaNodeIds.ByteString,
            new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[4096]))));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer(); await peer.ConnectAsync(endpoint, timeout.Token, maximumResponse: 1024);
        var session = server.FindSession(peer.AuthenticationToken).Diagnostics!; var before = session.Capture();
        var rejected = await Request(peer, new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(rejected, Is.TypeOf<ServiceFault>()); Assert.That(rejected.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        var after = session.Capture(); Assert.That(after.ReadCount.TotalCount, Is.EqualTo(before.ReadCount.TotalCount + 1));
        Assert.That(after.ReadCount.ErrorCount, Is.EqualTo(before.ReadCount.ErrorCount + 1)); Assert.That(server.Diagnostics.Summary.RejectedRequestsCount, Is.EqualTo(1));
        var next = await Request(peer, new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(next.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>逻辑会话变化不应改变持久订阅绑定的应用图，真正的应用模型变化仍必须改变签名。</summary>
    [Test]
    public async Task VolatileDiagnosticsDoNotChangeTheDurableApplicationModelSignature()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        var before = server.AddressSpace.DurableModelSignature(UaEncodingLimits.Default);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        Assert.That(server.AddressSpace.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 1000
        }, timeout.Token);
        Assert.That(subscription.SubscriptionId, Is.Not.Zero);
        Assert.That(server.AddressSpace.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
        server.Diagnostics.Enabled = false; Assert.That(server.AddressSpace.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
        server.Diagnostics.Enabled = true; Assert.That(server.AddressSpace.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
        var app = new UaNodeId("durable-diagnostic-application-model", 1);
        server.AddressSpace.AddNode(new UaNode(app, NodeClass.Object, new(1, "ApplicationModel"), new("ApplicationModel")));
        Assert.That(server.AddressSpace.DurableModelSignature(UaEncodingLimits.Default), Is.Not.EqualTo(before));
        Assert.That(server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = app, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.AddressSpace.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
        await client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
        Assert.That(server.AddressSpace.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
    }

    /// <summary>本地汇总、标准结构与标准子字段同步反映相同已提交数量，避免只检查内部计数。</summary>
    private static async Task RequireViewCountAsync(UaServer server, UaClient client, uint expected, CancellationToken token)
    {
        Assert.That(server.Diagnostics.Summary.ServerViewCount, Is.EqualTo(expected));
        var value = await Read(client, UaNodeIds.ServerDiagnosticsSummary, token);
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(value.Value, Is.Not.Null);
        var summary = (ServerDiagnosticsSummaryDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)value.Value!.Value.Value!)!;
        Assert.That(summary.ServerViewCount, Is.EqualTo(expected));
        var field = await Read(client, UaNodeIds.ServerDiagnosticsSummaryServerViewCount, token);
        Assert.That(field.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(field.Value?.GetUInt32(), Is.EqualTo(expected));
    }

    /// <summary>按客户端的认证令牌查找会话并取得其诊断快照。</summary>
    private static SessionDiagnosticsDataType Capture(UaServer server, UaClient client) => server.FindSession(client.AuthenticationToken).Diagnostics!.Capture();
    /// <summary>本地检查持有原节点实例，便于验证启禁和关闭确实退休原所有权。</summary>
    private static UaNode Node(UaServer server, UaNodeId id)
    {
        Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True); return node!;
    }
    /// <summary>沿实际HasComponent浏览名定位动态字段，不按私有节点编号格式猜测身份。</summary>
    private static UaNode Resolve(UaServer server, UaNodeId parent, params string[] names)
    {
        foreach (var name in names)
        {
            var result = server.AddressSpace.Browse(new BrowseDescription
            {
                NodeId = parent,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = UaNodeIds.HasComponent,
                IncludeSubtypes = true,
                ResultMask = UaBrowseResultMasks.All
            });
            parent = result.Single(reference => reference.BrowseName == new UaQualifiedName(0, name)).NodeId.NodeId;
        }
        return Node(server, parent);
    }
    /// <summary>启禁写入复用标准Value服务，不直接改变节点元数据。</summary>
    private static WriteValue Flag(bool enabled) => new()
    {
        NodeId = UaNodeIds.ServerDiagnosticsEnabledFlag,
        AttributeId = UaAttributeIds.Value,
        Value = new UaDataValue(UaVariant.FromBoolean(enabled))
    };
    /// <summary>原始TCP夹具分配真实请求序号，响应必须与刚发送的请求身份一致。</summary>
    private static async Task<IUaServiceResponse> Request(UaTcpTestPeer peer, IUaServiceRequest request, CancellationToken cancellation)
    {
        const uint handle = 401;
        var id = await peer.SendAsync(request, handle, cancellation); var received = await peer.ReadResponseAsync(cancellation);
        Assert.That(received.RequestId, Is.EqualTo(id)); Assert.That(received.Response.ResponseHeader.RequestHandle, Is.EqualTo(handle)); return received.Response;
    }
    /// <summary>每次线上读取同时校验服务与逐项响应数量，正文由调用者按具体行为断言。</summary>
    private static async Task<UaDataValue> Read(UaClient client, UaNodeId id, CancellationToken cancellation)
    {
        var result = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } }, cancellation);
        Assert.That(result.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(result.Results, Has.Length.EqualTo(1)); return result.Results![0];
    }
}
