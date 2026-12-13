using System;
using System.Buffers;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>本地化标量的源生成入口保持文本、语言和对象合同，重复读取不重新装箱。</summary>
public sealed class LocalizedTextScalarTests
{
    /// <summary>缺失与空字段分别保持，源生成工厂与原对象表示的线内容和相等性一致。</summary>
    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("中文😀", null)]
    [TestCase("Text", "")]
    [TestCase(null, "en-US")]
    [TestCase("中文😀", "zh-CN")]
    public void FactoryAndObjectStorageHaveTheSameValueAndWire(string? text, string? locale)
    {
        var value = new UaLocalizedText(text, locale);
        var compact = UaVariant.FromLocalizedText(value);
        var ordinary = new UaVariant(UaBuiltInType.LocalizedText, value);
        Assert.That(compact.GetLocalizedText(), Is.EqualTo(value));
        Assert.That(compact.Value, Is.EqualTo(value));
        Assert.That(compact.Type, Is.EqualTo(UaBuiltInType.LocalizedText));
        Assert.That(compact.IsArray, Is.False);
        Assert.That(compact.Dimensions, Is.Null);
        Assert.That(compact, Is.EqualTo(ordinary));
        Assert.That(ordinary, Is.EqualTo(compact));
        Assert.That(compact.GetHashCode(), Is.EqualTo(ordinary.GetHashCode()));
        Assert.That(UaValueOperations.ContentEquals(compact, ordinary), Is.True);
        Assert.That(UaValueOperations.Clone(compact), Is.EqualTo(ordinary));
        var bytes = Encode(compact);
        Assert.That(bytes, Is.EqualTo(Encode(ordinary)));
        var reader = new UaBinaryReader(bytes);
        Assert.That(reader.ReadVariant().GetLocalizedText(), Is.EqualTo(value));
        reader.EnsureEnd();
    }

    /// <summary>通用构造保留调用方装箱身份，紧凑值的属性更新仍按完整公开值转换。</summary>
    [Test]
    public void ObjectIdentityAndWithUpdatesKeepThePublicContract()
    {
        object boxed = new UaLocalizedText("original");
        var ordinary = new UaVariant(UaBuiltInType.LocalizedText, boxed);
        Assert.That(ordinary.Value, Is.SameAs(boxed));
        var compact = UaVariant.FromLocalizedText(new("original"));
        var changed = compact with { Value = new UaLocalizedText("updated", "en") };
        Assert.That(changed.GetLocalizedText(), Is.EqualTo(new UaLocalizedText("updated", "en")));
        Assert.That(compact.GetLocalizedText(), Is.EqualTo(new UaLocalizedText("original")));
        var reshaped = compact with { IsArray = true };
        Assert.That(reshaped.IsArray, Is.True);
        Assert.That(reshaped.Value, Is.EqualTo(new UaLocalizedText("original")));
        var (type, value, array, dimensions) = compact;
        Assert.That(type, Is.EqualTo(UaBuiltInType.LocalizedText));
        Assert.That(value, Is.EqualTo(new UaLocalizedText("original")));
        Assert.That(array, Is.False);
        Assert.That(dimensions, Is.Null);
    }

    /// <summary>错误标签、数组与空对象不能经新读取入口伪装成有效本地化标量。</summary>
    [Test]
    public void TypedAccessRejectsWrongShapesAndStorage()
    {
        Assert.Throws<InvalidCastException>(() => UaVariant.FromInt32(512).GetLocalizedText());
        Assert.Throws<InvalidCastException>(() => new UaVariant(UaBuiltInType.LocalizedText,
            new[] { new UaLocalizedText("value") }, true).GetLocalizedText());
        Assert.Throws<InvalidCastException>(() => new UaVariant(UaBuiltInType.LocalizedText, "wrong").GetLocalizedText());
        Assert.Throws<NullReferenceException>(() => new UaVariant(UaBuiltInType.LocalizedText, null).GetLocalizedText());
        Assert.That(UaVariant.FromLocalizedText(default).Value, Is.EqualTo(default(UaLocalizedText)));
        Assert.That(UaVariant.FromLocalizedText(default).HasStoredValue, Is.True);
    }

    /// <summary>完整解码四千个文本标量，未访问通用对象时不能先创建每项装箱。</summary>
    [Test]
    [NonParallelizable]
    public void DecodingAvoidsPerElementBoxing()
    {
        const int count = 4096;
        const long allocationBudget = count * 16L + 4096;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteArrayLength(count);
        var source = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("event message"));
        for (var index = 0; index < count; index++) writer.WriteVariant(source);
        var bytes = output.WrittenSpan.ToArray();
        _ = Decode(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var values = Decode(bytes);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(bytes);
        var length = 0;
        foreach (var value in values) length += ((UaLocalizedText)value.Value!).Text!.Length;
        Assert.That(length, Is.EqualTo(count * "event message".Length));
        Assert.That(values[^1].Value, Is.EqualTo(new UaLocalizedText("event message")));
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget));
        GC.KeepAlive(values);
    }

    /// <summary>强类型读取已有值不会物化通用对象，反复读取仍保留空语言和正文长度。</summary>
    [Test]
    [NonParallelizable]
    public void TypedConsumptionAvoidsRepeatedBoxing()
    {
        const int count = 4096;
        var value = UaVariant.FromLocalizedText(new("event message"));
        _ = value.GetLocalizedText();
        var length = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++) length += value.GetLocalizedText().Text!.Length;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(length, Is.EqualTo(count * "event message".Length));
        Assert.That(allocated, Is.LessThanOrEqualTo(4096));
    }

    /// <summary>过滤器兼容紧凑、装箱及带维度载体的标量，缺失和空字段的判空与转换含义保持一致。</summary>
    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("message", null)]
    [TestCase(null, "en-US")]
    [TestCase("", "")]
    [TestCase("中文😀", "zh-CN")]
    public void FiltersPreserveLocalizedTextStorageSemantics(string? text, string? locale)
    {
        var expected = new UaLocalizedText(text, locale);
        var isNull = string.IsNullOrEmpty(text) && string.IsNullOrEmpty(locale);
        foreach (var value in new[]
        {
            UaVariant.FromLocalizedText(expected),
            new UaVariant(UaBuiltInType.LocalizedText, expected),
            new UaVariant(UaBuiltInType.LocalizedText, expected, Dimensions: new[] { 1 })
        })
        {
            Assert.That(UaFilterOperations.IsNull(value), Is.EqualTo(isNull));
            Assert.That(UaFilterOperations.StringValue(value), Is.EqualTo(text));
            var converted = UaFilterConversions.ConvertValue(value, UaBuiltInType.String);
            Assert.That(converted.Type, Is.EqualTo(isNull ? UaBuiltInType.Null : UaBuiltInType.String));
            Assert.That(converted.Value, Is.EqualTo(isNull ? null : text));
        }
    }

    /// <summary>通用构造允许错误存储进入过滤边界，仍返回空结果，不能因使用强类型访问器而抛出异常。</summary>
    [Test]
    public void MalformedLocalizedStorageRemainsNullInFilters()
    {
        foreach (var storage in new object?[] { null, "message", new[] { new UaLocalizedText("message") }, 17 })
            foreach (var dimensions in new int[]?[] { null, new[] { 1 } })
            {
                var value = new UaVariant(UaBuiltInType.LocalizedText, storage, Dimensions: dimensions);
                Assert.That(UaFilterOperations.IsNull(value), Is.True);
                Assert.That(UaFilterOperations.StringValue(value), Is.Null);
                Assert.That(UaFilterConversions.ConvertValue(value, UaBuiltInType.String), Is.EqualTo(default(UaVariant)));
            }
        var array = new UaVariant(UaBuiltInType.LocalizedText, new[] { new UaLocalizedText("message") }, true);
        Assert.That(UaFilterOperations.IsNull(array), Is.False);
        Assert.That(UaFilterOperations.StringValue(array), Is.Null);
    }

    /// <summary>实际过滤判空、正文访问及转换连续消费同一紧凑值，不应为各阶段重复物化本地化结构。</summary>
    [Test]
    [NonParallelizable]
    public void FilteringAvoidsRepeatedLocalizedTextBoxing()
    {
        const int count = 4096;
        const long allocationBudget = 4096;
        const string text = "event message";
        var value = UaVariant.FromLocalizedText(new(text));
        _ = ConsumeFilters(value, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = ConsumeFilters(value, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result, Is.EqualTo(count * (1 + text.Length * 2)));
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget));
    }

    /// <summary>预热和计量共用真实过滤消费链，校验结果保留全部阶段，分配断言位于计量之外。</summary>
    private static int ConsumeFilters(UaVariant value, int count)
    {
        var result = 0;
        for (var index = 0; index < count; index++)
        {
            if (!UaFilterOperations.IsNull(value)) result++;
            result += UaFilterOperations.StringValue(value)?.Length ?? 0;
            result += (UaFilterConversions.ConvertValue(value, UaBuiltInType.String).Value as string)?.Length ?? 0;
        }
        return result;
    }

    /// <summary>紧凑标量编码仍逐字段检查UTF字节配额，不可变快照沿用原有共享语义。</summary>
    [Test]
    public void CompactTextStillHonorsFieldLimits()
    {
        var value = UaVariant.FromLocalizedText(new("中文😀"));
        var limits = new UaEncodingLimits(maxByteStringLength: 2);
        Assert.That(UaVariantCodec.HasValidStorage(value), Is.True);
        Assert.That(UaVariantCodec.HasValidFields(value, limits), Is.False);
        Assert.That(UaValueOperations.Clone(value, limits).Value, Is.EqualTo(value.Value));
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output, limits);
        uint? status = null;
        try { writer.WriteVariant(value); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>输入只经标准写入器构造，返回完整二进制以比较两种表示。</summary>
    private static byte[] Encode(UaVariant value)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(value);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>批量读取复用公开Variant入口，并检查没有遗漏正文。</summary>
    private static UaVariant[] Decode(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        var values = new UaVariant[reader.ReadArrayLength()];
        for (var index = 0; index < values.Length; index++) values[index] = reader.ReadVariant();
        reader.EnsureEnd();
        return values;
    }
}
