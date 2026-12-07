using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;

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
        _ = Decode(wire, new UaNodeIdTextCache());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var cache = new UaNodeIdTextCache();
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
        _ = Decode(wire, new UaNodeIdTextCache());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var cache = new UaNodeIdTextCache();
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
        var cache = new UaNodeIdTextCache();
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
        var cache = new UaNodeIdTextCache();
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
        Assert.That(alive, Is.GreaterThan(0).And.LessThanOrEqualTo(600));
        GC.KeepAlive(cache);
    }

    /// <summary>在独立栈帧完成各次解码，回收观测不受测试栈上的最后一次正文影响。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaNodeIdTextCache Cache, WeakReference[] References) PopulateChangingNames()
    {
        var cache = new UaNodeIdTextCache();
        var references = new WeakReference[3000];
        var suffix = new string('x', 100);
        for (var index = 0; index < references.Length; index++)
        {
            var wire = Encode(new[] { new UaNodeId(index.ToString("D6") + suffix, 1) });
            references[index] = new WeakReference(Decode(wire, cache)[0].StringIdentifier!);
        }
        return (cache, references);
    }

    /// <summary>
    /// 热缓存之后的非法UTF、截断和字段超限仍拒绝，下一条合法身份可以继续解码。
    /// </summary>
    [Test]
    public void WarmCacheStillRejectsMalformedAndOverQuotaInput()
    {
        var cache = new UaNodeIdTextCache();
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
        var cache = new UaNodeIdTextCache();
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
    private static UaNodeId[] Decode(byte[] wire, UaNodeIdTextCache cache, UaEncodingLimits? limits = null)
    {
        var reader = new UaBinaryReader(wire, limits, cache);
        var result = new UaNodeId[reader.ReadArrayLength()];
        for (var index = 0; index < result.Length; index++) result[index] = reader.ReadNodeId();
        reader.EnsureEnd();
        return result;
    }
}
