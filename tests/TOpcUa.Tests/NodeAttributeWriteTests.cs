using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 标量元数据通过真实TCP修改，核对拒绝原子性及其对数值、方法、模型准入和监控节拍的实际影响。
/// </summary>
public sealed class NodeAttributeWriteTests
{
    /// <summary>读写业务权限与元数据写权限属于不同角色，撤回后者不会让恢复验证失去连接。</summary>
    private static readonly UaNodeId Operator = new("node-operator", 1), Editor = new("node-editor", 1),
        Signal = new("attribute-signal", 1), Method = new("attribute-method", 1);
    /// <summary>测试节点显式开放八种标量属性及掩码自身，缺省节点仍不可修改元数据。</summary>
    private const AttributeWriteMask Writable = AttributeWriteMask.AccessLevel | AttributeWriteMask.UserAccessLevel
        | AttributeWriteMask.MinimumSamplingInterval | AttributeWriteMask.IsAbstract | AttributeWriteMask.Symmetric
        | AttributeWriteMask.InverseName | AttributeWriteMask.Executable | AttributeWriteMask.UserExecutable
        | AttributeWriteMask.WriteMask | AttributeWriteMask.UserWriteMask;
    /// <summary>访问位只包含标准定义的七位，保留位输入用补集构造而非散落协议数字。</summary>
    private const AccessLevelType StandardAccess = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite | AccessLevelType.HistoryRead
        | AccessLevelType.HistoryWrite | AccessLevelType.SemanticChange | AccessLevelType.StatusWrite | AccessLevelType.TimestampWrite;
    /// <summary>每个用例独占角色数组，服务端通过原子快照读取当前宿主授权。</summary>
    private UaNodeId[] _roles = null!;
    /// <summary>协议服务、调度器及节点都由当前夹具管理。</summary>
    private UaServer _server = null!;
    /// <summary>客户端所有请求使用同一真实激活的会话。</summary>
    private UaClient _client = null!;
    /// <summary>最小采样边界用可推进单调时钟验证，不依赖睡眠。</summary>
    private HandshakeClock _clock = null!;
    /// <summary>所有网络等待有本用例自己的取消预算。</summary>
    private CancellationTokenSource _timeout = null!;
    /// <summary>方法处理器的实际副作用次数用于排除仅修改读回属性的伪实现。</summary>
    private int _calls;

    /// <summary>各类节点使用相同权限模板，方法通过正式绑定入口安装。</summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _clock = new HandshakeClock();
        _calls = 0;
        _roles = new[] { Operator, Editor };
        _server = new UaServer(timeProvider: _clock)
        {
            Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) },
            SubscriptionOptions = new UaSubscriptionOptions { MaximumInterval = 100 }
        };
        _server.AddressSpace.AddNode(new UaNode(Signal, NodeClass.Variable, new UaQualifiedName(1, "Signal"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true, options: Options()));
        foreach (var nodeClass in new[] { NodeClass.ObjectType, NodeClass.VariableType, NodeClass.ReferenceType, NodeClass.DataType })
            _server.AddressSpace.AddNode(new UaNode(Id(nodeClass), nodeClass, new UaQualifiedName(1, nodeClass.ToString()), default,
                options: Options()));
        _server.AddressSpace.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, Id(NodeClass.ObjectType));
        _server.AddressSpace.AddReference(UaNodeIds.HasComponent, UaNodeIds.HasSubtype, Id(NodeClass.ReferenceType));
        _server.AddressSpace.AddMethod(UaNodeIds.Server, new UaNode(Method, NodeClass.Method, new UaQualifiedName(1, "Run"), default,
            method: new UaMethod(null, null, (_, _) =>
            {
                Interlocked.Increment(ref _calls);
                return ValueTask.FromResult(new CallMethodResult());
            }), options: Options()));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
    }

    /// <summary>先取消等待再按所有权逆序释放，不保留TimerX和网络连接。</summary>
    [TearDown]
    public async Task ReleaseState()
    {
        _timeout.Cancel();
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>每种标准类型和适用节点类别分别验证，显式名称避免框架把复杂测试数据写入报告身份。</summary>
    private static IEnumerable<TestCaseData> Attributes()
    {
        yield return Case("AccessLevel", Signal, UaAttributeIds.AccessLevel, AttributeWriteMask.AccessLevel,
            UaVariant.FromByte((byte)AccessLevelType.CurrentRead));
        yield return Case("UserAccessLevel", Signal, UaAttributeIds.UserAccessLevel, AttributeWriteMask.UserAccessLevel,
            UaVariant.FromByte((byte)AccessLevelType.CurrentRead));
        yield return Case("MinimumSamplingInterval", Signal, UaAttributeIds.MinimumSamplingInterval, AttributeWriteMask.MinimumSamplingInterval,
            UaVariant.FromDouble(25));
        foreach (var nodeClass in new[] { NodeClass.ObjectType, NodeClass.VariableType, NodeClass.ReferenceType, NodeClass.DataType })
            yield return Case("IsAbstract_" + nodeClass, Id(nodeClass), UaAttributeIds.IsAbstract, AttributeWriteMask.IsAbstract, UaVariant.FromBoolean(true));
        yield return Case("Symmetric", Id(NodeClass.ReferenceType), UaAttributeIds.Symmetric, AttributeWriteMask.Symmetric, UaVariant.FromBoolean(true));
        yield return Case("InverseName", Id(NodeClass.ReferenceType), UaAttributeIds.InverseName, AttributeWriteMask.InverseName,
            new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("OwnedBy", "en")));
        yield return Case("Executable", Method, UaAttributeIds.Executable, AttributeWriteMask.Executable, UaVariant.FromBoolean(false));
        yield return Case("UserExecutable", Method, UaAttributeIds.UserExecutable, AttributeWriteMask.UserExecutable, UaVariant.FromBoolean(false));
    }

    /// <summary>角色、两层掩码及错误类型分别拒绝且不改变原属性，逐次恢复后同一会话成功提交。</summary>
    [TestCaseSource(nameof(Attributes))]
    public async Task AttributeTransactionsRequirePermissionMasksAndExactTypes(UaNodeId node, uint attribute, AttributeWriteMask bit, UaVariant next)
    {
        var before = await Read(node, attribute);
        Assert.That(before.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Volatile.Write(ref _roles, new[] { Operator });
        Assert.That(await Write(node, attribute, next), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(await Read(node, attribute), Is.EqualTo(before));
        Volatile.Write(ref _roles, new[] { Operator, Editor });
        Assert.That(await Write(node, UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)(Writable & ~bit))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, attribute, next), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(await Read(node, attribute), Is.EqualTo(before));
        Assert.That(await Write(node, UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)(Writable & ~bit))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, attribute, next), Is.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That(await Read(node, attribute), Is.EqualTo(before));
        Assert.That(await Write(node, UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, attribute, UaVariant.FromInt32(7)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await Write(node, attribute, new UaVariant(next.Type, next.Type switch
        {
            UaBuiltInType.Byte => new byte[] { 1 },
            UaBuiltInType.Double => new double[] { 1 },
            UaBuiltInType.Boolean => new[] { true },
            _ => new[] { new UaLocalizedText("Array") }
        }, true)),
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await Read(node, attribute), Is.EqualTo(before));
        Assert.That(await Write(node, attribute, next), Is.EqualTo(UaStatusCodes.Good));
        var read = await Read(node, attribute);
        Assert.That(read.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Value, Is.EqualTo(next));
    }

    /// <summary>非适用属性不能通过宽掩码变成当前节点的隐藏配置，后继正常数值操作仍可用。</summary>
    [TestCase(UaAttributeIds.IsAbstract)]
    [TestCase(UaAttributeIds.Symmetric)]
    [TestCase(UaAttributeIds.InverseName)]
    [TestCase(UaAttributeIds.Executable)]
    [TestCase(UaAttributeIds.UserExecutable)]
    public async Task InapplicableAttributesCannotBeCreatedByWriting(uint attribute)
    {
        Assert.That(await Write(Signal, attribute, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That((await Read(Signal, attribute)).StatusCode, Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(43)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(Signal, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(43));
    }

    /// <summary>访问位控制真正数值提交，用户能力不能超过总体能力，恢复后不能丢失既有值。</summary>
    [TestCase(UaAttributeIds.AccessLevel, UaStatusCodes.BadNotWritable)]
    [TestCase(UaAttributeIds.UserAccessLevel, UaStatusCodes.BadUserAccessDenied)]
    public async Task AccessChangesProtectValueWritesAndRecover(uint attribute, uint denied)
    {
        Assert.That(await Write(Signal, attribute, UaVariant.FromByte((byte)AccessLevelType.CurrentRead)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(99)), Is.EqualTo(denied));
        Assert.That((await Read(Signal, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That((await Read(Signal, UaAttributeIds.UserAccessLevel)).Value!.Value.GetByte(), Is.EqualTo((byte)AccessLevelType.CurrentRead));
        Assert.That(_server.AddressSpace.TryGetNode(Signal, out var node), Is.True);
        Assert.That(node!.Writable, Is.EqualTo(attribute == UaAttributeIds.UserAccessLevel));
        Assert.That((await Read(Signal, UaAttributeIds.AccessLevelEx)).Value!.Value.GetUInt32(),
            Is.EqualTo((uint)(attribute == UaAttributeIds.AccessLevel ? AccessLevelType.CurrentRead : AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite)));
        Assert.That(await Write(Signal, attribute, UaVariant.FromByte((byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(99)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(Signal, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(99));
    }

    /// <summary>只写访问合同不能借由本地默认读取位泄漏数据，恢复访问后已存储的业务值仍存在。</summary>
    [TestCase(UaAttributeIds.AccessLevel, UaStatusCodes.BadNotReadable)]
    [TestCase(UaAttributeIds.UserAccessLevel, UaStatusCodes.BadUserAccessDenied)]
    public async Task AccessChangesAlsoProtectValueReads(uint attribute, uint denied)
    {
        Assert.That(await Write(Signal, attribute, UaVariant.FromByte((byte)AccessLevelType.CurrentWrite)), Is.EqualTo(UaStatusCodes.Good));
        var read = await Read(Signal, UaAttributeIds.Value);
        Assert.That(read.StatusCode, Is.EqualTo(denied));
        Assert.That(read.Value, Is.Null);
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(88)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, attribute, UaVariant.FromByte((byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(Signal, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(88));
    }

    /// <summary>保留访问位被整项拒绝，不能覆盖原有读写能力。</summary>
    [TestCase(UaAttributeIds.AccessLevel)]
    [TestCase(UaAttributeIds.UserAccessLevel)]
    public async Task ReservedAccessBitsLeaveTheOriginalCapabilityIntact(uint attribute)
    {
        var before = await Read(Signal, attribute);
        Assert.That(await Write(Signal, attribute, UaVariant.FromByte(unchecked((byte)~StandardAccess))), Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(await Read(Signal, attribute), Is.EqualTo(before));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(43)), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>品质和来源时标的写权限也来自当前访问位，不能只保护数值或只改变公开属性。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AccessChangesControlQualityAndSourceTimestampWrites(bool timestamp)
    {
        var request = new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = Signal, AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(UaVariant.FromInt32(71), timestamp ? UaStatusCodes.Good : UaStatusCodes.Uncertain,
                SourceTimestamp: timestamp ? _clock.GetUtcNow().UtcDateTime : null) } }
        };
        Assert.That((await _client.WriteAsync(request, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadWriteNotSupported }));
        Assert.That((await Read(Signal, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
        var access = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite | (timestamp ? AccessLevelType.TimestampWrite : AccessLevelType.StatusWrite);
        Assert.That(await Write(Signal, UaAttributeIds.AccessLevel, UaVariant.FromByte((byte)access)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, UaAttributeIds.UserAccessLevel, UaVariant.FromByte((byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await _client.WriteAsync(request, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        Assert.That((await Read(Signal, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(await Write(Signal, UaAttributeIds.UserAccessLevel, UaVariant.FromByte((byte)access)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await _client.WriteAsync(request, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var actual = (await _client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.Value } }
        }, _timeout.Token)).Results!.Single();
        Assert.That(actual.StatusCode, Is.EqualTo(request.NodesToWrite[0].Value.StatusCode));
        Assert.That(actual.Value!.Value.GetInt32(), Is.EqualTo(71));
        if (timestamp) Assert.That(actual.SourceTimestamp, Is.EqualTo(request.NodesToWrite[0].Value.SourceTimestamp));
    }

    /// <summary>撤权清除排队正文并拒绝旧重传；恢复前写入独立值以区分新初值和旧积压，后继更新须在有界周期内准确到达。</summary>
    [TestCase(UaAttributeIds.AccessLevel, UaStatusCodes.BadNotReadable)]
    [TestCase(UaAttributeIds.UserAccessLevel, UaStatusCodes.BadUserAccessDenied)]
    public async Task StaticReadRevocationRetiresQueuedValuesAndReplay(uint attribute, uint denied)
    {
        var subscription = await Subscribe();
        Assert.That((await Monitor(subscription)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var sent = await PublishAfter(10);
        Assert.That(Change(sent)!.Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(77)), Is.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromMilliseconds(10));
        _server.Subscriptions.ProcessDueWork();
        Assert.That(await Write(Signal, attribute, UaVariant.FromByte((byte)AccessLevelType.CurrentWrite)), Is.EqualTo(UaStatusCodes.Good));
        var rejected = Change(await PublishAfter(10))!.Value;
        Assert.That(rejected.StatusCode, Is.EqualTo(denied));
        Assert.That(rejected.Value, Is.Null);
        var replay = new RepublishRequest { SubscriptionId = subscription, RetransmitSequenceNumber = sent.NotificationMessage.SequenceNumber };
        var error = await Assert.ThrowsAsync<UaException>(async () => await _client.RepublishAsync(replay, _timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(denied));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(88)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, attribute, UaVariant.FromByte((byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite))), Is.EqualTo(UaStatusCodes.Good));
        error = await Assert.ThrowsAsync<UaException>(async () => await _client.RepublishAsync(replay, _timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
        _server.Subscriptions.ProcessDueWork();
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(99)), Is.EqualTo(UaStatusCodes.Good));
        var restored = new List<int>();
        for (var cycle = 0; cycle < 3 && (restored.Count == 0 || restored[^1] != 99); cycle++)
        {
            var published = await PublishAfter(10);
            var encoded = published.NotificationMessage.NotificationData;
            Assert.That(encoded, Has.Length.EqualTo(1));
            var notification = UaMessageEncoding.DecodeExtension(encoded![0]);
            Assert.That(notification, Is.TypeOf<DataChangeNotification>());
            foreach (var item in ((DataChangeNotification)notification!).MonitoredItems!)
            {
                Assert.That(item.ClientHandle, Is.EqualTo(1));
                Assert.That(item.Value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
                var value = item.Value.Value!.Value.GetInt32();
                Assert.That(value, Is.EqualTo(88).Or.EqualTo(99));
                restored.Add(value);
            }
        }
        Assert.That(restored, Is.Not.Empty);
        Assert.That(restored[^1], Is.EqualTo(99));
    }

    /// <summary>已发布消息即使没有待发队列也必须复查静态访问位，不能仅靠下一次采样阻止泄漏。</summary>
    [Test]
    public async Task StaticReadRevocationRejectsReplayBeforeAnotherSample()
    {
        var subscription = await Subscribe();
        Assert.That((await Monitor(subscription)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var sent = await PublishAfter(10);
        Assert.That(Change(sent)!.Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(await Write(Signal, UaAttributeIds.UserAccessLevel, UaVariant.FromByte((byte)AccessLevelType.CurrentWrite)), Is.EqualTo(UaStatusCodes.Good));
        var error = await Assert.ThrowsAsync<UaException>(async () => await _client.RepublishAsync(new RepublishRequest
        { SubscriptionId = subscription, RetransmitSequenceNumber = sent.NotificationMessage.SequenceNumber }, _timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>抽象引用类型不能用于新增引用，恢复后相同线上请求才能真正改变双向模型。</summary>
    [Test]
    public async Task AbstractReferenceChangesControlReferenceAdmission()
    {
        var type = Id(NodeClass.ReferenceType);
        var request = new AddReferencesRequest
        {
            ReferencesToAdd = new[] { new AddReferencesItem
            { SourceNodeId = UaNodeIds.Server, ReferenceTypeId = type, IsForward = true, TargetNodeId = new UaExpandedNodeId(Signal), TargetNodeClass = NodeClass.Variable } }
        };
        Assert.That(await Write(type, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await _client.AddReferencesAsync(request, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadReferenceTypeIdInvalid }));
        Assert.That(await Write(type, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(false)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await _client.AddReferencesAsync(request, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var browse = await _client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription
            { NodeId = Signal, BrowseDirection = BrowseDirection.Inverse, ReferenceTypeId = type } }
        }, _timeout.Token);
        Assert.That(browse.Results!.Single().References!.Single().NodeId.NodeId, Is.EqualTo(UaNodeIds.Server));
    }

    /// <summary>两个执行属性分别关闭真实方法，失败不得触发业务，重新开放后副作用恰好发生一次。</summary>
    [TestCase(UaAttributeIds.Executable, UaStatusCodes.BadNotExecutable)]
    [TestCase(UaAttributeIds.UserExecutable, UaStatusCodes.BadUserAccessDenied)]
    public async Task ExecutionAttributesControlTheBoundHandler(uint attribute, uint denied)
    {
        Assert.That(await Call(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_calls, Is.EqualTo(1));
        Assert.That(await Write(Method, attribute, UaVariant.FromBoolean(false)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(Method, UaAttributeIds.UserExecutable)).Value!.Value.GetBoolean(), Is.False);
        Assert.That(await Call(), Is.EqualTo(denied));
        Assert.That(_calls, Is.EqualTo(1));
        Assert.That(await Write(Method, attribute, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Call(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_calls, Is.EqualTo(2));
    }

    /// <summary>抽象对象类型不能实例化，恢复为具体类型后同一个新增请求才提交节点。</summary>
    [Test]
    public async Task AbstractTypeChangesControlActualInstanceCreation()
    {
        var type = Id(NodeClass.ObjectType);
        var instance = new UaNodeId("new-instance", 1);
        var request = new AddNodesRequest
        {
            NodesToAdd = new[] { new AddNodesItem
        {
            ParentNodeId = new UaExpandedNodeId(UaNodeIds.ObjectsFolder), ReferenceTypeId = UaNodeIds.Organizes,
            RequestedNewNodeId = new UaExpandedNodeId(instance), BrowseName = new UaQualifiedName(1, "Instance"), NodeClass = NodeClass.Object,
            NodeAttributes = UaMessageEncoding.EncodeExtension(new ObjectAttributes()), TypeDefinition = new UaExpandedNodeId(type)
        } }
        };
        Assert.That(await Write(type, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await _client.AddNodesAsync(request, _timeout.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(_server.AddressSpace.TryGetNode(instance, out _), Is.False);
        Assert.That(await Write(type, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(false)), Is.EqualTo(UaStatusCodes.Good));
        var created = (await _client.AddNodesAsync(request, _timeout.Token)).Results!.Single();
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.AddedNodeId, Is.EqualTo(instance));
        Assert.That(_server.AddressSpace.TryGetNode(instance, out var node), Is.True);
        Assert.That(node!.TypeDefinition, Is.EqualTo(type));
    }

    /// <summary>非有限值和标准未知值以外的负数都不能污染采样能力，拒绝后仍能建立合法监控。</summary>
    [TestCase(double.NaN, TestName = "NodeMinimumSampling_RejectNaN")]
    [TestCase(double.PositiveInfinity, TestName = "NodeMinimumSampling_RejectPositiveInfinity")]
    [TestCase(double.NegativeInfinity, TestName = "NodeMinimumSampling_RejectNegativeInfinity")]
    [TestCase(-0.01, TestName = "NodeMinimumSampling_RejectNegativeFraction")]
    [TestCase(-1.01, TestName = "NodeMinimumSampling_RejectBelowUnknown")]
    public async Task InvalidSamplingCapabilitiesAreRejectedAtomically(double invalid)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UaNode(new UaNodeId("invalid-minimum", 1), NodeClass.Variable, default, default,
            options: new UaNodeOptions { MinimumSamplingInterval = invalid }));
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(25)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(invalid)), Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That((await Read(Signal, UaAttributeIds.MinimumSamplingInterval)).Value!.Value.GetDouble(), Is.EqualTo(25));
        var created = await Monitor(await Subscribe());
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.RevisedSamplingInterval, Is.EqualTo(30));
    }

    /// <summary>未知和连续能力不施加额外下界，创建和修改都沿用服务器调度粒度。</summary>
    [TestCase(-1)]
    [TestCase(0)]
    public async Task UnknownAndContinuousCapabilitiesKeepServerRevision(double minimum)
    {
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(minimum)), Is.EqualTo(UaStatusCodes.Good));
        var subscription = await Subscribe();
        var created = await Monitor(subscription);
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.RevisedSamplingInterval, Is.EqualTo(10));
        var modified = await Modify(subscription, created.MonitoredItemId, 11, 7);
        Assert.That(modified.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(modified.RevisedSamplingInterval, Is.EqualTo(20));
    }

    /// <summary>声明下界同时约束修订结果及真实采样，运行时提高能力下界也不能继续提前读取。</summary>
    [Test]
    public async Task SamplingCapabilitiesReviseCreationModificationAndActualNotifications()
    {
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(25)), Is.EqualTo(UaStatusCodes.Good));
        var subscription = await Subscribe();
        var created = await Monitor(subscription);
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.RevisedSamplingInterval, Is.EqualTo(30));
        Assert.That(Change(await PublishAfter(10))!.Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(43)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Change(await PublishAfter(10)), Is.Null);
        var next = Change(await PublishAfter(10))!;
        Assert.That(next.Value.Value!.Value.GetInt32(), Is.EqualTo(43));
        Assert.That(next.Value.ServerTimestamp, Is.EqualTo(_clock.GetUtcNow().UtcDateTime));
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(60)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(44)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Change(await PublishAfter(30)), Is.Null);
        Assert.That(Change(await PublishAfter(30))!.Value.Value!.Value.GetInt32(), Is.EqualTo(44));
        var modified = await Modify(subscription, created.MonitoredItemId, 10, 7);
        Assert.That(modified.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(modified.RevisedSamplingInterval, Is.EqualTo(60));
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(0)), Is.EqualTo(UaStatusCodes.Good));
        modified = await Modify(subscription, created.MonitoredItemId, 10, 9);
        Assert.That(modified.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(modified.RevisedSamplingInterval, Is.EqualTo(10));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(45)), Is.EqualTo(UaStatusCodes.Good));
        next = Change(await PublishAfter(10))!;
        Assert.That(next.ClientHandle, Is.EqualTo(9));
        Assert.That(next.Value.Value!.Value.GetInt32(), Is.EqualTo(45));
    }

    /// <summary>超过服务器上限的能力只拒绝Value监控，失败修改不能提交新句柄或丢掉原监控项。</summary>
    [Test]
    public async Task UnsupportedSamplingLimitsRejectWithoutChangingTheExistingItem()
    {
        var subscription = await Subscribe();
        var created = await Monitor(subscription);
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Change(await PublishAfter(10))!.ClientHandle, Is.EqualTo(1));
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(101)), Is.EqualTo(UaStatusCodes.Good));
        var rejected = await Monitor(subscription);
        Assert.That(rejected.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(rejected.MonitoredItemId, Is.Zero);
        Assert.That((await Modify(subscription, created.MonitoredItemId, 10, 99)).StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        var metadata = await Monitor(subscription, UaAttributeIds.MinimumSamplingInterval);
        Assert.That(metadata.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(metadata.RevisedSamplingInterval, Is.EqualTo(10));
        Assert.That((await _client.DeleteMonitoredItemsAsync(new DeleteMonitoredItemsRequest
        { SubscriptionId = subscription, MonitoredItemIds = new[] { metadata.MonitoredItemId } }, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(0)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(51)), Is.EqualTo(UaStatusCodes.Good));
        var change = Change(await PublishAfter(10))!;
        Assert.That(change.ClientHandle, Is.EqualTo(1));
        Assert.That(change.Value.Value!.Value.GetInt32(), Is.EqualTo(51));
    }

    /// <summary>节点下界恰好等于服务器上界时合法，不能把相等边界误判为不支持。</summary>
    [Test]
    public async Task SamplingCapabilityAtTheServerLimitRemainsUsable()
    {
        Assert.That(await Write(Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(100)), Is.EqualTo(UaStatusCodes.Good));
        var created = await Monitor(await Subscribe());
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(created.RevisedSamplingInterval, Is.EqualTo(100));
        Assert.That(Change(await PublishAfter(10))!.Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(await Write(Signal, UaAttributeIds.Value, UaVariant.FromInt32(52)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Change(await PublishAfter(80)), Is.Null);
        Assert.That(Change(await PublishAfter(10))!.Value.Value!.Value.GetInt32(), Is.EqualTo(52));
    }

    /// <summary>生成稳定用例身份时只使用人工标签，真实输入作为参数保留。</summary>
    private static TestCaseData Case(string name, UaNodeId node, uint attribute, AttributeWriteMask mask, UaVariant value)
        => new TestCaseData(node, attribute, mask, value).SetName("NodeAttributeTransaction_" + name);

    /// <summary>各类别使用应用字符串身份，与标准协议数值常量区分。</summary>
    private static UaNodeId Id(NodeClass nodeClass) => new("attribute-" + nodeClass, 1);

    /// <summary>角色模板将数值业务和元数据编辑分开，所有数组只在节点安装时复制。</summary>
    private static UaNodeOptions Options() => new()
    {
        WriteMask = (uint)Writable,
        UserWriteMask = (uint)Writable,
        RolePermissions = new[]
        {
            new RolePermissionType { RoleId = Operator, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Write | PermissionType.Call },
            new RolePermissionType { RoleId = Editor, Permissions = PermissionType.WriteAttribute }
        }
    };

    /// <summary>写请求不附加质量和时标，使逐项状态准确指向被测合同。</summary>
    private async Task<uint> Write(UaNodeId node, uint attribute, UaVariant value)
        => (await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            { new WriteValue { NodeId = node, AttributeId = attribute, Value = new UaDataValue(value) } }
        }, _timeout.Token)).Results!.Single();

    /// <summary>不请求响应时标，避免属性原子性断言被服务器读取时刻影响。</summary>
    private async Task<UaDataValue> Read(UaNodeId node, uint attribute)
        => (await _client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            { new ReadValueId { NodeId = node, AttributeId = attribute } }
        }, _timeout.Token)).Results!.Single();

    /// <summary>真实Call请求核对绑定业务处理器的执行状态。</summary>
    private async Task<uint> Call() => (await _client.CallAsync(new CallRequest
    {
        MethodsToCall = new[]
        { new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = Method } }
    }, _timeout.Token)).Results!.Single().StatusCode;

    /// <summary>单周期保活允许用空通知证明采样尚未到期，生命周期仍留出足够预算。</summary>
    private async Task<uint> Subscribe() => (await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
    { RequestedPublishingInterval = 10, RequestedMaxKeepAliveCount = 1, RequestedLifetimeCount = 300, PublishingEnabled = true }, _timeout.Token)).SubscriptionId;

    /// <summary>每次创建返回服务器分配的真实身份，事件和非Value属性不受变量采样能力约束。</summary>
    private async Task<MonitoredItemCreateResult> Monitor(uint subscription, uint attribute = UaAttributeIds.Value)
        => (await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            { ItemToMonitor = new ReadValueId { NodeId = Signal, AttributeId = attribute }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 1, SamplingInterval = 10, QueueSize = 4, DiscardOldest = true } } }
        }, _timeout.Token)).Results!.Single();

    /// <summary>修改请求改变句柄以检出失败时部分提交，成功时同时核对修订周期。</summary>
    private async Task<MonitoredItemModifyResult> Modify(uint subscription, uint item, double interval, uint handle)
        => (await _client.ModifyMonitoredItemsAsync(new ModifyMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToModify = new[] { new MonitoredItemModifyRequest
            { MonitoredItemId = item, RequestedParameters = new MonitoringParameters
                { ClientHandle = handle, SamplingInterval = interval, QueueSize = 4, DiscardOldest = true } } }
        }, _timeout.Token)).Results!.Single();

    /// <summary>同连接读取先确认Publish已入服务处理，再推进唯一生产调度入口。</summary>
    private async Task<PublishResponse> PublishAfter(int milliseconds)
    {
        var pending = _client.PublishAsync(new PublishRequest(), _timeout.Token).AsTask();
        Assert.That((await Read(Signal, UaAttributeIds.NodeId)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        _server.Subscriptions.ProcessDueWork();
        return await pending;
    }

    /// <summary>空保活和唯一DataChange正文严格区分，错误通知类型不能当成成功采样。</summary>
    private static MonitoredItemNotification? Change(PublishResponse response)
    {
        var encoded = response.NotificationMessage.NotificationData;
        if (encoded == null || encoded.Length == 0) return null;
        Assert.That(encoded, Has.Length.EqualTo(1));
        var data = UaMessageEncoding.DecodeExtension(encoded[0]);
        Assert.That(data, Is.TypeOf<DataChangeNotification>());
        return ((DataChangeNotification)data!).MonitoredItems!.Single();
    }
}
