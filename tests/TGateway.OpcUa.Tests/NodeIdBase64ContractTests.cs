using System;
using System.Collections.Generic;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>以既有 Convert 合同和明确载荷核对 Base64 字符、空白、padding 及最终节点所有权。</summary>
public sealed class NodeIdBase64ContractTests
{
    /// <summary>边界包含合法非规范尾位、全部允许空白、Unicode 空白及长度和 padding 错误。</summary>
    public static IEnumerable<TestCaseData> TextCases()
    {
        var cases = new (string Name, string Text)[]
        {
            ("Empty", ""), ("WhitespaceOnly", " \t\r\n"), ("PadBitsOne", "AR=="), ("PadBitsTwo", "AQJ="),
            ("InterleavedWhitespace", " \tA\rQ\n= = \n"), ("WhitespaceInsideTwo", "A Q I ="),
            ("NoBreakSpace", "AQ==\u00a0"), ("VerticalTab", "AQ==\v"), ("FormFeed", "AQ==\f"),
            ("UrlAlphabet", "__8="), ("EarlyPadding", "=AAA"), ("TrailingGroup", "AQ==AAAA"),
            ("InteriorPadding", "AQ=I"), ("OnlyPadding", "===="), ("MissingPadding", "AQI"),
            ("ExtraPadding", "AQI=="), ("PaddingAfterWhitespace", "AQ== ="), ("InvalidUnicode", "AQ中=")
        };
        foreach (var item in cases) yield return new TestCaseData(item.Text).SetName("NodeIdBase64_" + item.Name);
    }

    /// <summary>有效载荷与拒绝行为均对齐原公开 BCL 入口，不能因使用 Span 改变可接受的文本集合。</summary>
    [TestCaseSource(nameof(TextCases))]
    public void Base64AcceptanceMatchesTheExistingContract(string body)
    {
        byte[] expected;
        try { expected = Convert.FromBase64String(body); }
        catch (FormatException)
        {
            Assert.That(() => UaNodeId.Parse("ns=1;b=" + body), Throws.InstanceOf<FormatException>());
            return;
        }
        var node = UaNodeId.Parse("ns=1;b=" + body);
        Assert.That(node.Kind, Is.EqualTo(3));
        Assert.That(node.NamespaceIndex, Is.EqualTo(1));
        Assert.That(node.OpaqueIdentifier.ToArray(), Is.EqualTo(expected));
        Assert.That(node.IsNull, Is.False);
    }

    /// <summary>三种末组宽度和长租用路径保留完整字节，破坏 JSON 输入后结果仍可稳定比较和寻址。</summary>
    [TestCase(4095)]
    [TestCase(4096)]
    [TestCase(4097)]
    public void LongJsonOpaqueIdentityOwnsAllDecodedBytes(int length)
    {
        var expected = new byte[length];
        for (var index = 0; index < expected.Length; index++) expected[index] = (byte)index;
        var input = Encoding.UTF8.GetBytes("\"ns=1;b=" + Convert.ToBase64String(expected) + "\"");
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:opaque" });
        var reader = new UaJsonReader(input, context);
        var node = reader.ReadNodeId();
        reader.EnsureEnd();
        var map = new Dictionary<UaNodeId, string> { [node] = "value" };
        input.AsSpan().Fill((byte)' ');
        Assert.That(node.OpaqueIdentifier.ToArray(), Is.EqualTo(expected));
        Assert.That(map[new UaNodeId(expected.AsSpan(), 1)], Is.EqualTo("value"));
    }
}
