using System;
using System.Buffers;
using System.Globalization;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>保护紧凑语言编号的生命周期、并发发布、满表回退和真实 Variant 解码分配。</summary>
public sealed class LocalizedTextLocaleStorageTests
{
    /// <summary>表满或碰撞拒绝新语言后，先前返回的每个编号仍对应原始语言，比较保留大小写。</summary>
    [Test]
    public void PublishedLocaleTokensNeverChangeWhenTableFills()
    {
        var locales = new UaLocalizedTextLocales();
        Assert.That(locales.TryGetToken("en-US", out var original), Is.True);
        Assert.That(locales.TryGetToken("EN-us", out var differentCase), Is.True);
        Assert.That(differentCase, Is.Not.EqualTo(original));
        Assert.That(locales.TryGetToken(string.Empty, out var empty), Is.True);
        Assert.That(locales.GetLocale(empty), Is.Empty);
        var rejected = 0;
        for (var index = 0; index < 4096; index++)
        {
            var text = "language-" + index.ToString(CultureInfo.InvariantCulture);
            if (locales.TryGetToken(text, out var token)) Assert.That(locales.GetLocale(token), Is.EqualTo(text));
            else rejected++;
        }
        Assert.That(rejected, Is.GreaterThan(0));
        Assert.That(locales.GetLocale(original), Is.EqualTo("en-US"));
        Assert.That(locales.GetLocale(differentCase), Is.EqualTo("EN-us"));
        Assert.That(locales.TryGetToken("en-US", out var repeated), Is.True);
        Assert.That(repeated, Is.EqualTo(original));
        Assert.That(locales.Find("en-US"u8, out var found), Is.EqualTo("en-US"));
        Assert.That(found, Is.EqualTo(original));
        Assert.That(locales.Find(ReadOnlySpan<byte>.Empty, out var foundEmpty), Is.Empty);
        Assert.That(foundEmpty, Is.EqualTo(empty));
        Assert.That(locales.Find("en-us"u8, out _), Is.Null);
        Assert.That(locales.Find(new byte[] { byte.MaxValue }, out _), Is.Null);
    }

    /// <summary>同时发布相同语言只产生一个稳定编号，独立语言不会因竞争被错误关联。</summary>
    [Test]
    public void ConcurrentPublicationsKeepExactLocaleIdentity()
    {
        const int count = 1024;
        var locales = new UaLocalizedTextLocales();
        var tokens = new int[count];
        Parallel.For(0, count, index =>
        {
            var text = index % 2 == 0 ? "en-US" : "zh-CN";
            if (!locales.TryGetToken(text, out tokens[index]))
                throw new InvalidOperationException("A known locale could not be published.");
        });
        for (var index = 0; index < tokens.Length; index++)
        {
            Assert.That(tokens[index], Is.EqualTo(tokens[index % 2]));
            Assert.That(locales.GetLocale(tokens[index]), Is.EqualTo(index % 2 == 0 ? "en-US" : "zh-CN"));
        }
    }

    /// <summary>不参与紧凑编号的长语言及 Unicode 语言仍保留完整对象值、编码和字段校验。</summary>
    [TestCase("language-name-that-exceeds-the-short-locale-storage-limit")]
    [TestCase("自定义语言😀")]
    public void UnsupportedLocaleStorageFallsBackWithoutChangingTheValue(string locale)
    {
        var original = new UaLocalizedText("正文😀", locale);
        var value = UaVariant.FromLocalizedText(original);
        Assert.That(value.HasCompactLocalizedText, Is.False);
        Assert.That(value.GetLocalizedText(), Is.EqualTo(original));
        Assert.That(value.Value, Is.EqualTo(original));
        var bytes = Encode(original);
        var reader = new UaBinaryReader(bytes);
        Assert.That(reader.ReadVariant().GetLocalizedText(), Is.EqualTo(original));
        reader.EnsureEnd();
    }

    /// <summary>完整解码互不相同的正文并保留所有结果，语言复用不能改变正文所有权或依靠临时装箱被 JIT 删除。</summary>
    [Test]
    [NonParallelizable]
    public void UniqueTextsRetainOwnedVariantsWithoutPerValueLocaleBoxes()
    {
        const int count = 512;
        const long maximumBytes = count * (16L + 56L) + 1024;
        var expected = new string[count];
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        for (var index = 0; index < count; index++)
        {
            expected[index] = "LocaleMessage" + index.ToString("D4", CultureInfo.InvariantCulture);
            writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(expected[index], "en-US")));
        }
        var bytes = output.WrittenSpan.ToArray();
        for (var index = 0; index < 32; index++) _ = Decode(bytes, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var decoded = Decode(bytes, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(bytes);
        for (var index = 0; index < count; index++)
        {
            Assert.That(decoded[index].GetLocalizedText(), Is.EqualTo(new UaLocalizedText(expected[index], "en-US")));
            Assert.That(decoded[index].Value, Is.EqualTo(new UaLocalizedText(expected[index], "en-US")));
        }
        Assert.That(allocated, Is.LessThanOrEqualTo(maximumBytes));
        GC.KeepAlive(decoded);
    }

    /// <summary>后续语言登记不会改变已经交付的紧凑值；普通构造继续保留调用方对象身份。</summary>
    [Test]
    public void ReturnedValueRetainsLanguageAfterUnrelatedPublications()
    {
        var expected = new UaLocalizedText("retained", "en-US");
        var value = UaVariant.FromLocalizedText(expected);
        for (var index = 0; index < 1024; index++)
        {
            _ = UaVariant.FromLocalizedText(new UaLocalizedText("temporary", "x-meta-" + index.ToString(CultureInfo.InvariantCulture)));
        }
        object original = expected;
        var ordinary = new UaVariant(UaBuiltInType.LocalizedText, original);
        Assert.That(ordinary.Value, Is.SameAs(original));
        Assert.That(value.GetLocalizedText(), Is.EqualTo(expected));
        Assert.That(value, Is.EqualTo(ordinary));
        Assert.That(value.GetHashCode(), Is.EqualTo(ordinary.GetHashCode()));
    }

    /// <summary>已登记语言的缓存命中仍须拒绝非法 UTF-8，失败后不改变后续字段的读取位置。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void CachedLocaleDoesNotHideInvalidUtf8(bool segmented)
    {
        const string locale = "en-US";
        _ = UaVariant.FromLocalizedText(new UaLocalizedText(null, locale));
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteByte((byte)UaBuiltInType.LocalizedText);
        writer.WriteByte(1);
        writer.WriteByteString([(byte)'e', byte.MaxValue, (byte)'-', (byte)'U', (byte)'S']);
        var followingPosition = output.WrittenCount;
        writer.WriteVariant(UaVariant.FromLocalizedText(new UaLocalizedText("following", locale)));
        var first = new UaMessageSegment(output.WrittenMemory[..7], 0);
        var last = first.Append(output.WrittenMemory[7..]);
        var reader = segmented ? new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length))
            : new UaBinaryReader(output.WrittenSpan);
        uint? status = null;
        try { _ = reader.ReadVariant(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(reader.Position, Is.EqualTo(followingPosition));
        Assert.That(reader.ReadVariant().GetLocalizedText(), Is.EqualTo(new UaLocalizedText("following", locale)));
        reader.EnsureEnd();
    }

    /// <summary>已登记语言重复出现时仍逐字段扣除逻辑分配预算，不因省去语言字符串绕过消息配额。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void CachedLocalesStillConsumeAllocationQuota(bool segmented)
    {
        var expected = new UaLocalizedText("metadata-value", "en-US");
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(UaVariant.FromLocalizedText(expected));
        writer.WriteVariant(UaVariant.FromLocalizedText(expected));
        var first = new UaMessageSegment(output.WrittenMemory[..7], 0);
        var last = first.Append(output.WrittenMemory[7..]);
        var limits = new UaEncodingLimits(output.WrittenCount, output.WrittenCount);
        var reader = segmented ? new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length), limits)
            : new UaBinaryReader(output.WrittenSpan, limits);
        Assert.That(reader.ReadVariant().GetLocalizedText(), Is.EqualTo(expected));
        uint? status = null;
        try { _ = reader.ReadVariant(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>独占结果数组保留每个完整 Variant，防止计量只观察临时值。</summary>
    private static UaVariant[] Decode(byte[] bytes, int count)
    {
        var reader = new UaBinaryReader(bytes);
        var result = new UaVariant[count];
        for (var index = 0; index < count; index++) result[index] = reader.ReadVariant();
        reader.EnsureEnd();
        return result;
    }

    /// <summary>使用正式写入器构造带语言标量，测量外完成输入准备。</summary>
    private static byte[] Encode(UaLocalizedText value)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, value));
        return output.WrittenSpan.ToArray();
    }
}
