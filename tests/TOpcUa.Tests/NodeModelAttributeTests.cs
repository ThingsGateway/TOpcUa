using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实TCP验证在线名称、视图和事件能力修改及其路径、队列和缓存消费者。</summary>
public sealed class NodeModelAttributeTests
{
    /// <summary>应用节点使用业务字符串身份，角色区分普通操作与元数据编辑。</summary>
    private static readonly UaNodeId Root = new("model-attributes-root", 1), Signal = new("model-attributes-signal", 1),
        View = new("model-attributes-view", 1), Reader = new("model-reader", 1), Editor = new("model-editor", 1);
    /// <summary>本夹具只显式开放本批属性及两层掩码自身。</summary>
    private const AttributeWriteMask Writable = AttributeWriteMask.BrowseName | AttributeWriteMask.DisplayName
        | AttributeWriteMask.ContainsNoLoops | AttributeWriteMask.EventNotifier | AttributeWriteMask.AccessLevelEx
        | AttributeWriteMask.WriteMask | AttributeWriteMask.UserWriteMask;
    /// <summary>每次用例创建独立角色目录，不让上一个用例的撤权泄漏到下一例。</summary>
    private UaNodeId[] _roles = null!;
    /// <summary>服务端持有本用例的节点、调度器与真实连接。</summary>
    private UaServer _server = null!;
    /// <summary>客户端的会话和连接由夹具关闭。</summary>
    private UaClient _client = null!;
    /// <summary>事件发布边界只使用可推进的实例时钟。</summary>
    private HandshakeClock _clock = null!;
    /// <summary>网络和挂起发布共享有界取消预算。</summary>
    private CancellationTokenSource _timeout = null!;

    /// <summary>对象与视图分别有事件能力，变量挂在对象组件路径下，所有请求经过实际会话。</summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _clock = new HandshakeClock();
        _roles = new[] { Reader, Editor };
        _server = new UaServer(timeProvider: _clock) { Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) } };
        _server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "Root"), new UaLocalizedText("Root"),
            eventNotifier: EventNotifierType.SubscribeToEvents, options: Options()));
        _server.AddressSpace.AddNode(new UaNode(View, NodeClass.View, new UaQualifiedName(1, "View"), new UaLocalizedText("View"),
            eventNotifier: EventNotifierType.SubscribeToEvents, options: Options()));
        _server.AddressSpace.AddNode(new UaNode(Signal, NodeClass.Variable, new UaQualifiedName(1, "Before"), new UaLocalizedText("Old display"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true, options: Options()));
        _server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Signal);
        _server.AddressSpace.AddReference(View, UaNodeIds.Organizes, Root);
        _server.AddressSpace.AddReference(View, UaNodeIds.HasNotifier, Root);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
    }

    /// <summary>先取消本用例等待，再释放客户端和服务器拥有的资源。</summary>
    [TearDown]
    public async Task ReleaseState()
    {
        _timeout.Cancel();
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>每个新属性均检查角色、服务器掩码、用户掩码及错误类型，拒绝必须保留原值且可恢复。</summary>
    [TestCase(UaAttributeIds.BrowseName, AttributeWriteMask.BrowseName)]
    [TestCase(UaAttributeIds.DisplayName, AttributeWriteMask.DisplayName)]
    [TestCase(UaAttributeIds.ContainsNoLoops, AttributeWriteMask.ContainsNoLoops)]
    [TestCase(UaAttributeIds.EventNotifier, AttributeWriteMask.EventNotifier)]
    [TestCase(UaAttributeIds.AccessLevelEx, AttributeWriteMask.AccessLevelEx)]
    public async Task ModelAttributeWritesAreAuthorizedTypedAndAtomic(uint attribute, AttributeWriteMask bit)
    {
        var target = attribute == UaAttributeIds.ContainsNoLoops ? View : attribute == UaAttributeIds.EventNotifier ? Root : Signal;
        var value = attribute switch
        {
            UaAttributeIds.BrowseName => new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "After")),
            UaAttributeIds.DisplayName => new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("新名称", "zh-CN")),
            UaAttributeIds.ContainsNoLoops => UaVariant.FromBoolean(true),
            UaAttributeIds.EventNotifier => UaVariant.FromByte(0),
            _ => UaVariant.FromUInt32((uint)AccessLevelExType.CurrentRead)
        };
        var before = await Read(target, attribute);
        Assert.That(before.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Volatile.Write(ref _roles, new[] { Reader });
        Assert.That(await Write(target, attribute, value), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(await Read(target, attribute), Is.EqualTo(before));
        Volatile.Write(ref _roles, new[] { Reader, Editor });
        Assert.That(await Write(target, UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)(Writable & ~bit))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(target, attribute, value), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(await Read(target, attribute), Is.EqualTo(before));
        Assert.That(await Write(target, UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(target, UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)(Writable & ~bit))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(target, attribute, value), Is.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That(await Read(target, attribute), Is.EqualTo(before));
        Assert.That(await Write(target, UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(target, attribute, UaVariant.FromInt32(7)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await Read(target, attribute), Is.EqualTo(before));
        Assert.That(await Write(target, attribute, value), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(target, attribute)).Value, Is.EqualTo(value));
    }

    /// <summary>浏览结果和相对路径都读取新限定名，旧路径失效但NodeId、引用和数值保持同一个对象。</summary>
    [Test]
    public async Task RenamingChangesBrowseAndTranslateWithoutChangingNodeIdentity()
    {
        Assert.That((await Translate("Before")).Targets!.Single().TargetId.NodeId, Is.EqualTo(Signal));
        Assert.That(await Write(Signal, UaAttributeIds.BrowseName, new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "After"))),
            Is.EqualTo(UaStatusCodes.Good));
        var display = new UaLocalizedText("温度", "zh-CN");
        Assert.That(await Write(Signal, UaAttributeIds.DisplayName, new UaVariant(UaBuiltInType.LocalizedText, display)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Translate("Before")).StatusCode, Is.EqualTo(UaStatusCodes.BadNoMatch));
        var target = (await Translate("After")).Targets!.Single();
        Assert.That(target.TargetId.NodeId, Is.EqualTo(Signal));
        Assert.That(target.RemainingPathIndex, Is.EqualTo(uint.MaxValue));
        var result = await _client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription
            { NodeId = Root, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = UaBrowseResultMasks.All } }
        }, _timeout.Token);
        var reference = result.Results!.Single().References!.Single();
        Assert.That(reference.BrowseName, Is.EqualTo(new UaQualifiedName(1, "After")));
        Assert.That(reference.DisplayName, Is.EqualTo(display));
        Assert.That(reference.NodeId.NodeId, Is.EqualTo(Signal));
        Assert.That((await Read(Signal, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>空名和未登记命名空间不能破坏既有路径，恢复合法名后同一会话仍可解析。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task InvalidQualifiedNamesPreserveTheOriginalPath(bool unknownNamespace)
    {
        var invalid = new UaQualifiedName(unknownNamespace ? ushort.MaxValue : (ushort)1, unknownNamespace ? "Unknown" : "");
        Assert.That(await Write(Signal, UaAttributeIds.BrowseName, new UaVariant(UaBuiltInType.QualifiedName, invalid)), Is.EqualTo(UaStatusCodes.BadBrowseNameInvalid));
        Assert.That((await Translate("Before")).Targets!.Single().TargetId.NodeId, Is.EqualTo(Signal));
        Assert.That(await Write(Signal, UaAttributeIds.BrowseName, new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Legal"))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Translate("Legal")).Targets!.Single().TargetId.NodeId, Is.EqualTo(Signal));
    }

    /// <summary>视图无环位是宿主声明，浏览实现仍处理真实环并去重，不能因声明而挂起或重复结果。</summary>
    [Test]
    public async Task ViewLoopDeclarationsDoNotDisableTraversalCycleProtection()
    {
        Assert.That(await Write(View, UaAttributeIds.ContainsNoLoops, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.Good));
        _server.AddressSpace.AddReference(Root, UaNodeIds.Organizes, View);
        var result = await _client.BrowseAsync(new BrowseRequest
        {
            View = new ViewDescription { ViewId = View },
            NodesToBrowse = new[] { new BrowseDescription { NodeId = Root, BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, ResultMask = UaBrowseResultMasks.All } }
        }, _timeout.Token);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.Results![0].References!.Select(item => item.NodeId.NodeId), Is.EquivalentTo(new[] { Signal, View }));
        Assert.That(await Write(View, UaAttributeIds.ContainsNoLoops, UaVariant.FromBoolean(false)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(View, UaAttributeIds.ContainsNoLoops)).Value!.Value.GetBoolean(), Is.False);
    }

    /// <summary>事件位保留位、非适用类别与错误标准类型均被拒绝，不能附带修改真实订阅能力。</summary>
    [Test]
    public async Task InvalidEventCapabilitiesPreserveTheNotifier()
    {
        const EventNotifierType supported = EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite;
        Assert.That(await Write(Root, UaAttributeIds.EventNotifier, UaVariant.FromByte(unchecked((byte)~supported))), Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(await Write(Root, UaAttributeIds.EventNotifier, UaVariant.FromUInt32((uint)supported)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await Write(Signal, UaAttributeIds.EventNotifier, UaVariant.FromByte(0)), Is.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That((await Read(Root, UaAttributeIds.EventNotifier)).Value!.Value.GetByte(), Is.EqualTo((byte)EventNotifierType.SubscribeToEvents));
        Assert.That((await Monitor(await Subscribe(), Root)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>对象和视图的事件能力均控制创建、现存监听、已排队正文与旧缓存，恢复不补发关闭期间事件。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task EventCapabilityChangesRetireQueuesAndReplayAndRecover(bool view)
    {
        var notifier = view ? View : Root;
        var subscription = await Subscribe();
        Assert.That((await Monitor(subscription, notifier)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Report(300), Is.EqualTo(1));
        var sent = await PublishAfter(10);
        Assert.That(Severity(sent), Is.EqualTo(300));
        Assert.That(Report(400), Is.EqualTo(1));
        Assert.That(await Write(notifier, UaAttributeIds.EventNotifier, UaVariant.FromByte(0)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Monitor(subscription, notifier)).StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(Report(500), Is.Zero);
        Assert.That((await PublishAfter(10)).NotificationMessage.NotificationData, Is.Empty);
        var replay = new RepublishRequest { SubscriptionId = subscription, RetransmitSequenceNumber = sent.NotificationMessage.SequenceNumber };
        var error = await Assert.ThrowsAsync<UaException>(async () => await _client.RepublishAsync(replay, _timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(await Write(notifier, UaAttributeIds.EventNotifier, UaVariant.FromByte((byte)EventNotifierType.SubscribeToEvents)), Is.EqualTo(UaStatusCodes.Good));
        error = await Assert.ThrowsAsync<UaException>(async () => await _client.RepublishAsync(replay, _timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
        Assert.That(Report(600), Is.EqualTo(1));
        Assert.That(Severity(await PublishAfter(10)), Is.EqualTo(600));
    }

    /// <summary>扩展访问位不能虚报未实现能力，拒绝不得提交其中混入的低位变化。</summary>
    [TestCase(AccessLevelExType.NonatomicRead)]
    [TestCase(AccessLevelExType.WriteFullArrayOnly)]
    [TestCase(AccessLevelExType.NoSubDataTypes)]
    [TestCase(AccessLevelExType.NonVolatile)]
    [TestCase(AccessLevelExType.Constant)]
    public async Task UnsupportedExtendedAccessBitsDoNotChangeAnyCapability(AccessLevelExType unsupported)
    {
        Assert.That(await Write(Signal, UaAttributeIds.AccessLevelEx, UaVariant.FromUInt32((uint)(unsupported | AccessLevelExType.CurrentRead))),
            Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(43)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, UaAttributeIds.AccessLevelEx, UaVariant.FromUInt32((uint)AccessLevelExType.CurrentRead)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(Signal, UaAttributeIds.AccessLevel)).Value!.Value.GetByte(), Is.EqualTo((byte)AccessLevelType.CurrentRead));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(44)), Is.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That((await Read(Signal, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(43));
        Assert.That(await Write(Signal, UaAttributeIds.AccessLevelEx, UaVariant.FromUInt32((uint)(AccessLevelExType.CurrentRead | AccessLevelExType.CurrentWrite))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(44)), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>元数据与事件操作的角色各自独立，关闭编辑许可不影响错误后业务恢复。</summary>
    private static UaNodeOptions Options() => new()
    {
        WriteMask = (uint)Writable,
        UserWriteMask = (uint)Writable,
        RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Write | PermissionType.ReceiveEvents },
            new RolePermissionType { RoleId = Editor, Permissions = PermissionType.WriteAttribute } }
    };

    /// <summary>单属性写请求不附带状态和时间戳，逐项结果来自实际属性合同。</summary>
    private async Task<uint> Write(UaNodeId node, uint attribute, UaVariant value) => (await _client.WriteAsync(new WriteRequest
    { NodesToWrite = new[] { new WriteValue { NodeId = node, AttributeId = attribute, Value = new UaDataValue(value) } } }, _timeout.Token)).Results!.Single();

    /// <summary>读取不返回响应时标，原子拒绝断言比较稳定属性内容。</summary>
    private async Task<UaDataValue> Read(UaNodeId node, uint attribute) => (await _client.ReadAsync(new ReadRequest
    { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = attribute } } }, _timeout.Token)).Results!.Single();

    /// <summary>路径解析使用完整限定名及实际组件引用，不按NodeId字符串猜测目标。</summary>
    private async Task<BrowsePathResult> Translate(string name) => (await _client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
    {
        BrowsePaths = new[] { new BrowsePath { StartingNode = Root, RelativePath = new RelativePath { Elements = new[]
            { new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new UaQualifiedName(1, name) } } } } }
    }, _timeout.Token)).Results!.Single();

    /// <summary>每周期保活让无事件状态也能通过线上空正文观察。</summary>
    private async Task<uint> Subscribe() => (await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
    { RequestedPublishingInterval = 10, RequestedMaxKeepAliveCount = 1, RequestedLifetimeCount = 300, PublishingEnabled = true }, _timeout.Token)).SubscriptionId;

    /// <summary>事件项只选择严重程度，准确核对关闭与恢复期间哪条正文被交付。</summary>
    private async Task<MonitoredItemCreateResult> Monitor(uint subscription, UaNodeId notifier) => (await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
    {
        SubscriptionId = subscription,
        ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId
            { NodeId = notifier, AttributeId = UaAttributeIds.EventNotifier }, MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
            { ClientHandle = 1, QueueSize = 4, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(new EventFilter { SelectClauses = new[]
                { new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                    BrowsePath = new[] { new UaQualifiedName(0, "Severity") } } } }) } } }
    }, _timeout.Token)).Results!.Single();

    /// <summary>事件真实来源是对象自身，视图经HasNotifier成为上游通知器。</summary>
    private int Report(ushort severity) => _server.ReportEvent(new UaEvent(UaNodeIds.BaseEventType, Root, "Root",
        _clock.GetUtcNow().UtcDateTime, new UaLocalizedText("Event"), severity));

    /// <summary>用同连接读取确认服务入队，再推进实例时钟和正式调度入口。</summary>
    private async Task<PublishResponse> PublishAfter(int milliseconds)
    {
        var pending = _client.PublishAsync(new PublishRequest(), _timeout.Token).AsTask();
        Assert.That((await Read(Root, UaAttributeIds.NodeId)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        _server.Subscriptions.ProcessDueWork();
        return await pending;
    }

    /// <summary>只有唯一事件和唯一选择字段才是期望正文，空保活不能冒充成功。</summary>
    private static ushort Severity(PublishResponse response)
    {
        var body = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single());
        Assert.That(body, Is.TypeOf<EventNotificationList>());
        var item = ((EventNotificationList)body!).Events!.Single();
        Assert.That(item.ClientHandle, Is.EqualTo(1));
        return item.EventFields!.Single().GetUInt16();
    }
}
