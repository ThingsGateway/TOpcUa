using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>持久检查点缓冲复用仍保留完整正文、失败恢复与小快照分配预算。</summary>
public sealed class CheckpointBufferTests
{
    /// <summary>标准身份进入持久模式，不利用匿名用户例外。</summary>
    private static readonly UaSubscriptionOwner Owner = new(UserTokenType.UserName, "checkpoint-user", true);

    /// <summary>每个夹具仅有一个会话和一个变化源，避免后台调度改变计量输入。</summary>
    private static readonly UaNodeId Session = new("checkpoint-test"), Node = new("checkpoint-source", 1);

    /// <summary>小快照重复保存只需内存存储的独占副本，完整内容保持稳定。</summary>
    [Test]
    public async Task RepeatedSmallCheckpointsKeepAStableBodyAndAllocationBudget()
    {
        var store = new UaMemoryDurableSubscriptionStore();
        var (created, _) = await CreateManagerAsync(store, new HandshakeClock(), 1024, 64 * 1024 * 1024);
        using var manager = created;
        await SaveAsync(manager, 8);
        var expected = await store.LoadAsync();
        var measurementThread = Environment.CurrentManagedThreadId;
        var start = GC.GetAllocatedBytesForCurrentThread();
        await SaveAsync(manager, 32);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That((await store.LoadAsync()).ToArray(), Is.EqualTo(expected.ToArray()));
        Assert.That(allocated, Is.LessThanOrEqualTo(32L * (expected.Length + 24 + 768)),
            "Repeated small checkpoints must fit one owned store copy per save.");
    }

    /// <summary>第一次存储等待期间允许更新监控值，直到存储完成才复用其借用的编码区。</summary>
    [Test]
    public async Task PendingStoreKeepsTheOriginalBodyUntilCommit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new HandshakeClock();
        var store = new ControlledDurableStore();
        var (created, node) = await CreateManagerAsync(store, clock, 512, 64 * 1024);
        using var manager = created;
        await manager.SaveCheckpointAsync(timeout.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeSave = (_, token) =>
        {
            entered.TrySetResult();
            return new ValueTask(release.Task.WaitAsync(token));
        };
        var first = manager.SaveCheckpointAsync(timeout.Token).AsTask();
        Task second;
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            node.UpdateValue(Value(128));
            clock.Advance(TimeSpan.FromMinutes(10));
            manager.ProcessDueWork();
            second = manager.SaveCheckpointAsync(timeout.Token).AsTask();
            Assert.That(second.IsCompleted, Is.False);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(first, second).WaitAsync(timeout.Token);
        await manager.SaveCheckpointAsync(timeout.Token);
        var writes = store.Writes;
        Assert.That(writes, Has.Length.EqualTo(4));
        Assert.That(writes[1], Is.EqualTo(writes[0]));
        Assert.That(writes[2].Length, Is.LessThan(writes[1].Length));
        Assert.That(writes[2], Is.EqualTo(writes[3]));
    }

    /// <summary>编码超限不覆盖前次成功正文，后续小快照可以恢复保存并通过恢复验证。</summary>
    [Test]
    public async Task EncodingFailureKeepsTheCommittedBodyAndAllowsRecovery()
    {
        var store = new UaMemoryDurableSubscriptionStore();
        var clock = new HandshakeClock();
        var (created, node) = await CreateManagerAsync(store, clock, 128, 4 * 1024 * 1024);
        using var manager = created;
        await manager.SaveCheckpointAsync();
        var expected = await store.LoadAsync();
        node.UpdateValue(Value(3 * 1024 * 1024));
        clock.Advance(TimeSpan.FromMinutes(10));
        manager.ProcessDueWork();
        var failure = await Assert.ThrowsAsync<UaException>(async () => await manager.SaveCheckpointAsync());
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That((await store.LoadAsync()).ToArray(), Is.EqualTo(expected.ToArray()));
        node.UpdateValue(Value(64));
        clock.Advance(TimeSpan.FromMinutes(10));
        manager.ProcessDueWork();
        await manager.SaveCheckpointAsync();
        var recovered = await store.LoadAsync();
        Assert.That(recovered.Length, Is.LessThan(expected.Length));
        var space = Model(64, out _);
        using var restored = new UaSubscriptionManager(space, clock, Options(),
            durableOptions: new UaDurableSubscriptionOptions
            {
                Store = store,
                CheckpointInterval = int.MaxValue,
                MaximumSnapshotBytes = 4 * 1024 * 1024
            });
        await restored.RestoreAsync();
        Assert.That(restored.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            SubscriptionIds = new[] { 1u }
        }, Owner).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>较大快照退场后重新保存小值，结果长度和尾部内容不受旧缓冲影响。</summary>
    [Test]
    public async Task LargeThenSmallSnapshotDoesNotPublishOldTailBytes()
    {
        var store = new UaMemoryDurableSubscriptionStore();
        var clock = new HandshakeClock();
        var (created, node) = await CreateManagerAsync(store, clock, 128, 64 * 1024 * 1024);
        using var manager = created;
        await manager.SaveCheckpointAsync();
        var originalLength = (await store.LoadAsync()).Length;
        node.UpdateValue(Value(1024 * 1024));
        clock.Advance(TimeSpan.FromMinutes(10));
        manager.ProcessDueWork();
        await manager.SaveCheckpointAsync();
        Assert.That((await store.LoadAsync()).Length, Is.GreaterThan(2 * 1024 * 1024));
        node.UpdateValue(Value(128));
        clock.Advance(TimeSpan.FromMinutes(10));
        manager.ProcessDueWork();
        await manager.SaveCheckpointAsync();
        Assert.That((await store.LoadAsync()).Length, Is.EqualTo(originalLength));
        await manager.StopAsync();
        using var restored = new UaSubscriptionManager(Model(128, out _), clock, Options(),
            durableOptions: new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue });
        await restored.RestoreAsync();
        Assert.That(restored.Transfer(new TransferSubscriptionsRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            SubscriptionIds = new[] { 1u }
        }, Owner).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>通过标准创建、持久化和监控入口建立具有真实排队正文的检查点。</summary>
    private static async ValueTask<(UaSubscriptionManager Manager, UaNode Node)> CreateManagerAsync(IUaDurableSubscriptionStore store,
        HandshakeClock clock, int size, int maximumSnapshotBytes)
    {
        var manager = new UaSubscriptionManager(Model(size, out var node), clock, Options(),
            durableOptions: new UaDurableSubscriptionOptions
            {
                Store = store,
                CheckpointInterval = int.MaxValue,
                MaximumSnapshotBytes = maximumSnapshotBytes
            });
        await manager.RestoreAsync();
        var id = manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            RequestedPublishingInterval = 600000,
            RequestedMaxKeepAliveCount = 2,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        }, Owner).SubscriptionId;
        Assert.That(manager.SetDurable(Session, id, 1), Is.EqualTo(1));
        var item = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            SubscriptionId = id,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new ReadValueId { NodeId = Node, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                { ClientHandle = 1, SamplingInterval = 600000, QueueSize = 1 } } }
        }).Results!.Single();
        Assert.That(item.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        manager.ProcessDueWork();
        return (manager, node);
    }

    /// <summary>测试使用相同模型声明和独立实时值，恢复只比较应当稳定的模型签名。</summary>
    private static UaAddressSpace Model(int size, out UaNode node)
    {
        var space = new UaAddressSpace("urn:checkpoint-buffer-tests");
        node = new UaNode(Node, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            UaNodeIds.ByteString, Value(size));
        space.AddNode(node);
        return space;
    }

    /// <summary>长调度周期仅由测试推进时钟，避免自动回调在计量中产生额外保存。</summary>
    private static UaSubscriptionOptions Options() => new() { MinimumInterval = 600000, MaximumInterval = 600000 };

    /// <summary>正文通过受支持的字节串值入口进入快照。</summary>
    private static UaDataValue Value(int size) => new(new UaVariant(UaBuiltInType.ByteString, new byte[size]));

    /// <summary>内存存储同步完成全部工作，当前线程分配计量覆盖真实保存入口。</summary>
    private static async ValueTask SaveAsync(UaSubscriptionManager manager, int count)
    {
        for (var index = 0; index < count; index++) await manager.SaveCheckpointAsync();
    }
}
