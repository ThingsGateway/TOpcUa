using System;
using System.Text;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证名称原子化的标准复用、未知名称隔离和真实 XML 命名空间语义。</summary>
public sealed class UaXmlNameTableTests
{
    /// <summary>标准字段与任意业务名称都必须在同一消息内保持一致的引用身份。</summary>
    [TestCase("ReadRequest")]
    [TestCase("ListOfInt32")]
    [TestCase("Vendor_Only_字段")]
    public void NamesRetainIdentityAcrossStringAndCharacterInputs(string text)
    {
        var table = new UaXmlNameTable();
        var independent = new string(text.ToCharArray());
        var characters = ("_" + text + "_").ToCharArray();
        var first = table.Add(independent);
        Assert.That(table.Add(characters, 1, text.Length), Is.SameAs(first));
        Assert.That(table.Get(text), Is.SameAs(first));
        Assert.That(table.Get(characters, 1, text.Length), Is.SameAs(first));
        Assert.That(first, Is.EqualTo(text));
    }

    /// <summary>未知名称不会进入其他读取器或静态目录，大小写仍严格区分。</summary>
    [Test]
    public void UnknownNamesBelongOnlyToTheirMessage()
    {
        const string name = "Vendor_MessageOnly";
        var first = new UaXmlNameTable();
        var second = new UaXmlNameTable();
        Assert.That(first.Get(name), Is.Null);
        Assert.That(second.Get(name), Is.Null);
        var registered = first.Add(new string(name.ToCharArray()));
        Assert.That(first.Get(name), Is.SameAs(registered));
        Assert.That(second.Get(name), Is.Null);
        Assert.That(first.Get(name.ToLowerInvariant()), Is.Null);
        Assert.That(first.Get("readrequest"), Is.Null);
        Assert.That(first.Get("ReadRequest"), Is.Not.Null);
    }

    /// <summary>非法切片必须在查询前失败，不能把截断或越界输入当作有效 XML 名称。</summary>
    [TestCase(-1, 1)]
    [TestCase(0, -1)]
    [TestCase(1, 2)]
    public void InvalidCharacterRangesAreRejected(int start, int length)
    {
        var table = new UaXmlNameTable();
        var value = new[] { 'a', 'b' };
        Assert.Throws<ArgumentOutOfRangeException>(() => table.Add(value, start, length));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.Get(value, start, length));
    }

    /// <summary>任意前缀和同名外来字段仍由完整命名空间区分，不能污染已知字段分派。</summary>
    [Test]
    public void PrefixesAndUnknownNamespacesPreserveQualifiedFields()
    {
        var bytes = Encoding.UTF8.GetBytes("<u:Variant xmlns:u=\"" + UaXmlNames.TypesNamespace
            + "\" xmlns:v=\"urn:vendor:name-table\"><u:Value><u:LocalizedText>"
            + "<v:Text>ignored</v:Text><u:Locale>zh-CN</u:Locale><u:Text>设备</u:Text>"
            + "</u:LocalizedText></u:Value></u:Variant>");
        var decoded = UaXmlEncoding.DecodeVariant(bytes);
        bytes.AsSpan().Clear();
        var text = (UaLocalizedText)decoded.Value!;
        Assert.That(text.Text, Is.EqualTo("设备"));
        Assert.That(text.Locale, Is.EqualTo("zh-CN"));
    }

    /// <summary>并发读取共享标准文本但各自持有未知前缀与名称，输出保留本次消息的独占值。</summary>
    [Test]
    public void ConcurrentReadersKeepIndependentNamespaceScopes()
    {
        Parallel.For(0, 64, static index =>
        {
            var prefix = "p" + index;
            var value = "value-" + index;
            var bytes = Encoding.UTF8.GetBytes("<" + prefix + ":Variant xmlns:" + prefix + "=\""
                + UaXmlNames.TypesNamespace + "\"><" + prefix + ":Value><" + prefix + ":String>"
                + value + "</" + prefix + ":String></" + prefix + ":Value></" + prefix + ":Variant>");
            var decoded = UaXmlEncoding.DecodeVariant(bytes);
            bytes.AsSpan().Clear();
            Assert.That(decoded.Value, Is.EqualTo(value));
        });
    }
}
