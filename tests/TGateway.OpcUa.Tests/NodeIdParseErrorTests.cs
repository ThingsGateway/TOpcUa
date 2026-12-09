using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>用官方固定语料检查解析结果与稳定失败分类，不依赖异常英文消息。</summary>
public sealed class NodeIdParseErrorTests
{
    /// <summary>语料保留官方原始输入、结果和本库更细的原因；参数身份按固定序号保持唯一。</summary>
    public static IEnumerable<TestCaseData> Cases()
    {
        using var stream = typeof(NodeIdParseErrorTests).Assembly.GetManifestResourceStream("official-nodeid-parse.json")!;
        using var document = JsonDocument.Parse(stream);
        var index = 0;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var text = item.GetProperty("text").GetString();
            if (text == null) continue;
            var error = item.GetProperty("expectedError").GetString();
            yield return new TestCaseData(text, item.GetProperty("canonical").GetString(), error)
                .SetName("NodeIdParseCorpus_" + index++);
        }
    }

    /// <summary>有效文本保持旧规范化与所有权规则，非法文本返回明确原因并仍属于格式异常。</summary>
    [TestCaseSource(nameof(Cases))]
    public void PublicParserPreservesValuesAndClassifiesFailures(string text, string? canonical, string? error)
    {
        if (error == null)
        {
            var value = UaNodeId.Parse(text);
            Assert.That(value.ToString(), Is.EqualTo(canonical));
            Assert.That(UaNodeId.Parse(value.ToString()), Is.EqualTo(value));
            return;
        }
        var failure = Assert.Throws<UaNodeIdParseException>(() => UaNodeId.Parse(text))!;
        Assert.That(failure, Is.InstanceOf<FormatException>());
        Assert.That(failure.Error, Is.EqualTo(Enum.Parse<UaNodeIdParseError>(error)));
    }

    /// <summary>空对象仍按公开参数合同拒绝，不把调用错误伪装成某一种文本格式错误。</summary>
    [Test]
    public void NullArgumentRemainsAnArgumentFailure()
    {
        Assert.That(() => UaNodeId.Parse(null!), Throws.TypeOf<ArgumentNullException>());
    }

    /// <summary>JSON解码继续将底层格式拒绝映射成协议状态，不泄露新的异常类型。</summary>
    [TestCase("i=-1")]
    [TestCase("g=not-a-guid")]
    [TestCase("b=A?")]
    [TestCase("not a NodeId")]
    public void ProtocolReaderStillReportsBadDecoding(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(text));
        var failure = Assert.Throws<UaException>(() =>
        {
            var reader = new UaJsonReader(bytes);
            _ = reader.ReadNodeId();
        })!;
        Assert.That(failure.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }
}
