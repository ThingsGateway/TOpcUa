using System;
using System.Runtime.CompilerServices;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证 XML 数组暂存复用后的独占结果、逻辑配额和异常退场。</summary>
public sealed class XmlArrayStorageTests
{
    /// <summary>覆盖池桶边界、非满桶及大数组，原始输入销毁和后继读取都不改变旧结果。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(15)]
    [TestCase(16)]
    [TestCase(17)]
    [TestCase(1023)]
    [TestCase(1024)]
    [TestCase(1025)]
    [TestCase(16383)]
    [TestCase(16384)]
    [TestCase(16385)]
    public void ArrayResultsKeepExactSizeAndIndependentOwnership(int length)
    {
        var expected = new long[length];
        for (var index = 0; index < expected.Length; index++) expected[index] = long.MinValue + index;
        var wire = UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.Int64, expected, true));
        var result = UaXmlEncoding.DecodeVariant(wire);
        wire.AsSpan().Fill(byte.MaxValue);
        for (var repeat = 0; repeat < 3; repeat++)
            _ = UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.Int64, new long[length], true)));
        Assert.That(result.Value, Is.TypeOf<long[]>());
        Assert.That((long[])result.Value!, Is.EqualTo(expected));
    }

    /// <summary>含引用的宽值类型在非二次幂配额及池阈值两侧仍交付准确长度和独占内容。</summary>
    [TestCase(1024)]
    [TestCase(1638)]
    [TestCase(2049)]
    public void WideValueArraysRespectExactConfiguredCapacity(int length)
    {
        var expected = new UaDataValue[length];
        for (var index = 0; index < expected.Length; index++)
            expected[index] = new UaDataValue(UaVariant.FromInt32(index));
        var limits = new UaEncodingLimits(maxArrayLength: length);
        byte[] input;
        using (var writer = new UaXmlWriter(limits: limits))
        {
            writer.WriteArray("Values", expected, static (target, value) => target.WriteDataValue("DataValue", value));
            input = writer.GetEncodedBytes();
        }
        UaDataValue[]? first;
        using (var reader = new UaXmlReader(input, limits: limits))
        {
            first = reader.ReadArray("Values", static source => source.ReadDataValue("DataValue"));
            reader.EnsureEnd();
        }
        using (var reader = new UaXmlReader(input, limits: limits))
        {
            var second = reader.ReadArray("Values", static source => source.ReadDataValue("DataValue"));
            reader.EnsureEnd();
            Assert.That(second, Is.EqualTo(expected));
            second![0] = new UaDataValue(UaVariant.FromInt32(-1));
        }
        input.AsSpan().Clear();
        Assert.That(first, Is.EqualTo(expected));
    }

    /// <summary>内层数组同时保留各自活动租约，后继同型读取不能覆盖外层尚未交付的值。</summary>
    [Test]
    public void ReentrantArrayReadsKeepIndependentBuffers()
    {
        using var reader = Reader("<Items><Row><String>first</String><String>second</String></Row>" +
            "<Row><String>third</String></Row></Items><Items><Row><String>later</String></Row></Items>");
        reader.StartElement("Root");
        var first = reader.ReadArray("Items", static source => source.ReadArray("Row", static child => child.ReadString("String")));
        var second = reader.ReadArray("Items", static source => source.ReadArray("Row", static child => child.ReadString("String")));
        reader.EndElement();
        reader.EnsureEnd();
        Assert.That(first, Has.Length.EqualTo(2));
        Assert.That(first![0], Is.EqualTo(new[] { "first", "second" }));
        Assert.That(first[1], Is.EqualTo(new[] { "third" }));
        Assert.That(second![0], Is.EqualTo(new[] { "later" }));
    }

    /// <summary>引用型元素中途抛错后归还暂存空间，继续读取时旧对象和已交付结果各自保持稳定。</summary>
    [Test]
    public void ElementFailureDoesNotPoisonLaterArrayReads()
    {
        using var reader = Reader("<Items><String>retained</String><String>failure</String></Items>" +
            "<Items><String>replacement</String></Items>");
        reader.StartElement("Root");
        var reads = 0;
        string? retained = null;
        Assert.Throws<InvalidOperationException>(() => reader.ReadArray("Items", source =>
        {
            var text = source.ReadString("String");
            if (++reads == 2) throw new InvalidOperationException("Injected element failure.");
            retained = text;
            return text;
        }));
        reader.EndElement();
        var next = reader.ReadArray("Items", static source => source.ReadString("String"));
        reader.EndElement();
        reader.EnsureEnd();
        Assert.That(reads, Is.EqualTo(2));
        Assert.That(retained, Is.EqualTo("retained"));
        Assert.That(next, Is.EqualTo(new[] { "replacement" }));
    }

    /// <summary>数组上限在超额元素进入回调前拒绝，池桶实际大小不能扩大允许数量。</summary>
    [TestCase(0)]
    [TestCase(3)]
    [TestCase(16)]
    [TestCase(17)]
    public void PhysicalBufferCapacityDoesNotRelaxElementLimit(int limit)
    {
        var content = new StringBuilder("<Items>");
        for (var index = 0; index <= limit; index++) content.Append("<Int32>1</Int32>");
        content.Append("</Items>");
        using var reader = Reader(content.ToString(), new UaEncodingLimits(4096, 100, limit, 10));
        reader.StartElement("Root");
        var reads = 0;
        var error = Assert.Throws<UaException>(() => reader.ReadArray("Items", source =>
        {
            reads++;
            return source.ReadInt32("Int32");
        }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(reads, Is.EqualTo(limit));
    }

    /// <summary>实际租约可复用，但每次解码仍按相同逻辑扩容和最终副本扣减消息预算。</summary>
    [TestCase(43, false)]
    [TestCase(44, true)]
    public void ReusedArrayStorageStillChargesLogicalGrowth(int remaining, bool succeeds)
    {
        using var reader = Reader("<Items><Item/><Item/><Item/><Item/><Item/></Items>",
            new UaEncodingLimits(4096, 100, 10, 10));
        reader.StartElement("Root");
        reader.ClaimAllocation(4096 - 56 - 32 - 40 - 56 - remaining);
        var reads = 0;
        Func<UaXmlReader, int> decode = source =>
        {
            Assert.That(source.StartElement("Item"), Is.True);
            source.EndElement();
            return ++reads;
        };
        if (succeeds)
        {
            Assert.That(reader.ReadArray("Items", decode), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
            reader.EndElement();
            reader.EnsureEnd();
        }
        else
            Assert.That(Assert.Throws<UaException>(() => reader.ReadArray("Items", decode))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(reads, Is.EqualTo(5));
    }

    /// <summary>纯数值大数组只需最终独占存储，避免为每次增长留下中间数组和集合对象。</summary>
    [Test]
    public void NumericArrayAvoidsIntermediateStorageAllocations()
    {
        var expected = new int[16384];
        for (var index = 0; index < expected.Length; index++) expected[index] = index;
        var input = UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.Int32, expected, true));
        _ = UaXmlEncoding.DecodeVariant(input);
        _ = UaXmlEncoding.DecodeVariant(input);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = UaXmlEncoding.DecodeVariant(input);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result.Value, Is.EqualTo(expected));
        Assert.That(allocated, Is.LessThan(115000));
    }

    /// <summary>空和 nil 数组保持不同含义，后继有效字段按原位置读取。</summary>
    [Test]
    public void EmptyAndNullArraysDoNotConsumeFollowingValues()
    {
        using var reader = Reader("<Items xsi:nil=\"true\"/><Items/><Int32>7</Int32>");
        reader.StartElement("Root");
        Assert.That(reader.ReadArray("Items", static source => source.ReadInt32("Int32")), Is.Null);
        Assert.That(reader.ReadArray("Items", static source => source.ReadInt32("Int32")), Is.Empty);
        Assert.That(reader.ReadInt32("Int32"), Is.EqualTo(7));
        reader.EndElement();
        reader.EnsureEnd();
    }

    /// <summary>异常退出的引用数组归还池时清空元素，缓存不能继续保留业务对象。</summary>
    [Test]
    public void FailedReferenceArrayDoesNotRetainItsElements()
    {
        var reference = CreateFailedReferenceArray();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        Assert.That(reference.IsAlive, Is.False);
    }

    /// <summary>独立调用帧只把弱引用带回测试，防止 JIT 活跃局部变量影响池保留检查。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateFailedReferenceArray()
    {
        using var reader = Reader("<Items><Item/><Item/></Items>");
        reader.StartElement("Root");
        WeakReference? reference = null;
        var reads = 0;
        try
        {
            reader.ReadArray("Items", source =>
            {
                source.StartElement("Item");
                source.EndElement();
                if (++reads == 2) throw new InvalidOperationException("Injected reference-array failure.");
                var value = new object();
                reference = new WeakReference(value);
                return value;
            });
        }
        catch (InvalidOperationException)
        {
        }
        if (reads != 2 || reference == null) throw new InvalidOperationException("Reference-array failure was not reached.");
        return reference;
    }

    /// <summary>构造实际 UTF-8 输入，所有测试走正式 XML 解析、配额和作用域边界。</summary>
    private static UaXmlReader Reader(string body, UaEncodingLimits? limits = null) => new(Encoding.UTF8.GetBytes(
        "<Root xmlns=\"" + UaXmlNames.TypesNamespace + "\" xmlns:xsi=\"" + UaXmlNames.SchemaInstanceNamespace + "\">" + body + "</Root>"), limits: limits);
}
