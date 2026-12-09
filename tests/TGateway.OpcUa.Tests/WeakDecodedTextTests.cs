using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>独立读取器的短文本复用保持严格校验、输入所有权与弱引用退场。</summary>
public sealed class WeakDecodedTextTests
{
    /// <summary>存活文本可以跨读取器复用，覆盖空字符、组合字符和代理对；输入改写不影响已交付值。</summary>
    [TestCase("short-name")]
    [TestCase("温度😀")]
    [TestCase("café")]
    [TestCase("cafe\u0301")]
    [TestCase("text\0suffix")]
    public void LivingShortTextCanBeReusedAfterTheInputIsDestroyed(string text)
    {
        var wire = Encode(text);
        var first = Read(wire);
        var second = Read(wire);
        Assert.That(second, Is.EqualTo(text).And.SameAs(first));
        Array.Clear(wire);
        Assert.That(first, Is.EqualTo(text));
        Assert.That(second, Is.EqualTo(text));
    }

    /// <summary>碰撞和并行替换始终核对完整字节，编码相近值不会互相串值。</summary>
    [Test]
    public void ParallelReplacementKeepsEveryValueExact()
    {
        var texts = Enumerable.Range(0, 2048).Select(static index => "parallel.温度." + index).ToArray();
        var messages = texts.Select(Encode).ToArray();
        Parallel.For(0, 8, worker =>
        {
            for (var index = worker; index < messages.Length; index += 8)
                for (var repetition = 0; repetition < 3; repetition++)
                    Assert.That(Read(messages[index]), Is.EqualTo(texts[index]));
        });
    }

    /// <summary>热命中仍拒绝非法UTF、截断及不足的逻辑分配额度，失败后有效消息可以再次解码。</summary>
    [Test]
    public void CachedTextDoesNotBypassValidationOrAllocationBudget()
    {
        const string text = "cache-boundary";
        var wire = Encode(text);
        var held = Read(wire);
        var invalid = wire.ToArray();
        invalid[sizeof(int)] = byte.MaxValue;
        Assert.That(() => Read(invalid), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(() => Read(wire[..^1]), Throws.TypeOf<UaException>());
        Assert.That(() => Read(wire, new UaEncodingLimits(wire.Length, wire.Length)),
            Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode))
                .EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Read(wire), Is.EqualTo(text));
        GC.KeepAlive(held);
    }

    /// <summary>读取器退出且消费者释放后，固定表不会强持有短业务文本。</summary>
    [Test]
    [NonParallelizable]
    public void SharedTableDoesNotKeepBusinessTextAlive()
    {
        var references = ReadAndReleaseTexts();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(references.Any(static reference => reference.IsAlive), Is.False);
    }

    /// <summary>长字段仍单独解码，缓存不会由长内容增加常驻容量。</summary>
    [Test]
    public void LongTextKeepsIndependentStorage()
    {
        var text = new string('长', 1000);
        var wire = Encode(text);
        var first = Read(wire);
        Assert.That(Read(wire), Is.EqualTo(text).And.Not.SameAs(first));
    }

    /// <summary>短文本准入按实际UTF-8字节计量，边界外仍独占解码，边界内保留完整内容。</summary>
    [TestCase(64, true)]
    [TestCase(65, false)]
    public void AsciiByteBoundaryKeepsTheExpectedStorage(int length, bool reused)
    {
        var text = new string('x', length);
        var wire = Encode(text);
        var first = Read(wire);
        var second = Read(wire);
        Assert.That(second, Is.EqualTo(text));
        Assert.That(ReferenceEquals(first, second), Is.EqualTo(reused));
    }

    /// <summary>多字节字符按编码长度准入，不能把字符数误用为字节上限。</summary>
    [TestCase(21, true)]
    [TestCase(22, false)]
    public void UnicodeByteBoundaryKeepsTheExpectedStorage(int length, bool reused)
    {
        var text = new string('温', length);
        var wire = Encode(text);
        var first = Read(wire);
        var second = Read(wire);
        Assert.That(second, Is.EqualTo(text));
        Assert.That(ReferenceEquals(first, second), Is.EqualTo(reused));
    }

    /// <summary>每轮释放全部读取器后再回收，反复换工作集不会让静态入口保留已退役表内的文本。</summary>
    [Test]
    [NonParallelizable]
    public void ReplacedTablesReleaseTextsAcrossMultipleCollections()
    {
        for (var iteration = 0; iteration < 4; iteration++)
        {
            var references = ReadAndReleaseTexts();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(references.Any(static reference => reference.IsAlive), Is.False);
        }
    }

    /// <summary>即使有读取作用域长期持有共享表，持续换值也只保留固定槽位内的文本。</summary>
    [Test]
    [NonParallelizable]
    public void ActiveTableKeepsABoundedSetDuringChurn()
    {
        var table = UaTransientTextCache.GetCurrent();
        var references = ReadChurningTexts();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(references.Count(static reference => reference.IsAlive), Is.LessThanOrEqualTo(512));
        GC.KeepAlive(table);
    }

    /// <summary>常见短字段在连续读取器之间复用，分配预算能检出重新创建每个最终字符串的退化。</summary>
    [Test]
    [NonParallelizable]
    public void RepeatedShortMessageAvoidsNewTextAllocations()
    {
        var wire = Encode("reuse-decoded-text-budget");
        var held = Read(wire);
        for (var index = 0; index < 256; index++) _ = Read(wire);
        var started = GC.GetAllocatedBytesForCurrentThread();
        var sum = 0;
        for (var index = 0; index < 4096; index++) sum += Read(wire)!.Length;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - started;
        Assert.That(sum, Is.EqualTo(4096 * held!.Length));
        Assert.That(allocated, Is.LessThan(4096 * 4L));
        GC.KeepAlive(held);
    }

    /// <summary>旧工作集仍被消费者持有时，新进入的稳定文本也能被接纳，不会因满槽持续重新分配。</summary>
    [Test]
    [NonParallelizable]
    public void NewRepeatedTextIsAdmittedWhileOldValuesRemainAlive()
    {
        const int previousCount = 4096;
        const int readCount = 4096;
        var previous = new string?[previousCount];
        for (var index = 0; index < previous.Length; index++)
            previous[index] = Read(Encode("previous-workload." + index));
        var wire = Encode("current-workload.stable-name");
        var expected = Read(wire);
        for (var index = 0; index < 256; index++) _ = Read(wire);
        var started = GC.GetAllocatedBytesForCurrentThread();
        var length = 0;
        for (var index = 0; index < readCount; index++) length += Read(wire)!.Length;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - started;
        Assert.That(length, Is.EqualTo(readCount * expected!.Length));
        Assert.That(allocated, Is.LessThan(readCount * 4L));
        for (var index = 0; index < previous.Length; index++)
            Assert.That(previous[index], Is.EqualTo("previous-workload." + index));
        GC.KeepAlive(previous);
        GC.KeepAlive(expected);
    }

    /// <summary>所有权测试只保留弱观察句柄，让方法退出清除局部强引用。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ReadAndReleaseTexts()
    {
        var references = new WeakReference[128];
        for (var index = 0; index < references.Length; index++)
            references[index] = new WeakReference(Read(Encode("weak-lifetime." + index)));
        return references;
    }

    /// <summary>持续经公开入口解码不同值，只把弱观察句柄交给调用方检查表的实际保留数。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ReadChurningTexts()
    {
        var references = new WeakReference[4096];
        for (var index = 0; index < references.Length; index++)
            references[index] = new WeakReference(Read(Encode("churning-workload." + index)));
        return references;
    }

    /// <summary>通过正式二进制写入器准备完整单字符串消息。</summary>
    private static byte[] Encode(string text)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteString(text);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>测试走公开读取器，配额与尾部消费保持生产边界。</summary>
    private static string? Read(byte[] wire, UaEncodingLimits? limits = null)
    {
        var reader = new UaBinaryReader(wire, limits);
        var text = reader.ReadString();
        reader.EnsureEnd();
        return text;
    }
}
