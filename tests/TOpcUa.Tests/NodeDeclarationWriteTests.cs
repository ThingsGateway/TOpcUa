using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TCP验证声明写入的父子约束、当前值、类型默认值及运行时复杂类型发现。</summary>
public sealed class NodeDeclarationWriteTests
{
    /// <summary>测试模型、编码和角色均采用应用字符串身份。</summary>
    private static readonly UaNodeId Scalar = new("declaration-scalar", 1), Vector = new("declaration-vector", 1),
        VariableType = new("declaration-variable-type", 1), ChildType = new("declaration-child-type", 1),
        Structure = new("declaration-structure", 1), Encoding = new("declaration-binary", 1),
        Enumeration = new("declaration-enum", 1), Reader = new("declaration-reader", 1), Editor = new("declaration-editor", 1);
    /// <summary>普通数据写与声明编辑分别授权，类型Value由专属掩码保护。</summary>
    private const AttributeWriteMask Writable = AttributeWriteMask.DataType | AttributeWriteMask.ValueRank | AttributeWriteMask.ArrayDimensions
        | AttributeWriteMask.DataTypeDefinition | AttributeWriteMask.IsAbstract | AttributeWriteMask.ValueForVariableType
        | AttributeWriteMask.WriteMask | AttributeWriteMask.UserWriteMask;
    /// <summary>每项测试使用当前宿主独占的原子角色数组。</summary>
    private UaNodeId[] _roles = null!;
    /// <summary>模型和TCP服务仅属于当前用例。</summary>
    private UaServer _server = null!;
    /// <summary>全部线上声明请求复用真实会话。</summary>
    private UaClient _client = null!;
    /// <summary>真实网络等待有界，测试失败仍能清理资源。</summary>
    private CancellationTokenSource _timeout = null!;
    /// <summary>模型事件交付使用实例时钟，不依赖真实等待触发订阅。</summary>
    private HandshakeClock _clock = null!;

    /// <summary>父类型为Number/Any，保留Double子类型用于检出收窄父类型时遗漏已有消费者。</summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _roles = new[] { Reader, Editor };
        _clock = new HandshakeClock();
        _server = new UaServer(timeProvider: _clock) { Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) } };
        _server.AddressSpace.AddNode(new UaNode(Scalar, NodeClass.Variable, new UaQualifiedName(1, "Scalar"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true, valueRank: UaValueRanks.Any, options: Options()));
        _server.AddressSpace.AddNode(new UaNode(Vector, NodeClass.Variable, new UaQualifiedName(1, "Vector"), default,
            UaNodeIds.Int32, new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true)), writable: true,
            valueRank: UaValueRanks.OneDimension, options: Options() with { ArrayDimensions = new uint[] { 0 } }));
        _server.AddressSpace.AddNode(new UaNode(VariableType, NodeClass.VariableType, new UaQualifiedName(1, "NumberType"), default,
            UaNodeIds.Number, new UaDataValue(UaVariant.FromInt32(7)), valueRank: UaValueRanks.Any, options: Options()));
        _server.AddressSpace.AddNode(new UaNode(ChildType, NodeClass.VariableType, new UaQualifiedName(1, "DoubleType"), default,
            UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(1.5)), options: Options()));
        _server.AddressSpace.AddReference(UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype, VariableType);
        _server.AddressSpace.AddReference(VariableType, UaNodeIds.HasSubtype, ChildType);
        _server.AddressSpace.AddNode(new UaNode(Structure, NodeClass.DataType, new UaQualifiedName(1, "Packet"), default,
            dataTypeDefinition: Definition(), options: Options()));
        _server.AddressSpace.AddNode(new UaNode(Encoding, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), default));
        _server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, Structure);
        _server.AddressSpace.AddReference(Structure, UaNodeIds.HasEncoding, Encoding);
        _server.AddressSpace.AddNode(new UaNode(Enumeration, NodeClass.DataType, new UaQualifiedName(1, "State"), default,
            dataTypeDefinition: EnumDefinition(), options: Options()));
        _server.AddressSpace.AddReference(UaNodeIds.Enumeration, UaNodeIds.HasSubtype, Enumeration);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
    }

    /// <summary>取消当前用例的请求，再按所有权逆序释放真实连接和服务。</summary>
    [TearDown]
    public async Task ReleaseState()
    {
        _timeout.Cancel();
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>每种声明属性有正确节点类别及标准线类型，参数标签保持报告安全。</summary>
    private static IEnumerable<TestCaseData> Attributes()
    {
        yield return new TestCaseData(Scalar, UaAttributeIds.DataType, AttributeWriteMask.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Number))
            .SetName("DeclarationTransaction_DataType");
        yield return new TestCaseData(Scalar, UaAttributeIds.ValueRank, AttributeWriteMask.ValueRank, UaVariant.FromInt32(UaValueRanks.Scalar))
            .SetName("DeclarationTransaction_ValueRank");
        yield return new TestCaseData(Vector, UaAttributeIds.ArrayDimensions, AttributeWriteMask.ArrayDimensions, new UaVariant(UaBuiltInType.UInt32, new uint[] { 2 }, true))
            .SetName("DeclarationTransaction_ArrayDimensions");
        yield return new TestCaseData(Structure, UaAttributeIds.DataTypeDefinition, AttributeWriteMask.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Definition("Renamed"))))
            .SetName("DeclarationTransaction_DataTypeDefinition");
    }

    /// <summary>声明逐项要求动态角色和两层掩码，错误类型不提交，恢复后准确读回完整标准正文。</summary>
    [TestCaseSource(nameof(Attributes))]
    public async Task DeclarationTransactionsRequirePermissionMasksAndExactTypes(UaNodeId node, uint attribute, AttributeWriteMask bit, UaVariant next)
    {
        var before = await Read(node, attribute);
        Assert.That(before.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Volatile.Write(ref _roles, new[] { Reader });
        Assert.That(await Write(node, attribute, next), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        AssertValueEqual((await Read(node, attribute)).Value!.Value, before.Value!.Value);
        Volatile.Write(ref _roles, new[] { Reader, Editor });
        Assert.That(await Write(node, UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)(Writable & ~bit))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, attribute, next), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(await Write(node, UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)(Writable & ~bit))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, attribute, next), Is.EqualTo(UaStatusCodes.BadNotWritable));
        AssertValueEqual((await Read(node, attribute)).Value!.Value, before.Value.Value);
        Assert.That(await Write(node, UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, attribute, new UaVariant(UaBuiltInType.String, "wrong")), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        AssertValueEqual((await Read(node, attribute)).Value!.Value, before.Value.Value);
        Assert.That(await Write(node, attribute, next), Is.EqualTo(UaStatusCodes.Good));
        AssertValueEqual((await Read(node, attribute)).Value!.Value, next);
    }

    /// <summary>数据类型改写必须容纳当前值，改变后实际数值写采用新类型，失败不能修改声明或值。</summary>
    [Test]
    public async Task DataTypeChangesValidateExistingValuesAndFutureWrites()
    {
        Assert.That(await Write(Scalar, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Boolean)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(Scalar, UaAttributeIds.DataType)).Value!.Value.Value, Is.EqualTo(UaNodeIds.Int32));
        Assert.That((await Read(Scalar, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(await Write(Scalar, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Number)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Scalar, UaAttributeIds.Value, UaVariant.FromDouble(3.25)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Scalar, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Double)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Scalar, UaAttributeIds.Value, UaVariant.FromInt32(8)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(Scalar, UaAttributeIds.Value)).Value!.Value.GetDouble(), Is.EqualTo(3.25));
        Assert.That(await Write(Scalar, UaAttributeIds.Value, UaVariant.FromDouble(4.5)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(Scalar, UaAttributeIds.Value)).Value!.Value.GetDouble(), Is.EqualTo(4.5));
    }

    /// <summary>秩变更对现存和后继值同时生效，Any允许按合法顺序从标量切换到数组。</summary>
    [Test]
    public async Task ValueRankChangesPreserveShapeAndAllowAnExplicitTransition()
    {
        Assert.That(await Write(Scalar, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.OneDimension)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(Scalar, UaAttributeIds.ValueRank)).Value!.Value.GetInt32(), Is.EqualTo(UaValueRanks.Any));
        Assert.That(await Write(Scalar, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.Scalar)), Is.EqualTo(UaStatusCodes.Good));
        var vector = new UaVariant(UaBuiltInType.Int32, new[] { 4, 5 }, true);
        Assert.That(await Write(Scalar, UaAttributeIds.Value, vector), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(Scalar, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(await Write(Scalar, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.Any)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Scalar, UaAttributeIds.Value, vector), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Scalar, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.OneDimension)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Scalar, UaAttributeIds.Value, UaVariant.FromInt32(9)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        AssertValueEqual((await Read(Scalar, UaAttributeIds.Value)).Value!.Value, vector);
    }

    /// <summary>每维上限不能截断当前数组，空声明可解除限制，失败写和后继合法值都保留完整形状。</summary>
    [Test]
    public async Task DimensionChangesValidateCurrentAndFutureArrayLengths()
    {
        Assert.That(await Write(Vector, UaAttributeIds.ArrayDimensions, Dimensions(1)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(Vector, UaAttributeIds.ArrayDimensions)).Value!.Value.Value, Is.EqualTo(new uint[] { 0 }));
        Assert.That(await Write(Vector, UaAttributeIds.ArrayDimensions, Dimensions(2)), Is.EqualTo(UaStatusCodes.Good));
        var larger = new UaVariant(UaBuiltInType.Int32, new[] { 3, 4, 5 }, true);
        Assert.That(await Write(Vector, UaAttributeIds.Value, larger), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(Vector, UaAttributeIds.Value)).Value!.Value.Value, Is.EqualTo(new[] { 1, 2 }));
        Assert.That(await Write(Vector, UaAttributeIds.ArrayDimensions, new UaVariant(UaBuiltInType.UInt32, null, true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Vector, UaAttributeIds.Value, larger), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Vector, UaAttributeIds.ArrayDimensions, Dimensions(2)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(Vector, UaAttributeIds.ArrayDimensions)).Value!.Value.Value, Is.Empty);
        AssertValueEqual((await Read(Vector, UaAttributeIds.Value)).Value!.Value, larger);
        Assert.That(await Write(Vector, UaAttributeIds.ArrayDimensions, Dimensions(3)), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>未知类型、错误节点类别、非法秩和维度形状都逐项拒绝，不能把下一次Value写变成服务异常。</summary>
    [TestCase("unknown-type", UaStatusCodes.BadTypeMismatch)]
    [TestCase("wrong-class", UaStatusCodes.BadTypeMismatch)]
    [TestCase("rank-below", UaStatusCodes.BadOutOfRange)]
    [TestCase("rank-above", UaStatusCodes.BadOutOfRange)]
    [TestCase("dimension-rank", UaStatusCodes.BadTypeMismatch)]
    [TestCase("dimension-scalar", UaStatusCodes.BadTypeMismatch)]
    public async Task InvalidDeclarationsPreserveAUsableVariable(string partition, uint expected)
    {
        var attribute = partition is "unknown-type" or "wrong-class" ? UaAttributeIds.DataType
            : partition.StartsWith("rank-", StringComparison.Ordinal) ? UaAttributeIds.ValueRank : UaAttributeIds.ArrayDimensions;
        var next = partition switch
        {
            "unknown-type" => new UaVariant(UaBuiltInType.NodeId, new UaNodeId("missing-type", 1)),
            "wrong-class" => new UaVariant(UaBuiltInType.NodeId, Encoding),
            "rank-below" => UaVariant.FromInt32(UaValueRanks.ScalarOrOneDimension - 1),
            "rank-above" => UaVariant.FromInt32(UaEncodingLimits.Default.MaxDepth + 1),
            "dimension-rank" => Dimensions(2, 2),
            _ => UaVariant.FromUInt32(2)
        };
        var before = await Read(Vector, attribute);
        Assert.That(await Write(Vector, attribute, next), Is.EqualTo(expected));
        AssertValueEqual((await Read(Vector, attribute)).Value!.Value, before.Value!.Value);
        var legal = new UaVariant(UaBuiltInType.Int32, new[] { 7, 8 }, true);
        Assert.That(await Write(Vector, UaAttributeIds.Value, legal), Is.EqualTo(UaStatusCodes.Good));
        AssertValueEqual((await Read(Vector, UaAttributeIds.Value)).Value!.Value, legal);
    }

    /// <summary>父类型收窄不能使已存在子类型无效，移除冲突消费者后同一声明请求才成功。</summary>
    [Test]
    public async Task TypeDeclarationChangesRespectExistingDescendants()
    {
        Assert.That(await Write(VariableType, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Integer)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(VariableType, UaAttributeIds.DataType)).Value!.Value.Value, Is.EqualTo(UaNodeIds.Number));
        Assert.That(await Write(ChildType, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseDataType)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(ChildType, UaAttributeIds.DataType)).Value!.Value.Value, Is.EqualTo(UaNodeIds.Double));
        Assert.That((await _client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[]
            { new DeleteNodesItem { NodeId = ChildType, DeleteTargetReferences = true } }
        }, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(await Write(VariableType, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Integer)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(VariableType, UaAttributeIds.Value, UaVariant.FromDouble(1.25)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await Write(VariableType, UaAttributeIds.Value, UaVariant.FromInt32(12)), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>VariableType的Value要求属性写权限及专属两层掩码，成功后新增实例继承新默认值。</summary>
    [Test]
    public async Task VariableTypeValueUsesAttributePermissionAndItsDedicatedMask()
    {
        Volatile.Write(ref _roles, new[] { Reader });
        Assert.That(await Write(VariableType, UaAttributeIds.Value, UaVariant.FromInt32(77)), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Volatile.Write(ref _roles, new[] { Reader, Editor });
        Assert.That(await Write(VariableType, UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)(Writable & ~AttributeWriteMask.ValueForVariableType))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(VariableType, UaAttributeIds.Value, UaVariant.FromInt32(77)), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(await Write(VariableType, UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(VariableType, UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)(Writable & ~AttributeWriteMask.ValueForVariableType))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(VariableType, UaAttributeIds.Value, UaVariant.FromInt32(77)), Is.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That((await Read(VariableType, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(7));
        Assert.That(await Write(VariableType, UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(VariableType, UaAttributeIds.Value, UaVariant.FromInt32(77)), Is.EqualTo(UaStatusCodes.Good));
        var id = new UaNodeId("inherited-default", 1);
        var created = await _client.AddNodesAsync(new AddNodesRequest
        {
            NodesToAdd = new[] { new AddNodesItem
            { ParentNodeId = new UaExpandedNodeId(UaNodeIds.ObjectsFolder), ReferenceTypeId = UaNodeIds.Organizes,
                RequestedNewNodeId = new UaExpandedNodeId(id), BrowseName = new UaQualifiedName(1, "Inherited"), NodeClass = NodeClass.Variable,
                TypeDefinition = new UaExpandedNodeId(VariableType), NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes()) } }
        }, _timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(id, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(77));
        Assert.That((await Read(id, UaAttributeIds.DataType)).Value!.Value.Value, Is.EqualTo(UaNodeIds.Number));
    }

    /// <summary>类型默认值没有品质或时标存储，范围与服务器时标写明确拒绝，不伪装成普通Variable。</summary>
    [Test]
    public async Task VariableTypeValuesKeepTheirStandardWriteSemantics()
    {
        var request = new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = VariableType, AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(UaVariant.FromInt32(91), UaStatusCodes.Uncertain, DateTime.UnixEpoch), IndexRange = "0" } }
        };
        Assert.That((await _client.WriteAsync(request, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadWriteNotSupported }));
        request.NodesToWrite[0].IndexRange = null;
        request.NodesToWrite[0].Value = request.NodesToWrite[0].Value with { ServerTimestamp = DateTime.UnixEpoch };
        Assert.That((await _client.WriteAsync(request, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadWriteNotSupported }));
        Assert.That((await Read(VariableType, UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(7));
        request.NodesToWrite[0].Value = request.NodesToWrite[0].Value with { ServerTimestamp = null };
        Assert.That((await _client.WriteAsync(request, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var result = await Read(VariableType, UaAttributeIds.Value);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.Value!.Value.GetInt32(), Is.EqualTo(91));
    }

    /// <summary>定义改写要被真实复杂类型发现器采用，源生成Binary正文重新解码后字段和值准确保留。</summary>
    [Test]
    public async Task DefinitionWritesAreVisibleToActualComplexTypeDiscovery()
    {
        using (var first = new UaComplexTypeLoader(_client))
            Assert.That((await first.LoadAsync(Structure, _timeout.Token)).Fields.Single().Name, Is.EqualTo("Payload"));
        var next = Definition("Measurement");
        next.Fields![0].DataType = UaNodeIds.Double;
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition, new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(next))),
            Is.EqualTo(UaStatusCodes.Good));
        using var loader = new UaComplexTypeLoader(_client);
        var descriptor = await loader.LoadAsync(Structure, _timeout.Token);
        Assert.That(descriptor.Fields.Single().Name, Is.EqualTo("Measurement"));
        Assert.That(descriptor.Fields[0].DataTypeId, Is.EqualTo(UaNodeIds.Double));
        Assert.That(descriptor.BinaryEncodingId, Is.EqualTo(Encoding));
        var actual = (StructureDefinition)UaMessageEncoding.DecodeExtension((UaExtensionObject)(await Read(Structure, UaAttributeIds.DataTypeDefinition)).Value!.Value.Value!)!;
        Assert.That(actual.Fields!.Single().Name, Is.EqualTo("Measurement"));
        Assert.That(actual.Fields![0].DataType, Is.EqualTo(UaNodeIds.Double));
        Assert.That(_server.AddressSpace.TryGetNode(Structure, out var node), Is.True);
        var local = (UaExtensionObject)node!.Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!;
        Array.Fill(local.Body!, byte.MaxValue);
        Assert.That(((StructureDefinition)UaMessageEncoding.DecodeExtension((UaExtensionObject)node.Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!)!).Fields![0].Name,
            Is.EqualTo("Measurement"));
    }

    /// <summary>成功定义写触发实际模型事件，同一个已缓存装载器失效并重新发现，失败写不推进版本。</summary>
    [Test]
    public async Task DefinitionChangesNotifyAndInvalidateTheExistingLoader()
    {
        using var loader = new UaComplexTypeLoader(_client);
        var before = await loader.LoadAsync(Structure, _timeout.Token);
        var old = new UaStructureValue(before) { ["Payload"] = 7 };
        var subscription = (await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        { RequestedPublishingInterval = 10, RequestedMaxKeepAliveCount = 100, RequestedLifetimeCount = 300, PublishingEnabled = true }, _timeout.Token)).SubscriptionId;
        var monitored = await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = 4,
                    Filter = UaMessageEncoding.EncodeExtension(UaPublishStream.CreateModelChangeFilter(includeChanges: true)) } } }
        }, _timeout.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var version = _server.AddressSpace.ModelVersion;
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition, default), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(version));
        var next = Definition();
        next.Fields![0].DataType = UaNodeIds.Double;
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition, new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(next))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(version + 1));
        var stream = new UaPublishStream(_client);
        stream.WatchModelChanges(subscription, 1, loader);
        _clock.Advance(TimeSpan.FromMilliseconds(10));
        _server.Subscriptions.ProcessDueWork();
        await using var reader = stream.ReadAllAsync(_timeout.Token).GetAsyncEnumerator();
        Assert.That(await reader.MoveNextAsync(), Is.True);
        var body = (EventNotificationList)UaMessageEncoding.DecodeExtension(reader.Current.Message.NotificationData!.Single())!;
        var fields = body.Events!.Single().EventFields!;
        Assert.That(fields[0].Value, Is.EqualTo(UaNodeIds.GeneralModelChangeEventType));
        var change = (ModelChangeStructureDataType)UaMessageEncoding.DecodeExtension(((UaExtensionObject[])fields[1].Value!).Single())!;
        Assert.That(change.Affected, Is.EqualTo(Structure));
        Assert.That(change.Verb, Is.EqualTo((byte)ModelChangeStructureVerbMask.DataTypeChanged));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        var after = await loader.LoadAsync(Structure, _timeout.Token);
        Assert.That(after.Fields.Single().DataTypeId, Is.EqualTo(UaNodeIds.Double));
        Assert.That(Assert.Throws<UaException>(() => loader.Registry.Encode(old))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var encoded = loader.Registry.Encode(new UaStructureValue(after) { ["Payload"] = 2.5 });
        Assert.That(encoded.Body, Is.EqualTo(new byte[] { 0, 0, 0, 0, 0, 0, 4, 64 }));
    }

    /// <summary>枚举与结构的定义种类不能互换，具体类型不能清除必需定义；抽象清除后也不能直接变回具体。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DefinitionKindsAndClearingRespectTheTypeHierarchy(bool enumeration)
    {
        var node = enumeration ? Enumeration : Structure;
        var wrong = enumeration ? (IUaEncodable)Definition() : EnumDefinition();
        Assert.That(await Write(node, UaAttributeIds.DataTypeDefinition, new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(wrong))),
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await Write(node, UaAttributeIds.DataTypeDefinition, default), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(await Write(node, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, UaAttributeIds.DataTypeDefinition, default), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(node, UaAttributeIds.DataTypeDefinition)).StatusCode, Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        Assert.That(await Write(node, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(false)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That((await Read(node, UaAttributeIds.IsAbstract)).Value!.Value.GetBoolean(), Is.True);
        var valid = enumeration ? (IUaEncodable)EnumDefinition() : Definition();
        Assert.That(await Write(node, UaAttributeIds.DataTypeDefinition, new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(valid))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(node, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(false)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(node, UaAttributeIds.IsAbstract)).Value!.Value.GetBoolean(), Is.False);
    }

    /// <summary>非法父类型、编码、字段类型和可选掩码不得发布，修复正文后仍可正常发现。</summary>
    [TestCase("parent")]
    [TestCase("encoding")]
    [TestCase("field-type")]
    [TestCase("field-rank")]
    [TestCase("duplicate-name")]
    [TestCase("optional-kind")]
    [TestCase("optional-overflow")]
    public async Task InvalidStructureDefinitionsLeaveTheOriginalSchemaIntact(string partition)
    {
        var definition = Definition();
        if (partition == "parent") definition.BaseDataType = UaNodeIds.Int32;
        else if (partition == "encoding") definition.DefaultEncodingId = UaNodeIds.ArgumentEncodingDefaultBinary;
        else if (partition == "field-type") definition.Fields![0].DataType = new UaNodeId("missing-field-type", 1);
        else if (partition == "field-rank") definition.Fields![0].ValueRank = UaValueRanks.ScalarOrOneDimension - 1;
        else if (partition == "duplicate-name") definition.Fields = new[] { definition.Fields![0], definition.Fields[0] };
        else if (partition == "optional-kind") definition.Fields![0].IsOptional = true;
        else
        {
            definition.StructureType = StructureType.StructureWithOptionalFields;
            definition.Fields = Enumerable.Range(0, sizeof(uint) * 8 + 1).Select(index => new StructureField
            { Name = "Optional" + index, DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar, IsOptional = true }).ToArray();
        }
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition, new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(definition))),
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        using var loader = new UaComplexTypeLoader(_client);
        var descriptor = await loader.LoadAsync(Structure, _timeout.Token);
        Assert.That(descriptor.Fields.Single().Name, Is.EqualTo("Payload"));
        Assert.That(descriptor.Fields[0].DataTypeId, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Definition("Restored")))), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>派生结构不得改写或遗漏继承前缀，失败保留模型版本及实际发现、编码能力。</summary>
    [TestCase("name")]
    [TestCase("type")]
    [TestCase("rank")]
    [TestCase("optional")]
    [TestCase("omitted")]
    public async Task DerivedDefinitionWritesPreserveInheritedFields(string partition)
    {
        var derived = AddDerivedStructure();
        var next = DerivedDefinition();
        if (partition == "name") next.Fields![0].Name = "Changed";
        else if (partition == "type") next.Fields![0].DataType = UaNodeIds.Double;
        else if (partition == "rank") next.Fields![0].ValueRank = UaValueRanks.OneDimension;
        else if (partition == "optional")
        {
            next.StructureType = StructureType.StructureWithOptionalFields;
            next.Fields![0].IsOptional = true;
        }
        else next.Fields = Array.Empty<StructureField>();
        var version = _server.AddressSpace.ModelVersion;
        Assert.That(await Write(derived, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(next))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(version));
        using var loader = new UaComplexTypeLoader(_client);
        var descriptor = await loader.LoadAsync(derived, _timeout.Token);
        Assert.That(descriptor.InheritedFieldCount, Is.EqualTo(1));
        Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Payload", "Tail" }));
        var encoded = loader.Registry.Encode(new UaStructureValue(descriptor) { ["Payload"] = 42, ["Tail"] = (byte)9 });
        Assert.That(encoded.Body, Is.EqualTo(new byte[] { 42, 0, 0, 0, 9 }));
    }

    /// <summary>父定义的修改和清除都检查现有派生结构，删除冲突消费者后同一合法修改可以提交。</summary>
    [Test]
    public async Task BaseDefinitionChangesPreserveExistingSubtypes()
    {
        var derived = AddDerivedStructure();
        var next = Definition("Renamed");
        var version = _server.AddressSpace.ModelVersion;
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(next))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(version));
        Assert.That(await Write(Structure, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition, default), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        using (var loader = new UaComplexTypeLoader(_client))
            Assert.That((await loader.LoadAsync(derived, _timeout.Token)).Fields[0].Name, Is.EqualTo("Payload"));
        Assert.That((await _client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[]
            { new DeleteNodesItem { NodeId = derived, DeleteTargetReferences = true } }
        }, _timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(next))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Structure, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(false)), Is.EqualTo(UaStatusCodes.Good));
        using var refreshed = new UaComplexTypeLoader(_client);
        Assert.That((await refreshed.LoadAsync(Structure, _timeout.Token)).Fields.Single().Name, Is.EqualTo("Renamed"));
    }

    /// <summary>可选掩码的空结构、首位和最高位都通过真实发现与独立期望字节验证，不能只验证溢出拒绝。</summary>
    [TestCase(0, new byte[] { 0, 0, 0, 0 }, TestName = "OptionalDefinition_Empty")]
    [TestCase(1, new byte[] { 1, 0, 0, 0, 42, 0, 0, 0 }, TestName = "OptionalDefinition_FirstBit")]
    [TestCase(32, new byte[] { 0, 0, 0, 128, 42, 0, 0, 0 }, TestName = "OptionalDefinition_HighestBit")]
    public async Task OptionalFieldBoundariesRemainDiscoverableAndEncodable(int count, byte[] expected)
    {
        var definition = Definition();
        definition.StructureType = StructureType.StructureWithOptionalFields;
        definition.Fields = Enumerable.Range(0, count).Select(index => new StructureField
        { Name = "Optional" + index, DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar, IsOptional = true }).ToArray();
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(definition))), Is.EqualTo(UaStatusCodes.Good));
        using var loader = new UaComplexTypeLoader(_client);
        var descriptor = await loader.LoadAsync(Structure, _timeout.Token);
        Assert.That(descriptor.Fields.Count, Is.EqualTo(count));
        var value = new UaStructureValue(descriptor);
        if (count != 0) value["Optional" + (count - 1)] = 42;
        var encoded = loader.Registry.Encode(value);
        Assert.That(encoded.Body, Is.EqualTo(expected));
        var decoded = loader.Registry.Decode(encoded)!;
        if (count != 0) Assert.That(decoded["Optional" + (count - 1)], Is.EqualTo(42));
    }

    /// <summary>整数位集合采用位索引而非位掩码，最高合法位可发现，越界、负值和重复位不能污染原定义。</summary>
    [TestCase(UaNodeIdValues.Byte, sizeof(byte) * 8)]
    [TestCase(UaNodeIdValues.UInt16, sizeof(ushort) * 8)]
    [TestCase(UaNodeIdValues.UInt32, sizeof(uint) * 8)]
    [TestCase(UaNodeIdValues.UInt64, sizeof(ulong) * 8)]
    public async Task IntegerOptionSetDefinitionsRespectTheirStorageWidth(uint parent, int width)
    {
        var id = AddDefinitionType("IntegerFlags", new UaNodeId(parent), EnumDefinition());
        var legal = new EnumDefinition { Fields = new[] { new EnumField { Name = "High", Value = width - 1 } } };
        Assert.That(await Write(id, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(legal))), Is.EqualTo(UaStatusCodes.Good));
        foreach (var invalid in new[] { new[] { new EnumField { Name = "Outside", Value = width } },
            new[] { new EnumField { Name = "Negative", Value = -1 } },
            new[] { new EnumField { Name = "First", Value = 0 }, new EnumField { Name = "SameBit", Value = 0 } } })
        {
            var version = _server.AddressSpace.ModelVersion;
            Assert.That(await Write(id, UaAttributeIds.DataTypeDefinition,
                new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new EnumDefinition { Fields = invalid }))),
                Is.EqualTo(UaStatusCodes.BadTypeMismatch));
            Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(version));
        }
        using var loader = new UaComplexTypeLoader(_client);
        var descriptor = await loader.LoadAsync(id, _timeout.Token);
        Assert.That(descriptor.Kind, Is.EqualTo(UaTypeKind.IntegerOptionSet));
        Assert.That(descriptor.EnumStorage, Is.EqualTo((UaBuiltInType)parent));
        Assert.That(descriptor.EnumMembers.Select(member => (member.Name, member.Value)), Is.EqualTo(new[] { ("High", (long)width - 1) }));
    }

    /// <summary>枚举保持标准Int32值域，结构定义不能附着标量，普通布尔或有符号别名不能伪装成位集合。</summary>
    [Test]
    public async Task DefinitionKindsAndEnumerationValuesMatchTheActualStorage()
    {
        var edges = new EnumDefinition
        {
            Fields = new[] { new EnumField { Name = "Low", Value = int.MinValue }, new EnumField { Name = "High", Value = int.MaxValue },
            new EnumField { Name = "HighAlias", Value = int.MaxValue } }
        };
        Assert.That(await Write(Enumeration, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(edges))), Is.EqualTo(UaStatusCodes.Good));
        foreach (var outside in new[] { (long)int.MinValue - 1, (long)int.MaxValue + 1 })
            Assert.That(await Write(Enumeration, UaAttributeIds.DataTypeDefinition,
                new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new EnumDefinition
                { Fields = new[] { new EnumField { Name = "Outside", Value = outside } } }))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        foreach (var parent in new[] { UaNodeIds.Boolean, UaNodeIds.Int32 })
        {
            var id = AddDefinitionType("ScalarAlias" + parent, parent, null);
            Assert.That(await Write(id, UaAttributeIds.DataTypeDefinition,
                new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(EnumDefinition()))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
            Assert.That(await Write(id, UaAttributeIds.DataTypeDefinition,
                new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Definition()))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
            Assert.That((await Read(id, UaAttributeIds.DataTypeDefinition)).StatusCode, Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        }
        using var loader = new UaComplexTypeLoader(_client);
        Assert.That((await loader.LoadAsync(Enumeration, _timeout.Token)).EnumMembers.Select(member => (member.Name, member.Value)),
            Is.EqualTo(new[] { ("Low", (long)int.MinValue), ("High", (long)int.MaxValue), ("HighAlias", (long)int.MaxValue) }));
    }

    /// <summary>结构位集合允许标准最大位索引元数据而不按索引分配内存，非法位和重复位拒绝后两字节串布局仍可用。</summary>
    [Test]
    public async Task StructuredOptionSetDefinitionsKeepBitIndexesAndTheirTwoByteStringLayout()
    {
        var id = AddDefinitionType("StructuredFlags", new UaNodeId(UaDataTypeIds.OptionSet), EnumDefinition());
        var encoding = new UaNodeId("StructuredFlags.Binary", 1);
        _server.AddressSpace.AddNode(new UaNode(encoding, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), default));
        _server.AddressSpace.AddReference(id, UaNodeIds.HasEncoding, encoding);
        var legal = new EnumDefinition { Fields = new[] { new EnumField { Name = "Low", Value = 0 }, new EnumField { Name = "Remote", Value = int.MaxValue } } };
        Assert.That(await Write(id, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(legal))), Is.EqualTo(UaStatusCodes.Good));
        foreach (var invalid in new[] { new[] { new EnumField { Name = "Outside", Value = (long)int.MaxValue + 1 } },
            new[] { new EnumField { Name = "Negative", Value = -1 } },
            new[] { new EnumField { Name = "First", Value = 0 }, new EnumField { Name = "Duplicate", Value = 0 } } })
            Assert.That(await Write(id, UaAttributeIds.DataTypeDefinition, new UaVariant(UaBuiltInType.ExtensionObject,
                UaMessageEncoding.EncodeExtension(new EnumDefinition { Fields = invalid }))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        using var loader = new UaComplexTypeLoader(_client);
        var descriptor = await loader.LoadAsync(id, _timeout.Token);
        Assert.That(descriptor.Kind, Is.EqualTo(UaTypeKind.OptionSet));
        Assert.That(descriptor.EnumMembers.Select(member => member.Value), Is.EqualTo(new long[] { 0, int.MaxValue }));
        var value = new UaStructureValue(descriptor) { ["Value"] = new byte[] { 1 }, ["ValidBits"] = new byte[] { 3 } };
        var encoded = loader.Registry.Encode(value);
        Assert.That(encoded.EncodingId, Is.EqualTo(encoding));
        Assert.That(encoded.Body, Is.EqualTo(new byte[] { 1, 0, 0, 0, 1, 1, 0, 0, 0, 3 }));
        var decoded = loader.Registry.Decode(encoded)!;
        Assert.That(decoded["Value"], Is.EqualTo(new byte[] { 1 }));
        Assert.That(decoded["ValidBits"], Is.EqualTo(new byte[] { 3 }));
    }

    /// <summary>结构字段不能借用变量的动态秩，拒绝后真实发现器继续采用原确定的标量布局。</summary>
    [TestCase(UaValueRanks.Any)]
    [TestCase(UaValueRanks.ScalarOrOneDimension)]
    [TestCase(UaValueRanks.OneOrMoreDimensions)]
    [TestCase(33)]
    public async Task StructureFieldsRequireADeterministicWireRank(int rank)
    {
        var definition = Definition();
        definition.Fields![0].ValueRank = rank;
        var version = _server.AddressSpace.ModelVersion;
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(definition))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(version));
        using var loader = new UaComplexTypeLoader(_client);
        var descriptor = await loader.LoadAsync(Structure, _timeout.Token);
        Assert.That(loader.Registry.Encode(new UaStructureValue(descriptor) { ["Payload"] = 42 }).Body, Is.EqualTo(new byte[] { 42, 0, 0, 0 }));
    }

    /// <summary>空扩展对象可明确清除抽象定义，坏正文和无关标准对象不能提交且不会破坏后继发现。</summary>
    [Test]
    public async Task DefinitionBodiesRequireStandardDefinitionsAndOwnedValidContent()
    {
        var malformed = new UaExtensionObject(new UaNodeId(UaBinaryEncodingIds.StructureDefinition),
            (byte)UaExtensionObjectEncodings.Binary, new byte[] { 1 });
        foreach (var body in new[] { malformed, UaMessageEncoding.EncodeExtension(new Argument { Name = "WrongKind" }) })
            Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition, new UaVariant(UaBuiltInType.ExtensionObject, body)), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        using (var loader = new UaComplexTypeLoader(_client))
            Assert.That((await loader.LoadAsync(Structure, _timeout.Token)).Fields.Single().Name, Is.EqualTo("Payload"));
        Assert.That(await Write(Structure, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition, new UaVariant(UaBuiltInType.ExtensionObject, default(UaExtensionObject))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(Structure, UaAttributeIds.DataTypeDefinition)).StatusCode, Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        Assert.That(await Write(Structure, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Definition()))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(Structure, UaAttributeIds.IsAbstract, UaVariant.FromBoolean(false)), Is.EqualTo(UaStatusCodes.Good));
        using var refreshed = new UaComplexTypeLoader(_client);
        Assert.That((await refreshed.LoadAsync(Structure, _timeout.Token)).Fields.Single().Name, Is.EqualTo("Payload"));
    }

    /// <summary>定义类别测试通过实际HasSubtype模型确定线存储，缺省定义保持为不存在的可读属性。</summary>
    private UaNodeId AddDefinitionType(string name, UaNodeId parent, IUaEncodable? definition)
    {
        var id = new UaNodeId(name, 1);
        _server.AddressSpace.AddNode(new UaNode(id, NodeClass.DataType, new UaQualifiedName(1, name), default,
            dataTypeDefinition: definition, options: Options()));
        _server.AddressSpace.AddReference(parent, UaNodeIds.HasSubtype, id);
        return id;
    }

    /// <summary>建立实际父链及独占编码对象，派生定义包含完整继承前缀。</summary>
    private UaNodeId AddDerivedStructure()
    {
        var id = new UaNodeId("declaration-derived", 1);
        var encoding = new UaNodeId("declaration-derived-binary", 1);
        _server.AddressSpace.AddNode(new UaNode(id, NodeClass.DataType, new UaQualifiedName(1, "Derived"), default,
            dataTypeDefinition: DerivedDefinition(), options: Options()));
        _server.AddressSpace.AddNode(new UaNode(encoding, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), default));
        _server.AddressSpace.AddReference(Structure, UaNodeIds.HasSubtype, id);
        _server.AddressSpace.AddReference(id, UaNodeIds.HasEncoding, encoding);
        return id;
    }

    /// <summary>派生类型把父字段放在首位，局部Byte尾字段使字段错序产生可观察的不同正文。</summary>
    private static StructureDefinition DerivedDefinition() => new()
    {
        BaseDataType = Structure,
        DefaultEncodingId = new UaNodeId("declaration-derived-binary", 1),
        Fields = new[]
        { new StructureField { Name = "Payload", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar },
            new StructureField { Name = "Tail", DataType = UaNodeIds.Byte, ValueRank = UaValueRanks.Scalar } }
    };

    /// <summary>结构定义使用真实可发现的HasEncoding对象及具名标准字段声明。</summary>
    private static StructureDefinition Definition(string name = "Payload") => new()
    {
        BaseDataType = UaNodeIds.Structure,
        DefaultEncodingId = Encoding,
        Fields = new[] { new StructureField { Name = name, DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar } }
    };

    /// <summary>枚举字段保留标准Int64数值与名称，不借用任意业务模型冒充定义。</summary>
    private static EnumDefinition EnumDefinition() => new() { Fields = new[] { new EnumField { Name = "Ready", Value = 1 } } };

    /// <summary>维度属性始终为标准UInt32数组，空数组表示不施加上限。</summary>
    private static UaVariant Dimensions(params uint[] limits) => new(UaBuiltInType.UInt32, limits, true);

    /// <summary>普通值操作与声明编辑分开，删除子类型只用于真实继承冲突解除。</summary>
    private static UaNodeOptions Options() => new()
    {
        WriteMask = (uint)Writable,
        UserWriteMask = (uint)Writable,
        RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Write | PermissionType.DeleteNode },
            new RolePermissionType { RoleId = Editor, Permissions = PermissionType.WriteAttribute } }
    };

    /// <summary>所有声明写经过实际TCP服务和标准源生成正文。</summary>
    private async Task<uint> Write(UaNodeId node, uint attribute, UaVariant value) => (await _client.WriteAsync(new WriteRequest
    { NodesToWrite = new[] { new WriteValue { NodeId = node, AttributeId = attribute, Value = new UaDataValue(value) } } }, _timeout.Token)).Results!.Single();

    /// <summary>原值比较去除服务器响应时标，保留实际属性的精确类型及正文。</summary>
    private async Task<UaDataValue> Read(UaNodeId node, uint attribute) => (await _client.ReadAsync(new ReadRequest
    {
        TimestampsToReturn = TimestampsToReturn.Neither,
        NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = attribute } }
    }, _timeout.Token)).Results!.Single();

    /// <summary>结构属性比较真实编码身份与字节内容，数组比较内容，避免依赖记录中数组的引用相等。</summary>
    private static void AssertValueEqual(UaVariant actual, UaVariant expected)
    {
        Assert.That(actual.Type, Is.EqualTo(expected.Type));
        Assert.That(actual.IsArray, Is.EqualTo(expected.IsArray));
        if (expected.Value is UaExtensionObject body)
        {
            var value = (UaExtensionObject)actual.Value!;
            Assert.That(value.EncodingId, Is.EqualTo(body.EncodingId));
            Assert.That(value.Encoding, Is.EqualTo(body.Encoding));
            Assert.That(value.Body, Is.EqualTo(body.Body));
        }
        else Assert.That(actual.Value, Is.EqualTo(expected.Value));
    }
}
