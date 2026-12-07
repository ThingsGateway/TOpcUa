using System;
using System.Globalization;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 校验事件路径键的长度前缀、命名空间和属性，确保构造方式变化不合并不同字段。
/// </summary>
public sealed class EventFieldKeyTests
{
    /// <summary>
    /// 单段路径保留 Unicode 的 UTF-16 长度与分隔符原文，按固定文化输出所有数值。
    /// </summary>
    [TestCase("Severity", (ushort)0, "13/0:8:Severity")]
    [TestCase("a/2:1:b", (ushort)1, "13/1:7:a/2:1:b")]
    [TestCase("设备🙂", ushort.MaxValue, "13/65535:4:设备🙂")]
    public void SinglePathPreservesCanonicalIdentity(string name, ushort namespaceIndex, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            Assert.That(UaEvent.FieldKey(new[] { new UaQualifiedName(namespaceIndex, name) }, UaAttributeIds.Value), Is.EqualTo(expected));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>
    /// 单段路径不能与多段路径、不同属性或命名空间碰撞，空名称仍按原合同拒绝。
    /// </summary>
    [Test]
    public void FieldIdentityDistinguishesPathsAndRejectsEmptyNames()
    {
        var path = new[] { new UaQualifiedName(1, "a/2:1:b") };
        var value = UaEvent.FieldKey(path, UaAttributeIds.Value);
        Assert.That(value, Is.Not.EqualTo(UaEvent.FieldKey(new[] { new UaQualifiedName(1, "a"), new UaQualifiedName(2, "b") }, UaAttributeIds.Value)));
        Assert.That(value, Is.Not.EqualTo(UaEvent.FieldKey(path, UaAttributeIds.Description)));
        Assert.That(value, Is.Not.EqualTo(UaEvent.FieldKey(new[] { new UaQualifiedName(2, "a/2:1:b") }, UaAttributeIds.Value)));
        Assert.Throws<ArgumentException>(() => UaEvent.FieldKey(new[] { new UaQualifiedName(0, "") }, UaAttributeIds.Value));
        Assert.Throws<ArgumentException>(() => UaEvent.FieldKey(new[] { new UaQualifiedName(0, null) }, UaAttributeIds.Value));
    }

    /// <summary>
    /// 对照同长度的最终字符串预算，阻止单段键重新产生构建器和数值文本临时对象。
    /// </summary>
    [TestCase("Severity")]
    [TestCase("设备🙂")]
    [TestCase("Event/Field:Value")]
    public void SinglePathAllocatesOnlyFinalKey(string name)
    {
        const int iterations = 1024;
        const int allowanceBytes = 1024;
        var path = new[] { new UaQualifiedName(ushort.MaxValue, name) };
        var expected = "13/65535:" + name.Length.ToString(CultureInfo.InvariantCulture) + ":" + name;
        for (var index = 0; index < 128; index++)
        {
            _ = UaEvent.FieldKey(path, UaAttributeIds.Value);
            GC.KeepAlive(new string('x', expected.Length));
        }
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
            GC.KeepAlive(new string('x', expected.Length));
        var outputBytes = GC.GetAllocatedBytesForCurrentThread() - start;
        string? last = null;
        start = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
            last = UaEvent.FieldKey(path, UaAttributeIds.Value);
        var actual = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.That(last, Is.EqualTo(expected));
        Assert.That(actual, Is.LessThanOrEqualTo(outputBytes + allowanceBytes));
    }
}
