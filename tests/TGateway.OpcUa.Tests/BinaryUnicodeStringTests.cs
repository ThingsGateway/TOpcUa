using System;
using System.Buffers;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 重复 Unicode 名称保持严格字节解码、独立输入所有权和原有逐字段配额。
/// </summary>
public sealed class BinaryUnicodeStringTests
{
    /// <summary>
    /// 各种非 ASCII 字符的重复解码只保留首个名称，防止批量节点每次重新创建相同字符串。
    /// </summary>
    [TestCase("设备.温度😀")]
    [TestCase("café")]
    [TestCase("cafe\u0301")]
    [TestCase("العربية")]
    [TestCase("节点\0数据")]
    public void RepeatedUnicodeNamesRemainWithinAllocationBudget(string name)
    {
        const int count = 4096;
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < count; index++)
            writer.WriteString(name);
        var bytes = buffer.WrittenSpan.ToArray();
        var warmup = new UaBinaryReader(bytes);
        for (var index = 0; index < count; index++)
            _ = warmup.ReadString();

        var reader = new UaBinaryReader(bytes);
        string? actual = null;
        var characters = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++)
        {
            actual = reader.ReadString();
            characters += actual!.Length;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(actual, Is.EqualTo(name));
        Assert.That(characters, Is.EqualTo(count * name.Length));
        Assert.That(allocated, Is.LessThanOrEqualTo(4096), $"Repeated Unicode decoding allocated {allocated} bytes.");
    }

    /// <summary>
    /// 代理对跨过分段边界时仍完整匹配，长文本的缓冲大小不随输入长度增长。
    /// </summary>
    [TestCase(1)]
    [TestCase(126)]
    [TestCase(127)]
    [TestCase(128)]
    [TestCase(129)]
    [TestCase(1024)]
    public void LongAlternatingNamesPreserveCharactersAndOwnership(int prefixLength)
    {
        var first = new string('温', prefixLength) + "😀尾";
        var second = "来源.压力.β";
        var bytes = Encode(first, second, first, second);
        var reader = new UaBinaryReader(bytes);
        var result = new string?[4];
        for (var index = 0; index < result.Length; index++)
            result[index] = reader.ReadString();
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(result, Is.EqualTo(new[] { first, second, first, second }));
    }

    /// <summary>
    /// 规范等价、大小写、末尾字符和嵌入空字符均属于名称身份，不能在复用时归一化。
    /// </summary>
    [Test]
    public void SimilarNamesRemainDistinct()
    {
        string[] names = ["café", "cafe\u0301", "Café", "café\0", "温😀", "温😁", "温😀尾", "温😀"];
        var reader = new UaBinaryReader(Encode(names));
        foreach (var expected in names)
            Assert.That(reader.ReadString(), Is.EqualTo(expected));
        reader.EnsureEnd();
    }

    /// <summary>
    /// 前缀匹配的畸形、过长或截断编码仍返回协议错误，不能因已有名称而跳过严格校验。
    /// </summary>
    [TestCase("E6B8A9F09F")]
    [TestCase("E6B8A9E080AF")]
    [TestCase("E6B8A9EDA080")]
    [TestCase("E6B8A9F4908080")]
    [TestCase("E6B8A980")]
    public void InvalidUtf8CannotReuseAValidUnicodeName(string invalidHex)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteString("温温");
        writer.WriteByteString(Convert.FromHexString(invalidHex));
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        Assert.That(reader.ReadString(), Is.EqualTo("温温"));
        uint? status = null;
        try { reader.ReadString(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 重复多字节名称仍逐项扣除最坏解码预算，减少实际分配不改变恶意消息准入边界。
    /// </summary>
    [Test]
    public void RepeatedUnicodeNamesConsumeTheOriginalQuota()
    {
        const string name = "变量abc";
        var bytes = Encode(name, name, name);
        var reader = new UaBinaryReader(bytes, new UaEncodingLimits(maxMessageLength: bytes.Length,
            maxByteStringLength: Encoding.UTF8.GetByteCount(name)));
        Assert.That(reader.ReadString(), Is.EqualTo(name));
        Assert.That(reader.ReadString(), Is.EqualTo(name));
        uint? status = null;
        try { reader.ReadString(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// 已消费的字节被改写时，复用只比较独立字符串，不能把旧输入视图当作名称。
    /// </summary>
    [Test]
    public void EarlierInputMutationCannotChangeUnicodeIdentity()
    {
        var bytes = Encode("温度", "来源", "压力");
        var reader = new UaBinaryReader(bytes);
        var first = reader.ReadString();
        var second = reader.ReadString();
        Encoding.UTF8.GetBytes("压力", bytes.AsSpan(sizeof(int), Encoding.UTF8.GetByteCount("温度")));
        Assert.That(reader.ReadString(), Is.EqualTo("压力"));
        Assert.That(first, Is.EqualTo("温度"));
        Assert.That(second, Is.EqualTo("来源"));
        reader.EnsureEnd();
    }

    /// <summary>
    /// 使用标准写入器准备完整字段，返回独立测试输入供内容破坏和配额检查。
    /// </summary>
    private static byte[] Encode(params string[] values)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        foreach (var value in values)
            writer.WriteString(value);
        return buffer.WrittenSpan.ToArray();
    }
}
