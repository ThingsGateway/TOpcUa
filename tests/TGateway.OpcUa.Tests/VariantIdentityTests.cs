using System;
using System.Collections.Generic;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 保护标量相等性与哈希的 CLR 语义，并通过真实集合访问检测重新装箱的分配回归。
/// </summary>
public sealed class VariantIdentityTests
{
    /// <summary>
    /// 重复规模足以识别逐项装箱，计量外完成输入、集合及 JIT 预热。
    /// </summary>
    private const int Iterations = 4096;

    /// <summary>
    /// 允许固定的运行时观测开销，但不允许每次比较或哈希都分配对象。
    /// </summary>
    private const long AllocationBudget = 4096;

    /// <summary>
    /// 同类型不同位模式覆盖普通不等值，以及 NaN、负零和时区标签的值相等边界。
    /// </summary>
    private static readonly (UaVariant Left, UaVariant Right)[] ScalarPairs =
    [
        (UaVariant.FromBoolean(true), UaVariant.FromBoolean(false)),
        (UaVariant.FromSByte(sbyte.MinValue), UaVariant.FromSByte(sbyte.MaxValue)),
        (UaVariant.FromByte(byte.MinValue), UaVariant.FromByte(byte.MaxValue)),
        (UaVariant.FromInt16(short.MinValue), UaVariant.FromInt16(short.MaxValue)),
        (UaVariant.FromUInt16(ushort.MinValue), UaVariant.FromUInt16(ushort.MaxValue)),
        (UaVariant.FromInt32(int.MinValue), UaVariant.FromInt32(int.MaxValue)),
        (UaVariant.FromUInt32(uint.MinValue), UaVariant.FromUInt32(uint.MaxValue)),
        (UaVariant.FromInt64(long.MinValue), UaVariant.FromInt64(long.MaxValue)),
        (UaVariant.FromUInt64(ulong.MinValue), UaVariant.FromUInt64(ulong.MaxValue)),
        (UaVariant.FromFloat(float.NegativeInfinity), UaVariant.FromFloat(float.PositiveInfinity)),
        (UaVariant.FromFloat(-0f), UaVariant.FromFloat(0f)),
        (UaVariant.FromFloat(BitConverter.Int32BitsToSingle(0x7fc00042)), UaVariant.FromFloat(float.NaN)),
        (UaVariant.FromDouble(double.MinValue), UaVariant.FromDouble(double.MaxValue)),
        (UaVariant.FromDouble(-0d), UaVariant.FromDouble(0d)),
        (UaVariant.FromDouble(BitConverter.Int64BitsToDouble(0x7ff8000000000042L)), UaVariant.FromDouble(double.NaN)),
        (UaVariant.FromStatusCode(UaStatusCodes.Good), UaVariant.FromStatusCode(UaStatusCodes.BadDecodingError)),
        (UaVariant.FromDateTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            UaVariant.FromDateTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local))),
        (UaVariant.FromDateTime(DateTime.MinValue), UaVariant.FromDateTime(DateTime.MaxValue))
    ];

    /// <summary>
    /// 用类型和输入行保留参数身份，相等的浮点值仍作为不同线位模式单独执行。
    /// </summary>
    public static IEnumerable<TestCaseData> EqualityCases()
    {
        for (var index = 0; index < ScalarPairs.Length; index++)
        {
            var pair = ScalarPairs[index];
            yield return new TestCaseData(pair.Left, pair.Right).SetName($"ScalarIdentity_{pair.Left.Type}_{index}");
        }
    }

    /// <summary>
    /// 相等性、运算符和哈希与原有对象表示一致，双向混合表示也保持同一结果。
    /// </summary>
    [TestCaseSource(nameof(EqualityCases))]
    public void ScalarsPreserveObjectEqualityAndHash(UaVariant left, UaVariant right)
    {
        var expected = Equals(left.Value, right.Value);
        Assert.That(left.Equals(right), Is.EqualTo(expected));
        Assert.That(right.Equals(left), Is.EqualTo(expected));
        Assert.That(left == right, Is.EqualTo(expected));
        Assert.That(left != right, Is.EqualTo(!expected));
        Assert.That(left.GetHashCode(), Is.EqualTo(HashCode.Combine(left.Type, left.Value, left.IsArray, left.Dimensions)));
        Assert.That(right.GetHashCode(), Is.EqualTo(HashCode.Combine(right.Type, right.Value, right.IsArray, right.Dimensions)));

        var boxed = new UaVariant(right.Type, right.Value);
        Assert.That(left.Equals(boxed), Is.EqualTo(expected));
        Assert.That(boxed.Equals(left), Is.EqualTo(expected));
        Assert.That(boxed.GetHashCode(), Is.EqualTo(right.GetHashCode()));
        if (expected)
        {
            Assert.That(left.GetHashCode(), Is.EqualTo(right.GetHashCode()));
        }
    }

    /// <summary>
    /// 数值作为集合键时保留全部查询结果，计量包含真实哈希与键比较。
    /// </summary>
    [Test]
    public void ScalarDictionaryLookupsAvoidPerValueBoxing()
    {
        var values = new Dictionary<UaVariant, int>();
        foreach (var pair in ScalarPairs)
        {
            values[pair.Left] = values.Count;
        }
        for (var iteration = 0; iteration < 64; iteration++)
        {
            foreach (var pair in ScalarPairs)
            {
                _ = values.ContainsKey(pair.Left);
            }
        }

        var found = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            foreach (var pair in ScalarPairs)
            {
                if (values.ContainsKey(pair.Left)) found++;
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        TestContext.Out.WriteLine($"Dictionary lookup allocation: {allocated} bytes.");
        Assert.That(found, Is.EqualTo(Iterations * ScalarPairs.Length));
        Assert.That(allocated, Is.LessThanOrEqualTo(AllocationBudget));
    }

    /// <summary>
    /// 不同位模式必须执行真实值比较，不能靠同一存储引用或相同数值位绕过分配预算。
    /// </summary>
    [Test]
    public void DifferentInlineBitsCompareWithoutPerValueBoxing()
    {
        var expectedMatches = 0;
        foreach (var pair in ScalarPairs)
        {
            if (Equals(pair.Left.Value, pair.Right.Value)) expectedMatches++;
        }
        for (var iteration = 0; iteration < 64; iteration++)
        {
            foreach (var pair in ScalarPairs)
            {
                _ = pair.Left.Equals(pair.Right);
            }
        }

        var matches = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            foreach (var pair in ScalarPairs)
            {
                if (pair.Left.Equals(pair.Right)) matches++;
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        TestContext.Out.WriteLine($"Scalar comparison allocation: {allocated} bytes.");
        Assert.That(matches, Is.EqualTo(Iterations * expectedMatches));
        Assert.That(allocated, Is.LessThanOrEqualTo(AllocationBudget));
    }

    /// <summary>
    /// 通用构造保留原始对象语义，不因紧凑数值分支把错误类型或引用数组解释成标量。
    /// </summary>
    [Test]
    public void GeneralValuesKeepTheirExistingEqualityBoundary()
    {
        var scalar = UaVariant.FromInt32(7);
        var wrongType = new UaVariant(UaBuiltInType.Int32, "7");
        var missing = new UaVariant(UaBuiltInType.Int32, null);
        Assert.That(scalar.Equals(wrongType), Is.False);
        Assert.That(wrongType.Equals(scalar), Is.False);
        Assert.That(scalar.Equals(missing), Is.False);
        Assert.That(missing.Equals(scalar), Is.False);
        Assert.That(scalar.Equals(UaVariant.FromUInt32(7)), Is.False);
        Assert.That(wrongType.GetHashCode(), Is.EqualTo(HashCode.Combine(wrongType.Type, wrongType.Value, false, (int[]?)null)));

        var source = new[] { 7 };
        var array = new UaVariant(UaBuiltInType.Int32, source, true);
        Assert.That(array.Equals(new UaVariant(UaBuiltInType.Int32, source, true)), Is.True);
        Assert.That(array.Equals(new UaVariant(UaBuiltInType.Int32, new[] { 7 }, true)), Is.False);
        Assert.That(array.Equals(scalar), Is.False);
        var presentNull = new UaDataValue(default(UaVariant)).Value!.Value;
        Assert.That(presentNull.Equals(default(UaVariant)), Is.True);
        Assert.That(presentNull.GetHashCode(), Is.EqualTo(default(UaVariant).GetHashCode()));
    }
}
