using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

using UaRange = TGateway.OpcUa.Protocol.Range;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 直接调用实际源生成 XML codec 检查全部标准根、继承、服务字段与扩展编码身份，不反射执行业务成员。
/// </summary>
public sealed class XmlProtocolTests
{
    /// <summary>
    /// 自定义 NodeId 仅在这个固定业务目录中解析，不依赖运行机器上的命名空间状态。
    /// </summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:xml:protocol" });

    /// <summary>
    /// 从冻结声明取得全部标准根名称和真实独立编码节点，实际模型仍由生产静态分派创建。
    /// </summary>
    public static IEnumerable<TestCaseData> StandardRoots()
    {
        using var stream = typeof(XmlProtocolTests).Assembly.GetManifestResourceStream("ProtocolSchema.xml")!;
        var schema = XElement.Load(stream);
        foreach (var type in schema.Elements("Type"))
        {
            var name = (string)type.Attribute("Name")!;
            yield return new TestCaseData(name, uint.Parse((string)type.Attribute("BinaryId")!, CultureInfo.InvariantCulture),
                uint.Parse((string)type.Attribute("XmlId")!, CultureInfo.InvariantCulture)).SetName("XmlStandard_" + name);
        }
    }

    /// <summary>
    /// 每个声明根都实际经过 XML 静态读写和 Binary 语义校验，不能只生成未使用的注册条目。
    /// </summary>
    [TestCaseSource(nameof(StandardRoots))]
    public void EveryStandardRootUsesItsActualGeneratedCodec(string name, uint binaryId, uint xmlId)
    {
        var golden = "<" + name + " xmlns=\"" + UaXmlNames.TypesNamespace + "\" />";
        var model = UaXmlEncoding.DecodeMessage(Encoding.UTF8.GetBytes(golden));
        Assert.That(model.BinaryEncodingId, Is.EqualTo(binaryId));
        var bytes = UaXmlEncoding.EncodeMessage(model);
        Assert.That(XElement.Parse(Encoding.UTF8.GetString(bytes)).Name, Is.EqualTo(XName.Get(name, UaXmlNames.TypesNamespace)));
        var restored = UaXmlEncoding.DecodeMessage(bytes);
        Assert.That(UaMessageEncoding.EncodeMessage(restored), Is.EqualTo(UaMessageEncoding.EncodeMessage(model)));
        var extension = UaXmlEncoding.EncodeExtension(model);
        Assert.That(extension.EncodingId, Is.EqualTo(new UaNodeId(xmlId)));
        Assert.That(extension.Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Xml));
        Assert.That(UaMessageEncoding.EncodeMessage(UaMessageEncoding.DecodeExtension(extension)!), Is.EqualTo(UaMessageEncoding.EncodeMessage(model)));
    }

    /// <summary>
    /// UserNameIdentityToken 的继承字段必须先于子类字段，并使用真正的 XML ByteString 词法。
    /// </summary>
    [Test]
    public void InheritedIdentityFieldsMatchIndependentXml()
    {
        var value = new UserNameIdentityToken { PolicyId = "p", UserName = "u", Password = new byte[] { 0, 255 }, EncryptionAlgorithm = null };
        var golden = "<UserNameIdentityToken xmlns=\"" + UaXmlNames.TypesNamespace + "\" xmlns:xsi=\"" + UaXmlNames.SchemaInstanceNamespace
            + "\"><PolicyId>p</PolicyId><UserName>u</UserName><Password>AP8=</Password><EncryptionAlgorithm xsi:nil=\"true\" /></UserNameIdentityToken>";
        XmlCodecTests.AssertXml(UaXmlEncoding.EncodeMessage(value), golden);
        var decoded = (UserNameIdentityToken)UaXmlEncoding.DecodeMessage(Encoding.UTF8.GetBytes(golden));
        Assert.That(decoded.PolicyId, Is.EqualTo("p"));
        Assert.That(decoded.UserName, Is.EqualTo("u"));
        Assert.That(decoded.Password, Is.EqualTo(new byte[] { 0, 255 }));
        Assert.That(decoded.EncryptionAlgorithm, Is.Null);
    }

    /// <summary>
    /// 独立 ReadRequest 使用完整节点字段及枚举符号，未知外来字段不污染已知字段或后续请求。
    /// </summary>
    [Test]
    public void ServiceFieldsUseQualifiedIdentityAndExactEnumerationStorage()
    {
        var golden = "<ReadRequest xmlns=\"" + UaXmlNames.TypesNamespace + "\"><NodesToRead><ReadValueId>"
            + "<NodeId><Identifier>ns=1;s=Counter</Identifier></NodeId><AttributeId>" + UaAttributeIds.Value.ToString(CultureInfo.InvariantCulture)
            + "</AttributeId><IndexRange>1:2</IndexRange><DataEncoding><Name>" + UaXmlNames.DefaultBinary + "</Name></DataEncoding></ReadValueId></NodesToRead>"
            + "<TimestampsToReturn>Both_2</TimestampsToReturn><MaxAge>1.25</MaxAge><Unknown xmlns=\"urn:future\"><x /></Unknown>"
            + "<RequestHeader><RequestHandle>7</RequestHandle><TimeoutHint>3000</TimeoutHint></RequestHeader></ReadRequest>";
        var request = (ReadRequest)UaXmlEncoding.DecodeMessage(Encoding.UTF8.GetBytes(golden), Context);
        Assert.That(request.RequestHeader.RequestHandle, Is.EqualTo(7));
        Assert.That(request.RequestHeader.TimeoutHint, Is.EqualTo(3000));
        Assert.That(request.MaxAge, Is.EqualTo(1.25));
        Assert.That(request.TimestampsToReturn, Is.EqualTo(TimestampsToReturn.Both));
        Assert.That(request.NodesToRead, Has.Length.EqualTo(1));
        Assert.That(request.NodesToRead![0].NodeId, Is.EqualTo(new UaNodeId("Counter", 1)));
        Assert.That(request.NodesToRead[0].DataEncoding, Is.EqualTo(new UaQualifiedName(0, UaXmlNames.DefaultBinary)));
        Assert.That(request.NodesToRead[0].IndexRange, Is.EqualTo("1:2"));
        var xml = XElement.Parse(Encoding.UTF8.GetString(UaXmlEncoding.EncodeMessage(request, Context)));
        Assert.That(xml.Element(XName.Get("TimestampsToReturn", UaXmlNames.TypesNamespace))!.Value, Is.EqualTo("Both_2"));
        Assert.That(xml.Elements().Any(element => element.Name.NamespaceName != UaXmlNames.TypesNamespace), Is.False);
        Assert.That(UaMessageEncoding.EncodeMessage(UaXmlEncoding.DecodeMessage(UaXmlEncoding.EncodeMessage(request, Context), Context)),
            Is.EqualTo(UaMessageEncoding.EncodeMessage(request)));
    }

    /// <summary>
    /// Binary 标准扩展转为 XML 时必须更换编码节点；读取已知 XML 后恢复准确 Binary 正文及独占所有权。
    /// </summary>
    [Test]
    public void KnownExtensionsUseXmlIdsAndConvertBackToExactBinary()
    {
        var model = new UaRange { Low = -1.25, High = 3.5 };
        var binary = UaMessageEncoding.EncodeExtension(model);
        var value = new UaVariant(UaBuiltInType.ExtensionObject, binary);
        var encoded = UaXmlEncoding.EncodeVariant(value);
        var xml = XElement.Parse(Encoding.UTF8.GetString(encoded));
        XNamespace types = UaXmlNames.TypesNamespace;
        Assert.That(xml.Descendants(types + "TypeId").Single().Element(types + "Identifier")!.Value, Is.EqualTo(UaXmlEncodingIds.Range.ToString()));
        Assert.That(xml.Descendants(types + "Body").Single().Element(types + "Range"), Is.Not.Null);
        Assert.That(xml.Descendants(types + "ByteString"), Is.Empty);
        var decoded = (UaExtensionObject)UaXmlEncoding.DecodeVariant(encoded).Value!;
        Assert.That(decoded.EncodingId, Is.EqualTo(binary.EncodingId));
        Assert.That(decoded.Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Binary));
        Assert.That(decoded.Body, Is.EqualTo(binary.Body).And.Not.SameAs(binary.Body));
        var direct = UaXmlEncoding.EncodeExtension(model);
        Assert.That(direct.EncodingId, Is.EqualTo(UaXmlEncodingIds.Range));
        var restored = (UaRange)UaMessageEncoding.DecodeExtension(direct)!;
        Assert.That((restored.Low, restored.High), Is.EqualTo((model.Low, model.High)));
    }

    /// <summary>
    /// 已知编码身份不能被同名外来根或其它标准正文替代，错误拒绝后仍允许同一类型合法读取。
    /// </summary>
    [TestCase("WrongRoot")]
    [TestCase("ForeignNamespace")]
    [TestCase("TrailingRoot")]
    public void XmlEncodingIdentityRejectsMismatchedBodies(string label)
    {
        var xml = label switch
        {
            "WrongRoot" => "<EUInformation xmlns=\"" + UaXmlNames.TypesNamespace + "\" />",
            "ForeignNamespace" => "<Range xmlns=\"urn:wrong\" />",
            _ => "<Range xmlns=\"" + UaXmlNames.TypesNamespace + "\" /><Range />"
        };
        var extension = new UaExtensionObject(UaXmlEncodingIds.Range, (byte)UaExtensionObjectEncodings.Xml, Encoding.UTF8.GetBytes(xml));
        Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(extension))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(UaMessageEncoding.DecodeExtension(UaXmlEncoding.EncodeExtension(new UaRange { High = 2 })), Is.TypeOf<UaRange>());
    }

    /// <summary>
    /// 标准根、字段和枚举分别拒绝重复、非法词法或未知身份，不把缺省模型作为成功结果。
    /// </summary>
    [TestCase("DuplicateField")]
    [TestCase("DuplicateNestedField")]
    [TestCase("EnumerationOverflow")]
    [TestCase("EnumerationLexical")]
    [TestCase("UnknownRoot")]
    [TestCase("ForeignRoot")]
    public void StandardFieldsRejectInvalidInput(string label)
    {
        var body = label switch
        {
            "DuplicateField" => "<MaxAge>1</MaxAge><MaxAge>2</MaxAge>",
            "DuplicateNestedField" => "<RequestHeader><TimeoutHint>1</TimeoutHint><TimeoutHint>2</TimeoutHint></RequestHeader>",
            "EnumerationOverflow" => "<TimestampsToReturn>2147483648</TimestampsToReturn>",
            "EnumerationLexical" => "<TimestampsToReturn>Both</TimestampsToReturn>",
            _ => ""
        };
        var name = label == "UnknownRoot" ? "UnknownService" : "ReadRequest";
        var uri = label == "ForeignRoot" ? "urn:wrong" : UaXmlNames.TypesNamespace;
        var input = Encoding.UTF8.GetBytes("<" + name + " xmlns=\"" + uri + "\">" + body + "</" + name + ">");
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.DecodeMessage(input))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }
}
