using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// XML 字典读取只处理有界声明，验证独占正文、QName、错误语法和不编译外部依赖的边界。
/// </summary>
public sealed class XmlDictionaryTests
{
    /// <summary>
    /// 未提供的外部导入和未解析类型引用可以作为声明保留，不能触发文件读取或 XSD 编译。
    /// </summary>
    private const string Schema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:t="urn:test:xml:schema"
          xmlns:missing="urn:test:xml:unresolved" targetNamespace="urn:test:xml:schema" elementFormDefault="qualified">
          <xs:import namespace="urn:test:xml:unresolved" schemaLocation="file:///never-open-opcua-schema.xsd"/>
          <xs:complexType name="Packet"><xs:sequence><xs:element name="Value" type="missing:Value"/></xs:sequence></xs:complexType>
          <xs:element name="Packet" type="t:Packet" nillable="true"/>
        </xs:schema>
        """;

    /// <summary>
    /// 输入和返回文本被覆写后后继提取仍保持准确声明，根属性、QName 和导入也保持可解释。
    /// </summary>
    [Test]
    public void DeclarationsAndImportsOwnTheirTextWithoutCompilingReferences()
    {
        var bytes = Encoding.UTF8.GetBytes(Schema);
        var dictionary = UaXmlTypeDictionary.Parse(bytes);
        Array.Fill(bytes, (byte)' ');
        Assert.That(dictionary.NamespaceUri, Is.EqualTo("urn:test:xml:schema"));
        Assert.That(dictionary.TypeNames, Is.EqualTo(new[] { "Packet" }));
        Assert.That(dictionary.ElementNames, Is.EqualTo(new[] { "Packet" }));
        Assert.That(dictionary.Imports.Single().NamespaceUri, Is.EqualTo("urn:test:xml:unresolved"));
        Assert.That(dictionary.Imports.Single().Location, Is.EqualTo("file:///never-open-opcua-schema.xsd"));
        var extracted = dictionary.GetSchema("Packet")!;
        XNamespace ns = UaXmlTypeDictionary.SchemaNamespace;
        var root = XElement.Parse(Encoding.UTF8.GetString(extracted));
        Assert.That(root.Attribute("targetNamespace")!.Value, Is.EqualTo(dictionary.NamespaceUri));
        Assert.That(root.GetNamespaceOfPrefix("t")!.NamespaceName, Is.EqualTo(dictionary.NamespaceUri));
        Assert.That(root.Elements(ns + "complexType").Single().Attribute("name")!.Value, Is.EqualTo("Packet"));
        Assert.That(root.Elements(ns + "element").Single().Attribute("type")!.Value, Is.EqualTo("t:Packet"));
        Assert.That(root.Elements(ns + "import").Single().Attribute("schemaLocation")!.Value,
            Is.EqualTo("file:///never-open-opcua-schema.xsd"));
        Assert.That(dictionary.GetSchema("Missing"), Is.Null);
        Assert.That(UaXmlTypeDictionary.Parse(extracted).TypeNames, Is.EqualTo(dictionary.TypeNames));
        Array.Fill(extracted, (byte)' ');
        Assert.That(Encoding.UTF8.GetString(dictionary.GetSchema()!), Is.EqualTo(Schema));
    }

    /// <summary>
    /// 畸形、DTD、符号空间重复和错误声明都拒绝，后继独立输入不会继承失败状态。
    /// </summary>
    [TestCase("root", TestName = "XmlDictionary_RejectsWrongSchemaRoot")]
    [TestCase("duplicateType", TestName = "XmlDictionary_RejectsDuplicateTypeSymbol")]
    [TestCase("duplicateElement", TestName = "XmlDictionary_RejectsDuplicateElementSymbol")]
    [TestCase("name", TestName = "XmlDictionary_RejectsInvalidDeclarationName")]
    [TestCase("namespace", TestName = "XmlDictionary_RejectsRelativeTargetNamespace")]
    [TestCase("declaration", TestName = "XmlDictionary_RejectsInvalidSchemaGrammar")]
    [TestCase("dtd", TestName = "XmlDictionary_RejectsExternalEntity")]
    [TestCase("tail", TestName = "XmlDictionary_RejectsTrailingRoot")]
    public void InvalidDeclarationsRejectAndAllowLaterParsing(string scenario)
    {
        var text = scenario switch
        {
            "root" => Schema.Replace("xs:schema", "xs:document", StringComparison.Ordinal),
            "duplicateType" => Schema.Replace("</xs:schema>", "<xs:simpleType name=\"Packet\"><xs:restriction base=\"xs:string\"/></xs:simpleType></xs:schema>", StringComparison.Ordinal),
            "duplicateElement" => Schema.Replace("</xs:schema>", "<xs:element name=\"Packet\" type=\"xs:string\"/></xs:schema>", StringComparison.Ordinal),
            "name" => Schema.Replace("name=\"Packet\"", "name=\"Invalid Name\"", StringComparison.Ordinal),
            "namespace" => Schema.Replace("targetNamespace=\"urn:test:xml:schema\"", "targetNamespace=\"relative\"", StringComparison.Ordinal),
            "declaration" => Schema.Replace("<xs:sequence>", "<xs:unknown>", StringComparison.Ordinal).Replace("</xs:sequence>", "</xs:unknown>", StringComparison.Ordinal),
            "dtd" => "<!DOCTYPE schema [<!ENTITY external SYSTEM 'file:///never-open'>]>" + Schema,
            "tail" => Schema + "<other/>",
            _ => throw new InvalidOperationException("Unknown XML dictionary rejection scenario.")
        };
        Assert.That(Assert.Throws<UaException>(() => UaXmlTypeDictionary.Parse(Encoding.UTF8.GetBytes(text)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(UaXmlTypeDictionary.Parse(Encoding.UTF8.GetBytes(Schema)).GetSchema("Packet"), Is.Not.Empty);
    }

    /// <summary>
    /// 字节、声明数量及 XML 深度分别验证精确边界，相邻失败和取消不会影响后继合法输入。
    /// </summary>
    [Test]
    public void ByteDeclarationAndDepthQuotasUseExactBoundaries()
    {
        var bytes = Encoding.UTF8.GetBytes(Schema);
        foreach (var margin in new[] { 0, 1 })
            Assert.That(UaXmlTypeDictionary.Parse(bytes, new UaEncodingLimits(bytes.Length + margin, bytes.Length + margin, 3, 4))
                .TypeNames, Is.EqualTo(new[] { "Packet" }));
        Assert.That(Assert.Throws<UaException>(() => UaXmlTypeDictionary.Parse(bytes,
            new UaEncodingLimits(bytes.Length, bytes.Length - 1, 3, 4)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaXmlTypeDictionary.Parse(bytes,
            new UaEncodingLimits(bytes.Length, bytes.Length, 2, 4)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaXmlTypeDictionary.Parse(bytes,
            new UaEncodingLimits(bytes.Length, bytes.Length, 3, 3)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => UaXmlTypeDictionary.Parse(bytes, cancellationToken: canceled.Token));
        Assert.That(UaXmlTypeDictionary.Parse(bytes).GetSchema(), Is.EqualTo(bytes).And.Not.SameAs(bytes));
    }
}
