using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Models;
using TOpcUa.Protocol;
using TOpcUa.Verification;

using UaRange = TOpcUa.Protocol.Range;

namespace TOpcUa.Tests;

/// <summary>
/// 在真实 Foundation TCP 上验证显式 Binary/XML 编码、逐项错误、质量与形状，不用同库编码往返代替服务行为。
/// </summary>
public sealed class DataEncodingTransportTests
{
    /// <summary>
    /// 业务模型显式注册后经真实 TCP 双向转换，在线加载器发现独立 XML 编码，失败替换不污染先前目录。
    /// </summary>
    [TestCase(false, TestName = "DataEncoding_GeneratedBusinessModelsConvertOverTcp")]
    [TestCase(true, TestName = "DataEncoding_DynamicBusinessModelsConvertOverTcp")]
    public async Task BusinessConversionsUseRegisteredModelAndDiscoveredXmlIdentity(bool dynamic)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var index = server.AddressSpace.RegisterNamespace("urn:test:generated:main");
        server.AddressSpace.RegisterNamespace("urn:test:generated:metadata");
        var uris = server.AddressSpace.TextEncodingContext.NamespaceUris.ToArray();
        var model = new FixtureModel(uris);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var codecs = new IUaXmlModelCodec[] { dynamic ? registry : model };
        server.AddressSpace.SetXmlModelCodecs(codecs);
        codecs[0] = null!;
        var context = server.AddressSpace.TextEncodingContext;
        var invalidUris = uris.ToArray();
        (invalidUris[index], invalidUris[index + 1]) = (invalidUris[index + 1], invalidUris[index]);
        Assert.That(Assert.Throws<UaException>(() => server.AddressSpace.SetXmlModelCodecs(new IUaXmlModelCodec[] { new FixtureModel(invalidUris) }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(server.AddressSpace.TextEncodingContext, Is.SameAs(context));
        var definition = new StructureDefinition
        {
            DefaultEncodingId = model.BaseBinaryEncodingId,
            BaseDataType = UaNodeIds.Structure,
            Fields = new[] { new StructureField { Name = "Sequence", DataType = UaNodeIds.UInt16, ValueRank = UaValueRanks.Scalar } }
        };
        server.AddressSpace.AddNode(new UaNode(model.BaseDataTypeId, NodeClass.DataType, new UaQualifiedName(index, "Base"),
            new UaLocalizedText("Base"), dataTypeDefinition: definition));
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, model.BaseDataTypeId);
        foreach (var encoding in new[] { (model.BaseBinaryEncodingId, UaXmlNames.DefaultBinary), (model.BaseXmlEncodingId, UaXmlNames.DefaultXml) })
        {
            server.AddressSpace.AddNode(new UaNode(encoding.Item1, NodeClass.Object, new UaQualifiedName(0, encoding.Item2), new UaLocalizedText(encoding.Item2)));
            server.AddressSpace.AddReference(model.BaseDataTypeId, UaNodeIds.HasEncoding, encoding.Item1);
        }
        var binary = model.EncodeBase(new FixtureModel.BaseValue { Sequence = 258 });
        var xml = UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, context);
        var binaryNode = Install(server, "BusinessBinary", model.BaseDataTypeId, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, binary)));
        var xmlNode = Install(server, "BusinessXml", model.BaseDataTypeId, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, xml)));
        await using var client = await Connect(server, timeout.Token);
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(binaryNode, UaXmlNames.DefaultXml), Read(xmlNode, UaXmlNames.DefaultBinary), Read(binaryNode, null) }
        }, timeout.Token);
        var results = response.Results!;
        Assert.That(results.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(Extension(results[0]).EncodingId, Is.EqualTo(model.BaseXmlEncodingId));
        Assert.That(Extension(results[1]).EncodingId, Is.EqualTo(model.BaseBinaryEncodingId));
        Assert.That(Extension(results[1]).Body, Is.EqualTo(binary.Body));
        Assert.That(Extension(results[2]).Body, Is.EqualTo(binary.Body));
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(model.BaseDataTypeId, timeout.Token);
        Assert.That(descriptor.XmlEncodingId, Is.EqualTo(model.BaseXmlEncodingId));
        Assert.That(descriptor.BinaryEncodingId, Is.EqualTo(model.BaseBinaryEncodingId));
        var discovered = new UaTextEncodingContext(uris, xmlModelCodecs: new IUaXmlModelCodec[] { loader.Registry });
        var restored = UaXmlEncoding.ConvertExtension(Extension(results[0]), (byte)UaExtensionObjectEncodings.Binary, discovered);
        Assert.That(loader.Registry.Decode(restored)!["Sequence"], Is.EqualTo((ushort)258));
        Assert.That(restored.Body, Is.EqualTo(binary.Body).And.Not.SameAs(binary.Body));
    }

    /// <summary>
    /// 标准 Argument 中引用新注册的业务 NodeId，XML 转换必须使用最新 URI 快照并保留源质量和时标。
    /// </summary>
    [Test]
    public async Task ScalarConversionsPreserveMetadataAndCurrentNamespaceSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var oldContext = server.AddressSpace.TextEncodingContext;
        var businessNamespace = server.AddressSpace.RegisterNamespace("urn:xml:late-model");
        var current = server.AddressSpace.TextEncodingContext;
        Assert.That(oldContext.NamespaceUris, Has.Count.EqualTo(2));
        Assert.That(current.NamespaceUris[businessNamespace], Is.EqualTo("urn:xml:late-model"));
        var model = new Argument { Name = "input", DataType = new UaNodeId("BusinessType", businessNamespace), ValueRank = UaValueRanks.Scalar };
        var binary = UaMessageEncoding.EncodeExtension(model);
        var xml = UaXmlEncoding.EncodeExtension(model, current);
        var timestamp = DateTime.UnixEpoch.AddTicks(1234567);
        var original = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, binary), UaStatusCodes.Uncertain,
            SourceTimestamp: timestamp, SourcePicoseconds: 7);
        var binaryNode = Install(server, "Binary", UaNodeIds.Argument, original);
        var xmlNode = Install(server, "Xml", UaNodeIds.Argument, original with { Value = new UaVariant(UaBuiltInType.ExtensionObject, xml) });
        await using var client = await Connect(server, timeout.Token);
        var result = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { Read(binaryNode, UaXmlNames.DefaultXml), Read(xmlNode, UaXmlNames.DefaultBinary), Read(binaryNode, null) }
        }, timeout.Token);
        Assert.That(result.Results, Has.Length.EqualTo(3));
        foreach (var value in result.Results!)
        {
            Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Uncertain));
            Assert.That(value.SourceTimestamp, Is.EqualTo(timestamp));
            Assert.That(value.SourcePicoseconds, Is.EqualTo(7));
            Assert.That(value.ServerTimestamp, Is.Not.Null);
        }
        var convertedXml = Extension(result.Results![0]);
        var convertedBinary = Extension(result.Results[1]);
        Assert.That(convertedXml.EncodingId, Is.EqualTo(UaXmlEncodingIds.Argument));
        Assert.That(convertedXml.Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Xml));
        Assert.That(convertedBinary.EncodingId, Is.EqualTo(UaNodeIds.ArgumentEncodingDefaultBinary));
        Assert.That(convertedBinary.Body, Is.EqualTo(binary.Body));
        Assert.That(Extension(result.Results[2]).Body, Is.EqualTo(binary.Body));
        var restored = (Argument)UaMessageEncoding.DecodeExtension(convertedXml, context: current)!;
        Assert.That(restored.Name, Is.EqualTo(model.Name));
        Assert.That(restored.DataType, Is.EqualTo(model.DataType));
        Assert.That(restored.ValueRank, Is.EqualTo(UaValueRanks.Scalar));
        Assert.That(oldContext.NamespaceUris, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// 混合原始编码和空元素的矩阵在范围裁剪后转换，结果不能丢维度或回写原存储。
    /// </summary>
    [Test]
    public async Task MatrixConversionsPreserveNullElementsRangesAndStoredBodies()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var first = UaMessageEncoding.EncodeExtension(new UaRange { Low = 1, High = 2 });
        var second = UaXmlEncoding.EncodeExtension(new UaRange { Low = 3, High = 4 });
        var stored = new[] { first, default, second, first };
        var node = Install(server, "MixedMatrix", UaNodeIds.Range,
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, stored, true, new[] { 2, 2 })), UaValueRanks.TwoDimensions);
        await using var client = await Connect(server, timeout.Token);
        var slice = Read(node, UaXmlNames.DefaultXml);
        slice.IndexRange = "0:1,1";
        var result = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(node, UaXmlNames.DefaultXml), Read(node, UaXmlNames.DefaultBinary), slice, Read(node, null) }
        }, timeout.Token);
        Assert.That(result.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var xmlValues = (UaExtensionObject[])result.Results![0].Value!.Value.Value!;
        var binaryValues = (UaExtensionObject[])result.Results[1].Value!.Value.Value!;
        Assert.That(result.Results[0].Value!.Value.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        Assert.That(result.Results[1].Value!.Value.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        Assert.That(xmlValues.Where(value => !value.EncodingId.IsNull).All(value => value.EncodingId == UaXmlEncodingIds.Range), Is.True);
        Assert.That(binaryValues.Where(value => !value.EncodingId.IsNull).All(value => value.EncodingId == UaNodeIds.RangeEncodingDefaultBinary), Is.True);
        Assert.That(xmlValues[1], Is.EqualTo(default(UaExtensionObject)));
        Assert.That(binaryValues[1], Is.EqualTo(default(UaExtensionObject)));
        var range = (UaRange)UaMessageEncoding.DecodeExtension(binaryValues[2])!;
        Assert.That((range.Low, range.High), Is.EqualTo((3d, 4d)));
        Assert.That(result.Results[2].Value!.Value.Dimensions, Is.EqualTo(new[] { 2, 1 }));
        var sliced = (UaExtensionObject[])result.Results[2].Value!.Value.Value!;
        Assert.That(sliced, Has.Length.EqualTo(2));
        Assert.That(sliced[0], Is.EqualTo(default(UaExtensionObject)));
        Assert.That(sliced[1].EncodingId, Is.EqualTo(UaXmlEncodingIds.Range));
        var original = (UaExtensionObject[])result.Results[3].Value!.Value.Value!;
        Assert.That(original.Select(value => value.Encoding), Is.EqualTo(stored.Select(value => value.Encoding)));
        Assert.That(original.Select(value => value.Body), Is.EqualTo(stored.Select(value => value.Body)));
        Assert.That(stored[0].Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Binary));
        Assert.That(stored[2].Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Xml));
    }

    /// <summary>
    /// 一个 Read 批次独立返回成功、未知编码、坏正文和参数错误，失败的数组部分转换不能污染后继读取。
    /// </summary>
    [Test]
    public async Task PartialErrorsAndFailedArrayConversionsLeaveStorageUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var known = UaMessageEncoding.EncodeExtension(new UaRange { Low = 1, High = 2 });
        var vendor = new UaExtensionObject(new UaNodeId("Vendor.Binary", 1), (byte)UaExtensionObjectEncodings.Binary, new byte[] { 0, 255 });
        var broken = new UaExtensionObject(UaNodeIds.RangeEncodingDefaultBinary, (byte)UaExtensionObjectEncodings.Binary, new byte[] { 1 });
        var knownId = Install(server, "Known", UaNodeIds.Range, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, known)));
        var vendorId = Install(server, "Vendor", UaNodeIds.Structure, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, vendor)));
        var brokenId = Install(server, "Broken", UaNodeIds.Range, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, broken)));
        var scalarId = Install(server, "Scalar", UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(7)));
        var nullId = Install(server, "Null", UaNodeIds.Structure, new UaDataValue(default(UaVariant)));
        var arrayId = Install(server, "FailedArray", UaNodeIds.Structure, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
            new[] { known, vendor, known }, true)), UaValueRanks.OneDimension);
        var attribute = Read(knownId, UaXmlNames.DefaultXml);
        attribute.AttributeId = UaAttributeIds.DataType;
        var foreign = Read(knownId, UaXmlNames.DefaultXml);
        foreign.DataEncoding = new UaQualifiedName(1, UaXmlNames.DefaultXml);
        await using var client = await Connect(server, timeout.Token);
        var result = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(knownId, UaXmlNames.DefaultXml), Read(vendorId, UaXmlNames.DefaultXml), Read(brokenId, UaXmlNames.DefaultXml),
                Read(scalarId, UaXmlNames.DefaultXml), attribute, foreign, Read(knownId, UaXmlNames.DefaultJson), Read(nullId, "Unknown"),
                Read(arrayId, UaXmlNames.DefaultXml), Read(vendorId, UaXmlNames.DefaultBinary) }
        }, timeout.Token);
        Assert.That(result.Results!.Select(value => value.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadDataEncodingUnsupported, UaStatusCodes.BadTypeMismatch, UaStatusCodes.BadDataEncodingUnsupported,
            UaStatusCodes.BadDataEncodingInvalid, UaStatusCodes.BadDataEncodingUnsupported, UaStatusCodes.BadDataEncodingInvalid, UaStatusCodes.Good,
            UaStatusCodes.BadDataEncodingUnsupported, UaStatusCodes.Good
        }));
        Assert.That(Extension(result.Results![0]).EncodingId, Is.EqualTo(UaXmlEncodingIds.Range));
        Assert.That(Extension(result.Results[9]).Body, Is.EqualTo(vendor.Body));
        var recovered = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(arrayId, null), Read(knownId, UaXmlNames.DefaultXml), Read(scalarId, null) }
        }, timeout.Token);
        Assert.That(recovered.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var values = (UaExtensionObject[])recovered.Results![0].Value!.Value.Value!;
        Assert.That(values.Select(value => value.Encoding), Is.All.EqualTo((byte)UaExtensionObjectEncodings.Binary));
        Assert.That(values[0].Body, Is.EqualTo(known.Body));
        Assert.That(values[1].Body, Is.EqualTo(vendor.Body));
        Assert.That(recovered.Results[2].Value!.Value.GetInt32(), Is.EqualTo(7));
    }

    /// <summary>
    /// Write 接受正确 XML 编码节点、拒绝其它数据类型；并发交替读取转换不得共享或污染结果正文。
    /// </summary>
    [Test]
    public async Task XmlWritesAndConcurrentReadsKeepExactTypeAndOwnedResults()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var id = Install(server, "Writable", UaNodeIds.Range,
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new UaRange { High = 1 }))));
        await using var client = await Connect(server, timeout.Token);
        var wrong = UaXmlEncoding.EncodeExtension(new Argument { Name = "wrong" });
        var accepted = UaXmlEncoding.EncodeExtension(new UaRange { Low = -1.25, High = 5.5 });
        var result = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            new WriteValue { NodeId = id, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, wrong)) },
            new WriteValue { NodeId = id, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, accepted)) }
        }
        }, timeout.Token);
        Assert.That(result.Results, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good }));
        var reads = await Task.WhenAll(Enumerable.Range(0, 24).Select(index => client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(id, index % 2 == 0 ? UaXmlNames.DefaultXml : UaXmlNames.DefaultBinary) }
        }, timeout.Token).AsTask()));
        for (var index = 0; index < reads.Length; index++)
        {
            var value = reads[index].Results!.Single();
            Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var extension = Extension(value);
            Assert.That(extension.Encoding, Is.EqualTo(index % 2 == 0 ? (byte)UaExtensionObjectEncodings.Xml : (byte)UaExtensionObjectEncodings.Binary));
            var model = (UaRange)UaMessageEncoding.DecodeExtension(extension)!;
            Assert.That((model.Low, model.High), Is.EqualTo((-1.25, 5.5)));
        }
        var firstBody = Extension(reads[0].Results![0]).Body!;
        var secondBody = Extension(reads[2].Results![0]).Body!;
        Assert.That(firstBody, Is.Not.SameAs(secondBody));
        Array.Fill(firstBody, (byte)' ');
        Assert.That(((UaRange)UaMessageEncoding.DecodeExtension(Extension(reads[2].Results![0]))!).High, Is.EqualTo(5.5));
        var stored = await client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = new[] { Read(id, null) } }, timeout.Token);
        Assert.That(Extension(stored.Results!.Single()).Body, Is.EqualTo(accepted.Body));
    }

    /// <summary>
    /// 测试变量使用字符串身份，声明类型与秩明确安装，读写均经过真实地址空间校验。
    /// </summary>
    private static UaNodeId Install(UaServer server, string name, UaNodeId type, UaDataValue value, int rank = UaValueRanks.Scalar)
    {
        var id = new UaNodeId(name, 1);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, name), new UaLocalizedText(name), type, value, true, rank));
        return id;
    }

    /// <summary>
    /// 客户端建立真实安全通道及会话；连接失败时测试自己负责释放尚未交付的实例。
    /// </summary>
    private static async Task<UaClient> Connect(UaServer server, CancellationToken cancellationToken)
    {
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, cancellationToken);
        var client = new UaClient();
        try
        {
            await client.ConnectAsync(endpoint, cancellationToken);
            await client.OpenSessionAsync(cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 空名称表示默认读取，所有显式选择都以标准零命名空间发送。
    /// </summary>
    private static ReadValueId Read(UaNodeId id, string? encoding) => new()
    {
        NodeId = id,
        AttributeId = UaAttributeIds.Value,
        DataEncoding = new UaQualifiedName(0, encoding)
    };

    /// <summary>
    /// 先核对 Variant 的实际类型，避免错误存储被强制转换掩盖成后续解码异常。
    /// </summary>
    private static UaExtensionObject Extension(UaDataValue value)
    {
        Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.ExtensionObject));
        return (UaExtensionObject)value.Value!.Value.Value!;
    }
}
