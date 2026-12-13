using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实Foundation TCP及逻辑会话核对标准方法模型、逐参数状态、句柄查询、重发及动态撤权。
/// </summary>
public sealed class SubscriptionMethodTransportTests
{
    /// <summary>
    /// 实际读者角色与应用节点身份不使用标准裸编号。
    /// </summary>
    private static readonly UaNodeId Reader = new("method-tcp-reader", 1), ValueId = new("method-tcp-value", 1);

    /// <summary>
    /// 整个网络场景和失败清理共享有限总期限。
    /// </summary>
    private CancellationTokenSource _timeout = null!;

    /// <summary>
    /// 调度与响应时标共用本例独立的可推进时钟。
    /// </summary>
    private HandshakeClock _clock = null!;

    /// <summary>
    /// 本例唯一服务器及监听归测试拥有，不能影响其它工作实例。
    /// </summary>
    private UaServer _server = null!;

    /// <summary>
    /// 客户端只通过公开源生成服务发送业务请求。
    /// </summary>
    private UaClient _client = null!;

    /// <summary>
    /// 标准方法便利客户端借用同一会话，不能绕过线上所有权检查。
    /// </summary>
    private UaSubscriptionClient _methods = null!;

    /// <summary>
    /// 节点值及访问角色在已成功采样后才改变，以区分真实撤权与初始配置失败。
    /// </summary>
    private UaNode _value = null!;

    /// <summary>
    /// 动态角色通过原子替换改变，不依赖重新激活会话。
    /// </summary>
    private UaNodeId[] _roles = null!;

    /// <summary>
    /// 动态端口由现有夹具分配，第二会话使用同一真实服务器。
    /// </summary>
    private string _endpoint = null!;

    /// <summary>
    /// 构图、监听、建立真实Session后才测试标准方法，初始化模型代次仍为零。
    /// </summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _clock = new HandshakeClock();
        _roles = new[] { Reader };
        _server = new UaServer(timeProvider: _clock)
        {
            Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) }
        };
        _value = new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), default, UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(17), SourceTimestamp: _clock.GetUtcNow().UtcDateTime), options: new UaNodeOptions
            {
                RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read } }
            });
        _server.AddressSpace.AddNode(_value);
        Assert.That(_server.AddressSpace.ModelVersion, Is.Zero);
        _endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(_endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(_endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
        _methods = new UaSubscriptionClient(_client);
    }

    /// <summary>
    /// 网络断言失败后同样释放本例会话、订阅调度及监听。
    /// </summary>
    [TearDown]
    public async Task ReleaseState()
    {
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>
    /// 实例与类型公布准确签名；错误参数、未知订阅和类型声明调用各返回准确逐项状态，后继正常查询仍可用。
    /// </summary>
    [Test]
    public async Task StandardSignaturesAndMixedCallResultsRoundTripWithoutLosingTheSession()
    {
        var browse = await _client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[]
        {
            new BrowseDescription { NodeId = UaNodeIds.Server, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent,
                IncludeSubtypes = true, NodeClassMask = (uint)NodeClass.Method, ResultMask = UaBrowseResultMasks.All },
            new BrowseDescription { NodeId = UaNodeIds.ServerType, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent,
                IncludeSubtypes = true, NodeClassMask = (uint)NodeClass.Method, ResultMask = UaBrowseResultMasks.All }
        }
        }, _timeout.Token);
        Assert.That(browse.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(browse.Results![0].References!.Select(item => item.NodeId.NodeId), Does.Contain(UaNodeIds.ServerGetMonitoredItems).And.Contain(UaNodeIds.ServerResendData));
        Assert.That(browse.Results![1].References!.Select(item => item.NodeId.NodeId), Does.Contain(UaNodeIds.ServerTypeGetMonitoredItems).And.Contain(UaNodeIds.ServerTypeResendData));
        foreach (var property in new[] { UaNodeIds.ServerGetMonitoredItemsInputArguments, UaNodeIds.ServerTypeGetMonitoredItemsInputArguments,
            UaNodeIds.ServerResendDataInputArguments, UaNodeIds.ServerTypeResendDataInputArguments })
        {
            var arguments = await Arguments(property);
            Assert.That(arguments.Select(item => (item.Name, item.DataType, item.ValueRank)), Is.EqualTo(new[] { ("SubscriptionId", UaNodeIds.UInt32, UaValueRanks.Scalar) }));
        }
        foreach (var property in new[] { UaNodeIds.ServerGetMonitoredItemsOutputArguments, UaNodeIds.ServerTypeGetMonitoredItemsOutputArguments })
        {
            var arguments = await Arguments(property);
            Assert.That(arguments.Select(item => (item.Name, item.DataType, item.ValueRank)), Is.EqualTo(new[]
                { ("ServerHandles", UaNodeIds.UInt32, UaValueRanks.OneDimension), ("ClientHandles", UaNodeIds.UInt32, UaValueRanks.OneDimension) }));
        }
        var subscription = await Subscribe();
        var empty = await _methods.GetMonitoredItemsAsync(subscription, _timeout.Token);
        Assert.That(empty.ServerHandles.IsEmpty, Is.True);
        Assert.That(empty.ClientHandles.IsEmpty, Is.True);
        var calls = await _client.CallAsync(new CallRequest
        {
            MethodsToCall = new[]
        {
            Call(UaNodeIds.ServerGetMonitoredItems), Call(UaNodeIds.ServerResendData, UaVariant.FromInt32(1)),
            Call(UaNodeIds.ServerGetMonitoredItems, UaVariant.FromUInt32(0)),
            Call(UaNodeIds.ServerGetMonitoredItems, UaVariant.FromUInt32(subscription), UaVariant.FromUInt32(subscription)),
            Call(UaNodeIds.ServerTypeGetMonitoredItems, UaVariant.FromUInt32(subscription)),
            Call(UaNodeIds.ServerResendData, UaVariant.FromUInt32(subscription)),
            new CallMethodRequest { ObjectId = UaNodeIds.ServerType, MethodId = UaNodeIds.ServerTypeResendData,
                InputArguments = new[] { UaVariant.FromUInt32(subscription) } }
        }
        }, _timeout.Token);
        Assert.That(calls.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls.Results!.Select(item => item.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.BadArgumentsMissing, UaStatusCodes.BadInvalidArgument, UaStatusCodes.BadSubscriptionIdInvalid,
            UaStatusCodes.BadTooManyArguments, UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadNotExecutable
        }));
        Assert.That(calls.Results![1].InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch }));
        Assert.That((await _methods.GetMonitoredItemsAsync(subscription, _timeout.Token)).ServerHandles.IsEmpty, Is.True);
        Assert.That((await Read()).Value!.Value.GetInt32(), Is.EqualTo(17));
    }

    /// <summary>
    /// 跨会话调用必须在真实所有权检查拒绝且不能唤醒原Publish；合法重发产生新序号和精确可重传正文。
    /// </summary>
    [Test]
    public async Task ForeignMethodsCannotWakePublishAndTheOwnerResendsTheExactCachedValue()
    {
        var subscription = await Subscribe();
        var created = await Monitor(subscription);
        var handles = await _methods.GetMonitoredItemsAsync(subscription, _timeout.Token);
        Assert.That(handles.ServerHandles.ToArray(), Is.EqualTo(new[] { created.MonitoredItemId }));
        Assert.That(handles.ClientHandles.ToArray(), Is.EqualTo(new uint[] { uint.MaxValue }));
        Tick();
        var initial = await _client.PublishAsync(new PublishRequest(), _timeout.Token);
        Assert.That(Change(initial).Value.Value!.Value.GetInt32(), Is.EqualTo(17));
        var pending = _client.PublishAsync(new PublishRequest(), _timeout.Token).AsTask();
        Assert.That((await Read()).Value!.Value.GetInt32(), Is.EqualTo(17));
        Assert.That(pending.IsCompleted, Is.False);
        await using var other = new UaClient();
        await other.ConnectAsync(_endpoint, _timeout.Token);
        await other.OpenSessionAsync(_timeout.Token);
        var foreign = new UaSubscriptionClient(other);
        var get = await Assert.ThrowsAsync<UaException>(async () => await foreign.GetMonitoredItemsAsync(subscription, _timeout.Token));
        var resend = await Assert.ThrowsAsync<UaException>(async () => await foreign.ResendDataAsync(subscription, _timeout.Token));
        Assert.That(get!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(resend!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(pending.IsCompleted, Is.False);
        await _methods.ResendDataAsync(subscription, _timeout.Token);
        var resent = await pending;
        Assert.That(resent.MoreNotifications, Is.False);
        Assert.That(Change(resent).ClientHandle, Is.EqualTo(uint.MaxValue));
        Assert.That(resent.NotificationMessage.SequenceNumber, Is.EqualTo(initial.NotificationMessage.SequenceNumber + 1));
        Assert.That(resent.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(initial.NotificationMessage.NotificationData!.Single().Body));
        var replay = await _client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = resent.NotificationMessage.SequenceNumber
        }, _timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(resent.NotificationMessage.NotificationData!.Single().Body));
        var removed = await _client.DeleteMonitoredItemsAsync(new DeleteMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            MonitoredItemIds = new[] { created.MonitoredItemId }
        }, _timeout.Token);
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await _methods.GetMonitoredItemsAsync(subscription, _timeout.Token)).ServerHandles.IsEmpty, Is.True);
        var acknowledge = _client.PublishAsync(new PublishRequest
        {
            SubscriptionAcknowledgements = new[]
        {
            new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = initial.NotificationMessage.SequenceNumber },
            new SubscriptionAcknowledgement { SubscriptionId = subscription, SequenceNumber = resent.NotificationMessage.SequenceNumber }
        }
        }, _timeout.Token).AsTask();
        Tick(40);
        var empty = await acknowledge;
        Assert.That(empty.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(empty.AvailableSequenceNumbers, Is.Empty);
        Assert.That(empty.NotificationMessage.NotificationData, Is.Empty);
    }

    /// <summary>
    /// 撤回普通读取后重发只能报告无正文拒绝且旧重传被拒绝；恢复时同会话只收到当前新值。
    /// </summary>
    [Test]
    public async Task RevokedResendRetiresOldBodiesAndTheSameSessionRecovers()
    {
        var subscription = await Subscribe();
        await Monitor(subscription);
        Tick();
        var initial = await _client.PublishAsync(new PublishRequest(), _timeout.Token);
        Assert.That(Change(initial).Value.Value!.Value.GetInt32(), Is.EqualTo(17));
        Volatile.Write(ref _roles, Array.Empty<UaNodeId>());
        await _methods.ResendDataAsync(subscription, _timeout.Token);
        var denied = await _client.PublishAsync(new PublishRequest(), _timeout.Token);
        Assert.That(Change(denied).Value.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(Change(denied).Value.Value, Is.Null);
        var old = await Assert.ThrowsAsync<UaException>(async () => await _client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = initial.NotificationMessage.SequenceNumber
        }, _timeout.Token));
        Assert.That(old!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Volatile.Write(ref _roles, new[] { Reader });
        _value.UpdateValue(new UaDataValue(UaVariant.FromInt32(99), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
        Tick();
        var current = await _client.PublishAsync(new PublishRequest(), _timeout.Token);
        Assert.That(Change(current).Value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Change(current).Value.Value!.Value.GetInt32(), Is.EqualTo(99));
        Assert.That((await _methods.GetMonitoredItemsAsync(subscription, _timeout.Token)).ClientHandles.ToArray(), Is.EqualTo(new uint[] { uint.MaxValue }));
        Assert.That((await Read()).Value!.Value.GetInt32(), Is.EqualTo(99));
    }

    /// <summary>
    /// 标准方法请求始终指定Server对象，类型方法身份由服务器解析到实际实例实现。
    /// </summary>
    private static CallMethodRequest Call(UaNodeId method, params UaVariant[] arguments) => new()
    { ObjectId = UaNodeIds.Server, MethodId = method, InputArguments = arguments };

    /// <summary>
    /// 元数据从线上Argument数组独立解码，不能用本地生成表作为预期结果来源。
    /// </summary>
    private async Task<Argument[]> Arguments(UaNodeId id)
    {
        var response = await _client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } }
        }, _timeout.Token);
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var value = response.Results!.Single().Value!.Value;
        Assert.That(value.Type, Is.EqualTo(UaBuiltInType.ExtensionObject));
        Assert.That(value.IsArray, Is.True);
        return ((UaExtensionObject[])value.Value!).Select(item => (Argument)UaMessageEncoding.DecodeExtension(item)!).ToArray();
    }

    /// <summary>
    /// 订阅保活短于总期限，未知或停滞路径不能无限挂住网络测试。
    /// </summary>
    private async Task<uint> Subscribe() => (await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
    {
        RequestedPublishingInterval = 20,
        RequestedMaxKeepAliveCount = 2,
        RequestedLifetimeCount = 1000,
        PublishingEnabled = true
    }, _timeout.Token)).SubscriptionId;

    /// <summary>
    /// 最大UInt32客户端句柄验证全宽数值不被有符号转换，服务和单项状态分别核对。
    /// </summary>
    private async Task<MonitoredItemCreateResult> Monitor(uint subscription)
    {
        var response = await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[]
            {
                new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value },
                    MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                    { ClientHandle = uint.MaxValue, SamplingInterval = 20, QueueSize = 4, DiscardOldest = true } }
            }
        }, _timeout.Token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results!.Single();
    }

    /// <summary>
    /// 后继读取既是实际业务结果，也证明会话未因前一方法拒绝而整体停止。
    /// </summary>
    private async Task<UaDataValue> Read() => (await _client.ReadAsync(new ReadRequest
    {
        NodesToRead = new[]
        { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
    }, _timeout.Token)).Results!.Single();

    /// <summary>
    /// 时间只在测试显式推进，背景TimerX无法以墙钟制造额外采样。
    /// </summary>
    private void Tick(int milliseconds = 20)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        _server.Subscriptions.ProcessDueWork();
    }

    /// <summary>
    /// 完整解码并要求恰好一条数据通知，保活或事件不能冒充成功重发。
    /// </summary>
    private static MonitoredItemNotification Change(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var body = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single());
        Assert.That(body, Is.TypeOf<DataChangeNotification>());
        return ((DataChangeNotification)body!).MonitoredItems!.Single();
    }
}
