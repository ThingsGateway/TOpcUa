using System;
using System.Buffers;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 以独立预期元素、线字节和并发结果验证范围选择，不依赖反射访问生产状态。
/// </summary>
public sealed class NumericRangeTests
{
    /// <summary>
    /// 无效语法统一返回范围错误，控制字符仅作输入数据，不进入报告名称。
    /// </summary>
    [TestCase("1:1", TestName = "RangeSyntax_EqualEndpoints")]
    [TestCase("2:1", TestName = "RangeSyntax_ReversedEndpoints")]
    [TestCase("-1", TestName = "RangeSyntax_Negative")]
    [TestCase("1,", TestName = "RangeSyntax_TrailingComma")]
    [TestCase(",1", TestName = "RangeSyntax_LeadingComma")]
    [TestCase("1,,2", TestName = "RangeSyntax_EmptyDimension")]
    [TestCase(" 1", TestName = "RangeSyntax_Whitespace")]
    [TestCase("+1", TestName = "RangeSyntax_PlusSign")]
    [TestCase("1:", TestName = "RangeSyntax_MissingUpperBound")]
    [TestCase("1:2:3", TestName = "RangeSyntax_ExtraColon")]
    [TestCase("2147483648", TestName = "RangeSyntax_IntegerOverflow")]
    [TestCase("\u000c", TestName = "RangeSyntax_ControlCharacter")]
    public void InvalidSyntaxReturnsProtocolStatus(string text)
    {
        Assert.That(Assert.Throws<UaException>(() => UaNumericRange.Parse(text))!.StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeInvalid));
    }

    /// <summary>
    /// 一维读取裁剪上界，单索引仍返回数组，UInt64 极值与输出所有权均保持。
    /// </summary>
    [Test]
    public void ArrayReadsClipUpperBoundAndOwnTheirSelectedStorage()
    {
        var source = new[] { 0UL, ulong.MaxValue, 2UL, 3UL };
        var value = new UaVariant(UaBuiltInType.UInt64, source, true);
        var selected = UaNumericRange.Parse("1:2147483647").Read(value);
        Assert.That(selected.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(selected.IsArray, Is.True);
        Assert.That(selected.Dimensions, Is.Null);
        Assert.That(selected.Value, Is.EqualTo(new[] { ulong.MaxValue, 2UL, 3UL }));
        ((ulong[])selected.Value!)[0] = 10;
        Assert.That(source[1], Is.EqualTo(ulong.MaxValue));
        Assert.That(UaNumericRange.Parse("1").Read(value).Value, Is.EqualTo(new[] { ulong.MaxValue }));
        Assert.That(UaNumericRange.Parse(null).Read(value).Value, Is.SameAs(source));
        Assert.That(Assert.Throws<UaException>(() => UaNumericRange.Parse("4").Read(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeNoData));
        Assert.That(Assert.Throws<UaException>(() => UaNumericRange.Parse("0").Read(new UaVariant(UaBuiltInType.Int32, Array.Empty<int>(), true)))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeNoData));
        Assert.That(Assert.Throws<UaException>(() => UaNumericRange.Parse("0").Read(new UaVariant(UaBuiltInType.Int32, 5)))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeNoData));
    }

    /// <summary>
    /// 二维选择保持行优先排列，裁剪后每维长度和 Binary 黄金向量一致。
    /// </summary>
    [Test]
    public void MatrixSelectionRetainsRankAndCanonicalRowOrder()
    {
        var source = new UaVariant(UaBuiltInType.Int32, Enumerable.Range(0, 12).ToArray(), true, new[] { 3, 4 });
        var selected = UaNumericRange.Parse("1:9,1:2").Read(source);
        Assert.That(selected.Value, Is.EqualTo(new[] { 5, 6, 9, 10 }));
        Assert.That(selected.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(selected);
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo("C6040000000500000006000000090000000A000000020000000200000002000000"));
        var single = UaNumericRange.Parse("2,3").Read(source);
        Assert.That(single.Value, Is.EqualTo(new[] { 11 }));
        Assert.That(single.Dimensions, Is.EqualTo(new[] { 1, 1 }));
        Assert.That(Assert.Throws<UaException>(() => UaNumericRange.Parse("0").Read(source))!.StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeNoData));
    }

    /// <summary>
    /// 范围写只修改选区副本；长度不匹配、越界、同数量错误形状均保留原数组。
    /// </summary>
    [Test]
    public void MatrixWritesValidateWholeShapeBeforePublishingReplacement()
    {
        var original = Enumerable.Range(0, 12).ToArray();
        var value = new UaVariant(UaBuiltInType.Int32, original, true, new[] { 3, 4 });
        var range = UaNumericRange.Parse("1:2,1:2");
        var slice = new UaVariant(UaBuiltInType.Int32, new[] { 50, 60, 90, 100 }, true, new[] { 2, 2 });
        var result = range.Replace(value, slice);
        Assert.That(result.Value, Is.EqualTo(new[] { 0, 1, 2, 3, 4, 50, 60, 7, 8, 90, 100, 11 }));
        Assert.That(result.Dimensions, Is.EqualTo(new[] { 3, 4 }));
        Assert.That(original, Is.EqualTo(Enumerable.Range(0, 12)));
        Assert.That(Assert.Throws<UaException>(() => range.Replace(value, slice with { Dimensions = new[] { 1, 4 } }))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeDataMismatch));
        var outside = UaNumericRange.Parse("1:3,1:2");
        Assert.That(Assert.Throws<UaException>(() => outside.Replace(value, slice))!.StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeDataMismatch));
        var fullSlice = new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3, 4, 5, 6 }, true, new[] { 3, 2 });
        Assert.That(Assert.Throws<UaException>(() => outside.Replace(value, fullSlice))!.StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeNoData));
        Assert.That(Assert.Throws<UaException>(() => range.Replace(value, new UaVariant(UaBuiltInType.UInt32, new uint[4], true, new[] { 2, 2 })))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(original, Is.EqualTo(Enumerable.Range(0, 12)));
    }

    /// <summary>
    /// String 和 ByteString 保持标量身份，读取可裁剪而写入拒绝裁剪长度。
    /// </summary>
    [Test]
    public void ScalarTextAndBytesUseRangeWithoutChangingTheirValueKind()
    {
        var text = new UaVariant(UaBuiltInType.String, "甲abcd乙");
        var range = UaNumericRange.Parse("1:2");
        var selected = range.Read(text);
        Assert.That(selected.Value, Is.EqualTo("ab"));
        Assert.That(selected.IsArray, Is.False);
        Assert.That(range.Replace(text, new UaVariant(UaBuiltInType.String, "UV")).Value, Is.EqualTo("甲UVcd乙"));
        var bytes = new byte[] { 1, 2, 3, 4 };
        var byteValue = new UaVariant(UaBuiltInType.ByteString, bytes);
        Assert.That(range.Read(byteValue).Value, Is.EqualTo(new byte[] { 2, 3 }));
        Assert.That(range.Replace(byteValue, new UaVariant(UaBuiltInType.ByteString, new byte[] { 8, 9 })).Value,
            Is.EqualTo(new byte[] { 1, 8, 9, 4 }));
        Assert.That(bytes, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        var outside = UaNumericRange.Parse("2:9");
        Assert.That(outside.Read(byteValue).Value, Is.EqualTo(new byte[] { 3, 4 }));
        Assert.That(Assert.Throws<UaException>(() => outside.Replace(byteValue, new UaVariant(UaBuiltInType.ByteString, new byte[] { 8, 9 })))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeDataMismatch));
        Assert.That(Assert.Throws<UaException>(() => range.Read(new UaVariant(UaBuiltInType.XmlElement, "<x/>")))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeNoData));
    }

    /// <summary>
    /// 最后一维可进入文本或字节串数组元素，后续元素失败不会发布前面已经处理的结果。
    /// </summary>
    [Test]
    public void ElementSubrangesReplaceStringsAndByteStringsAtomically()
    {
        var strings = new[] { "first", "abcd", "xyz" };
        var value = new UaVariant(UaBuiltInType.String, strings, true);
        var range = UaNumericRange.Parse("1:2,1:2");
        Assert.That(range.Read(value).Value, Is.EqualTo(new[] { "bc", "yz" }));
        var replaced = range.Replace(value, new UaVariant(UaBuiltInType.String, new[] { "UV", "JK" }, true));
        Assert.That(replaced.Value, Is.EqualTo(new[] { "first", "aUVd", "xJK" }));
        var invalid = new UaVariant(UaBuiltInType.String, new[] { "UV", "J" }, true);
        Assert.That(Assert.Throws<UaException>(() => range.Replace(value, invalid))!.StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeDataMismatch));
        Assert.That(strings, Is.EqualTo(new[] { "first", "abcd", "xyz" }));
        var bytes = new[] { new byte[] { 1, 2 }, new byte[] { 3, 4, 5 }, new byte[] { 6, 7, 8 } };
        var byteValue = new UaVariant(UaBuiltInType.ByteString, bytes, true);
        var selected = (byte[][])range.Read(byteValue).Value!;
        Assert.That(selected[0], Is.EqualTo(new byte[] { 4, 5 }));
        Assert.That(selected[1], Is.EqualTo(new byte[] { 7, 8 }));
        selected[0][0] = 0;
        Assert.That(bytes[1], Is.EqualTo(new byte[] { 3, 4, 5 }));
        var updated = range.Replace(byteValue, new UaVariant(UaBuiltInType.ByteString,
            new[] { new byte[] { 10, 20 }, new byte[] { 30, 40 } }, true));
        Assert.That(((byte[][])updated.Value!)[1], Is.EqualTo(new byte[] { 3, 10, 20 }));
        Assert.That(((byte[][])updated.Value!)[2], Is.EqualTo(new byte[] { 6, 30, 40 }));
        Assert.That(bytes[2], Is.EqualTo(new byte[] { 6, 7, 8 }));
    }

    /// <summary>
    /// 本地构造的坏矩阵也必须拒绝，不能由范围计算掩盖原值的维度错误或溢出。
    /// </summary>
    [Test]
    public void MalformedShapesAndExcessiveDimensionsAreRejected()
    {
        var value = new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true, new[] { 2, 2 });
        Assert.That(Assert.Throws<UaException>(() => UaNumericRange.Parse("0,0").Read(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        value = value with { Dimensions = new[] { int.MaxValue, 2 } };
        Assert.That(Assert.Throws<UaException>(() => UaNumericRange.Parse("0,0").Read(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => UaNumericRange.Parse(string.Join(',', Enumerable.Repeat("0", 101))))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeInvalid));
    }

    /// <summary>
    /// 同节点的并发范围写在锁内读取最新快照并提交，每个不相交选区都必须保留。
    /// </summary>
    [Test]
    public async Task ConcurrentNodeRangeWritesRetainEveryCommittedSlice()
    {
        var original = new int[32];
        var node = new UaNode(new UaNodeId(1000, 1), NodeClass.Variable, new UaQualifiedName(1, "Values"),
            new UaLocalizedText("Values"), UaNodeIds.Int32, new UaDataValue(new UaVariant(UaBuiltInType.Int32, original, true)), true, 1);
        var tasks = Enumerable.Range(0, 32).Select(index => Task.Run(() => node.Write(
            new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { index + 1 }, true)), DateTime.UnixEpoch,
            UaNumericRange.Parse(index.ToString(System.Globalization.CultureInfo.InvariantCulture))))).ToArray();
        Assert.That(await Task.WhenAll(tasks), Is.All.Zero);
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(Enumerable.Range(1, 32)));
        Assert.That(original, Is.All.Zero);
        Assert.That(node.Read(UaAttributeIds.Value).SourceTimestamp, Is.EqualTo(DateTime.UnixEpoch));
    }
}
