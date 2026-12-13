using System;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>大模型的小事务只复制有限分区，扩展前后的目录仍保持独立键值。</summary>
public sealed class CompactDictionaryTests
{
    /// <summary>扩展后的添加、替换和删除不能改变旧目录，旧目录的后续写入也不影响新目录。</summary>
    [Test]
    public void ExpandedClonesKeepIndependentKeysAndValues()
    {
        var source = new UaCompactDictionary<int, int>();
        for (var index = 0; index < 100_000; index++) source.Add(index, index);
        var expanded = source.Clone();
        var next = expanded.Clone();
        next[123] = -123;
        Assert.That(next.Remove(456), Is.True);
        next.Add(100_000, 7);
        expanded[789] = -789;
        source[987] = -987;
        Assert.That(source[123], Is.EqualTo(123));
        Assert.That(expanded[123], Is.EqualTo(123));
        Assert.That(next[123], Is.EqualTo(-123));
        Assert.That(source[456], Is.EqualTo(456));
        Assert.That(expanded[456], Is.EqualTo(456));
        Assert.That(next.ContainsKey(456), Is.False);
        Assert.That(expanded[789], Is.EqualTo(-789));
        Assert.That(next[789], Is.EqualTo(789));
        Assert.That(expanded[987], Is.EqualTo(987));
        Assert.That(next[987], Is.EqualTo(987));
        Assert.That(source.ContainsKey(100_000), Is.False);
        Assert.That(expanded.ContainsKey(100_000), Is.False);
        Assert.That(next.Count, Is.EqualTo(100_000));
        var count = 0;
        foreach (var pair in next)
        {
            Assert.That(next[pair.Key], Is.EqualTo(pair.Value));
            count++;
        }
        Assert.That(count, Is.EqualTo(next.Count));
    }

    /// <summary>十万键模型中连续小事务的复制预算按变更规模计，不随每个键重建完整分区。</summary>
    [Test]
    public void RepeatedSmallTransactionsAvoidLargePartitionCopies()
    {
        var source = new UaCompactDictionary<int, int>();
        for (var index = 0; index < 100_000; index++) source.Add(index, index);
        source = source.Clone();
        var original = source;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 100; index++)
        {
            source = source.Clone();
            source[index] = -index;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(3_000_000));
        Assert.That(original[99], Is.EqualTo(99));
        Assert.That(source[99], Is.EqualTo(-99));
    }
}
