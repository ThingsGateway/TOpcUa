using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 真实TCP节点管理同时验证逐项结果、标准事件、授权拒绝、可选版本、重传及同会话模型目录刷新。
/// </summary>
public sealed class NodeManagementModelChangeTransportTests
{
    /// <summary>
    /// 节点、属性与动态角色均使用独立应用身份，类型和服务字段使用标准生成常量。
    /// </summary>
    private static readonly UaNodeId Owner = new("managed-tcp-owner", 1), Peer = new("managed-tcp-peer", 1),
        Child = new("managed-tcp-child", 1), Version = new("managed-tcp-version", 1),
        Reader = new("managed-tcp-reader", 1), Editor = new("managed-tcp-editor", 1);

    /// <summary>
    /// 所有标准模型事件由明确的客户端句柄接收，普通值不会混入此事件队列。
    /// </summary>
    private const uint ModelHandle = 41;

    /// <summary>
    /// 自有单调时钟用于精确推进发布节拍，不用真实等待或日志驱动协议状态。
    /// </summary>
    private HandshakeClock _clock = null!;

    /// <summary>
    /// 每项测试拥有独立服务器及Foundation监听，清理不影响其它实例。
    /// </summary>
    private UaServer _server = null!;

    /// <summary>
    /// 业务请求只经过源生成客户端及真实会话，不直接调用服务器服务分派器。
    /// </summary>
    private UaClient _client = null!;

    /// <summary>
    /// 所有网络操作及失败路径拥有有限总等待期限。
    /// </summary>
    private CancellationTokenSource _timeout = null!;

    /// <summary>
    /// 每次授权即时读取当前角色，撤权测试不依赖重新连接。
    /// </summary>
    private UaNodeId[] _roles = null!;

    /// <summary>
    /// 初始节点通过低层构图入口安装，监听前不产生单项管理批次或遗留事件。
    /// </summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _clock = new HandshakeClock();
        _roles = new[] { Editor };
        _server = new UaServer(timeProvider: _clock)
        {
            Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) }
        };
        _server.AddressSpace.AddNode(new UaNode(Owner, NodeClass.Object, new UaQualifiedName(1, "Owner"), default,
            typeDefinition: UaNodeIds.BaseObjectType, options: Options()));
        _server.AddressSpace.AddNode(new UaNode(Peer, NodeClass.Object, new UaQualifiedName(1, "Peer"), default,
            typeDefinition: UaNodeIds.BaseObjectType, options: Options()));
        _server.AddressSpace.AddNode(new UaNode(Version, NodeClass.Variable, new UaQualifiedName(0, "NodeVersion"), default,
            UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, "1")),
            typeDefinition: UaNodeIds.PropertyType, options: Options()));
        _server.AddressSpace.AddReference(Owner, UaNodeIds.HasProperty, Version);
        _server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Owner);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
    }

    /// <summary>
    /// 先释放客户端再排空服务器，异常断言也不能遗留自有监听或订阅调度。
    /// </summary>
    [TearDown]
    public async Task ReleaseState()
    {
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>
    /// 四种服务的成功项各有一条精确事件，错误项不通知；实际值、版本和完整重传正文分别核对。
    /// </summary>
    [Test]
    public async Task PartialManagementServicesPublishExactEventsAndReplayWithoutFailedSideEffects()
    {
        var subscription = await MonitorAsync();
        var before = await CounterAsync();
        var generation = _server.AddressSpace.ModelVersion;
        var created = await _client.AddNodesAsync(new AddNodesRequest
        {
            NodesToAdd = new[]
        {
            NewVariable(Child), NewVariable(Child), NewVariable(new UaNodeId("bad-managed-child", 1), new UaNodeId("absent-parent", 1))
        }
        }, _timeout.Token);
        Assert.That(created.Results!.Select(item => item.StatusCode), Is.EqualTo(new[]
            { UaStatusCodes.Good, UaStatusCodes.BadNodeIdExists, UaStatusCodes.BadParentNodeIdInvalid }));
        Assert.That(created.Results!.Select(item => item.AddedNodeId), Is.EqualTo(new[] { Child, default(UaNodeId), default(UaNodeId) }));
        Assert.That((await ReadAsync(Child, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(17));
        var add = new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer)
        };
        var added = await _client.AddReferencesAsync(new AddReferencesRequest { ReferencesToAdd = new[] { add, add } }, _timeout.Token);
        Assert.That(added.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadDuplicateReferenceNotAllowed }));
        var remove = new DeleteReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer),
            DeleteBidirectional = true
        };
        var removed = await _client.DeleteReferencesAsync(new DeleteReferencesRequest { ReferencesToDelete = new[] { remove, remove } }, _timeout.Token);
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.UncertainReferenceNotDeleted }));
        var deleted = await _client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[]
        {
            new DeleteNodesItem { NodeId = Child, DeleteTargetReferences = true }, new DeleteNodesItem { NodeId = Child },
            new DeleteNodesItem { NodeId = UaNodeIds.Server }
        }
        }, _timeout.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.BadNoDeleteRights }));
        var published = await PublishAsync();
        Assert.That(published.SubscriptionId, Is.EqualTo(subscription));
        var events = DecodeEvents(published);
        Assert.That(events, Has.Length.EqualTo(4));
        AssertChanges(events[0], new UaModelChange(Child, UaNodeIds.BaseDataVariableType, ModelChangeStructureVerbMask.NodeAdded),
            new UaModelChange(Owner, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceAdded),
            new UaModelChange(UaNodeIds.BaseDataVariableType, default, ModelChangeStructureVerbMask.ReferenceAdded));
        AssertChanges(events[1], new UaModelChange(Owner, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceAdded),
            new UaModelChange(Peer, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceAdded));
        AssertChanges(events[2], new UaModelChange(Owner, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceDeleted),
            new UaModelChange(Peer, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceDeleted));
        AssertChanges(events[3], new UaModelChange(Child, UaNodeIds.BaseDataVariableType, ModelChangeStructureVerbMask.NodeDeleted),
            new UaModelChange(Owner, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceDeleted),
            new UaModelChange(UaNodeIds.BaseDataVariableType, default, ModelChangeStructureVerbMask.ReferenceDeleted));
        Assert.That(await CounterAsync(), Is.EqualTo(before + 4));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(generation + 4));
        var replay = await _client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
        }, _timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Select(item => item.Body),
            Is.EqualTo(published.NotificationMessage.NotificationData!.Select(item => item.Body)));
        var read = await _client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = Child, AttributeId = UaAttributeIds.Value } }
        }, _timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That((await ReadAsync(Version, UaAttributeIds.Value)).Value!.Value.Type, Is.EqualTo(UaBuiltInType.String));
    }

    /// <summary>
    /// 动态撤权阻止四种服务的图、版本和通知副作用，恢复权限后的真实成功项仍可发布和读取。
    /// </summary>
    [Test]
    public async Task DeniedManagementDoesNotPublishOrAdvanceAndTheSameSessionRecovers()
    {
        await MonitorAsync();
        var before = await CounterAsync();
        var generation = _server.AddressSpace.ModelVersion;
        _roles = new[] { Reader };
        var created = await _client.AddNodesAsync(new AddNodesRequest { NodesToAdd = new[] { NewVariable(Child) } }, _timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var add = new AddReferencesItem
        {
            SourceNodeId = Owner,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer)
        };
        Assert.That((await _client.AddReferencesAsync(new AddReferencesRequest { ReferencesToAdd = new[] { add } }, _timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        Assert.That((await _client.DeleteReferencesAsync(new DeleteReferencesRequest
        {
            ReferencesToDelete = new[]
        {
            new DeleteReferencesItem { SourceNodeId = Owner, ReferenceTypeId = UaNodeIds.HasProperty, IsForward = true,
                TargetNodeId = new UaExpandedNodeId(Version), DeleteBidirectional = true }
        }
        }, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        Assert.That((await _client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[]
            { new DeleteNodesItem { NodeId = Peer, DeleteTargetReferences = true } }
        }, _timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        Assert.That(await CounterAsync(), Is.EqualTo(before));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(generation));
        _roles = new[] { Editor };
        Assert.That((await _client.AddReferencesAsync(new AddReferencesRequest { ReferencesToAdd = new[] { add } }, _timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
        var events = DecodeEvents(await PublishAsync());
        AssertChanges(events.Single(), new UaModelChange(Owner, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceAdded),
            new UaModelChange(Peer, UaNodeIds.BaseObjectType, ModelChangeStructureVerbMask.ReferenceAdded));
        Assert.That(await CounterAsync(), Is.EqualTo(before + 1));
        Assert.That(_server.AddressSpace.TryGetNode(Child, out _), Is.False);
        Assert.That((await ReadAsync(Peer, UaAttributeIds.NodeId)).Value!.Value.Value, Is.EqualTo(Peer));
    }

    /// <summary>
    /// 引用服务通知使同一会话的复杂类型目录失效，恢复编码关系后重新发现并拒绝旧描述器值。
    /// </summary>
    [Test]
    public async Task ManagedEncodingReferencesInvalidateAndReloadTheExistingComplexTypeLoader()
    {
        var type = new UaNodeId("managed-type", 1);
        var encoding = new UaNodeId("managed-type.binary", 1);
        _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[]
        {
            new UaNode(type, NodeClass.DataType, new UaQualifiedName(1, "ManagedType"), default,
                dataTypeDefinition: new StructureDefinition { BaseDataType = UaNodeIds.Structure, DefaultEncodingId = encoding,
                    Fields = new[] { new StructureField { Name = "Value", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } } }),
            new UaNode(encoding, NodeClass.Object, new UaQualifiedName(0, UaXmlNames.DefaultBinary), default)
        }, addedReferences: new[] { new UaModelReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, type),
            new UaModelReference(type, UaNodeIds.HasEncoding, encoding) }));
        using var loader = new UaComplexTypeLoader(_client);
        var before = await loader.LoadAsync(type, _timeout.Token);
        var oldValue = new UaStructureValue(before) { ["Value"] = 17 };
        var token = _client.AuthenticationToken;
        var subscription = await MonitorAsync();
        var stream = new UaPublishStream(_client);
        stream.WatchModelChanges(subscription, ModelHandle, loader);
        await using var reader = stream.ReadAllAsync(_timeout.Token).GetAsyncEnumerator();
        Assert.That((await _client.DeleteReferencesAsync(new DeleteReferencesRequest
        {
            ReferencesToDelete = new[]
        {
            new DeleteReferencesItem { SourceNodeId = type, ReferenceTypeId = UaNodeIds.HasEncoding, IsForward = true,
                TargetNodeId = new UaExpandedNodeId(encoding), DeleteBidirectional = true }
        }
        }, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await _client.AddReferencesAsync(new AddReferencesRequest
        {
            ReferencesToAdd = new[]
        {
            new AddReferencesItem { SourceNodeId = type, ReferenceTypeId = UaNodeIds.HasEncoding, IsForward = true,
                TargetNodeId = new UaExpandedNodeId(encoding) }
        }
        }, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Tick();
        Assert.That(await reader.MoveNextAsync(), Is.True);
        Assert.That(reader.Current.SubscriptionId, Is.EqualTo(subscription));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.That(_client.AuthenticationToken, Is.EqualTo(token));
        var after = await loader.LoadAsync(type, _timeout.Token);
        Assert.That(after, Is.Not.SameAs(before));
        Assert.That(after.Fields.Single().DataTypeId, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(Assert.Throws<UaException>(() => loader.Registry.Encode(oldValue))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var body = loader.Registry.Encode(new UaStructureValue(after) { ["Value"] = 23 });
        Assert.That(loader.Registry.Decode(body)!["Value"], Is.EqualTo(23));
    }

    /// <summary>
    /// 长身份超出完整明细字节预算时发送基础刷新，创建的完整节点身份仍能通过真实读服务取回。
    /// </summary>
    [Test]
    public async Task LongManagedIdentitiesRequestFullRefreshWithoutTruncatingTheGraph()
    {
        await MonitorAsync();
        var id = new UaNodeId(new string('x', 400_000), 1);
        var request = NewVariable(id);
        var result = await _client.AddNodesAsync(new AddNodesRequest { NodesToAdd = new[] { request } }, _timeout.Token);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.Results!.Single().AddedNodeId, Is.EqualTo(id));
        var value = DecodeEvents(await PublishAsync()).Single();
        Assert.That(value.ClientHandle, Is.EqualTo(ModelHandle));
        Assert.That(value.EventFields![0].Value, Is.EqualTo(UaNodeIds.BaseModelChangeEventType));
        Assert.That(value.EventFields[1].Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That((await ReadAsync(id, UaAttributeIds.NodeId)).Value!.Value.Value, Is.EqualTo(id));
        Assert.That((await ReadAsync(id, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(17));
    }

    /// <summary>
    /// 单节点输入使用标准属性正文，值、类型和秩都显式指定，避免依赖生成DTO的缺省值。
    /// </summary>
    private static AddNodesItem NewVariable(UaNodeId id, UaNodeId? parent = null) => new()
    {
        ParentNodeId = new UaExpandedNodeId(parent ?? Owner),
        ReferenceTypeId = UaNodeIds.Organizes,
        RequestedNewNodeId = new UaExpandedNodeId(id),
        BrowseName = new UaQualifiedName(1, "ManagedValue"),
        NodeClass = NodeClass.Variable,
        NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
        {
            SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.ValueRank | NodeAttributesMask.Value),
            DataType = UaNodeIds.Int32,
            ValueRank = UaValueRanks.Scalar,
            Value = UaVariant.FromInt32(17)
        })
    };

    /// <summary>
    /// 读者只有浏览读取权限，编辑者的四种管理权限明确声明在受保护来源上。
    /// </summary>
    private static UaNodeOptions Options() => new()
    {
        RolePermissions = new[]
        {
            new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read },
            new RolePermissionType { RoleId = Editor, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.AddNode
                | PermissionType.DeleteNode | PermissionType.AddReference | PermissionType.RemoveReference }
        }
    };

    /// <summary>
    /// 精确检查服务及逐项状态，禁止把丢失数据或默认值当成有效业务读取。
    /// </summary>
    private async Task<UaDataValue> ReadAsync(UaNodeId id, uint attribute)
    {
        var response = await _client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = id, AttributeId = attribute } }
        }, _timeout.Token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results!.Single();
    }

    /// <summary>
    /// 相对计数只用于检查管理去重，客户端公开用法仍将版本当作不透明文本。
    /// </summary>
    private async Task<ulong> CounterAsync() => ulong.Parse((string)(await ReadAsync(Version, UaAttributeIds.Value)).Value!.Value.Value!, CultureInfo.InvariantCulture);

    /// <summary>
    /// 创建精确选取EventType和Changes的真实监控项，队列足以保留本轮全部成功操作。
    /// </summary>
    private async Task<uint> MonitorAsync()
    {
        var id = (await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, _timeout.Token)).SubscriptionId;
        var result = await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = id,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = ModelHandle, QueueSize = 16, DiscardOldest = true,
                    Filter = UaMessageEncoding.EncodeExtension(UaPublishStream.CreateModelChangeFilter(includeChanges: true))
                }
            } }
        }, _timeout.Token);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return id;
    }

    /// <summary>
    /// 用实例时钟推进采样与发布，不以真实睡眠决定模型事件是否可见。
    /// </summary>
    private void Tick()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _server.Subscriptions.ProcessDueWork();
    }

    /// <summary>
    /// 仅在成功业务已产生事件后发出Publish，并确认服务成功返回。
    /// </summary>
    private async Task<PublishResponse> PublishAsync()
    {
        Tick();
        var response = await _client.PublishAsync(new PublishRequest(), _timeout.Token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        return response;
    }

    /// <summary>
    /// 事件通知使用生成接口解码，实际正文不能由服务器观察器的内存对象代替。
    /// </summary>
    private static EventFieldList[] DecodeEvents(PublishResponse response) => ((EventNotificationList)UaMessageEncoding.DecodeExtension(
        response.NotificationMessage.NotificationData!.Single())!).Events!;

    /// <summary>
    /// 每一条事件核对标准类型、句柄及全部受影响身份/类型/动词，不只比较数量。
    /// </summary>
    private static void AssertChanges(EventFieldList value, params UaModelChange[] expected)
    {
        Assert.That(value.ClientHandle, Is.EqualTo(ModelHandle));
        Assert.That(value.EventFields![0].Value, Is.EqualTo(UaNodeIds.GeneralModelChangeEventType));
        var changes = ((UaExtensionObject[])value.EventFields[1].Value!).Select(item =>
            (ModelChangeStructureDataType)UaMessageEncoding.DecodeExtension(item)!).Select(item =>
            new UaModelChange(item.Affected, item.AffectedType, (ModelChangeStructureVerbMask)item.Verb));
        Assert.That(changes, Is.EquivalentTo(expected));
    }
}
