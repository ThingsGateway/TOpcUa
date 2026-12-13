using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>保留旧诊断节点时，订阅终止仍须解除监控值和重传的可达引用。</summary>
public sealed class SubscriptionRetirementTests
{
    /// <summary>弱引用夹具使用独立字符串身份，避免标准模型拥有源节点。</summary>
    private static readonly UaNodeId Session = new("retirement-owner"), ValueId = new("retirement-value", 1);

    /// <summary>公开节点可被宿主持有，四种终止入口都必须撤销原订阅的载荷。</summary>
    [TestCase("delete")]
    [TestCase("session-close")]
    [TestCase("expiry")]
    [TestCase("dispose")]
    public async Task TerminalPathsReleasePayloadWithRetainedDiagnostic(string terminal)
    {
        var fixture = Seed();
        await using var server = fixture.Server;
        var manager = server.Subscriptions;
        switch (terminal)
        {
            case "delete":
                Assert.That(manager.Delete(new() { RequestHeader = Header(), SubscriptionIds = new[] { fixture.State.Id } }).Results,
                    Is.EqualTo(new[] { UaStatusCodes.Good }));
                break;
            case "session-close":
                manager.RemoveSession(Session, true);
                break;
            case "expiry":
                fixture.Clock.Advance(TimeSpan.FromMilliseconds(60));
                manager.ProcessDueWork();
                break;
            case "dispose":
                manager.Dispose();
                break;
        }
        server.Diagnostics.SynchronizeSubscriptions();
        Assert.That(server.AddressSpace.DeleteNode(new() { NodeId = ValueId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Collect();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Diagnostic.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
            Assert.That(fixture.State.Items, Is.Empty, "A retired state must not retain its monitored nodes.");
            Assert.That(fixture.State.AvailableSequences(), Is.Empty, "A retired state must not retain retransmission messages.");
            Assert.That(fixture.Queued.IsAlive, Is.False, "The last sampled array must be collectible after retirement.");
            Assert.That(fixture.Node.IsAlive, Is.False, "Retained diagnostics must not keep the deleted source node alive.");
        });
        GC.KeepAlive(fixture.Diagnostic);
        GC.KeepAlive(fixture.State);
    }

    /// <summary>保留订阅的会话关闭仍允许原主体接管，不能当作永久退役清空正文。</summary>
    [Test]
    public async Task DetachedSubscriptionKeepsValuesForTransferAndRepublish()
    {
        var fixture = Seed();
        await using var server = fixture.Server;
        server.Subscriptions.RemoveSession(Session, false);
        Collect();
        Assert.That(fixture.State.Items, Has.Count.EqualTo(1));
        Assert.That(fixture.State.AvailableSequences(), Is.EqualTo(new uint[] { 1 }));
        Assert.That(fixture.Queued.IsAlive, Is.True);
        var message = fixture.State.Republish(1);
        var changes = (DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData![0])!;
        Assert.That(((byte[])changes.MonitoredItems![0].Value.Value!.Value.Value!).Length, Is.EqualTo(65536));
        GC.KeepAlive(fixture.Diagnostic);
    }

    /// <summary>构造一条已发布重传和一份最新采样，并只将载荷弱引用交给调用方。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaServer Server, HandshakeClock Clock, UaNode Diagnostic, UaSubscriptionState State,
        WeakReference Node, WeakReference Queued) Seed()
    {
        var clock = new HandshakeClock();
        var server = new UaServer(timeProvider: clock);
        var source = new UaNode(ValueId, NodeClass.Variable, new(1, "Payload"), new("Payload"), UaNodeIds.ByteString,
            new(new(UaBuiltInType.ByteString, new byte[65536])));
        server.AddressSpace.AddNode(source);
        var manager = server.Subscriptions;
        var id = manager.Create(new()
        {
            RequestHeader = Header(),
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 3,
            RequestedMaxKeepAliveCount = 1,
            PublishingEnabled = true
        }).SubscriptionId;
        var created = manager.CreateItems(new()
        {
            RequestHeader = Header(),
            SubscriptionId = id,
            ItemsToCreate = new[]
        {
            new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { QueueSize = 2, SamplingInterval = 20 } }
        }
        });
        Assert.That(created.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        var published = manager.Publish(new() { RequestHeader = Header() }, default);
        Assert.That(published.IsCompletedSuccessfully, Is.True);
        Assert.That(published.Result.NotificationMessage.SequenceNumber, Is.EqualTo(1));
        source.UpdateValue(new(new(UaBuiltInType.ByteString, new byte[65537])));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        manager.ProcessDueWork();
        var state = manager.CaptureDiagnosticTopology().Items.Single().State;
        var latest = (byte[])state.Items.Values.Single().Take().Value.Value!.Value.Value!;
        Assert.That(latest.Length, Is.EqualTo(65537));
        server.Diagnostics.SynchronizeSubscriptions();
        var reference = server.AddressSpace.Browse(new()
        {
            NodeId = UaNodeIds.SubscriptionDiagnosticsArray,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasComponent,
            ResultMask = UaBrowseResultMasks.All
        }).Single();
        Assert.That(server.AddressSpace.TryGetNode(reference.NodeId.NodeId, out var diagnostic), Is.True);
        return (server, clock, diagnostic!, state, new(source), new(latest));
    }

    /// <summary>每次请求有独立头对象，使用当前测试逻辑会话。</summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Session };

    /// <summary>仅验证终止后的引用存活，不将强制收集当作自然GC性能。</summary>
    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
