using System;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证JSON扩展正文直接编码时的Unicode、配额、所有权和分配边界。</summary>
public sealed class JsonExtensionBodyTests
{
    /// <summary>原始与转义正文都恢复精确UTF8内容，返回数组独立于输入和后续解码。</summary>
    [TestCase("null", null)]
    [TestCase("\"\"", "")]
    [TestCase("\"<v>plain text</v>\"", "<v>plain text</v>")]
    [TestCase("\"<v>中文🙂</v>\"", "<v>中文🙂</v>")]
    [TestCase("\"\\u003Cv>\\u4e2d\\u6587\\ud83d\\ude42\\u003C/v>\"", "<v>中文🙂</v>")]
    [TestCase("\"<v a=\\\"b\\\">\\\\\\n\\r\\t\\u0000</v>\"", "<v a=\"b\">\\\n\r\t\0</v>")]
    public void XmlDecodingPreservesContentAndOwnership(string jsonBody, string? expected)
    {
        var input = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"i=999999\",\"UaEncoding\":2,\"UaBody\":" + jsonBody + "}");
        var first = DecodeXml(input);
        var second = DecodeXml(input);
        Array.Fill(input, byte.MaxValue);
        Assert.That(first.Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Xml));
        Assert.That(first.EncodingId, Is.EqualTo(new UaNodeId(999999)));
        Assert.That(first.Body, Is.EqualTo(expected == null ? null : Encoding.UTF8.GetBytes(expected)));
        if (first.Body is { Length: > 0 })
        {
            Assert.That(first.Body, Is.Not.SameAs(second.Body));
            Array.Fill(first.Body, byte.MaxValue);
            Assert.That(second.Body, Is.EqualTo(Encoding.UTF8.GetBytes(expected!)));
        }
    }

    /// <summary>直接写入UTF8正文仍按JSON规则转义，调用结束不改写源数组。</summary>
    [TestCase(null)]
    [TestCase("")]
    [TestCase("<v>中文🙂</v>")]
    [TestCase("<v a=\"b\">\\\n\r\t\0</v>")]
    public void XmlEncodingPreservesJsonStringSemantics(string? text)
    {
        var body = text == null ? null : Encoding.UTF8.GetBytes(text);
        var encoded = EncodeXml(body);
        Assert.That(body, Is.EqualTo(text == null ? null : Encoding.UTF8.GetBytes(text)));
        if (body != null) Array.Fill(body, byte.MaxValue);
        using var document = JsonDocument.Parse(encoded);
        Assert.That(document.RootElement.GetProperty("UaBody").GetString(), Is.EqualTo(text));
        Assert.That(document.RootElement.GetProperty("UaEncoding").GetByte(), Is.EqualTo(2));
    }

    /// <summary>非法UTF8及孤立代理项继续返回协议错误，不允许词法器替换为有效文本。</summary>
    [TestCase("C328")]
    [TestCase("C080")]
    [TestCase("EDA080")]
    public void InvalidUtf8BodiesAreRejected(string hex)
    {
        var body = Convert.FromHexString(hex);
        Assert.That(Assert.Throws<UaException>(() => EncodeXml(body))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
        var prefix = "{\"UaEncoding\":2,\"UaBody\":\""u8;
        var input = new byte[prefix.Length + body.Length + 2];
        prefix.CopyTo(input);
        body.CopyTo(input, prefix.Length);
        "\"}"u8.CopyTo(input.AsSpan(prefix.Length + body.Length));
        Assert.That(Assert.Throws<UaException>(() => DecodeXml(input))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>转义后的孤立代理项也必须拒绝，失败后的下一次解码继续使用独立缓冲。</summary>
    [TestCase("\\ud800")]
    [TestCase("\\udc00")]
    public void UnpairedSurrogatesAreRejected(string body)
    {
        var input = Encoding.UTF8.GetBytes("{\"UaEncoding\":2,\"UaBody\":\"" + new string('x', 1024) + body + "\"}");
        Assert.That(Assert.Throws<UaException>(() => DecodeXml(input))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var valid = Encoding.UTF8.GetBytes("{\"UaEncoding\":2,\"UaBody\":\"" + new string('y', 1024) + "\"}");
        Assert.That(DecodeXml(valid).Body, Is.EqualTo(Encoding.UTF8.GetBytes(new string('y', 1024))));
    }

    /// <summary>字段上限按UTF8字节检查，正好达到上限与少一字节的两侧行为保持一致。</summary>
    [Test]
    public void XmlBodiesRespectExactUtf8Quota()
    {
        var body = "中文文字"u8.ToArray();
        var input = "{\"UaEncoding\":2,\"UaBody\":\"\\u4e2d\\u6587\\u6587\\u5b57\"}"u8.ToArray();
        var exact = new UaEncodingLimits(1024, body.Length);
        var shortLimit = new UaEncodingLimits(1024, body.Length - 1);
        Assert.That(DecodeXml(input, exact).Body, Is.EqualTo(body));
        Assert.That(Assert.Throws<UaException>(() => DecodeXml(input, shortLimit))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(EncodeXml(body, exact), Is.Not.Empty);
        Assert.That(Assert.Throws<UaException>(() => EncodeXml(body, shortLimit))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>省去中间字符串仍保留共享文本与字节预算，不能使既有累计上限失效。</summary>
    [Test]
    public void XmlDecodingRetainsCumulativeAllocationQuota()
    {
        var input = Encoding.UTF8.GetBytes("{\"UaEncoding\":2,\"UaBody\":\"" + new string('x', 1000) + "\"}");
        Assert.That(Assert.Throws<UaException>(() => DecodeXml(input, new UaEncodingLimits(2048, 1024)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>大正文只保留最终独占数组的成本，预算能检出重新引入完整UTF16中间字符串。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void XmlBodiesAvoidIntermediateStringAllocations(bool encode)
    {
        const int repetitions = 32;
        var expected = new string('x', 8192);
        var body = Encoding.UTF8.GetBytes(expected);
        var input = Encoding.UTF8.GetBytes("{\"UaEncoding\":2,\"UaBody\":\"" + expected + "\"}");
        byte[]? last = null;
        for (var index = 0; index < 16; index++) last = encode ? EncodeXml(body) : DecodeXml(input).Body;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < repetitions; index++) last = encode ? EncodeXml(body) : DecodeXml(input).Body;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan((body.Length + 2048L) * repetitions));
        if (encode)
        {
            using var document = JsonDocument.Parse(last!);
            Assert.That(document.RootElement.GetProperty("UaBody").GetString(), Is.EqualTo(expected));
        }
        else
            Assert.That(last, Is.EqualTo(body));
    }

    /// <summary>密集空ByteString不产生逐元素数组，null与后续非空值继续按原线序读取。</summary>
    [Test]
    [NonParallelizable]
    public void EmptyByteStringsAvoidPerElementArrays()
    {
        const int count = 1024;
        var input = Encoding.UTF8.GetBytes("[null," + string.Concat(System.Linq.Enumerable.Repeat("\"\",", count)) + "\"AQ==\"]");
        _ = DecodeEmptyByteStrings(input, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var last = DecodeEmptyByteStrings(input, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(last, Is.EqualTo(new byte[] { 1 }));
        Assert.That(allocated, Is.LessThan(1024));
    }

    /// <summary>按已声明元素个数读取空字节串，最后的非空值证明读取位置未被空值分支改变。</summary>
    private static byte[]? DecodeEmptyByteStrings(byte[] input, int count)
    {
        var reader = new UaJsonReader(input);
        if (reader.ReadArrayLength(IntPtr.Size) != count + 2 || reader.ReadByteString() != null)
            throw new InvalidOperationException("Unexpected array or null value.");
        for (var index = 0; index < count; index++)
            if (reader.ReadByteString() is not { Length: 0 }) throw new InvalidOperationException("Expected an empty byte string.");
        var last = reader.ReadByteString();
        reader.EndArray();
        reader.EnsureEnd();
        return last;
    }

    /// <summary>通过正式扩展对象入口完整解码，不借用返回后可能被改写的输入。</summary>
    private static UaExtensionObject DecodeXml(byte[] input, UaEncodingLimits? limits = null)
    {
        var reader = new UaJsonReader(input, limits: limits);
        var value = reader.ReadExtensionObject();
        reader.EnsureEnd();
        return value;
    }

    /// <summary>使用未知数字类型身份保留XML信封，包含编码器的最终独占副本成本。</summary>
    private static byte[] EncodeXml(byte[]? body, UaEncodingLimits? limits = null)
    {
        using var writer = new UaJsonWriter(limits: limits);
        writer.WriteExtensionObject(new UaExtensionObject(new UaNodeId(999999), (byte)UaExtensionObjectEncodings.Xml, body));
        return writer.GetEncodedBytes();
    }
}
