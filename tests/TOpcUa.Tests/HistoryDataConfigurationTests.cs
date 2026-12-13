using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 逐变量历史合同必须同时改变真实计算与标准配置图，输入所有权、共享身份和事务失败分别验证。
/// </summary>
public sealed class HistoryDataConfigurationTests
{
    /// <summary>
    /// 第二个变量使用相同数据和独立阶梯合同，避免把不同原始值误当成配置差异。
    /// </summary>
    private static readonly UaNodeId SteppedId = new("SteppedHistory", 1);
    /// <summary>
    /// 独立业务配置不占用标准默认身份。
    /// </summary>
    private static readonly UaNodeId ConfigurationId = new("SteppedHistory.Configuration", 1);
    /// <summary>
    /// 完整计算信息位独立声明为测试预期，不从计算结果剥离品质。
    /// </summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;

    /// <summary>
    /// 相同数据在指定时刻和时间平均产生独立手算结果；清空原配置字典不能改变已经构造的provider。
    /// </summary>
    [Test]
    public async Task OwnedConfigurationsDriveIndependentAtTimeAndTimeAverageValues()
    {
        var configuration = new UaHistoricalDataConfiguration { ConfigurationId = ConfigurationId, Stepped = true };
        var input = new Dictionary<UaNodeId, UaHistoricalDataConfiguration> { [SteppedId] = configuration };
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions { DataConfigurations = input });
        input.Clear();
        Assert.That(store.GetDataConfiguration(SteppedId), Is.EqualTo(configuration));
        foreach (var id in new[] { HistoryStoreTests.NodeId, SteppedId })
        {
            await Insert(store, id, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(10, 100));
            using var reader = await store.OpenReaderAsync(id, new ReadAtTimeDetails
            {
                UseSimpleBounds = true,
                ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5), HistoryStoreTests.Origin.AddSeconds(10) }
            });
            var values = (await reader.ReadAsync(2)).DataValues;
            Assert.That(values.Select(value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { id == SteppedId ? 0 : 50, 100 }));
            Assert.That(values.Select(value => value.StatusCode), Is.EqualTo(new[]
                { UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated, UaStatusCodes.Good }));
            Assert.That(values[0].SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(5)));
            using var processed = await store.OpenReaderAsync(id, Details(UaNodeIds.AggregateFunctionTimeAverage2));
            var average = (await processed.ReadAsync(1)).DataValues.Single();
            Assert.That(average.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Double));
            Assert.That(average.Value!.Value.GetDouble(), Is.EqualTo(id == SteppedId ? 0 : 50));
            Assert.That(average.StatusCode, Is.EqualTo(Calculated));
            Assert.That(average.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin));
        }
    }

    /// <summary>
    /// 同一半开区间的一好一坏恰好达到50%阈值，默认100%与变量50%产生不同完整品质，显式请求可以覆盖默认。
    /// </summary>
    [Test]
    public async Task QualityDefaultsAndExplicitOverridesApplyOnlyToTheirOwnNode()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions
        {
            DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
            {
                [SteppedId] = new() { ConfigurationId = ConfigurationId, AggregateConfiguration = new UaAggregateOptions { PercentDataGood = 50 } }
            }
        });
        foreach (var id in new[] { HistoryStoreTests.NodeId, SteppedId })
        {
            await Insert(store, id, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(5, 500) with { StatusCode = UaStatusCodes.BadNoData },
                HistoryStoreTests.Value(10, 100));
            using var reader = await store.OpenReaderAsync(id, Details(UaNodeIds.AggregateFunctionCount));
            var value = (await reader.ReadAsync(1)).DataValues.Single();
            Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(1));
            Assert.That(value.StatusCode, Is.EqualTo(Calculated | (id == SteppedId ? UaStatusCodes.Good : UaStatusCodes.UncertainDataSubNormal)));
        }
        var explicitConfiguration = Details(UaNodeIds.AggregateFunctionCount);
        explicitConfiguration.AggregateConfiguration = new AggregateConfiguration { PercentDataBad = 100, PercentDataGood = 100, TreatUncertainAsBad = true };
        using var overridden = await store.OpenReaderAsync(SteppedId, explicitConfiguration);
        var result = (await overridden.ReadAsync(1)).DataValues.Single();
        Assert.That(result.Value!.Value.GetInt32(), Is.EqualTo(1));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.UncertainDataSubNormal | Calculated));
    }

    /// <summary>
    /// 变量通过HasHistoricalConfiguration指向实际合同，默认配置和业务配置的Stepped及品质字段必须分别准确。
    /// </summary>
    [Test]
    public void PublishedBindingsMatchTheProvidersActualDefaultsAndOverrides()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions
        {
            DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
            {
                [SteppedId] = new()
                {
                    ConfigurationId = ConfigurationId,
                    Stepped = true,
                    AggregateConfiguration = new UaAggregateOptions { TreatUncertainAsBad = false, PercentDataBad = 75, PercentDataGood = 50, UseSlopedExtrapolation = true }
                }
            }
        });
        var space = Space();
        UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions(), store, maximumSessions: 16);
        Assert.That(Browse(space, HistoryStoreTests.NodeId, UaNodeIds.HasHistoricalConfiguration).Single().NodeId.NodeId, Is.EqualTo(UaNodeIds.HAConfiguration));
        var stepped = Browse(space, SteppedId, UaNodeIds.HasHistoricalConfiguration).Single();
        Assert.That(stepped.NodeId.NodeId, Is.EqualTo(ConfigurationId));
        Assert.That(stepped.TypeDefinition.NodeId, Is.EqualTo(UaNodeIds.HistoricalDataConfigurationType));
        Assert.That(Property(space, ConfigurationId, "Stepped").GetBoolean(), Is.True);
        Assert.That(Property(space, UaNodeIds.HAConfiguration, "Stepped").GetBoolean(), Is.False);
        var aggregate = Browse(space, ConfigurationId, UaNodeIds.HasComponent).Single(value => value.BrowseName.Name == "AggregateConfiguration").NodeId.NodeId;
        Assert.That(Property(space, aggregate, "TreatUncertainAsBad").GetBoolean(), Is.False);
        Assert.That(Property(space, aggregate, "PercentDataBad").GetByte(), Is.EqualTo(75));
        Assert.That(Property(space, aggregate, "PercentDataGood").GetByte(), Is.EqualTo(50));
        Assert.That(Property(space, aggregate, "UseSlopedExtrapolation").GetBoolean(), Is.True);
        Assert.That(space.TryGetNode(UaNodeIds.HasHistoricalConfiguration, out var reference), Is.True);
        Assert.That(((UaLocalizedText)reference!.Read(UaAttributeIds.InverseName).Value!.Value.Value!).Text, Is.EqualTo("HistoricalConfigurationOf"));
    }

    /// <summary>
    /// 共享身份具有相同值时只安装一次，来源根包含路径分隔符时也不能与另一个根的子属性冲突。
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void EquivalentSharingAndSeparatedRootNamesKeepExactBindings(bool shared)
    {
        var first = new UaHistoricalDataConfiguration { ConfigurationId = new UaNodeId("Configuration/Stepped", 1), Stepped = true };
        var second = shared ? first with { AggregateConfiguration = first.AggregateConfiguration with { } }
            : first with { ConfigurationId = new UaNodeId("Configuration/Stepped/Stepped", 1), Stepped = false };
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions
        {
            DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
            { [HistoryStoreTests.NodeId] = first, [SteppedId] = second }
        });
        var space = Space();
        UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions(), store, maximumSessions: 16);
        var firstId = Browse(space, HistoryStoreTests.NodeId, UaNodeIds.HasHistoricalConfiguration).Single().NodeId.NodeId;
        var secondId = Browse(space, SteppedId, UaNodeIds.HasHistoricalConfiguration).Single().NodeId.NodeId;
        Assert.That(firstId, Is.EqualTo(first.ConfigurationId));
        Assert.That(secondId, Is.EqualTo(second.ConfigurationId));
        Assert.That(Property(space, firstId, "Stepped").GetBoolean(), Is.True);
        Assert.That(Property(space, secondId, "Stepped").GetBoolean(), Is.EqualTo(shared));
        Assert.That(Browse(space, firstId, UaNodeIds.HasHistoricalConfiguration, BrowseDirection.Inverse).Length, Is.EqualTo(shared ? 2 : 1));
    }

    /// <summary>
    /// 同一标准默认身份不能同时表示线性和阶梯；拒绝时能力节点和历史引用都不能部分进入模型。
    /// </summary>
    [Test]
    public void ConflictingSharedIdentityRejectsTheEntireStartupModel()
    {
        using var store = new UaMemoryHistoryStore(new UaHistoryOptions
        {
            DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
            { [SteppedId] = new() { Stepped = true } }
        });
        var space = Space();
        var before = space.ModelVersion;
        Assert.Throws<ArgumentException>(() => UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions(), store, maximumSessions: 16));
        Assert.That(space.ModelVersion, Is.EqualTo(before));
        Assert.That(space.TryGetNode(UaNodeIds.HAConfiguration, out _), Is.False);
        Assert.That(space.TryGetNode(UaNodeIds.ServerCapabilities, out _), Is.False);
        Assert.That(Browse(space, SteppedId, UaNodeIds.HasHistoricalConfiguration), Is.Empty);
    }

    /// <summary>
    /// 配置键、对象身份、品质和目录预算在创建provider前验证，不能让非法配置延迟污染运行中的历史请求。
    /// </summary>
    [TestCase("null-key")]
    [TestCase("null-value")]
    [TestCase("null-id")]
    [TestCase("standard-id")]
    [TestCase("null-quality")]
    [TestCase("bad-quality")]
    [TestCase("capacity")]
    public void InvalidConfigurationEntriesAreRejectedBeforeAStoreCanBeUsed(string partition)
    {
        var configuration = new UaHistoricalDataConfiguration { ConfigurationId = ConfigurationId };
        var input = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
        {
            [partition == "null-key" ? default : SteppedId] = partition switch
            {
                "null-value" => null!,
                "null-id" => configuration with { ConfigurationId = default },
                "standard-id" => configuration with { ConfigurationId = UaNodeIds.Server },
                "null-quality" => configuration with { AggregateConfiguration = null! },
                "bad-quality" => configuration with { AggregateConfiguration = new UaAggregateOptions { PercentDataGood = 101 } },
                _ => configuration
            }
        };
        if (partition == "capacity") input.Add(HistoryStoreTests.NodeId, configuration);
        var options = new UaHistoryOptions { DataConfigurations = input, MaximumNodes = partition == "capacity" ? 1 : 10 };
        if (partition == "bad-quality")
        {
            var failure = Assert.Throws<UaException>(() => new UaMemoryHistoryStore(options));
            Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateConfigurationRejected));
        }
        else if (partition == "capacity") Assert.Throws<ArgumentOutOfRangeException>(() => new UaMemoryHistoryStore(options));
        else Assert.Throws<ArgumentException>(() => new UaMemoryHistoryStore(options));
    }

    /// <summary>
    /// 测试业务变量显式开放历史读，普通当前值不承担归档语义。
    /// </summary>
    private static UaAddressSpace Space()
    {
        var result = new UaAddressSpace("urn:historical-data-configuration");
        foreach (var id in new[] { HistoryStoreTests.NodeId, SteppedId })
            result.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, id.StringIdentifier), new UaLocalizedText(id.StringIdentifier),
                UaNodeIds.Int32, options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead }));
        return result;
    }

    /// <summary>
    /// 各变量逐值提交相同原始数据，先检查操作结果，避免读取空归档造成错误比较。
    /// </summary>
    private static async Task Insert(UaMemoryHistoryStore store, UaNodeId id, params UaDataValue[] values)
    {
        var update = await store.UpdateAsync(new UpdateDataDetails { NodeId = id, PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = values }, HistoryStoreTests.Context);
        Assert.That(update.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.Good, values.Length)));
    }

    /// <summary>
    /// 固定0到10秒的独立手算区间，最后精确端点只作为右边界。
    /// </summary>
    private static ReadProcessedDetails Details(UaNodeId function) => new()
    {
        StartTime = HistoryStoreTests.Origin,
        EndTime = HistoryStoreTests.Origin.AddSeconds(10),
        ProcessingInterval = 10000,
        AggregateType = new[] { function },
        AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
    };

    /// <summary>
    /// 浏览完整身份及类型，反向历史关系用于检查共享配置的消费者数。
    /// </summary>
    private static ReferenceDescription[] Browse(UaAddressSpace space, UaNodeId id, UaNodeId reference, BrowseDirection direction = BrowseDirection.Forward)
        => space.Browse(new BrowseDescription { NodeId = id, ReferenceTypeId = reference, BrowseDirection = direction, ResultMask = UaBrowseResultMasks.All });

    /// <summary>
    /// 从标准属性关系解析实际子节点，不依赖业务子节点身份的实现格式。
    /// </summary>
    private static UaVariant Property(UaAddressSpace space, UaNodeId parent, string name)
    {
        var id = Browse(space, parent, UaNodeIds.HasProperty).Single(value => value.BrowseName == new UaQualifiedName(0, name)).NodeId.NodeId;
        Assert.That(space.TryGetNode(id, out var node), Is.True);
        var result = node!.Read(UaAttributeIds.Value);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.Value!.Value;
    }
}
