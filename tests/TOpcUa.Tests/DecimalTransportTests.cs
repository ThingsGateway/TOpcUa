using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Models;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 标准 Decimal 经真实 TCP、类型发现及节点声明校验执行，失败写入不能覆盖上次提交值。
/// </summary>
public sealed class DecimalTransportTests
{
    /// <summary>
    /// Decimal 无结构定义和虚构编码节点，Number 可保存该数值，Integer 和普通结构必须拒绝它。
    /// </summary>
    [Test]
    public async Task DiscoveredDecimalAndNumberValuesRetainExactNetworkSemantics()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer();
        var original = new UaDecimal((BigInteger.One << 190) + 7, short.MaxValue);
        var id = new UaNodeId("DecimalValue", 1);
        var numberId = new UaNodeId("NumberValue", 1);
        var integerId = new UaNodeId("IntegerValue", 1);
        var extension = UaMessageEncoding.EncodeExtension(original);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "DecimalValue"), new UaLocalizedText("DecimalValue"),
            new UaNodeId(UaDataTypeIds.Decimal), Value(extension), true));
        server.AddressSpace.AddNode(new UaNode(numberId, NodeClass.Variable, new UaQualifiedName(1, "NumberValue"), new UaLocalizedText("NumberValue"),
            UaNodeIds.Number, Value(extension), true));
        server.AddressSpace.AddNode(new UaNode(integerId, NodeClass.Variable, new UaQualifiedName(1, "IntegerValue"), new UaLocalizedText("IntegerValue"),
            UaNodeIds.Integer, new UaDataValue(UaVariant.FromInt32(17)), true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(cancellationToken: timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(new UaNodeId(UaDataTypeIds.Decimal), timeout.Token);
        Assert.That(descriptor.Kind, Is.EqualTo(UaTypeKind.ScalarAlias));
        Assert.That(descriptor.EnumStorage, Is.EqualTo(UaBuiltInType.ExtensionObject));
        Assert.That(descriptor.BaseDataTypeId, Is.EqualTo(UaNodeIds.Number));
        Assert.That(descriptor.Fields, Is.Empty);
        var encodings = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription
        {
            NodeId = new UaNodeId(UaDataTypeIds.Decimal), BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasEncoding, ResultMask = (uint)BrowseResultMask.All
        } }
        }, timeout.Token);
        Assert.That(encodings.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(encodings.Results[0].References ?? Array.Empty<ReferenceDescription>(), Is.Empty);
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(id), Read(id, UaXmlNames.DefaultXml), Read(numberId) }
        }, timeout.Token);
        Assert.That(read.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        foreach (var result in read.Results!)
            Assert.That((UaDecimal)UaMessageEncoding.DecodeExtension((UaExtensionObject)result.Value!.Value.Value!)!, Is.EqualTo(original));
        var update = UaMessageEncoding.EncodeExtension(new UaDecimal(-original.UnscaledValue, short.MinValue));
        var wrong = UaMessageEncoding.EncodeExtension(new DecimalDataType { Scale = 1, Value = new byte[] { 1 } });
        var malformed = new UaExtensionObject(new UaNodeId(UaDataTypeIds.Decimal), (byte)UaExtensionObjectEncodings.Binary, new byte[sizeof(short)]);
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            Write(id, update), Write(id, wrong), Write(id, malformed), Write(numberId, update), Write(integerId, update)
        }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch, UaStatusCodes.BadTypeMismatch,
            UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch }));
        var verified = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(id), Read(numberId), Read(integerId) }
        }, timeout.Token);
        Assert.That(verified.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(((UaExtensionObject)verified.Results![0].Value!.Value.Value!).Body, Is.EqualTo(update.Body));
        Assert.That(((UaExtensionObject)verified.Results[1].Value!.Value.Value!).Body, Is.EqualTo(update.Body));
        Assert.That(verified.Results[2].Value!.Value.GetInt32(), Is.EqualTo(17));
    }

    /// <summary>
    /// 运行时 NodeSet 安装后由会话发现 Decimal 字段及别名，动态写回仍可被独立的静态生成模型消费。
    /// </summary>
    [Test]
    public async Task InstalledDecimalFieldsAndAliasesDiscoverAndWriteBackOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer();
        using var source = typeof(DecimalTransportTests).Assembly.GetManifestResourceStream("Decimal.NodeSet2.xml")!;
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        server.AddressSpace.InstallNodeSets(new[] { UaNodeSet.Parse(buffer.ToArray()) }, timeout.Token);
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.NamespaceArray, out var namespaceNode), Is.True);
        var model = new DecimalModel((string[])namespaceNode!.Read(UaAttributeIds.Value).Value!.Value.Value!);
        var amount = UaMessageEncoding.EncodeExtension(new UaDecimal((BigInteger.One << 170) + 1, 3));
        var encoded = model.EncodeEnvelope(new DecimalModel.EnvelopeValue
        {
            Amount = amount,
            Aliased = amount,
            Values = new[] { amount, default },
            Grid = new UaMatrix(new[] { amount }, new[] { 1, 1 })
        });
        var id = new UaNodeId("DecimalEnvelope", 1);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "DecimalEnvelope"), new UaLocalizedText("DecimalEnvelope"),
            model.EnvelopeDataTypeId, Value(encoded), true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(model.EnvelopeDataTypeId, timeout.Token);
        Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Amount", "Aliased", "Values", "Grid" }));
        Assert.That(loader.Registry.TryGet(model.DecimalAliasDataTypeId, out var alias), Is.True);
        Assert.That(alias!.Kind, Is.EqualTo(UaTypeKind.ScalarAlias));
        Assert.That(alias.BaseDataTypeId, Is.EqualTo(new UaNodeId(UaDataTypeIds.Decimal)));
        var read = await client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = new[] { Read(id) } }, timeout.Token);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var dynamicValue = loader.Registry.Decode((UaExtensionObject)read.Results[0].Value!.Value.Value!)!;
        Assert.That(((UaExtensionObject)dynamicValue["Amount"]!).Body, Is.EqualTo(amount.Body));
        var updated = UaMessageEncoding.EncodeExtension(new UaDecimal(-129, short.MinValue));
        dynamicValue["Amount"] = updated;
        var write = await client.WriteAsync(new WriteRequest { NodesToWrite = new[] { Write(id, loader.Registry.Encode(dynamicValue)) } }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var verified = await client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = new[] { Read(id) } }, timeout.Token);
        Assert.That(verified.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var typed = model.DecodeEnvelope((UaExtensionObject)verified.Results[0].Value!.Value.Value!);
        Assert.That(typed.Amount.Body, Is.EqualTo(updated.Body));
        Assert.That(typed.Aliased.Body, Is.EqualTo(amount.Body));
        Assert.That(typed.Values![1].EncodingId.IsNull, Is.True);
    }

    /// <summary>
    /// 读取默认 Binary 或明确 XML 正文，不按数据类型编号推测编码节点。
    /// </summary>
    private static ReadValueId Read(UaNodeId id, string? encoding = null) => new()
    {
        NodeId = id,
        AttributeId = UaAttributeIds.Value,
        DataEncoding = new UaQualifiedName(0, encoding)
    };

    /// <summary>
    /// 每项写入独立携带声明属性和扩展对象，便于核对混合结果与拒绝无副作用。
    /// </summary>
    private static WriteValue Write(UaNodeId id, UaExtensionObject value) => new()
    {
        NodeId = id,
        AttributeId = UaAttributeIds.Value,
        Value = Value(value)
    };

    /// <summary>
    /// Decimal 在线上仍是 ExtensionObject Variant，没有新增非法的内置 Variant 标签。
    /// </summary>
    private static UaDataValue Value(UaExtensionObject value) => new(new UaVariant(UaBuiltInType.ExtensionObject, value));
}
