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
/// 标准版本属性通过真实Foundation TCP验证声明、动态授权、数据通知和模型刷新。
/// </summary>
public sealed class NodeVersionTransportTests
{
    /// <summary>
    /// 同一模型包含变量、版本属性、引用目标以及两个动态角色，身份不借用标准数字。
    /// </summary>
    private static readonly UaNodeId Signal = new("version-signal", 1), Version = new("version-signal.property", 1),
        Peer = new("version-target", 1), Reader = new("version-reader", 1), Editor = new("version-editor", 1);

    /// <summary>
    /// 值与事件各有独立监控句柄，Publish正文按实际类型分开验证。
    /// </summary>
    private const uint ValueHandle = 31, EventHandle = 32;

    /// <summary>
    /// 只有声明变更可编辑，普通数值写依旧使用独立的Write权限。
    /// </summary>
    private const AttributeWriteMask Declarations = AttributeWriteMask.DataType | AttributeWriteMask.ValueRank
        | AttributeWriteMask.ArrayDimensions | AttributeWriteMask.DataTypeDefinition | AttributeWriteMask.BrowseName;

    /// <summary>
    /// 每个测试拥有自己的时钟，按确定节拍触发真实采样与发布。
    /// </summary>
    private HandshakeClock _clock = null!;

    /// <summary>
    /// 服务、网络连接及模型均归当前夹具，不访问外部运行实例。
    /// </summary>
    private UaServer _server = null!;

    /// <summary>
    /// 所有请求经过源生成客户端与同一真实Session。
    /// </summary>
    private UaClient _client = null!;

    /// <summary>
    /// 真实网络与失败清理均有总等待上限。
    /// </summary>
    private CancellationTokenSource _timeout = null!;

    /// <summary>
    /// 角色数组按请求读取，撤权不依赖重连或重新认证。
    /// </summary>
    private UaNodeId[] _roles = null!;

    /// <summary>
    /// 初始变量允许Any形状，标准版本属性可由编辑者显式写入以触发基础刷新事件。
    /// </summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _clock = new HandshakeClock();
        _roles = new[] { Editor };
        _server = new UaServer(timeProvider: _clock)
        {
            Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) }
        };
        _server.AddressSpace.AddNode(new UaNode(Signal, NodeClass.Variable, new UaQualifiedName(1, "Signal"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(7)), writable: true, valueRank: UaValueRanks.Any,
            typeDefinition: UaNodeIds.BaseDataVariableType, options: Options()));
        _server.AddressSpace.AddNode(new UaNode(Version, NodeClass.Variable, new UaQualifiedName(0, "NodeVersion"), default,
            UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, "1")), writable: true,
            typeDefinition: UaNodeIds.PropertyType, options: Options()));
        _server.AddressSpace.AddNode(new UaNode(Peer, NodeClass.Object, new UaQualifiedName(1, "Peer"), default,
            typeDefinition: UaNodeIds.BaseObjectType, options: Options()));
        _server.AddressSpace.AddReference(Signal, UaNodeIds.HasProperty, Version);
        _server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Signal);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
    }

    /// <summary>
    /// 先退出客户端再排空独立服务器，失败用例不留下共享服务或计时器。
    /// </summary>
    [TearDown]
    public async Task ReleaseState()
    {
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>
    /// 普通数值写、重复声明和失败声明不改版本，成功类型/秩/维度变化按真实次数推进。
    /// </summary>
    [Test]
    public async Task DeclarationChangesAdvanceVersionWhileValueWritesAndFailuresDoNot()
    {
        var initial = await CounterAsync();
        Assert.That(await WriteAsync(Signal, UaAttributeIds.Value, UaVariant.FromInt32(8)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(initial));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Number)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 1));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Number)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 1));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.String)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 1));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.Scalar)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 2));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.OneDimension)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 2));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.Any)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.Value, new UaVariant(UaBuiltInType.Int32, new[] { 8, 9 }, true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.OneDimension)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 4));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.ArrayDimensions, new UaVariant(UaBuiltInType.UInt32, new uint[] { 2 }, true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 5));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.ArrayDimensions, new UaVariant(UaBuiltInType.UInt32, new uint[] { 1 }, true)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 5));
        Assert.That((await ReadAsync(Signal)).Value!.Value.Value, Is.EqualTo(new[] { 8, 9 }));
    }

    /// <summary>
    /// 外部版本写保留不透明字符串且触发一次基础模型事件；错误类型和动态撤权不得产生额外事件。
    /// </summary>
    [Test]
    public async Task ExternalVersionWritesPublishExactValuesAndBaseEventsWithoutDeniedSideEffects()
    {
        var subscription = await MonitorAsync();
        var initial = await PublishAsync();
        Assert.That(Decode<DataChangeNotification>(initial).MonitoredItems!.Single().ClientHandle, Is.EqualTo(ValueHandle));
        var before = _server.AddressSpace.ModelVersion;
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, new UaVariant(UaBuiltInType.String, "revision-two")), Is.EqualTo(UaStatusCodes.Good));
        Tick();
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, UaVariant.FromInt32(99)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Volatile.Write(ref _roles, new[] { Reader });
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, new UaVariant(UaBuiltInType.String, "forbidden")), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(before + 1));
        Assert.That((await ReadAsync(Version)).Value!.Value.Value, Is.EqualTo("revision-two"));
        Volatile.Write(ref _roles, new[] { Editor });
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, new UaVariant(UaBuiltInType.String, "revision-three")), Is.EqualTo(UaStatusCodes.Good));
        Tick();
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, new UaVariant(UaBuiltInType.String, "revision-three")), Is.EqualTo(UaStatusCodes.Good));
        var response = await PublishAsync();
        Assert.That(response.SubscriptionId, Is.EqualTo(subscription));
        var events = Decode<EventNotificationList>(response).Events!;
        Assert.That(events, Has.Length.EqualTo(3));
        foreach (var item in events)
        {
            Assert.That(item.ClientHandle, Is.EqualTo(EventHandle));
            Assert.That(item.EventFields![0].Value, Is.EqualTo(UaNodeIds.BaseModelChangeEventType));
            Assert.That(item.EventFields[1].Type, Is.EqualTo(UaBuiltInType.Null));
        }
        var data = Decode<DataChangeNotification>(response).MonitoredItems!;
        Assert.That(data.Select(item => item.Value.Value!.Value.Value), Is.EqualTo(new[] { "revision-two", "revision-three" }));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(before + 3));
        var replay = await _client.RepublishAsync(new RepublishRequest
        {
            SubscriptionId = subscription,
            RetransmitSequenceNumber = response.NotificationMessage.SequenceNumber
        }, _timeout.Token);
        Assert.That(replay.NotificationMessage.NotificationData!.Select(item => item.Body),
            Is.EqualTo(response.NotificationMessage.NotificationData!.Select(item => item.Body)));
    }

    /// <summary>
    /// 线上引用增删的混合错误不误改版本，节点删除继续更新实际失去引用的源属性。
    /// </summary>
    [Test]
    public async Task ManagedReferenceServicesPreserveExactVersionAndPartialResults()
    {
        var initial = await CounterAsync();
        var reference = new AddReferencesItem
        {
            SourceNodeId = Signal,
            ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer)
        };
        var added = await _client.AddReferencesAsync(new AddReferencesRequest { ReferencesToAdd = new[] { reference, reference } }, _timeout.Token);
        Assert.That(added.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadDuplicateReferenceNotAllowed }));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 1));
        var remove = new DeleteReferencesItem
        {
            SourceNodeId = Signal,
            ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Peer),
            DeleteBidirectional = true
        };
        var removed = await _client.DeleteReferencesAsync(new DeleteReferencesRequest { ReferencesToDelete = new[] { remove, remove } }, _timeout.Token);
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.UncertainReferenceNotDeleted }));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 2));
        added = await _client.AddReferencesAsync(new AddReferencesRequest { ReferencesToAdd = new[] { reference } }, _timeout.Token);
        Assert.That(added.Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        var deleted = await _client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[]
            { new DeleteNodesItem { NodeId = Peer, DeleteTargetReferences = true } }
        }, _timeout.Token);
        Assert.That(deleted.Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(initial + 4));
        Assert.That((await ReadAsync(Signal)).Value!.Value.GetInt32(), Is.EqualTo(7));
    }

    /// <summary>
    /// 属性在线改名后立即停止标准跟踪，改回标准限定名后重新生效，不残留旧索引。
    /// </summary>
    [Test]
    public async Task PropertyRenamesImmediatelyChangeTrackingWithoutStaleCache()
    {
        var initial = await CounterAsync();
        Assert.That(await WriteAsync(Version, UaAttributeIds.BrowseName, new UaVariant(UaBuiltInType.QualifiedName,
            new UaQualifiedName(1, "NodeVersion"))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Number)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(initial));
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, new UaVariant(UaBuiltInType.String, "business-value")), Is.EqualTo(UaStatusCodes.Good));
        var generation = _server.AddressSpace.ModelVersion;
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, new UaVariant(UaBuiltInType.String, "business-next")), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(generation));
        Assert.That(await WriteAsync(Version, UaAttributeIds.BrowseName, new UaVariant(UaBuiltInType.QualifiedName,
            new UaQualifiedName(0, "NodeVersion"))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await WriteAsync(Signal, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.Scalar)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(1));
    }

    /// <summary>
    /// 定义的真实字段变化推进所属类型版本，重复定义和失败定义不污染版本或后继线上发现。
    /// </summary>
    [Test]
    public async Task DefinitionChangesAdvanceTypeVersionAndRejectInvalidBodiesAtomically()
    {
        var typeId = new UaNodeId("version-structure", 1);
        var encodingId = new UaNodeId("version-structure.binary", 1);
        var versionId = new UaNodeId("version-structure.property", 1);
        var definition = new StructureDefinition
        {
            BaseDataType = UaNodeIds.Structure,
            DefaultEncodingId = encodingId,
            Fields = new[] { new StructureField { Name = "Original", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } }
        };
        var property = new UaNode(versionId, NodeClass.Variable, new UaQualifiedName(0, "NodeVersion"), default, UaNodeIds.String,
            new UaDataValue(new UaVariant(UaBuiltInType.String, "1")), typeDefinition: UaNodeIds.PropertyType, options: Options());
        _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[]
        {
            new UaNode(typeId, NodeClass.DataType, new UaQualifiedName(1, "VersionedStructure"), default, dataTypeDefinition: definition, options: Options()),
            new UaNode(encodingId, NodeClass.Object, new UaQualifiedName(0, UaXmlNames.DefaultBinary), default), property
        }, addedReferences: new[]
        {
            new UaModelReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, typeId),
            new UaModelReference(typeId, UaNodeIds.HasEncoding, encodingId),
            new UaModelReference(typeId, UaNodeIds.HasProperty, versionId)
        }));
        var before = (string)(await ReadAsync(versionId)).Value!.Value.Value!;
        definition.Fields![0].DataType = new UaNodeId("version-unknown-field", 1);
        Assert.That(await WriteAsync(typeId, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(definition))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await ReadAsync(versionId)).Value!.Value.Value, Is.EqualTo(before));
        definition.Fields[0].DataType = UaNodeIds.Int32;
        definition.Fields[0].Name = "Updated";
        var next = new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(definition));
        Assert.That(await WriteAsync(typeId, UaAttributeIds.DataTypeDefinition, next), Is.EqualTo(UaStatusCodes.Good));
        var expected = (ulong.Parse(before, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
        Assert.That((await ReadAsync(versionId)).Value!.Value.Value, Is.EqualTo(expected));
        Assert.That(await WriteAsync(typeId, UaAttributeIds.DataTypeDefinition, next), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await ReadAsync(versionId)).Value!.Value.Value, Is.EqualTo(expected));
        using var loader = new UaComplexTypeLoader(_client);
        var descriptor = await loader.LoadAsync(typeId, _timeout.Token);
        Assert.That(descriptor.Fields.Single().Name, Is.EqualTo("Updated"));
        Assert.That(descriptor.Fields.Single().DataTypeId, Is.EqualTo(UaNodeIds.Int32));
    }

    /// <summary>
    /// 同名属性失去HasProperty所有者后只属于普通业务值，外部写入不再触发模型刷新。
    /// </summary>
    [Test]
    public async Task DetachedVersionPropertyWritesDoNotConsumeModelGeneration()
    {
        var removed = await _client.DeleteReferencesAsync(new DeleteReferencesRequest
        {
            ReferencesToDelete = new[]
        {
            new DeleteReferencesItem { SourceNodeId = Signal, ReferenceTypeId = UaNodeIds.HasProperty,
                IsForward = true, TargetNodeId = new UaExpandedNodeId(Version), DeleteBidirectional = true }
        }
        }, _timeout.Token);
        Assert.That(removed.Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        var before = _server.AddressSpace.ModelVersion;
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, new UaVariant(UaBuiltInType.String, "detached")), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(before));
        Assert.That((await ReadAsync(Version)).Value!.Value.Value, Is.EqualTo("detached"));
        var attached = await _client.AddReferencesAsync(new AddReferencesRequest
        {
            ReferencesToAdd = new[]
        {
            new AddReferencesItem { SourceNodeId = Signal, ReferenceTypeId = UaNodeIds.HasProperty,
                IsForward = true, TargetNodeId = new UaExpandedNodeId(Version) }
        }
        }, _timeout.Token);
        Assert.That(attached.Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await CounterAsync(), Is.EqualTo(1));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(before + 1));
        Assert.That(await WriteAsync(Version, UaAttributeIds.Value, new UaVariant(UaBuiltInType.String, "restored")), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(before + 2));
    }

    /// <summary>
    /// 读者可浏览读取版本，编辑者可以写值、声明和管理测试引用，两个角色权限不交叉借用。
    /// </summary>
    private static UaNodeOptions Options() => new()
    {
        WriteMask = (uint)Declarations,
        UserWriteMask = (uint)Declarations,
        RolePermissions = new[]
        {
            new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read },
            new RolePermissionType { RoleId = Editor, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Write
                | PermissionType.WriteAttribute | PermissionType.AddReference | PermissionType.RemoveReference | PermissionType.DeleteNode }
        }
    };

    /// <summary>
    /// 单次请求核对服务和逐项状态，不把通信成功视为节点写入成功。
    /// </summary>
    private async Task<uint> WriteAsync(UaNodeId id, uint attribute, UaVariant value)
    {
        var response = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            { new WriteValue { NodeId = id, AttributeId = attribute, Value = new UaDataValue(value) } }
        }, _timeout.Token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        return response.Results!.Single();
    }

    /// <summary>
    /// 读取真实线上值和状态，错误响应不能以缺省版本冒充成功。
    /// </summary>
    private async Task<UaDataValue> ReadAsync(UaNodeId id)
    {
        var response = await _client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } },
            TimestampsToReturn = TimestampsToReturn.Both
        }, _timeout.Token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results!.Single();
    }

    /// <summary>
    /// 只在数值推进用例中解析十进制，外部不透明版本另按字符串断言。
    /// </summary>
    private async Task<ulong> CounterAsync() => ulong.Parse((string)(await ReadAsync(Version)).Value!.Value.Value!, CultureInfo.InvariantCulture);

    /// <summary>
    /// 真实订阅同时监控版本值和标准模型事件，独立队列保留两个有效外部写入。
    /// </summary>
    private async Task<uint> MonitorAsync()
    {
        var subscription = (await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, _timeout.Token)).SubscriptionId;
        var response = await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            ItemsToCreate = new[]
            {
                new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = Version, AttributeId = UaAttributeIds.Value },
                    MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                    { ClientHandle = ValueHandle, SamplingInterval = 20, QueueSize = 8, DiscardOldest = true } },
                new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                    MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                    { ClientHandle = EventHandle, QueueSize = 8, DiscardOldest = true,
                        Filter = UaMessageEncoding.EncodeExtension(UaPublishStream.CreateModelChangeFilter(includeChanges: true)) } }
            }
        }, _timeout.Token);
        Assert.That(response.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        return subscription;
    }

    /// <summary>
    /// 确定性推进实例时钟后处理采样，不以日志或真实延时驱动并发。
    /// </summary>
    private void Tick()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _server.Subscriptions.ProcessDueWork();
    }

    /// <summary>
    /// 只在有真实初值或变化排队时发布，检查服务状态并保留原始通知用于重传比较。
    /// </summary>
    private async Task<PublishResponse> PublishAsync()
    {
        Tick();
        var response = await _client.PublishAsync(new PublishRequest(), _timeout.Token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        return response;
    }

    /// <summary>
    /// 从发布响应中解码指定类型的唯一通知。
    /// </summary>
    private static T Decode<T>(PublishResponse response) where T : class, IUaEncodable => response.NotificationMessage.NotificationData!
        .Select(item => UaMessageEncoding.DecodeExtension(item)).OfType<T>().Single();
}
