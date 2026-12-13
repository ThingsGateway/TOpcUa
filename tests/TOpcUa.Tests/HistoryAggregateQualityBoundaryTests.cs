using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证历史请求配置与短尾区间的标准品质边界，期望由独立官方语料核实。</summary>
public sealed class HistoryAggregateQualityBoundaryTests
{
    /// <summary>成功计算信息位必须与品质及Partial独立比较。</summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;

    /// <summary>显式选择历史分发规则后，空与全零配置才使用同一节点默认品质。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionCount, false, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, true, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, false, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, true, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, false, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, true, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, false, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, true, true)]
    public async Task ImplicitConfigurationUsesHistoricalDefaults(uint function, bool reverse, bool external)
    {
        foreach (var missing in new[] { false, true })
        {
            var details = Request(function, reverse ? 2 : 0, reverse ? 0 : 2, 2000);
            details.AggregateConfiguration = missing ? null! : new AggregateConfiguration();
            using var reader = await Open(QualityValues(), details, new UaHistoryOptions { UseHistorianAggregateConfiguration = true }, external);
            var value = (await reader.ReadAsync(1)).DataValues.Single();
            Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated), $"missing={missing}");
            Assert.That(value.SourceTimestamp, Is.EqualTo(details.StartTime));
            Assert.That(value.ServerTimestamp, Is.EqualTo(details.StartTime));
            Assert.That(function == UaNodeIdValues.AggregateFunctionCount ? value.Value!.Value.GetInt32()
                : value.Value!.Value.GetDouble(), Is.EqualTo(function == UaNodeIdValues.AggregateFunctionCount ? 1 : reverse ? 102 : 100));
        }
    }

    /// <summary>未启用规则时，全零阈值仍为显式配置，不能因历史入口修复改变已有结果。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionCount, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, true)]
    public async Task DefaultHistoryKeepsExplicitZeroThresholds(uint function, bool external)
    {
        var details = Request(function, 0, 2, 2000);
        details.AggregateConfiguration = new AggregateConfiguration();
        using var reader = await Open(QualityValues(), details, new UaHistoryOptions(), external);
        Assert.That((await reader.ReadAsync(1)).DataValues.Single().StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>查询尾窗比处理刻度短但仍在真实数据覆盖内，不标记数据缺失。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionCount, false, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, true, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, false, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, true, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, false, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, true, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, false, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, true, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, false, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, true, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, false, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, true, true)]
    public async Task CoveredShortIntervalHasNoPartialBit(uint function, bool reverse, bool external)
    {
        var data = new[] {
            HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20),
            HistoryStoreTests.Value(3, 30), HistoryStoreTests.Value(4, 40), HistoryStoreTests.Value(5, 50) };
        var details = Request(function, reverse ? 4.5 : 0.5, reverse ? 0.5 : 4.5, 1500);
        using var reader = await Open(data, details, new(), external);
        var results = (await reader.ReadAsync(4)).DataValues;
        Assert.That(results, Has.Length.EqualTo(3));
        Assert.That(results.Select(static value => value.StatusCode & UaStatusCodeMasks.HistorianPartial), Is.All.Zero);
        Assert.That(results[^1].SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(reverse ? 1.5 : 3.5)));
        Assert.That(results[^1].Value, Is.Not.Null);
    }

    /// <summary>实际历史首尾落在窗口内部时仍设置Partial，查询长度不代替覆盖事实。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionCount, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionMinimum, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionMaximum, true)]
    public async Task ActualCoverageEdgesStillHavePartialBit(uint function, bool reverse)
    {
        var values = new[] { HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20), HistoryStoreTests.Value(3, 30) };
        using var reader = await Open(values, Request(function, reverse ? 4 : 0, reverse ? 0 : 4, 2000), new(), false);
        var result = (await reader.ReadAsync(2)).DataValues;
        Assert.That(result, Has.Length.EqualTo(2));
        Assert.That(result.Select(static value => value.StatusCode & UaStatusCodeMasks.HistorianPartial),
            Is.All.EqualTo(UaStatusCodeMasks.HistorianPartial));
        Assert.That(result.Select(static value => value.Value), Is.All.Not.Null);
    }

    /// <summary>显式100/0保持定义的零好值门槛，不能被全零隐式配置规则吞并。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionCount, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, false)]
    [TestCase(UaNodeIdValues.AggregateFunctionCount, true)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage, true)]
    public async Task ExplicitGoodThresholdZeroRemainsExplicit(uint function, bool external)
    {
        var details = Request(function, 0, 2, 2000);
        details.AggregateConfiguration = new AggregateConfiguration { PercentDataBad = 100, PercentDataGood = 0 };
        using var reader = await Open(QualityValues(), details, new UaHistoryOptions { UseHistorianAggregateConfiguration = true }, external);
        Assert.That((await reader.ReadAsync(1)).DataValues.Single().StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>历史规则拒绝无效的总阈值和越界百分比，正常后继请求仍可使用同一来源事实。</summary>
    [TestCase(30, 50, false, false)]
    [TestCase(0, 0, true, false)]
    [TestCase(0, 0, false, true)]
    [TestCase(101, 100, false, false)]
    [TestCase(100, 101, false, false)]
    public async Task HistorianConfigurationRejectsInvalidEffectivePercentages(byte bad, byte good, bool uncertain, bool sloped)
    {
        var options = new UaHistoryOptions { UseHistorianAggregateConfiguration = true };
        foreach (var external in new[] { false, true })
        {
            var details = Request(UaNodeIdValues.AggregateFunctionCount, 0, 2, 2000);
            details.AggregateConfiguration = new AggregateConfiguration
            { PercentDataBad = bad, PercentDataGood = good, TreatUncertainAsBad = uncertain, UseSlopedExtrapolation = sloped };
            var error = await Assert.ThrowsAsync<UaException>(async () =>
            {
                using var reader = await Open(QualityValues(), details, options, external);
            });
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateInvalidInputs), $"external={external}");
            details.AggregateConfiguration = new AggregateConfiguration { PercentDataBad = 100, PercentDataGood = 0 };
            using var next = await Open(QualityValues(), details, options, external);
            Assert.That((await next.ReadAsync(1)).DataValues.Single().StatusCode, Is.EqualTo(Calculated));
        }
    }

    /// <summary>官方规则只在历史边界选择默认品质，节点默认优先于存储默认。</summary>
    [Test]
    public async Task HistorianConfigurationUsesTheNodesEffectiveDefaults()
    {
        var nodeDefaults = new UaAggregateOptions { PercentDataBad = 50, PercentDataGood = 50 };
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions
        {
            UseHistorianAggregateConfiguration = true,
            DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
            {
                [HistoryStoreTests.NodeId] = new() { AggregateConfiguration = nodeDefaults }
            }
        });
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, QualityValues());
        foreach (var configuration in new AggregateConfiguration?[] { null, new(), new() { UseServerCapabilitiesDefaults = true } })
        {
            var details = Request(UaNodeIdValues.AggregateFunctionCount, 0, 2, 2000);
            details.AggregateConfiguration = configuration!;
            using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, details);
            Assert.That((await reader.ReadAsync(1)).DataValues.Single().StatusCode, Is.EqualTo(Calculated));
        }
    }

    /// <summary>请求显式选择默认时忽略其它覆盖字段，不能因未选中的非法百分比拒绝节点默认。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ExplicitDefaultSelectionIgnoresUnusedPercentages(bool external)
    {
        var details = Request(UaNodeIdValues.AggregateFunctionCount, 0, 2, 2000);
        details.AggregateConfiguration = new AggregateConfiguration
        {
            UseServerCapabilitiesDefaults = true,
            PercentDataGood = byte.MaxValue,
            PercentDataBad = byte.MaxValue,
            UseSlopedExtrapolation = true
        };
        using var reader = await Open(QualityValues(), details,
            new UaHistoryOptions { UseHistorianAggregateConfiguration = true }, external);
        var value = (await reader.ReadAsync(1)).DataValues.Single();
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
        Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(1));
    }

    /// <summary>没有启用历史规则时保留原来的空配置拒绝，不把外部源遗留在失败路径。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DefaultHistoryRejectsNullConfigurationAndReleasesExternalSource(bool external)
    {
        var details = Request(UaNodeIdValues.AggregateFunctionCount, 0, 2, 2000);
        details.AggregateConfiguration = null!;
        if (external)
        {
            var source = new ExternalHistoryDataSource(QualityValues());
            var error = await Assert.ThrowsAsync<UaException>(async () =>
                await UaHistoryProcessing.OpenProcessedAsync(source, details));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateConfigurationRejected));
            Assert.That(source.Disposed, Is.True);
            Assert.That(source.ReadValues, Is.Zero);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () =>
            {
                using var reader = await Open(QualityValues(), details, new(), false);
            });
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateConfigurationRejected));
        }
    }

    /// <summary>无效节点默认只在实际使用历史规则时拒绝，不能悄悄放宽或替换阈值。</summary>
    [Test]
    public async Task HistorianConfigurationValidatesSelectedNodeDefaults()
    {
        var options = new UaHistoryOptions
        {
            UseHistorianAggregateConfiguration = true,
            AggregateConfiguration = new UaAggregateOptions { PercentDataBad = 30, PercentDataGood = 50 }
        };
        foreach (var external in new[] { false, true })
        {
            var details = Request(UaNodeIdValues.AggregateFunctionCount, 0, 2, 2000);
            var error = await Assert.ThrowsAsync<UaException>(async () =>
            {
                using var reader = await Open(QualityValues(), details, options, external);
            });
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateInvalidInputs));
            details.AggregateConfiguration = new AggregateConfiguration { PercentDataBad = 100, PercentDataGood = 0 };
            using var explicitReader = await Open(QualityValues(), details, options, external);
            Assert.That((await explicitReader.ReadAsync(1)).DataValues.Single().StatusCode, Is.EqualTo(Calculated));
        }
    }

    /// <summary>全零节点默认是选定的实际阈值，严格历史配置不能把它再次解释为另一组默认。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ZeroNodeDefaultsAreRejectedOnlyWhenSelected(bool external)
    {
        var options = new UaHistoryOptions
        {
            UseHistorianAggregateConfiguration = true,
            AggregateConfiguration = new UaAggregateOptions
            { PercentDataBad = 0, PercentDataGood = 0, TreatUncertainAsBad = false }
        };
        var details = Request(UaNodeIdValues.AggregateFunctionCount, 0, 2, 2000);
        details.AggregateConfiguration = new AggregateConfiguration();
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            using var reader = await Open(QualityValues(), details, options, external);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateInvalidInputs));
        details.AggregateConfiguration = new AggregateConfiguration { PercentDataBad = 100, PercentDataGood = 0 };
        using var valid = await Open(QualityValues(), details, options, external);
        Assert.That((await valid.ReadAsync(1)).DataValues.Single().StatusCode, Is.EqualTo(Calculated));
    }

    /// <summary>历史外部源开始异步后，请求可变配置不能改写已经固定的品质策略。</summary>
    [Test]
    public async Task HistorianConfigurationIsFrozenBeforeExternalAwait()
    {
        var details = Request(UaNodeIdValues.AggregateFunctionCount, 0, 2, 2000);
        details.AggregateConfiguration = new AggregateConfiguration();
        var source = new ExternalHistoryDataSource(QualityValues())
        {
            BeforeOpen = _ =>
            {
                details.AggregateConfiguration.PercentDataBad = 100;
                details.AggregateConfiguration.PercentDataGood = 0;
                return ValueTask.CompletedTask;
            }
        };
        using var reader = await UaHistoryProcessing.OpenProcessedAsync(source, details,
            new UaHistoryOptions { UseHistorianAggregateConfiguration = true });
        Assert.That((await reader.ReadAsync(1)).DataValues.Single().StatusCode,
            Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
        Assert.That(source.Disposed, Is.True);
    }

    /// <summary>历史全零兼容策略不能改写实时过滤器的显式零门槛或持久化品质字段。</summary>
    [TestCase(UaNodeIdValues.AggregateFunctionCount)]
    [TestCase(UaNodeIdValues.AggregateFunctionAverage)]
    public void LiveExplicitZeroThresholdKeepsItsConfiguration(uint function)
    {
        var start = HistoryStoreTests.Origin;
        var received = new List<UaDataValue>();
        var filter = new AggregateFilter
        {
            StartTime = start,
            ProcessingInterval = 2000,
            AggregateType = new UaNodeId(function),
            AggregateConfiguration = new AggregateConfiguration()
        };
        var state = new UaAggregateMonitoredItemState(filter, 1000, 4, true,
            new UaSubscriptionOptions(), start, received.Add);
        state.Sample(HistoryStoreTests.Value(0, 100), start);
        state.Sample(HistoryStoreTests.Value(1, 999) with { StatusCode = UaStatusCodes.Bad }, start.AddSeconds(1));
        state.Sample(HistoryStoreTests.Value(2, 102), start.AddSeconds(2));
        Assert.That(received, Has.Count.EqualTo(1));
        Assert.That(received[0].StatusCode, Is.EqualTo(Calculated));
        Assert.That(received[0].SourceTimestamp, Is.EqualTo(start));
        Assert.That(received[0].ServerTimestamp, Is.EqualTo(start.AddSeconds(2)));
        var revised = (AggregateFilterResult)UaMessageEncoding.DecodeExtension(state.CreateResult())!;
        Assert.That(revised.RevisedAggregateConfiguration.PercentDataGood, Is.Zero);
        Assert.That(revised.RevisedAggregateConfiguration.PercentDataBad, Is.Zero);
        Assert.That(state.CreateFilter().AggregateConfiguration.PercentDataGood, Is.Zero);
        Assert.That(state.CreateFilter().AggregateConfiguration.PercentDataBad, Is.Zero);
    }

    /// <summary>默认配置在打开游标时固定，请求对象和后继配置不能改写已经接纳的页。</summary>
    private static ReadProcessedDetails Request(uint function, double first, double last, double interval) => new()
    {
        StartTime = HistoryStoreTests.Origin.AddSeconds(first),
        EndTime = HistoryStoreTests.Origin.AddSeconds(last),
        ProcessingInterval = interval,
        AggregateType = [new UaNodeId(function)],
        AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
    };

    /// <summary>固定一个坏点以区分默认品质与显式零门槛，不从被测配置函数取得预期。</summary>
    private static UaDataValue[] QualityValues() =>
        [HistoryStoreTests.Value(0, 100), HistoryStoreTests.Value(1, 101) with { StatusCode = UaStatusCodes.Bad },
            HistoryStoreTests.Value(2, 102)];

    /// <summary>内存归档与公开外部组合器消费相同记录，返回游标独占结果所需正文。</summary>
    private static async ValueTask<IUaHistoryReader> Open(UaDataValue[] values, ReadProcessedDetails details,
        UaHistoryOptions options, bool external)
    {
        if (external)
            return await UaHistoryProcessing.OpenProcessedAsync(new ExternalHistoryDataSource(values, 1), details, options);
        using var store = new UaMemoryHistoryStore(options);
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
        return await store.OpenReaderAsync(HistoryStoreTests.NodeId, details, CancellationToken.None);
    }
}
