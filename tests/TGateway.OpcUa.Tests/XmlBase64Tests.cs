using System;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>通过真实 XML 读取入口验证 Base64 分块、字符节点边界、配额和返回数组的独占所有权。</summary>
public sealed class XmlBase64Tests
{
    /// <summary>四字符编码组可以跨文本、CDATA 和读取缓冲边界，后继字段不能被前一个值吞掉。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(767)]
    [TestCase(768)]
    [TestCase(769)]
    [TestCase(1023)]
    [TestCase(1024)]
    [TestCase(1025)]
    [TestCase(16384)]
    [TestCase(65536)]
    public void TextAndCdataBoundariesPreserveIndependentValues(int length)
    {
        var expected = Bytes(length);
        var text = Convert.ToBase64String(expected);
        var segments = new[] { 1, 2, 1023, 1024, 1025 };
        var content = new StringBuilder();
        for (int offset = 0, segment = 0; offset < text.Length; segment++)
        {
            var count = Math.Min(segments[segment % segments.Length], text.Length - offset);
            content.Append(segment % 2 == 0 ? "<![CDATA[" : string.Empty);
            content.Append(text, offset, count);
            content.Append(segment % 2 == 0 ? "]]>" : string.Empty);
            content.Append(" \t\r\n");
            offset += count;
        }
        var document = Document(content.ToString(), "<ByteString>AP8B</ByteString>");
        byte[]? first;
        using (var reader = new UaXmlReader(document))
        {
            Assert.That(reader.StartElement("Envelope"), Is.True);
            first = reader.ReadByteString("ByteString");
            var second = reader.ReadByteString("ByteString");
            reader.EndElement();
            reader.EnsureEnd();
            Assert.That(second, Is.EqualTo(new byte[] { 0, 255, 1 }));
        }
        Array.Fill(document, byte.MaxValue);
        _ = Read(Document(Convert.ToBase64String(Bytes(length + 1))));
        Assert.That(first, Is.EqualTo(expected));
    }

    /// <summary>非法字符、缺失编码组和跨节点的错误填充保持准确拒绝，不能被分块吞掉。</summary>
    [TestCase("A")]
    [TestCase("AA")]
    [TestCase("AAA")]
    [TestCase("=AAA")]
    [TestCase("A===")]
    [TestCase("AA=A")]
    [TestCase("AA==A")]
    [TestCase("AA==<![CDATA[AA==]]>")]
    [TestCase("AA<![CDATA[=]]>A")]
    [TestCase("AA==!")]
    [TestCase("AA\u00a0==")]
    [TestCase("AA<unexpected/>==")]
    public void InvalidLexicalContentIsRejected(string content)
    {
        var error = Assert.Throws<UaException>(() => Read(Document(content)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>读取器沿现有设置忽略注释和处理指令，它们不截断跨节点的有效编码组。</summary>
    [TestCase("AA<!--split-->==")]
    [TestCase("AA<?split value?>==")]
    [TestCase("A<![CDATA[A]]><!--split-->=<?split value?>=")]
    [TestCase("<!--before-->AA==<!--after-->")]
    public void IgnoredMarkupPreservesBase64Groups(string content)
    {
        Assert.That(Read(Document(content)), Is.EqualTo(new byte[] { 0 }));
    }

    /// <summary>独立空值、空正文和全空白正文不会读取外层的下一个兄弟值。</summary>
    [Test]
    public void NullEmptyAndWhitespaceRemainDistinct()
    {
        var body = Encoding.UTF8.GetBytes("<Envelope xmlns=\"" + UaXmlNames.TypesNamespace + "\" xmlns:xsi=\""
            + UaXmlNames.SchemaInstanceNamespace + "\"><ByteString xsi:nil=\"true\"/><ByteString/><ByteString> \t\r\n</ByteString>"
            + "<ByteString>AAAA</ByteString></Envelope>");
        using var reader = new UaXmlReader(body);
        Assert.That(reader.StartElement("Envelope"), Is.True);
        Assert.That(reader.ReadByteString("ByteString"), Is.Null);
        Assert.That(reader.ReadByteString("ByteString"), Is.Empty);
        Assert.That(reader.ReadByteString("ByteString"), Is.Empty);
        Assert.That(reader.ReadByteString("ByteString"), Is.EqualTo(new byte[3]));
        reader.EndElement();
        reader.EnsureEnd();
    }

    /// <summary>解码后字节数按精确边界校验，Base64 的文本长度不会误用作原始字节限制。</summary>
    [TestCase(1)]
    [TestCase(1025)]
    [TestCase(16384)]
    public void DecodedByteLimitUsesExactLength(int length)
    {
        var expected = Bytes(length);
        var document = Document(Convert.ToBase64String(expected));
        var messageLength = Math.Max(32768, document.Length * 4);
        Assert.That(Read(document, new UaEncodingLimits(messageLength, length)), Is.EqualTo(expected));
        var error = Assert.Throws<UaException>(() => Read(document, new UaEncodingLimits(messageLength, length - 1)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>大正文解码不再生成完整 Base64 字符串；宽松分配上限同时保留最终数组和 XML 词法器成本。</summary>
    [Test]
    public void LargeValueDoesNotMaterializeBase64Text()
    {
        const int length = 65536;
        var document = Document(Convert.ToBase64String(Bytes(length)));
        _ = Read(document);
        _ = Read(document);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var value = Read(document);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(value);
        Assert.That(value, Has.Length.EqualTo(length));
        Assert.That(allocated, Is.LessThan(length * 2L + 32768));
    }

    /// <summary>异常后的缓冲会被后继读取复用，先前交付数组仍必须保留原值。</summary>
    [Test]
    public void InvalidSuffixCannotCorruptPreviousOrNextResult()
    {
        var expected = Bytes(16384);
        var previous = Read(Document(Convert.ToBase64String(expected)));
        Assert.Throws<UaException>(() => Read(Document(Convert.ToBase64String(Bytes(12288)) + "!")));
        var next = Read(Document("AP8B"));
        Assert.That(previous, Is.EqualTo(expected));
        Assert.That(next, Is.EqualTo(new byte[] { 0, 255, 1 }));
    }

    /// <summary>不同长度输入共用非平凡字节序列，以检出字符组边界和顺序错误。</summary>
    private static byte[] Bytes(int length)
    {
        var result = new byte[length];
        for (var index = 0; index < result.Length; index++) result[index] = unchecked((byte)(index * 31 + 7));
        return result;
    }

    /// <summary>独立构造标准命名空间下的两个层次，不经被测 XML 编码器生产期望正文。</summary>
    private static byte[] Document(string content, string suffix = "") => Encoding.UTF8.GetBytes(
        "<Envelope xmlns=\"" + UaXmlNames.TypesNamespace + "\"><ByteString>" + content + "</ByteString>" + suffix + "</Envelope>");

    /// <summary>完整消费真实读取器作用域，读回结果在读取器释放后仍有效。</summary>
    private static byte[]? Read(byte[] document, UaEncodingLimits? limits = null)
    {
        using var reader = new UaXmlReader(document, limits: limits);
        if (!reader.StartElement("Envelope")) throw new InvalidOperationException("Missing test envelope.");
        var value = reader.ReadByteString("ByteString");
        reader.EndElement();
        reader.EnsureEnd();
        return value;
    }
}
