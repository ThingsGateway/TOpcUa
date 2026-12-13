using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 两个独立安全TCP服务器实例通过同一存储恢复订阅，标准方法、认证、重传和后继发布均经过真实协议链路。
/// </summary>
public sealed class DurableSubscriptionTransportTests
{
    /// <summary>
    /// 业务身份与读者角色使用具名字符串，标准节点只使用生成常量。
    /// </summary>
    private static readonly UaNodeId ValueId = new("durable-tcp-value", 1), Reader = new("durable-tcp-reader", 1);

    /// <summary>
    /// 网络重启后只有相同稳定身份能接管，未确认正文、队列及监控句柄保持一致，后继实时值继续正常发布。
    /// </summary>
    [Test]
    public async Task SecureRestartTransfersTheOwnerAndPreservesRetransmissionsQueuesAndFuturePublishing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var fixture = new SecurityHandshakeFixture();
        var clock = new HandshakeClock();
        var store = new UaMemoryDurableSubscriptionStore();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        uint subscription;
        uint item;
        NotificationMessage sent;
        await using (var server = Server(fixture, clock, store))
        {
            await server.StartAsync(endpoint, timeout.Token);
            await using var client = await Client(fixture, endpoint, timeout.Token);
            subscription = await Subscribe(client, timeout.Token);
            var methods = new UaSubscriptionClient(client);
            Assert.That(await methods.SetSubscriptionDurableAsync(subscription, cancellationToken: timeout.Token), Is.EqualTo(24));
            await CheckSignature(client, timeout.Token);
            var invalid = await client.CallAsync(new CallRequest
            {
                MethodsToCall = new[]
            {
                new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = UaNodeIds.ServerSetSubscriptionDurable,
                    InputArguments = new[] { UaVariant.FromUInt32(subscription) } },
                new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = UaNodeIds.ServerSetSubscriptionDurable,
                    InputArguments = new[] { UaVariant.FromUInt32(subscription), UaVariant.FromInt32(1) } }
            }
            }, timeout.Token);
            Assert.That(invalid.Results!.Select(result => result.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadArgumentsMissing, UaStatusCodes.BadInvalidArgument }));
            Assert.That(invalid.Results![1].InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch }));
            item = await Monitor(client, subscription, timeout.Token);
            Tick(server, clock);
            sent = (await client.PublishAsync(new PublishRequest(), timeout.Token)).NotificationMessage;
            Assert.That(Change(sent).Value.Value!.Value.GetInt32(), Is.EqualTo(10));
            Update(server, clock, 20);
            await server.SaveSubscriptionCheckpointAsync(timeout.Token);
            await server.DisposeAsync();
            Assert.That(server.DurableSubscriptionStatus!.Value.LastError, Is.Null);
        }
        await using var restored = Server(fixture, clock, store, initial: 20);
        await restored.StartAsync(endpoint, timeout.Token);
        await using var target = await Client(fixture, endpoint, timeout.Token);
        await using (var foreign = await Client(fixture, endpoint, timeout.Token, userName: "guest"))
        {
            var refused = await foreign.TransferSubscriptionsAsync(new TransferSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, timeout.Token);
            Assert.That(refused.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        }
        var transfer = await target.TransferSubscriptionsAsync(new TransferSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, timeout.Token);
        Assert.That(transfer.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(transfer.Results!.Single().AvailableSequenceNumbers, Is.EqualTo(new[] { sent.SequenceNumber }));
        var handles = await new UaSubscriptionClient(target).GetMonitoredItemsAsync(subscription, timeout.Token);
        Assert.That(handles.ServerHandles.ToArray(), Is.EqualTo(new[] { item }));
        Assert.That(handles.ClientHandles.ToArray(), Is.EqualTo(new uint[] { 17 }));
        var replay = await target.RepublishAsync(new RepublishRequest { SubscriptionId = subscription, RetransmitSequenceNumber = sent.SequenceNumber }, timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(sent.NotificationData!.Single().Body));
        var queued = await target.PublishAsync(new PublishRequest
        {
            SubscriptionAcknowledgements = new[]
            { new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = sent.SequenceNumber } }
        }, timeout.Token);
        Assert.That(queued.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(Change(queued.NotificationMessage).Value.Value!.Value.GetInt32(), Is.EqualTo(20));
        Update(restored, clock, 99);
        Assert.That(Change((await target.PublishAsync(new PublishRequest(), timeout.Token)).NotificationMessage).Value.Value!.Value.GetInt32(), Is.EqualTo(99));
        Assert.That((await target.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token)).Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(99));
    }

    /// <summary>
    /// 重启后的角色撤权必须在提交转移前拒绝，重新授予后同一新会话可正常接管并取得缓存，失败不会抢占所有权。
    /// </summary>
    [Test]
    public async Task RestoredTransferRechecksCurrentNodePermissionsBeforeReleasingCachedValues()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var fixture = new SecurityHandshakeFixture();
        var clock = new HandshakeClock();
        var store = new UaMemoryDurableSubscriptionStore();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var allowed = true;
        Func<UaAuthenticatedUser, ReadOnlyMemory<UaNodeId>> roles = _ => Volatile.Read(ref allowed) ? new[] { Reader } : Array.Empty<UaNodeId>();
        uint subscription;
        uint sequence;
        await using (var server = Server(fixture, clock, store, roles: roles))
        {
            await server.StartAsync(endpoint, timeout.Token);
            await using var client = await Client(fixture, endpoint, timeout.Token);
            subscription = await Subscribe(client, timeout.Token);
            _ = await new UaSubscriptionClient(client).SetSubscriptionDurableAsync(subscription, 1, timeout.Token);
            _ = await Monitor(client, subscription, timeout.Token);
            Tick(server, clock);
            var initial = await client.PublishAsync(new PublishRequest(), timeout.Token);
            Assert.That(Change(initial.NotificationMessage).Value.Value!.Value.GetInt32(), Is.EqualTo(10));
            sequence = initial.NotificationMessage.SequenceNumber;
            await server.SaveSubscriptionCheckpointAsync(timeout.Token);
            await server.DisposeAsync();
        }
        Volatile.Write(ref allowed, false);
        await using var restored = Server(fixture, clock, store, roles: roles);
        await restored.StartAsync(endpoint, timeout.Token);
        await using var target = await Client(fixture, endpoint, timeout.Token);
        var rejected = await target.TransferSubscriptionsAsync(new TransferSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, timeout.Token);
        Assert.That(rejected.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Volatile.Write(ref allowed, true);
        var accepted = await target.TransferSubscriptionsAsync(new TransferSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, timeout.Token);
        Assert.That(accepted.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var replay = await target.RepublishAsync(new RepublishRequest { SubscriptionId = subscription, RetransmitSequenceNumber = sequence }, timeout.Token);
        Assert.That(Change(replay.NotificationMessage).Value.Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 未配置存储的真实服务器公布标准方法但明确返回不支持，方法拒绝后普通监控和读服务仍可使用。
    /// </summary>
    [Test]
    public async Task ServerWithoutAStoreRejectsDurabilityAndKeepsOrdinaryServicesUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = await Subscribe(client, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaSubscriptionClient(client).SetSubscriptionDurableAsync(subscription, 1, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
            { NodeId = UaNodeIds.ServerSetSubscriptionDurable, AttributeId = UaAttributeIds.Executable } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Single().Value!.Value.GetBoolean(), Is.True);
    }

    /// <summary>
    /// 停机最终提交失败向宿主报告，原检查点保持完整，同时监听和活动连接被释放，原端口可被新实例使用。
    /// </summary>
    [Test]
    public async Task FinalStorageFailureStillReleasesTheListenerAndConnectionsForTheNextServer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        var clock = new HandshakeClock();
        var store = new ControlledDurableStore();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using (var server = Server(fixture, clock, store))
        {
            await server.StartAsync(endpoint, timeout.Token);
            await using var client = await Client(fixture, endpoint, timeout.Token);
            var subscription = await Subscribe(client, timeout.Token);
            _ = await new UaSubscriptionClient(client).SetSubscriptionDurableAsync(subscription, 1, timeout.Token);
            await server.SaveSubscriptionCheckpointAsync(timeout.Token);
            var original = (await store.LoadAsync(timeout.Token)).ToArray();
            store.BeforeSave = (_, _) => ValueTask.FromException(new IOException("The final checkpoint write failed."));
            await Assert.ThrowsAsync<IOException>(async () => await server.DisposeAsync());
            Assert.That(server.DurableSubscriptionStatus!.Value.Failures, Is.EqualTo(1));
            Assert.That((await store.LoadAsync(timeout.Token)).ToArray(), Is.EqualTo(original));
            Assert.That(store.Writes, Has.Length.EqualTo(1));
        }
        await using var replacement = Server(fixture, clock, new UaMemoryDurableSubscriptionStore());
        await replacement.StartAsync(endpoint, timeout.Token);
        await using var fresh = await Client(fixture, endpoint, timeout.Token);
        var read = await fresh.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 构造相同声明的安全模型，实时值和角色来源允许变化，证书与存储仍由外层夹具拥有。
    /// </summary>
    private static UaServer Server(SecurityHandshakeFixture fixture, HandshakeClock clock, IUaDurableSubscriptionStore store, int initial = 10,
        Func<UaAuthenticatedUser, ReadOnlyMemory<UaNodeId>>? roles = null)
    {
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            UserNameValidator = (name, secret) => name == "guest" && secret.SequenceEqual("password"u8),
            DurableSubscriptions = new UaDurableSubscriptionOptions { Store = store, CheckpointInterval = int.MaxValue },
            Authorization = roles == null ? null : new UaAuthorizationOptions { ResolveRoles = user => roles(user) }
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), default, UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(initial)), options: roles == null ? null : new UaNodeOptions
            { RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read } } }));
        return server;
    }

    /// <summary>
    /// 新建真实签名加密通道及逻辑会话，失败时同样释放已经建立的连接资源。
    /// </summary>
    private static async Task<UaClient> Client(SecurityHandshakeFixture fixture, string endpoint, CancellationToken token, string? userName = null)
    {
        var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt),
            UserIdentity = userName == null ? null : new UaUserNameIdentity { UserName = userName, PasswordUtf8 = "password"u8.ToArray() }
        };
        try
        {
            await client.ConnectAsync(endpoint, token);
            await client.OpenSessionAsync(token);
            return client;
        }
        catch { await client.DisposeAsync(); throw; }
    }

    /// <summary>
    /// 同一实例及类型声明分别从线上读取Argument数组，预期名称、顺序及秩不依赖本地生成表。
    /// </summary>
    private static async Task CheckSignature(UaClient client, CancellationToken token)
    {
        foreach (var id in new[] { UaNodeIds.ServerSetSubscriptionDurableInputArguments, UaNodeIds.ServerTypeSetSubscriptionDurableInputArguments })
        {
            var arguments = await Arguments(client, id, token);
            Assert.That(arguments.Select(argument => (argument.Name, argument.DataType, argument.ValueRank)), Is.EqualTo(new[]
                { ("SubscriptionId", UaNodeIds.UInt32, UaValueRanks.Scalar), ("LifetimeInHours", UaNodeIds.UInt32, UaValueRanks.Scalar) }));
        }
        foreach (var id in new[] { UaNodeIds.ServerSetSubscriptionDurableOutputArguments, UaNodeIds.ServerTypeSetSubscriptionDurableOutputArguments })
        {
            var arguments = await Arguments(client, id, token);
            Assert.That(arguments.Select(argument => (argument.Name, argument.DataType, argument.ValueRank)), Is.EqualTo(new[]
                { ("RevisedLifetimeInHours", UaNodeIds.UInt32, UaValueRanks.Scalar) }));
        }
    }

    /// <summary>
    /// 必须解码线上实际Argument扩展数组，不能以读取成功代替标准签名校验。
    /// </summary>
    private static async Task<Argument[]> Arguments(UaClient client, UaNodeId id, CancellationToken token)
    {
        var read = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } }, token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return ((UaExtensionObject[])read.Results!.Single().Value!.Value.Value!).Select(value => (Argument)UaMessageEncoding.DecodeExtension(value)!).ToArray();
    }

    /// <summary>
    /// 长寿命标准订阅保证网络初始化不会误触普通短期限，后继持久模式另行修订。
    /// </summary>
    private static async Task<uint> Subscribe(UaClient client, CancellationToken token) => (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
    { RequestedPublishingInterval = 20, RequestedMaxKeepAliveCount = 2, RequestedLifetimeCount = 1000, PublishingEnabled = true }, token)).SubscriptionId;

    /// <summary>
    /// 创建真实数据项并验证逐项状态，队列正文必须参与后续恢复和发布断言。
    /// </summary>
    private static async Task<uint> Monitor(UaClient client, uint subscription, CancellationToken token)
    {
        var response = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { SamplingInterval = 20, ClientHandle = 17, QueueSize = 4, DiscardOldest = true }
            } }
        }, token);
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results!.Single().MonitoredItemId;
    }

    /// <summary>
    /// 实际业务值通过地址空间原节点更新，随后由正式订阅调度取得样本。
    /// </summary>
    private static void Update(UaServer server, HandshakeClock clock, int value)
    {
        Assert.That(server.AddressSpace.TryGetNode(ValueId, out var node), Is.True);
        node!.UpdateValue(new UaDataValue(UaVariant.FromInt32(value)));
        Tick(server, clock);
    }

    /// <summary>
    /// 墙钟TimerX与显式调度共享同一冻结时钟，不产生额外不确定采样。
    /// </summary>
    private static void Tick(UaServer server, HandshakeClock clock)
    {
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
    }

    /// <summary>
    /// 要求实际数据变化正文而非保活，保持通知序号与业务值的核对链路。
    /// </summary>
    private static MonitoredItemNotification Change(NotificationMessage message)
    {
        Assert.That(message.NotificationData, Has.Length.EqualTo(1));
        return ((DataChangeNotification)UaMessageEncoding.DecodeExtension(message.NotificationData!.Single())!).MonitoredItems!.Single();
    }
}
