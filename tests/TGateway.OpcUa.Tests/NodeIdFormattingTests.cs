using System;
using System.Globalization;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 节点文本保持可交换的规范形式，完整输出只需要自身字符串的存储。
/// </summary>
public sealed class NodeIdFormattingTests
{
    /// <summary>
    /// 覆盖省略零命名空间、数值边界、Unicode、GUID 大小写以及 Base64 填充。
    /// </summary>
    [TestCase("ns=0;i=0", "i=0")]
    [TestCase("ns=65535;i=4294967295", "ns=65535;i=4294967295")]
    [TestCase("ns=7;s=设备;A=1\n🙂", "ns=7;s=设备;A=1\n🙂")]
    [TestCase("ns=0;s=", "s=")]
    [TestCase("ns=9;s=", "ns=9;s=")]
    [TestCase("ns=0;g=00112233-4455-6677-8899-AABBCCDDEEFF", "g=00112233-4455-6677-8899-aabbccddeeff")]
    [TestCase("ns=65535;g=00112233-4455-6677-8899-AABBCCDDEEFF", "ns=65535;g=00112233-4455-6677-8899-aabbccddeeff")]
    [TestCase("ns=0;b=", "b=")]
    [TestCase("ns=9;b=", "ns=9;b=")]
    [TestCase("ns=0;b=AQ==", "b=AQ==")]
    [TestCase("ns=9;b=AQI=", "ns=9;b=AQI=")]
    [TestCase("ns=65535;b= A Q L/ ", "ns=65535;b=AQL/")]
    public void CanonicalTextPreservesIdentity(string input, string expected)
    {
        var node = UaNodeId.Parse(input);
        var actual = node.ToString();
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(UaNodeId.Parse(actual), Is.EqualTo(node));
    }

    /// <summary>
    /// 数字和 GUID 的线上形式保持不变文化，格式化不能依赖当前线程的数字符号。
    /// </summary>
    [TestCase("ar-SA")]
    [TestCase("fa-IR")]
    [TestCase("tr-TR")]
    public void FormattingUsesInvariantCulture(string cultureName)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            Assert.That(new UaNodeId(uint.MaxValue, ushort.MaxValue).ToString(), Is.EqualTo("ns=65535;i=4294967295"));
            Assert.That(new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 9).ToString(),
                Is.EqualTo("ns=9;g=00112233-4455-6677-8899-aabbccddeeff"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    /// <summary>
    /// Base64 的三字节分组、尾部填充与大正文在不同前缀长度下均必须完全写入结果。
    /// </summary>
    [TestCase(0, (ushort)0)]
    [TestCase(1, (ushort)0)]
    [TestCase(2, (ushort)0)]
    [TestCase(3, (ushort)0)]
    [TestCase(4, ushort.MaxValue)]
    [TestCase(1024, (ushort)0)]
    [TestCase(1025, ushort.MaxValue)]
    [TestCase(16384, ushort.MaxValue)]
    public void OpaqueFormattingWritesEveryByte(int length, ushort namespaceIndex)
    {
        var bytes = new byte[length];
        for (var index = 0; index < bytes.Length; index++)
            bytes[index] = unchecked((byte)(index * 37));
        var node = new UaNodeId(bytes, namespaceIndex);
        var prefix = namespaceIndex == 0 ? "b=" : "ns=65535;b=";
        var expected = prefix + Convert.ToBase64String(bytes);
        Array.Fill(bytes, byte.MaxValue);

        var result = node.ToString();
        Assert.That(result, Is.EqualTo(expected));
        Assert.That(UaNodeId.Parse(result), Is.EqualTo(node));
    }

    /// <summary>
    /// URI 输出调用标识正文格式化，必须保留原始字节和上下文命名空间身份。
    /// </summary>
    [TestCase(1)]
    [TestCase(1024)]
    public void OpaqueFormattingPreservesContextIdentity(int length)
    {
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:Device;Model" });
        var node = new UaNodeId(new byte[length], 1);
        var text = context.FormatNodeId(node);
        Assert.That(text, Is.EqualTo("nsu=urn:Device%3BModel;b=" + Convert.ToBase64String(new byte[length])));
        Assert.That(context.ParseNodeId(text), Is.EqualTo(node));
    }

    /// <summary>
    /// 真实格式化与同长度独占字符串比较分配，阻止临时数值文本和前缀副本回到热路径。
    /// </summary>
    [TestCase("i=4294967295")]
    [TestCase("ns=65535;i=4294967295")]
    [TestCase("ns=9;s=设备;A=1🙂")]
    [TestCase("g=00112233-4455-6677-8899-aabbccddeeff")]
    [TestCase("ns=65535;g=00112233-4455-6677-8899-aabbccddeeff")]
    [TestCase("b=AQL/")]
    [TestCase("ns=1;b=AQL/")]
    [TestCase("ns=9;b=AQL/")]
    [TestCase("ns=10;b=AQL/")]
    [TestCase("ns=99;b=AQL/")]
    [TestCase("ns=100;b=AQL/")]
    [TestCase("ns=999;b=AQL/")]
    [TestCase("ns=1000;b=AQL/")]
    [TestCase("ns=9999;b=AQL/")]
    [TestCase("ns=10000;b=AQL/")]
    [TestCase("ns=65535;b=AQL/")]
    public void FormattingAllocatesOnlyTheReturnedString(string text)
    {
        const int iterations = 1024;
        const int allowanceBytes = 1024;
        var node = UaNodeId.Parse(text);
        for (var index = 0; index < 128; index++)
        {
            _ = node.ToString();
            GC.KeepAlive(new string('x', text.Length));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
        {
            GC.KeepAlive(new string('x', text.Length));
        }
        var outputBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        var characters = 0;
        string? last = null;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
        {
            last = node.ToString();
            characters += last.Length;
        }
        var actualBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        TestContext.Out.WriteLine($"Formatting allocation: {actualBytes}; returned string allocation: {outputBytes}.");
        Assert.That(last, Is.EqualTo(text));
        Assert.That(characters, Is.EqualTo(iterations * text.Length));
        Assert.That(actualBytes, Is.LessThanOrEqualTo(outputBytes + allowanceBytes));
    }
}
