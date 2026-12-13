using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 独立手算末尾无新来源时的积分、边界和原始统计，区分外推品质与真实部分区间。
/// </summary>
public sealed class AggregateExtrapolationTests
{
    /// <summary>
    /// 完整计算标记必须与品质子码一起核对，不能只断言严重级别。
    /// </summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;

    /// <summary>
    /// 插值点沿用源类型，其标记与积分的Calculated分开验证。
    /// </summary>
    private const uint Interpolated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated;

    /// <summary>
    /// 每个用例拥有独立时钟，不以实际等待制造采样或发布边界。
    /// </summary>
    private HandshakeClock _clock = null!;

    /// <summary>
    /// 原始来源时刻固定为可控时钟的初值，后继重复采样不得伪造新来源。
    /// </summary>
    private DateTime _origin;

    /// <summary>
    /// 监控项通过正式节点读取取得原始数值及品质。
    /// </summary>
    private UaNode _node = null!;

    /// <summary>
    /// 独占地址空间防止其它测试节点或模型代次影响监控资格。
    /// </summary>
    private UaAddressSpace _space = null!;

    /// <summary>
    /// 业务变量只在测试明确更新时改变来源时刻。
    /// </summary>
    [SetUp]
    public void CreateSource()
    {
        _clock = new HandshakeClock();
        _origin = _clock.GetUtcNow().UtcDateTime;
        _space = new UaAddressSpace("urn:aggregate-extrapolation-tests");
        _node = new UaNode(new UaNodeId("Source", 1), NodeClass.Variable, new UaQualifiedName(1, "Source"), new UaLocalizedText("Source"),
            UaNodeIds.Int32, Value(0, 0));
        _space.AddNode(_node);
    }

    /// <summary>
    /// 两个积分函数连续三个区间均可外推，阶梯变量忽略斜率配置，外推不附加尾部Partial。
    /// </summary>
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage, false, false, 7.5, 10, 10, TestName = "LiveExtrapolation_TimeAverage_Hold")]
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage, false, true, 10, 30, 50, TestName = "LiveExtrapolation_TimeAverage_Slope")]
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage, true, true, 5, 10, 10, TestName = "LiveExtrapolation_TimeAverage_Stepped")]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal, false, false, 15, 20, 20, TestName = "LiveExtrapolation_Total_Hold")]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal, false, true, 20, 60, 100, TestName = "LiveExtrapolation_Total_Slope")]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal, true, true, 10, 20, 20, TestName = "LiveExtrapolation_Total_Stepped")]
    public void ConsecutiveIntervalsWithoutNewSourceDataKeepTheirExactExtrapolatedValues(uint function, bool stepped, bool slope,
        double first, double second, double third)
    {
        var item = Create(function, stepped, slope);
        item.Sample(_clock, _clock.GetTimestamp());
        Tick(item, 1, Value(1, 10));
        Tick(item, 2);
        Check(item.Take().Value, first, UaBuiltInType.Double, UaStatusCodes.UncertainDataSubNormal | Calculated, 0, 2);
        Tick(item, 4);
        Check(item.Take().Value, second, UaBuiltInType.Double, UaStatusCodes.UncertainDataSubNormal | Calculated, 2, 4);
        Tick(item, 6);
        Check(item.Take().Value, third, UaBuiltInType.Double, UaStatusCodes.UncertainDataSubNormal | Calculated, 4, 6);
        Assert.That(item.HasNotifications, Is.False);
    }

    /// <summary>
    /// 指定时刻仍保留整数源类型，最后两个非坏原始点在多个区间修剪后仍能提供斜率。
    /// </summary>
    [TestCase(false, 10, 10, TestName = "LiveExtrapolation_Interpolative_Hold")]
    [TestCase(true, 20, 40, TestName = "LiveExtrapolation_Interpolative_Slope")]
    public void InterpolativePreservesItsSourceTypeAndRetainedSlope(bool slope, int second, int third)
    {
        var item = Create(UaNodeIdValues.AggregateFunctionInterpolative, false, slope);
        item.Sample(_clock, _clock.GetTimestamp());
        Tick(item, 1, Value(1, 10));
        Tick(item, 2);
        Check(item.Take().Value, 0, UaBuiltInType.Int32, UaStatusCodes.Good, 0, 2);
        Tick(item, 4);
        Check(item.Take().Value, second, UaBuiltInType.Int32, UaStatusCodes.UncertainDataSubNormal | Interpolated, 2, 4);
        Tick(item, 6);
        Check(item.Take().Value, third, UaBuiltInType.Int32, UaStatusCodes.UncertainDataSubNormal | Interpolated, 4, 6);
    }

    /// <summary>
    /// 缺少第二斜率点时保持唯一值，坏末点不能替代真正的非坏边界。
    /// </summary>
    [TestCase(false, TestName = "LiveExtrapolation_SinglePointFallback")]
    [TestCase(true, TestName = "LiveExtrapolation_BadTailSkipped")]
    public void SingleUsablePointFallsBackToAnUncertainHeldValue(bool badTail)
    {
        _node.UpdateValue(Value(0, 25));
        var item = Create(UaNodeIdValues.AggregateFunctionTimeAverage, false, true);
        item.Sample(_clock, _clock.GetTimestamp());
        if (badTail) Tick(item, 1, Value(1, 999) with { StatusCode = UaStatusCodes.BadNoData });
        Tick(item, 2);
        Check(item.Take().Value, 25, UaBuiltInType.Double, UaStatusCodes.UncertainDataSubNormal | Calculated, 0, 2);
        Tick(item, 4);
        Check(item.Take().Value, 25, UaBuiltInType.Double, UaStatusCodes.UncertainDataSubNormal | Calculated, 2, 4);
    }

    /// <summary>
    /// 简单边界和原始统计都不外推，也不把重复采样当成新的原始数据。
    /// </summary>
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage2)]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal2)]
    [TestCase(UaNodeIdValues.AggregateFunctionStartBound)]
    [TestCase(UaNodeIdValues.AggregateFunctionEndBound)]
    [TestCase(UaNodeIdValues.AggregateFunctionDeltaBounds)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum2)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum2)]
    [TestCase(UaNodeIdValues.AggregateFunctionRange2)]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationInStateZero)]
    [TestCase(UaNodeIdValues.AggregateFunctionDurationInStateNonZero)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount)]
    [TestCase(UaNodeIdValues.AggregateFunctionWorstQuality)]
    public void SimpleBoundsAndRawFunctionsCannotInventDataAfterTheLastSourceValue(uint function)
    {
        var item = Create(function, false, true);
        item.Sample(_clock, _clock.GetTimestamp());
        Tick(item, 1, Value(1, 10));
        Tick(item, 2);
        item.Take();
        Tick(item, 4);
        var missing = item.Take().Value;
        Assert.That(missing.Value, Is.Null);
        Assert.That(missing.StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(missing.SourceTimestamp, Is.EqualTo(_origin.AddSeconds(2)));
        Assert.That(missing.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(4)));
    }

    /// <summary>
    /// 真实右边界恢复后重新使用实际插值，之前的不确定品质不能粘在后继完整区间上。
    /// </summary>
    [Test]
    public void NewRawBoundsRestoreGoodQualityAfterExtrapolatedIntervals()
    {
        var item = Create(UaNodeIdValues.AggregateFunctionTimeAverage, false, true);
        item.Sample(_clock, _clock.GetTimestamp());
        Tick(item, 1, Value(1, 10));
        Tick(item, 4);
        item.Take();
        Check(item.Take().Value, 30, UaBuiltInType.Double, UaStatusCodes.UncertainDataSubNormal | Calculated, 2, 4);
        Tick(item, 5, Value(5, 50));
        Tick(item, 6, Value(6, 60));
        Check(item.Take().Value, 50, UaBuiltInType.Double, Calculated, 4, 6);
    }

    /// <summary>
    /// 完全无非坏边界的时间轴不能伪造零值或成功外推，后继真实数据仍可恢复。
    /// </summary>
    [Test]
    public void MissingUsableBoundsReturnNoDataUntilRealValuesArrive()
    {
        _node.UpdateValue(Value(0, 999) with { StatusCode = UaStatusCodes.BadNoData });
        var item = Create(UaNodeIdValues.AggregateFunctionTimeAverage, false, true);
        item.Sample(_clock, _clock.GetTimestamp());
        Tick(item, 4);
        item.Take();
        var missing = item.Take().Value;
        Assert.That(missing.Value, Is.Null);
        Assert.That(missing.StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Tick(item, 5, Value(5, 50));
        Tick(item, 6, Value(6, 60));
        Check(item.Take().Value, 55, UaBuiltInType.Double, UaStatusCodes.UncertainDataSubNormal | Calculated, 4, 6);
    }

    /// <summary>
    /// 历史积分与实时共用外推；正反向完整区间和按请求截短的尾部都不因长度附加Partial。
    /// </summary>
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage, false, false, 30, 50, TestName = "HistoryExtrapolation_TimeAverage_Forward")]
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage, true, false, 50, 30, TestName = "HistoryExtrapolation_TimeAverage_Reverse")]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal, false, false, 60, 100, TestName = "HistoryExtrapolation_Total_Forward")]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal, true, false, 100, 60, TestName = "HistoryExtrapolation_Total_Reverse")]
    [TestCase(UaNodeIdValues.AggregateFunctionTimeAverage, false, true, 30, 45, TestName = "HistoryExtrapolation_TimeAverage_Truncated")]
    [TestCase(UaNodeIdValues.AggregateFunctionTotal, false, true, 60, 45, TestName = "HistoryExtrapolation_Total_Truncated")]
    public async Task ProcessedHistoryKeepsDirectionAndDoesNotMarkRequestedShortIntervalsPartial(uint function, bool reverse,
        bool truncated, double first, double second)
    {
        using var history = new UaMemoryHistoryStore(new UaHistoryOptions
        {
            AggregateConfiguration = new UaAggregateOptions { UseSlopedExtrapolation = true }
        });
        var update = await history.UpdateAsync(new UpdateDataDetails
        {
            NodeId = _node.NodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { Value(0, 0), Value(1, 10) }
        }, new UaHistoryUpdateContext("user", _origin));
        Assert.That(update.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        var end = _origin.AddSeconds(truncated ? 5 : 6);
        using var reader = await history.OpenReaderAsync(_node.NodeId, new ReadProcessedDetails
        {
            StartTime = reverse ? end : _origin.AddSeconds(2),
            EndTime = reverse ? _origin.AddSeconds(2) : end,
            ProcessingInterval = 2000,
            AggregateType = new[] { new UaNodeId(function) },
            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
        });
        var page = await reader.ReadAsync(2);
        Assert.That(page.HasMore, Is.False);
        Assert.That(page.DataValues, Has.Length.EqualTo(2));
        var values = page.DataValues;
        Assert.That(values.Select(value => value.Value!.Value.GetDouble()), Is.EqualTo(new[] { first, second }));
        Assert.That(values.Select(value => value.Value!.Value.Type), Is.All.EqualTo(UaBuiltInType.Double));
        Assert.That(values[0].StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
        Assert.That(values[1].StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
        Assert.That(values.Select(value => value.SourceTimestamp), Is.EqualTo(reverse ? new[] { end, end.AddSeconds(-2) }
            : new[] { _origin.AddSeconds(2), _origin.AddSeconds(4) }));
        Assert.That(values.Select(value => value.ServerTimestamp), Is.EqualTo(values.Select(value => value.SourceTimestamp)));
    }

    /// <summary>
    /// 同一监控公共合同提供默认配置，所有请求均经过源生成过滤器编码。
    /// </summary>
    private UaMonitoredItemState Create(uint function, bool stepped, bool slope) => new(1, _node, _space, new MonitoredItemCreateRequest
    {
        ItemToMonitor = new ReadValueId { NodeId = _node.NodeId, AttributeId = UaAttributeIds.Value },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters
        {
            ClientHandle = 7,
            SamplingInterval = 1000,
            QueueSize = 4,
            DiscardOldest = true,
            Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter
            {
                AggregateType = new UaNodeId(function),
                StartTime = _origin,
                ProcessingInterval = 2000,
                AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
            })
        }
    }, TimestampsToReturn.Both, 20, new UaSubscriptionOptions
    {
        AggregateStepped = stepped,
        AggregateConfiguration = new UaAggregateOptions { UseSlopedExtrapolation = slope }
    }, _clock);

    /// <summary>
    /// 不更新来源时刻也照常调度采样，测试不能以伪造新原始点掩盖外推。
    /// </summary>
    private void Tick(UaMonitoredItemState item, int second, UaDataValue? value = null)
    {
        _clock.Advance(_origin.AddSeconds(second) - _clock.GetUtcNow().UtcDateTime);
        if (value.HasValue) _node.UpdateValue(value.Value);
        item.Sample(_clock, _clock.GetTimestamp());
    }

    /// <summary>
    /// 来源和值独立指定，服务器时刻由生产监控入口设置。
    /// </summary>
    private UaDataValue Value(int second, int number) => new(UaVariant.FromInt32(number), SourceTimestamp: _origin.AddSeconds(second));

    /// <summary>
    /// 每个结果都核对类型、独立手算值、完整状态和区间双时标。
    /// </summary>
    private void Check(UaDataValue value, double expected, UaBuiltInType type, uint status, int start, int end)
    {
        Assert.That(value.Value, Is.Not.Null);
        Assert.That(value.Value!.Value.Type, Is.EqualTo(type));
        Assert.That(type == UaBuiltInType.Int32 ? value.Value.Value.GetInt32() : value.Value.Value.GetDouble(), Is.EqualTo(expected).Within(1e-12));
        Assert.That(value.StatusCode, Is.EqualTo(status));
        Assert.That(value.SourceTimestamp, Is.EqualTo(_origin.AddSeconds(start)));
        Assert.That(value.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(end)));
    }
}
