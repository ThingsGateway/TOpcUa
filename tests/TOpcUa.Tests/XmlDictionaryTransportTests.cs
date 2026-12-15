using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 真实 TCP 上的 XML 字典分页、描述绑定、独立 schema URI 和失败后重试，不预置客户端模型。
/// </summary>
public sealed class XmlDictionaryTransportTests
{
    /// <summary>
    /// 测试模型类型与编码采用可辨认的字符串身份，不从编号偏移推算关联。
    /// </summary>
    private static readonly UaNodeId Packet = new("Xml.Packet", 1);

    /// <summary>
    /// 实际 Binary 编码节点，与 XML 编码分别浏览。
    /// </summary>
    private static readonly UaNodeId Binary = new("Xml.Packet.Binary", 1);

    /// <summary>
    /// 默认 XML 编码通过 HasDescription 指向字典内的 Packet 元素。
    /// </summary>
    private static readonly UaNodeId Xml = new("Xml.Packet.Xml", 1);

    /// <summary>
    /// 描述变量的文本是声明名称，不能用 BrowseName 代替其值。
    /// </summary>
    private static readonly UaNodeId Description = new("Xml.Packet.Description", 1);

    /// <summary>
    /// 第一份字典只公布一个业务类型，第二份独立字典强制类型系统分页。
    /// </summary>
    private static readonly UaNodeId Dictionary = new("Xml.Dictionary", 1);

    /// <summary>
    /// schema URI 与服务器应用 URI 不同，避免默认映射掩盖发现缺陷。
    /// </summary>
    private const string XmlNamespace = "urn:test:xml:wire";

    /// <summary>
    /// 字典包含未发布的外部导入，读取与描述提取均不得打开 schemaLocation 或编译依赖。
    /// </summary>
    private const string Schema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:t="urn:test:xml:wire"
            targetNamespace="urn:test:xml:wire" elementFormDefault="qualified">
          <xs:import namespace="urn:test:xml:external" schemaLocation="https://invalid.test/never-open.xsd"/>
          <xs:complexType name="Packet"><xs:sequence><xs:element name="Counter" type="xs:unsignedInt"/></xs:sequence></xs:complexType>
          <xs:element name="Packet" type="t:Packet"/>
        </xs:schema>
        """;

    /// <summary>
    /// 完整目录分页后保留描述和导入，现代类型在线发现采用实际 schema URI 并能解码独立黄金 XML。
    /// </summary>
    [Test]
    public async Task PagedDictionariesBindDescriptionsAndDiscoverActualXmlNamespace()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var continuations = 0;
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            switch (request)
            {
                case ReadRequest read:
                    return await client.ReadAsync(read, token);
                case BrowseRequest browse:
                    browse.RequestedMaxReferencesPerNode = 1;
                    return await client.BrowseAsync(browse, token);
                case BrowseNextRequest next:
                    Interlocked.Increment(ref continuations);
                    return await client.BrowseNextAsync(next, token);
                default:
                    throw new InvalidOperationException("Unexpected XML dictionary discovery service.");
            }
        });
        using var loader = new UaComplexTypeLoader(transport);
        var dictionaries = await loader.LoadXmlDictionariesAsync(timeout.Token);
        Assert.That(dictionaries, Has.Count.EqualTo(2));
        Assert.That(continuations, Is.GreaterThan(0));
        var dictionary = dictionaries.Single(item => item.DictionaryId == Dictionary);
        Assert.That(dictionary.Descriptions[Description], Is.EqualTo("Packet"));
        Assert.That(dictionary.GetSchema(new UaNodeId("Unknown", 1)), Is.Null);
        var extracted = dictionary.GetSchema(Description)!;
        Assert.That(UaXmlTypeDictionary.Parse(extracted).NamespaceUri, Is.EqualTo(XmlNamespace));
        Array.Fill(extracted, (byte)' ');
        var descriptor = await loader.LoadAsync(Packet, timeout.Token);
        Assert.That(descriptor.NamespaceUri, Is.EqualTo(server.ApplicationUri));
        Assert.That(descriptor.XmlNamespaceUri, Is.EqualTo(XmlNamespace));
        Assert.That(descriptor.XmlEncodingId, Is.EqualTo(Xml));
        Assert.That(descriptor.BinaryEncodingId, Is.EqualTo(Binary));
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, server.ApplicationUri },
            xmlModelCodecs: new IUaXmlModelCodec[] { loader.Registry });
        var golden = Encoding.UTF8.GetBytes("<Packet xmlns=\"urn:test:xml:wire\"><Counter>4294967295</Counter></Packet>");
        var value = loader.Registry.DecodeXml(Packet, golden, context);
        Assert.That(value["Counter"], Is.EqualTo(uint.MaxValue));
        Assert.That(loader.Registry.Encode(value).Body, Is.EqualTo(new byte[] { byte.MaxValue, byte.MaxValue, byte.MaxValue, byte.MaxValue }));
        Assert.That(XElement.Parse(Encoding.UTF8.GetString(loader.Registry.EncodeXml(value, context))).Name,
            Is.EqualTo(XName.Get("Packet", XmlNamespace)));
        loader.Invalidate();
        Assert.That(dictionary.GetSchema(Description), Is.Not.Empty);
    }

    /// <summary>
    /// 错误描述或坏字典不发布类型缓存；修复服务器后同一会话能够装载并取得真实声明。
    /// </summary>
    [TestCase(false, TestName = "XmlDictionaryTransport_InvalidDescriptionThenRetry")]
    [TestCase(true, TestName = "XmlDictionaryTransport_InvalidSchemaThenRetry")]
    public async Task InvalidDictionaryOrDescriptionDoesNotPoisonLaterLoads(bool invalidSchema)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        Assert.That(server.AddressSpace.TryGetNode(invalidSchema ? Dictionary : Description, out var bad), Is.True);
        bad!.UpdateValue(invalidSchema ? new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Encoding.UTF8.GetBytes("<bad/>")))
            : new UaDataValue(new UaVariant(UaBuiltInType.String, "NotDeclared")));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var error = await Assert.ThrowsAsync<UaException>(async () => await loader.LoadAsync(Packet, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await loader.LoadXmlDictionariesAsync(timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        bad.UpdateValue(invalidSchema ? new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Encoding.UTF8.GetBytes(Schema)))
            : new UaDataValue(new UaVariant(UaBuiltInType.String, "Packet")));
        Assert.That((await loader.LoadAsync(Packet, timeout.Token)).XmlNamespaceUri, Is.EqualTo(XmlNamespace));
        Assert.That((await loader.LoadXmlDictionariesAsync(timeout.Token)).Single(item => item.DictionaryId == Dictionary)
            .GetSchema(Description), Is.Not.Empty);
    }

    /// <summary>
    /// 默认服务器的 XML 类型系统存在，未安装字典时返回空目录。
    /// </summary>
    [Test]
    public async Task XmlDictionaryTransport_EmptyTypeSystemIsEmpty()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.XmlSchemaTypeSystem, out _), Is.True);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        Assert.That(await loader.LoadXmlDictionariesAsync(timeout.Token), Is.Empty);
    }

    /// <summary>模拟未提供 XML 类型系统的服务器，验证未知节点响应返回空目录。</summary>
    [Test]
    public async Task XmlDictionaryTransport_MissingTypeSystemIsEmpty()
    {
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is ReadRequest read)
            {
                Assert.That(read.NodesToRead!.Single().NodeId, Is.EqualTo(UaNodeIds.NamespaceArray));
                return Task.FromResult<IUaServiceResponse>(new ReadResponse
                {
                    Results = new[] { new UaDataValue(new UaVariant(UaBuiltInType.String, new[] { UaBinarySchema.UaNamespaceUri })) }
                });
            }

            Assert.That(request, Is.TypeOf<BrowseRequest>());
            Assert.That(((BrowseRequest)request).NodesToBrowse!.Single().NodeId, Is.EqualTo(UaNodeIds.XmlSchemaTypeSystem));
            return Task.FromResult<IUaServiceResponse>(new BrowseResponse
            {
                Results = new[] { new BrowseResult { StatusCode = UaStatusCodes.BadNodeIdUnknown } }
            });
        });
        using var loader = new UaComplexTypeLoader(transport);
        Assert.That(await loader.LoadXmlDictionariesAsync(), Is.Empty);
    }

    /// <summary>
    /// 现代结构先装载抽象父计划，保存父字段前缀并拒绝父实例，具体派生字段仍能从独立 XML 正文读取。
    /// </summary>
    [Test]
    public async Task AbstractBaseDiscoveryPreservesInheritedFieldsAndRejectsAbstractInstances()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var parentId = new UaNodeId("Xml.AbstractBase", 1);
        var fields = new[] { new StructureField { Name = "Counter", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } };
        server.AddressSpace.AddNode(new UaNode(parentId, NodeClass.DataType, new UaQualifiedName(1, "AbstractBase"), new UaLocalizedText("AbstractBase"),
            dataTypeDefinition: new StructureDefinition { BaseDataType = UaNodeIds.Structure, Fields = fields }, options: new UaNodeOptions { IsAbstract = true }));
        server.AddressSpace.AddNode(new UaNode(Packet, NodeClass.DataType, new UaQualifiedName(1, "Packet"), new UaLocalizedText("Packet"),
            dataTypeDefinition: new StructureDefinition
            {
                BaseDataType = parentId,
                DefaultEncodingId = Binary,
                Fields = fields.Concat(new[] { new StructureField { Name = "Total", DataType = UaNodeIds.UInt64, ValueRank = UaValueRanks.Scalar } }).ToArray()
            }));
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, parentId);
        server.AddressSpace.AddReference(parentId, UaNodeIds.HasSubtype, Packet);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(Packet, timeout.Token);
        Assert.That(descriptor.BaseDataTypeId, Is.EqualTo(parentId));
        Assert.That(descriptor.InheritedFieldCount, Is.EqualTo(1));
        Assert.That(descriptor.IsAbstract, Is.False);
        Assert.That(loader.Registry.TryGet(parentId, out var parent), Is.True);
        Assert.That(parent!.IsAbstract, Is.True);
        Assert.Throws<ArgumentException>(() => new UaStructureValue(parent));
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, server.ApplicationUri });
        var value = loader.Registry.DecodeXml(Packet, Encoding.UTF8.GetBytes("<Packet xmlns=\"" + server.ApplicationUri
            + "\"><Counter>4294967295</Counter><Total>18446744073709551615</Total></Packet>"), context);
        Assert.That(value["Counter"], Is.EqualTo(uint.MaxValue));
        Assert.That(value["Total"], Is.EqualTo(ulong.MaxValue));
        Assert.That(loader.Registry.Encode(value).Body, Is.EqualTo(Enumerable.Repeat(byte.MaxValue, sizeof(uint) + sizeof(ulong)).ToArray()));
        var exported = XElement.Parse(Encoding.UTF8.GetString(loader.ExportNodeSet(cancellationToken: timeout.Token)));
        XNamespace ns = UaNodeSetExporter.NodeSetNamespace;
        Assert.That(exported.Elements(ns + "UADataType").Single(element => (string?)element.Attribute("NodeId") == parentId.ToString())
            .Attribute("IsAbstract")!.Value, Is.EqualTo("true"));
    }

    /// <summary>
    /// 只在服务器安装类型、描述、两份字典和实际引用，客户端全部通过标准服务发现。
    /// </summary>
    private static void Install(UaServer server)
    {
        var space = server.AddressSpace;
        space.AddNode(new UaNode(Packet, NodeClass.DataType, new UaQualifiedName(1, "Packet"), new UaLocalizedText("Packet"),
            dataTypeDefinition: new StructureDefinition
            {
                DefaultEncodingId = Binary,
                BaseDataType = UaNodeIds.Structure,
                Fields = new[] { new StructureField { Name = "Counter", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } }
            }));
        space.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, Packet);
        space.AddNode(new UaNode(Binary, NodeClass.Object, new UaQualifiedName(0, UaXmlNames.DefaultBinary), new UaLocalizedText("Binary")));
        space.AddNode(new UaNode(Xml, NodeClass.Object, new UaQualifiedName(0, UaXmlNames.DefaultXml), new UaLocalizedText("XML")));
        space.AddReference(Packet, UaNodeIds.HasEncoding, Binary);
        space.AddReference(Packet, UaNodeIds.HasEncoding, Xml);
        space.AddNode(new UaNode(Description, NodeClass.Variable, new UaQualifiedName(1, "Packet"), new UaLocalizedText("Packet"),
            UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, "Packet"))));
        space.AddNode(new UaNode(Dictionary, NodeClass.Variable, new UaQualifiedName(1, "Dictionary"), new UaLocalizedText("Dictionary"),
            UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Encoding.UTF8.GetBytes(Schema)))));
        space.AddReference(Xml, UaNodeIds.HasDescription, Description);
        space.AddReference(Dictionary, UaNodeIds.HasComponent, Description);
        space.AddReference(UaNodeIds.XmlSchemaTypeSystem, UaNodeIds.HasComponent, Dictionary);
        var other = new UaNodeId("Xml.OtherDictionary", 1);
        space.AddNode(new UaNode(other, NodeClass.Variable, new UaQualifiedName(1, "Other"), new UaLocalizedText("Other"),
            UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString,
                Encoding.UTF8.GetBytes("<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"urn:test:xml:other\"/>")))));
        space.AddReference(UaNodeIds.XmlSchemaTypeSystem, UaNodeIds.HasComponent, other);
    }
}
