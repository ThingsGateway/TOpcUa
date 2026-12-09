using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>内联 XML 使用原始解析器完成一次读取，验证完整正文、配额及后续字段位置。</summary>
public sealed class XmlBodyDecodingTests
{
    /// <summary>以独立 BCL 输出为基准，保持命名空间、CDATA、实体和大文本复制行为。</summary>
    [TestCase("<x />")]
    [TestCase("<x></x>")]
    [TestCase("<x> a<![CDATA[<&]]>温😀&amp;&#xD; </x>")]
    [TestCase("<x xmlns=\"urn:x\" xml:space=\"preserve\">  <y a=\"&quot;&amp;&lt;\">尾</y> </x>")]
    [TestCase("<p:x q:a=\"1\"><q:y/><p:z/></p:x>")]
    [TestCase("<x xmlns=\"\"><y xmlns=\"urn:y\"><z xmlns=\"\"/></y></x>")]
    [TestCase("<x><!--ignored--><?ignored value?><y>v</y></x>")]
    public void InlineBodyMatchesTheOriginalXmlReader(string body)
    {
        var document = Wrap(body);
        var expected = OriginalBody(document);
        var input = Encoding.UTF8.GetBytes(document);
        using var reader = new UaXmlReader(input);
        Assert.That(reader.StartElement("Root"), Is.True);
        var actual = reader.ReadXmlElement("Body");
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(reader.ReadInt32("Tail"), Is.EqualTo(17));
        reader.EndElement();
        reader.EnsureEnd();
        Array.Clear(input);
        Assert.That(actual, Is.EqualTo(expected));
    }

    /// <summary>分块文本大小跨过 BCL 复制缓冲，不能截断或重复消费字符。</summary>
    [Test]
    public void LargeTextAndAttributesRemainComplete()
    {
        var text = string.Concat(Enumerable.Repeat("温😀&<>\r\n", 1800));
        var attribute = new string('a', 6000);
        var body = "<x a=\"" + attribute + "\"><![CDATA[" + text + "]]><y>tail</y></x>";
        var document = Wrap(body);
        using var reader = new UaXmlReader(Encoding.UTF8.GetBytes(document));
        reader.StartElement("Root");
        Assert.That(reader.ReadXmlElement("Body"), Is.EqualTo(OriginalBody(document)));
        Assert.That(reader.ReadInt32("Tail"), Is.EqualTo(17));
        reader.EndElement();
        reader.EnsureEnd();
    }

    /// <summary>正文根与内部节点的真实深度包含外层包装，精确边界可以通过而下一层必须拒绝。</summary>
    [TestCase("<x><y><z /></y></x>", 5)]
    [TestCase("<x><y><z>text</z></y></x>", 5)]
    [TestCase("<x><y><z a=\"value\" /></y></x>", 5)]
    [TestCase("<x />", 3)]
    public void AbsoluteDepthIsCheckedDuringBodyCopy(string body, int depth)
    {
        var input = Encoding.UTF8.GetBytes(Wrap(body));
        using (var reader = new UaXmlReader(input, limits: Limits(depth)))
        {
            reader.StartElement("Root");
            Assert.That(reader.ReadXmlElement("Body"), Is.Not.Empty);
            Assert.That(reader.ReadInt32("Tail"), Is.EqualTo(17));
            reader.EndElement();
            reader.EnsureEnd();
        }
        using var limited = new UaXmlReader(input, limits: Limits(depth - 1));
        limited.StartElement("Root");
        var error = Assert.Throws<UaException>(() => limited.ReadXmlElement("Body"));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>同一消息复用正文视图时，空、非空及 nil 字段不能覆盖彼此或吞掉兄弟字段。</summary>
    [Test]
    public void ConsecutiveBodiesKeepPresenceAndSiblingPosition()
    {
        var document = "<Root xmlns=\"" + UaXmlNames.TypesNamespace + "\" xmlns:xsi=\"" + UaXmlNames.SchemaInstanceNamespace
            + "\"><Body><x xmlns=\"urn:one\">one</x></Body><Body/><Body xsi:nil=\"true\"/><Body><y xmlns=\"urn:two\">two</y></Body><Tail>17</Tail></Root>";
        using var reader = new UaXmlReader(Encoding.UTF8.GetBytes(document));
        reader.StartElement("Root");
        var first = reader.ReadXmlElement("Body");
        Assert.That(reader.ReadXmlElement("Body"), Is.Null);
        Assert.That(reader.ReadXmlElement("Body"), Is.Null);
        var last = reader.ReadXmlElement("Body");
        Assert.That(first, Is.EqualTo("<x xmlns=\"urn:one\">one</x>"));
        Assert.That(last, Is.EqualTo("<y xmlns=\"urn:two\">two</y>"));
        Assert.That(reader.ReadInt32("Tail"), Is.EqualTo(17));
        reader.EndElement();
        reader.EnsureEnd();
        Assert.That(first, Is.EqualTo("<x xmlns=\"urn:one\">one</x>"));
    }

    /// <summary>格式错误必须仍为解码错误，不能因移除二次解析而交付部分正文。</summary>
    [TestCase("<x><y></x>")]
    [TestCase("<x>&unknown;</x>")]
    [TestCase("<x a=\"1\" a=\"2\" />")]
    [TestCase("<x><q:unknown xmlns:q=\"\" /></x>")]
    [TestCase("<x>\u0001</x>", TestName = "MalformedAndMultipleBodiesAreRejected_ControlCharacter")]
    [TestCase("<x/><y/>")]
    public void MalformedAndMultipleBodiesAreRejected(string body)
    {
        using var reader = new UaXmlReader(Encoding.UTF8.GetBytes(Wrap(body)));
        reader.StartElement("Root");
        var error = Assert.Throws<UaException>(() => reader.ReadXmlElement("Body"));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>DTD 和外部实体禁令在原始读取器创建后仍覆盖全部内联正文。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void EntitiesCannotBeEnabledByBodyExtraction(bool external)
    {
        var declaration = external ? "<!DOCTYPE Root [<!ENTITY secret SYSTEM 'file:///unavailable-xml-body'>]>"
            : "<!DOCTYPE Root [<!ENTITY secret 'value'>]>";
        using var reader = new UaXmlReader(Encoding.UTF8.GetBytes(declaration + Wrap("<x>&secret;</x>")));
        var error = Assert.Throws<UaException>(() => reader.StartElement("Root"));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>多字节正文按 UTF-8 长度执行精确字段边界，字符数量不能代替字节预算。</summary>
    [Test]
    public void Utf8BodyLengthHasAnExactBoundary()
    {
        var document = Wrap("<x xmlns=\"urn:x\">温😀</x>");
        var input = Encoding.UTF8.GetBytes(document);
        var size = Encoding.UTF8.GetByteCount(OriginalBody(document));
        using (var reader = new UaXmlReader(input, limits: new UaEncodingLimits(4096, size)))
        {
            reader.StartElement("Root");
            Assert.That(reader.ReadXmlElement("Body"), Is.Not.Empty);
            Assert.That(reader.ReadInt32("Tail"), Is.EqualTo(17));
            reader.EndElement();
            reader.EnsureEnd();
        }
        using var limited = new UaXmlReader(input, limits: new UaEncodingLimits(4096, size - 1));
        limited.StartElement("Root");
        Assert.That(Assert.Throws<UaException>(() => limited.ReadXmlElement("Body"))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>同一个原始正文被重复读取仍扣除各自独占字符串预算，不因视图复用获得新预算。</summary>
    [Test]
    public void RepeatedBodiesKeepTheCumulativeAllocationQuota()
    {
        var body = "<x xmlns=\"urn:quota\">" + new string('a', 1200) + "</x>";
        var document = "<Root xmlns=\"" + UaXmlNames.TypesNamespace + "\">" + string.Concat(Enumerable.Repeat("<Body>" + body + "</Body>", 3)) + "</Root>";
        var bytes = Encoding.UTF8.GetBytes(document);
        using var reader = new UaXmlReader(bytes, limits: new UaEncodingLimits(bytes.Length, bytes.Length));
        reader.StartElement("Root");
        Assert.That(reader.ReadXmlElement("Body"), Is.EqualTo(body));
        Assert.That(Assert.Throws<UaException>(() => reader.ReadXmlElement("Body"))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>数组热点采用真实公开解码入口，分配预算阻止每个元素重新创建 XML 解析器。</summary>
    [Test]
    [NonParallelizable]
    public void BodyArraysAvoidPerElementReparsing()
    {
        const int count = 1024;
        const long budget = 5 * 1024 * 1024;
        var body = "<ListOfXmlElement>" + string.Concat(Enumerable.Repeat("<XmlElement><x xmlns=\"urn:values\">温😀</x></XmlElement>", count)) + "</ListOfXmlElement>";
        var document = "<Variant xmlns=\"" + UaXmlNames.TypesNamespace + "\"><Value>" + body + "</Value></Variant>";
        var bytes = Encoding.UTF8.GetBytes(document);
        _ = UaXmlEncoding.DecodeVariant(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = UaXmlEncoding.DecodeVariant(bytes);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result.Type, Is.EqualTo(UaBuiltInType.XmlElement));
        Assert.That(result.IsArray, Is.True);
        Assert.That(result.Value, Is.EqualTo(Enumerable.Repeat("<x xmlns=\"urn:values\">温😀</x>", count).ToArray()));
        Assert.That(allocated, Is.LessThan(budget), $"XML body array decoding allocated {allocated} bytes.");
    }

    /// <summary>未知扩展正文保留 XML 编码和独占 UTF-8 字节，视图复用不能改变对象身份。</summary>
    [Test]
    public void UnknownExtensionBodyRemainsIndependent()
    {
        const string body = "<u:Payload xmlns:u=\"urn:unknown\"><u:Value>温😀</u:Value></u:Payload>";
        var document = "<ExtensionObject xmlns=\"" + UaXmlNames.TypesNamespace + "\"><TypeId><Identifier>ns=1;s=custom-body</Identifier></TypeId><Body>"
            + body + "</Body></ExtensionObject>";
        var bytes = Encoding.UTF8.GetBytes(document);
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:unknown" });
        using var reader = new UaXmlReader(bytes, context);
        var result = reader.ReadExtensionObject("ExtensionObject");
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(result.EncodingId, Is.EqualTo(new UaNodeId("custom-body", 1)));
        Assert.That(result.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Xml));
        Assert.That(Encoding.UTF8.GetString(result.Body!), Is.EqualTo(body));
    }

    /// <summary>完整包装提供继承前缀和兄弟字段，检出正文复制后的光标偏移。</summary>
    private static string Wrap(string body) => "<Root xmlns=\"" + UaXmlNames.TypesNamespace
        + "\" xmlns:p=\"urn:prefix\" xmlns:q=\"urn:attribute\"><Body>" + body + "</Body><Tail>17</Tail></Root>";

    /// <summary>只在断言准备阶段用原生 XmlReader 生成既有词法输出。</summary>
    private static string OriginalBody(string document)
    {
        using var source = new StringReader(document);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        reader.MoveToContent();
        reader.ReadStartElement("Root", UaXmlNames.TypesNamespace);
        reader.ReadStartElement("Body", UaXmlNames.TypesNamespace);
        reader.MoveToContent();
        return reader.ReadOuterXml();
    }

    /// <summary>测试只调整深度，其余预算足以完整物化当前正文。</summary>
    private static UaEncodingLimits Limits(int depth) => new(4096, 4096, 100, depth);
}
