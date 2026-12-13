using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 指定时刻的独立值和品质向量，包含简单/好值边界、阶梯、外推及全宽整数精度。
/// </summary>
public sealed class HistoryAtTimeTests
{
    /// <summary>
    /// 未排序和重复请求保持原序，原始精确点不被插值改写，插值位置保留请求时刻。
    /// </summary>
    [Test]
    public async Task ExactAndInterpolatedTimesRetainOrderPrecisionAndQuality()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(10, 100));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = true,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5), HistoryStoreTests.Origin.AddSeconds(10),
                HistoryStoreTests.Origin.AddSeconds(5), HistoryStoreTests.Origin.AddSeconds(-1) }
        });
        var first = await reader.ReadAsync(2);
        Assert.That(first.HasMore, Is.True);
        Assert.That(first.DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 50, 100 }));
        Assert.That(first.DataValues.Select(item => item.StatusCode), Is.EqualTo(new[]
            { UaStatusCodes.Good | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated, UaStatusCodes.Good }));
        var second = await reader.ReadAsync(2);
        Assert.That(second.HasMore, Is.False);
        Assert.That(second.DataValues[0].Value!.Value.GetInt32(), Is.EqualTo(50));
        Assert.That(second.DataValues[0].SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(5)));
        Assert.That(second.DataValues[1].StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(second.DataValues[1].SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(-1)));
    }

    /// <summary>
    /// 简单边界不跨过最近坏值；好值边界跨越坏区间仍保留不确定品质，精确坏点原样返回。
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task BadBoundsAreNotSilentlyPromotedToGood(bool simple)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0),
            HistoryStoreTests.Value(5, 500) with { StatusCode = UaStatusCodes.BadNoData }, HistoryStoreTests.Value(10, 100));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = simple,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(3), HistoryStoreTests.Origin.AddSeconds(7), HistoryStoreTests.Origin.AddSeconds(5) }
        });
        var page = await reader.ReadAsync(3);
        var uncertain = UaStatusCodes.UncertainDataSubNormal | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated;
        Assert.That(page.DataValues[0].Value!.Value.GetInt32(), Is.EqualTo(simple ? 0 : 30));
        Assert.That(page.DataValues[0].StatusCode, Is.EqualTo(uncertain));
        Assert.That(page.DataValues[1].StatusCode, Is.EqualTo(simple ? UaStatusCodes.BadNoData : uncertain));
        if (!simple) Assert.That(page.DataValues[1].Value!.Value.GetInt32(), Is.EqualTo(70));
        Assert.That(page.DataValues[2].StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(page.DataValues[2].Value!.Value.GetInt32(), Is.EqualTo(500));
    }

    /// <summary>
    /// 简单外推保持最近值，好值外推按末尾斜率；两者在采集末尾外均为不确定。
    /// </summary>
    [TestCase(true, false, 100)]
    [TestCase(false, false, 150)]
    [TestCase(true, true, 100)]
    [TestCase(false, true, 100)]
    public async Task ExtrapolationAndSteppedModeUseExplicitQuality(bool simple, bool stepped, int expected)
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { Stepped = stepped });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(10, 100));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = simple,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(15) }
        });
        var page = await reader.ReadAsync(1);
        Assert.That(page.DataValues[0].Value!.Value.GetInt32(), Is.EqualTo(expected));
        Assert.That(page.DataValues[0].StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal
            | UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated));
    }

    /// <summary>
    /// UInt64 最高相邻值不经 Double 缩窄，半整数遵循偶数舍入，原始最大值精确返回。
    /// </summary>
    [Test]
    public async Task IntegerInterpolationPreservesUInt64PrecisionAndRounding()
    {
        using var store = new UaMemoryHistoryStore();
        var a = new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue - 3), SourceTimestamp: HistoryStoreTests.Origin);
        var b = new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(10));
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, a, b);
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = true,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5), HistoryStoreTests.Origin.AddSeconds(10) }
        });
        var values = (await reader.ReadAsync(2)).DataValues;
        Assert.That(values[0].Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(values[0].Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue - 1));
        Assert.That(values[1].Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 非数值按显式阶梯配置保持原值，斜率模式不能将字符串假转换成数字。
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task NonNumericValuesRequireSteppedInterpolation(bool stepped)
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { Stepped = stepped });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            new UaDataValue(new UaVariant(UaBuiltInType.String, "before"), SourceTimestamp: HistoryStoreTests.Origin),
            new UaDataValue(new UaVariant(UaBuiltInType.String, "after"), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(10)));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = true,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5) }
        });
        var value = (await reader.ReadAsync(1)).DataValues[0];
        if (stepped)
        {
            Assert.That(value.Value!.Value.Value, Is.EqualTo("before"));
            Assert.That(value.StatusCode & UaStatusCodeMasks.Severity, Is.EqualTo(UaStatusCodes.Good));
        }
        else Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// 所有十种数值静态入口实际参与插值，整数半点取偶数，浮点保留小数和原声明类型。
    /// </summary>
    [TestCase(UaBuiltInType.SByte)]
    [TestCase(UaBuiltInType.Byte)]
    [TestCase(UaBuiltInType.Int16)]
    [TestCase(UaBuiltInType.UInt16)]
    [TestCase(UaBuiltInType.Int32)]
    [TestCase(UaBuiltInType.UInt32)]
    [TestCase(UaBuiltInType.Int64)]
    [TestCase(UaBuiltInType.UInt64)]
    [TestCase(UaBuiltInType.Float)]
    [TestCase(UaBuiltInType.Double)]
    public async Task EveryGeneratedNumericPathPreservesTypeAndItsRoundingContract(UaBuiltInType type)
    {
        using var store = new UaMemoryHistoryStore();
        var a = Number(type, 1);
        var b = Number(type, 4);
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            new UaDataValue(a, SourceTimestamp: HistoryStoreTests.Origin),
            new UaDataValue(b, SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(10)));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = true,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5) }
        });
        var result = (await reader.ReadAsync(1)).DataValues[0];
        Assert.That(result.Value!.Value.Type, Is.EqualTo(type));
        var expected = type is UaBuiltInType.Float or UaBuiltInType.Double ? Number(type, 2.5) : Number(type, 2);
        Assert.That(UaValueOperations.ContentEquals(result.Value.Value, expected), Is.True);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated));
    }

    /// <summary>
    /// 整数外推溢出和非有限浮点计算分别拒绝，不能回绕成合法数值或提交错误的 Good 品质。
    /// </summary>
    [Test]
    public async Task OverflowAndNonFiniteCalculationsAreExplicitFailures()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert,
            new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue - 2), SourceTimestamp: HistoryStoreTests.Origin),
            new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(10)));
        using var overflow = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = false,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(20) }
        });
        var invalid = (await overflow.ReadAsync(1)).DataValues[0];
        Assert.That(invalid.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(invalid.Value, Is.Null);
        await HistoryStoreTests.Update(store, PerformUpdateType.Replace,
            new UaDataValue(UaVariant.FromDouble(double.NegativeInfinity), SourceTimestamp: HistoryStoreTests.Origin),
            new UaDataValue(UaVariant.FromDouble(10), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(10)));
        using var floating = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        {
            UseSimpleBounds = true,
            ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5) }
        });
        Assert.That((await floating.ReadAsync(1)).DataValues[0].StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// 测试输入显式构造每种数值，不使用被测插值分派生成期望结果。
    /// </summary>
    private static UaVariant Number(UaBuiltInType type, double value) => type switch
    {
        UaBuiltInType.SByte => UaVariant.FromSByte((sbyte)value),
        UaBuiltInType.Byte => UaVariant.FromByte((byte)value),
        UaBuiltInType.Int16 => UaVariant.FromInt16((short)value),
        UaBuiltInType.UInt16 => UaVariant.FromUInt16((ushort)value),
        UaBuiltInType.Int32 => UaVariant.FromInt32((int)value),
        UaBuiltInType.UInt32 => UaVariant.FromUInt32((uint)value),
        UaBuiltInType.Int64 => UaVariant.FromInt64((long)value),
        UaBuiltInType.UInt64 => UaVariant.FromUInt64((ulong)value),
        UaBuiltInType.Float => UaVariant.FromFloat((float)value),
        UaBuiltInType.Double => UaVariant.FromDouble(value),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };
}
