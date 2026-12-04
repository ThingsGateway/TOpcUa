using System;
using System.Buffers;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证重复名称解码仍保持内容、输入所有权和每字段独立的安全配额。</summary>
public sealed class BinaryStringTests
{
    /// <summary>空字段穿插在重复名称之间，大小写和多字节内容不能错误复用。</summary>
    [Test]
    public void MixedRepeatedNamesPreserveEveryValue()
    {
        string?[] values = ["Value.1", "Value.1", null, "", "Value.1", "value.1", "中文😀", "中文😀", "Value.1"];
        var bytes = Encode(values);
        var reader = new UaBinaryReader(bytes);
        var actual = new string?[values.Length];
        for (var index = 0; index < actual.Length; index++) actual[index] = reader.ReadString();
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(actual, Is.EqualTo(values));
    }

    /// <summary>调用方可以改写之前读取的字节，后继字段不能以该借用区的当前内容代表先前字符串。</summary>
    [Test]
    public void PreviouslyReadInputMutationCannotChangeTheNextValue()
    {
        var bytes = Encode("first", "other");
        var reader = new UaBinaryReader(bytes);
        var first = reader.ReadString();
        Encoding.UTF8.GetBytes("other", bytes.AsSpan(sizeof(int), "first".Length));
        var next = reader.ReadString();
        reader.EnsureEnd();
        Assert.That(first, Is.EqualTo("first"));
        Assert.That(next, Is.EqualTo("other"));
    }

    /// <summary>两个名称交替出现时，更早的输入被改写也不能污染后续字段。</summary>
    [Test]
    public void EarlierInputMutationCannotChangeAnAlternatingName()
    {
        var bytes = Encode("first", "middle", "other");
        var reader = new UaBinaryReader(bytes);
        var first = reader.ReadString();
        var middle = reader.ReadString();
        Encoding.UTF8.GetBytes("other", bytes.AsSpan(sizeof(int), "first".Length));
        var next = reader.ReadString();
        reader.EnsureEnd();
        Assert.That(first, Is.EqualTo("first"));
        Assert.That(middle, Is.EqualTo("middle"));
        Assert.That(next, Is.EqualTo("other"));
    }

    /// <summary>相同名称仍逐字段占用原有逻辑预算，复用字符串不能放宽恶意消息准入。</summary>
    [Test]
    public void RepeatedNamesCannotBypassTheMessageAllocationBudget()
    {
        const string name = "Name.Value";
        var bytes = Encode(name, name, name);
        var reader = new UaBinaryReader(bytes, new UaEncodingLimits(maxMessageLength: bytes.Length,
            maxByteStringLength: name.Length));
        Assert.That(reader.ReadString(), Is.EqualTo(name));
        Assert.That(reader.ReadString(), Is.EqualTo(name));
        uint? failure = null;
        try { reader.ReadString(); }
        catch (UaException exception) { failure = exception.StatusCode; }
        Assert.That(failure, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>成功读取的 ASCII 不能让相同长度的畸形 UTF-8 走过校验。</summary>
    [TestCase("FF", TestName = "FollowingUtf8_InvalidLead")]
    [TestCase("80", TestName = "FollowingUtf8_StrayContinuation")]
    [TestCase("C0", TestName = "FollowingUtf8_TruncatedSequence")]
    public void InvalidUtf8AfterAValidNameIsRejected(string invalidHex)
    {
        var bytes = Encode("A", "A");
        bytes[^1] = Convert.FromHexString(invalidHex)[0];
        var reader = new UaBinaryReader(bytes);
        Assert.That(reader.ReadString(), Is.EqualTo("A"));
        uint? failure = null;
        try { reader.ReadString(); }
        catch (UaException exception) { failure = exception.StatusCode; }
        Assert.That(failure, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>不同输入读取器交错使用时，各自的当前名称和消费位置彼此独立。</summary>
    [Test]
    public void InterleavedReadersKeepSeparateNames()
    {
        var first = new UaBinaryReader(Encode("same", "same"));
        var second = new UaBinaryReader(Encode("diff", "diff"));
        Assert.That(first.ReadString(), Is.EqualTo("same"));
        Assert.That(second.ReadString(), Is.EqualTo("diff"));
        Assert.That(first.ReadString(), Is.EqualTo("same"));
        Assert.That(second.ReadString(), Is.EqualTo("diff"));
        first.EnsureEnd();
        second.EnsureEnd();
    }

    /// <summary>内嵌零字节和长度差异属于真实名称内容，不能按终止符或前缀命中。</summary>
    [Test]
    public void LengthCaseAndEmbeddedNullRemainSignificant()
    {
        string?[] values = ["name", "Name", "name\0", "\0name", "names", "name"];
        var reader = new UaBinaryReader(Encode(values));
        foreach (var value in values) Assert.That(reader.ReadString(), Is.EqualTo(value));
        reader.EnsureEnd();
    }

    /// <summary>截断字段不能因前一名称已出现而跳过实际正文长度验证。</summary>
    [Test]
    public void TruncatedRepeatIsRejectedBeforeReusingAName()
    {
        var bytes = Encode("repeat", "repeat");
        var reader = new UaBinaryReader(bytes.AsSpan(0, bytes.Length - 1));
        Assert.That(reader.ReadString(), Is.EqualTo("repeat"));
        uint? failure = null;
        try { reader.ReadString(); }
        catch (UaException exception) { failure = exception.StatusCode; }
        Assert.That(failure, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>通过真实 Variant 数组入口解码，返回的所有文本在输入清空后仍独立有效。</summary>
    [Test]
    public void VariantStringArrayOwnsAllDecodedValues()
    {
        string?[] values = ["tag", "tag", "TAG", "中文", "中文", null, ""];
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(new UaVariant(UaBuiltInType.String, values, true));
        var bytes = buffer.WrittenSpan.ToArray();
        var reader = new UaBinaryReader(bytes);
        var result = reader.ReadVariant();
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(result.Type, Is.EqualTo(UaBuiltInType.String));
        Assert.That(result.IsArray, Is.True);
        Assert.That(result.Value, Is.EqualTo(values));
    }

    /// <summary>使用现有写入器准备多字段正文，每例另以明确期望值或错误状态核验读取结果。</summary>
    private static byte[] Encode(params string?[] values)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        foreach (var value in values) writer.WriteString(value);
        return buffer.WrittenSpan.ToArray();
    }
}
