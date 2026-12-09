using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 连接内身份文本复用仍完整检查线上字节、配额与命名空间，公开读取器继续产生独占模型。
/// </summary>
public sealed class BinaryNodeIdCacheTests
{
    /// <summary>千项结果数组和固定调用成本的回归预算，重复名称不能每轮重新分配文本。</summary>
    private const long MaximumWarmAllocation = 24 * 1024;

    /// <summary>单地址连接只初始化小缓存，不能立即承担最大批量地址表的常驻容量。</summary>
    [Test]
    [NonParallelizable]
    public void ColdSingleNameStartsWithSmallAllocation()
    {
        var wire = Encode(new[] { new UaNodeId("Single.Identity", 1) });
        _ = Decode(wire, new UaDecodedTextCache());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var cache = new UaDecodedTextCache();
        var result = Decode(wire, cache);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result[0], Is.EqualTo(new UaNodeId("Single.Identity", 1)));
        Assert.That(allocated, Is.LessThanOrEqualTo(2 * 1024));
        GC.KeepAlive(cache);
    }

    /// <summary>长名称直接由请求拥有，不因单个大字段初始化短身份缓存。</summary>
    [Test]
    [NonParallelizable]
    public void LongNameDoesNotAllocateTheShortNameTable()
    {
        var name = new string('长', 256);
        var wire = Encode(new[] { new UaNodeId(name, 1) });
        _ = Decode(wire, new UaDecodedTextCache());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var cache = new UaDecodedTextCache();
        var result = Decode(wire, cache);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result[0].StringIdentifier, Is.EqualTo(name));
        Assert.That(allocated, Is.LessThanOrEqualTo(1024));
        GC.KeepAlive(cache);
    }

    /// <summary>
    /// 两轮独立帧复用相同的完整身份文本，覆盖ASCII、中文及补充平面字符。
    /// </summary>
    [TestCase("Value.")]
    [TestCase("变量.😀.")]
    [NonParallelizable]
    public void WarmBatchKeepsNamesWithinAllocationBudget(string prefix)
    {
        const int count = 1000;
        var ids = Enumerable.Range(0, count).Select(index => new UaNodeId(prefix + index, (ushort)(index % 3 + 1))).ToArray();
        var wire = Encode(ids);
        var cache = new UaDecodedTextCache();
        _ = Decode(wire, cache);
        _ = Decode(wire, cache);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Decode(wire, cache);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(wire);
        Assert.That(actual, Is.EqualTo(ids));
        Assert.That(allocated, Is.LessThanOrEqualTo(MaximumWarmAllocation));
        GC.KeepAlive(actual);
    }

    /// <summary>
    /// 大于缓存容量的不断变换身份仍逐项正确，早期请求的不可变文本不会随缓存回收改变。
    /// </summary>
    [Test]
    public void BoundedCachePreservesEarlierRequestsAfterManyDistinctNames()
    {
        var cache = new UaDecodedTextCache();
        var ids = Enumerable.Range(0, 12000).Select(static index => new UaNodeId("Cache.Identity." + index, 1)).ToArray();
        var earlier = Decode(Encode(ids[..100]), cache);
        var current = Decode(Encode(ids), cache);
        Assert.That(current, Is.EqualTo(ids));
        Assert.That(earlier, Is.EqualTo(ids[..100]));
        Assert.That(Decode(Encode(ids[..100]), cache), Is.EqualTo(earlier));
    }

    /// <summary>持续更换地址后，失效代的字符串可回收，缓存存活量受文本预算限制。</summary>
    [Test]
    [NonParallelizable]
    public void ChangedNamesReleaseEarlierCacheGenerations()
    {
        var (cache, references) = PopulateChangingNames();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var alive = references.Count(static reference => reference.IsAlive);
        Assert.That(alive, Is.LessThanOrEqualTo(600));
        GC.KeepAlive(cache);
    }

    /// <summary>在独立栈帧完成各次解码，回收观测不受测试栈上的最后一次正文影响。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaDecodedTextCache Cache, WeakReference[] References) PopulateChangingNames()
    {
        var cache = new UaDecodedTextCache();
        var references = new WeakReference[3000];
        var suffix = new string('x', 100);
        for (var index = 0; index < references.Length; index++)
        {
            var wire = Encode(new[] { new UaNodeId(index.ToString("D6") + suffix, 1) });
            references[index] = new WeakReference(Decode(wire, cache)[0].StringIdentifier!);
        }
        return (cache, references);
    }

    /// <summary>大批量不重复名称结束后，不继续保留没有复用价值的末尾字符串。</summary>
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void DistinctStreamReleasesUnreusedText(bool concurrent)
    {
        var (cache, references) = PopulateDistinctStream(concurrent);
        using (cache)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(references.Count(static reference => reference.IsAlive), Is.Zero);
        }
    }

    /// <summary>独立栈帧只留下缓存和弱引用，观测长流结束后的实际保留对象。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaDecodedTextCache Cache, WeakReference[] References) PopulateDistinctStream(bool concurrent)
    {
        var cache = new UaDecodedTextCache(concurrent);
        var references = new WeakReference[512];
        const int count = 16000;
        for (var index = 0; index < count; index++)
        {
            var text = cache.Read(Encoding.UTF8.GetBytes("Cold.Cache.Stream." + index), Encoding.UTF8);
            if (index >= count - references.Length)
                references[index - (count - references.Length)] = new WeakReference(text);
        }
        return (cache, references);
    }

    /// <summary>低复用流变为固定名称后能重新复用；绕过期间仍拒绝非法UTF并保持完整值。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ReuseResumesWhenInputStabilizes(bool concurrent)
    {
        var (cache, _) = PopulateDistinctStream(concurrent);
        using (cache)
        {
            var wire = Encode([new UaNodeId("Identity.Value", 1)]);
            var malformed = wire.ToArray();
            malformed[^1] = byte.MaxValue;
            Assert.That(Assert.Throws<UaException>(() => Decode(malformed, cache))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadDecodingError));
            var values = Enumerable.Range(0, 1000).Select(static index =>
                Encoding.UTF8.GetBytes("Stable.Cache." + index)).ToArray();
            for (var cycle = 0; cycle < 100; cycle++)
                foreach (var value in values)
                    Assert.That(cache.Read(value, Encoding.UTF8), Is.EqualTo(Encoding.UTF8.GetString(value)));
            var first = cache.Read(values[0], Encoding.UTF8);
            Assert.That(cache.Read(values[0], Encoding.UTF8), Is.SameAs(first));
        }
    }

    /// <summary>
    /// 热缓存之后的非法UTF、截断和字段超限仍拒绝，下一条合法身份可以继续解码。
    /// </summary>
    [Test]
    public void WarmCacheStillRejectsMalformedAndOverQuotaInput()
    {
        var cache = new UaDecodedTextCache();
        var ids = new[] { new UaNodeId("Identity.Value", 1) };
        var wire = Encode(ids);
        _ = Decode(wire, cache);
        var malformed = wire.ToArray();
        malformed[^1] = byte.MaxValue;
        Assert.That(Assert.Throws<UaException>(() => Decode(malformed, cache))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => Decode(wire[..^1], cache))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => Decode(wire, cache,
            new UaEncodingLimits(maxByteStringLength: 2)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Decode(wire, cache), Is.EqualTo(ids));
    }

    /// <summary>
    /// 每个已命中的名称继续消耗完整逻辑预算，不能利用重复文本绕过消息配额。
    /// </summary>
    [Test]
    public void WarmCacheStillChargesEveryDecodedName()
    {
        var cache = new UaDecodedTextCache();
        var id = new UaNodeId("Identity.Value", 1);
        _ = Decode(Encode(new[] { id }), cache);
        var wire = Encode(new[] { id, id, id });
        var error = Assert.Throws<UaException>(() => Decode(wire, cache,
            new UaEncodingLimits(maxMessageLength: wire.Length, maxByteStringLength: id.StringIdentifier!.Length)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>构造带长度前缀的独立身份向量，范围外不包含业务分配计量。</summary>
    private static byte[] Encode(UaNodeId[] ids)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteArrayLength(ids.Length);
        foreach (var id in ids) writer.WriteNodeId(id);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>复用实际内部连接读取器，独立数组只保存已验证的完整身份。</summary>
    private static UaNodeId[] Decode(byte[] wire, UaDecodedTextCache cache, UaEncodingLimits? limits = null)
    {
        var reader = new UaBinaryReader(wire, limits, cache);
        var result = new UaNodeId[reader.ReadArrayLength()];
        for (var index = 0; index < result.Length; index++) result[index] = reader.ReadNodeId();
        reader.EnsureEnd();
        return result;
    }
}
