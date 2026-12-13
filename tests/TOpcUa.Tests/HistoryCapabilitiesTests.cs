using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 检查标准能力图的真实浏览、provider声明隔离、事务失败和实际网络分页，不把元数据存在当作功能通过。
/// </summary>
public sealed class HistoryCapabilitiesTests
{
    /// <summary>
    /// 独立冻结的37函数预期，避免从被测源生成目录反推出相同结果。
    /// </summary>
    private static readonly UaNodeId[] HistoricalFunctions =
    [
        UaNodeIds.AggregateFunctionInterpolative, UaNodeIds.AggregateFunctionAverage, UaNodeIds.AggregateFunctionTimeAverage,
        UaNodeIds.AggregateFunctionTotal, UaNodeIds.AggregateFunctionMinimum, UaNodeIds.AggregateFunctionMaximum,
        UaNodeIds.AggregateFunctionMinimumActualTime, UaNodeIds.AggregateFunctionMaximumActualTime, UaNodeIds.AggregateFunctionRange,
        UaNodeIds.AggregateFunctionAnnotationCount, UaNodeIds.AggregateFunctionCount, UaNodeIds.AggregateFunctionNumberOfTransitions,
        UaNodeIds.AggregateFunctionStart, UaNodeIds.AggregateFunctionEnd, UaNodeIds.AggregateFunctionDelta, UaNodeIds.AggregateFunctionDurationGood,
        UaNodeIds.AggregateFunctionDurationBad, UaNodeIds.AggregateFunctionPercentGood, UaNodeIds.AggregateFunctionPercentBad, UaNodeIds.AggregateFunctionWorstQuality,
        UaNodeIds.AggregateFunctionTimeAverage2, UaNodeIds.AggregateFunctionMinimum2, UaNodeIds.AggregateFunctionMaximum2, UaNodeIds.AggregateFunctionRange2,
        UaNodeIds.AggregateFunctionWorstQuality2, UaNodeIds.AggregateFunctionTotal2, UaNodeIds.AggregateFunctionMinimumActualTime2,
        UaNodeIds.AggregateFunctionMaximumActualTime2, UaNodeIds.AggregateFunctionDurationInStateZero, UaNodeIds.AggregateFunctionDurationInStateNonZero,
        UaNodeIds.AggregateFunctionStandardDeviationSample, UaNodeIds.AggregateFunctionStandardDeviationPopulation,
        UaNodeIds.AggregateFunctionVarianceSample, UaNodeIds.AggregateFunctionVariancePopulation,
        UaNodeIds.AggregateFunctionStartBound, UaNodeIds.AggregateFunctionEndBound, UaNodeIds.AggregateFunctionDeltaBounds
    ];

    /// <summary>
    /// 内置历史和实时目录都包括独立注释计数，每个函数必须有实际对象类型及稳定浏览名。
    /// </summary>
    [Test]
    public void BuiltInDirectoriesHaveExactFunctionsAndStandardTypeRelationships()
    {
        using var store = new UaMemoryHistoryStore();
        var space = new UaAddressSpace("urn:history-capabilities");
        UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions { MinimumInterval = 40 },
            new UaHistoryOptions { PageSize = 3, MaximumContinuationPoints = 7 }, store, maximumSessions: 16);
        Assert.That(space.TryGetNode(UaRoleIds.ServerCapabilitiesTypeRoleSet, out _), Is.False);
        var history = Browse(space, UaNodeIds.HistoryServerCapabilitiesAggregateFunctions, UaNodeIds.Organizes);
        Assert.That(history.Select(value => value.NodeId.NodeId), Is.EquivalentTo(HistoricalFunctions));
        var live = Browse(space, UaNodeIds.ServerCapabilitiesAggregateFunctions, UaNodeIds.Organizes);
        Assert.That(live.Select(value => value.NodeId.NodeId), Is.EquivalentTo(HistoricalFunctions));
        foreach (var function in history)
        {
            Assert.That(function.TypeDefinition.NodeId, Is.EqualTo(UaNodeIds.AggregateFunctionType));
            Assert.That(function.NodeClass, Is.EqualTo(NodeClass.Object));
            Assert.That(function.BrowseName.NamespaceIndex, Is.Zero);
            Assert.That(function.BrowseName.Name, Is.Not.Null.And.Not.Empty);
        }
        Assert.That(history.Single(value => value.NodeId.NodeId == UaNodeIds.AggregateFunctionAverage).BrowseName.Name, Is.EqualTo("Average"));
        Assert.That(Browse(space, UaNodeIds.Server, UaNodeIds.HasComponent).Single(value => value.BrowseName.Name == "ServerCapabilities").NodeId.NodeId,
            Is.EqualTo(UaNodeIds.ServerCapabilities));
        Assert.That(Browse(space, UaNodeIds.ServerCapabilities, UaNodeIds.HasComponent).Single(value => value.BrowseName.Name == "HistoryServerCapabilities").TypeDefinition.NodeId,
            Is.EqualTo(UaNodeIds.HistoryServerCapabilitiesType));
        Assert.That(Read(space, UaNodeIds.HistoryServerCapabilitiesMaxReturnDataValues).Value!.Value.GetUInt32(), Is.EqualTo(3));
        Assert.That(Read(space, UaNodeIds.HistoryServerCapabilitiesMaxReturnEventValues).Value!.Value.GetUInt32(), Is.EqualTo(3));
        Assert.That(Read(space, UaNodeIds.ServerCapabilitiesMinSupportedSampleRate).Value!.Value.GetDouble(), Is.EqualTo(40));
        Assert.That(Read(space, UaNodeIds.ServerCapabilitiesMaxHistoryContinuationPoints).Value!.Value.Value, Is.EqualTo((ushort)7));
        var properties = Browse(space, UaNodeIds.HistoryServerCapabilities, UaNodeIds.HasProperty);
        Assert.That(properties, Has.Length.EqualTo(15));
        foreach (var property in properties.Where(value => value.BrowseName.Name!.EndsWith("Capability", StringComparison.Ordinal)
            || value.BrowseName.Name == "ServerTimestampSupported"))
            Assert.That(Read(space, property.NodeId.NodeId).Value!.Value.GetBoolean(), Is.True, property.BrowseName.Name);
        Assert.That(Browse(space, UaNodeIds.HistoricalDataConfigurationType, UaNodeIds.HasComponent)
                .Single(value => value.BrowseName.Name == "AggregateConfiguration").TypeDefinition.NodeId,
            Is.EqualTo(UaNodeIds.AggregateConfigurationType));
        Assert.That(Browse(space, UaNodeIds.AggregateConfigurationType, UaNodeIds.HasProperty).Select(value => value.BrowseName.Name),
            Is.EquivalentTo(new[] { "TreatUncertainAsBad", "PercentDataBad", "PercentDataGood", "UseSlopedExtrapolation" }));
    }

    /// <summary>
    /// 无provider和未声明能力的provider均不冒充可读写历史，但实时聚合目录保持可用。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void AbsentOrUndeclaredProvidersNeverAdvertiseUnprovenHistory(bool undeclared)
    {
        using var store = new UaMemoryHistoryStore();
        var space = new UaAddressSpace("urn:undeclared-history");
        UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions(), undeclared ? new HistoryProviderProbe(store) : null, maximumSessions: 16);
        foreach (var property in Browse(space, UaNodeIds.HistoryServerCapabilities, UaNodeIds.HasProperty))
        {
            var value = Read(space, property.NodeId.NodeId).Value!.Value;
            if (value.Type == UaBuiltInType.Boolean) Assert.That(value.GetBoolean(), Is.False, property.BrowseName.Name);
            else Assert.That(value.GetUInt32(), Is.Zero);
        }
        Assert.That(Browse(space, UaNodeIds.HistoryServerCapabilitiesAggregateFunctions, UaNodeIds.Organizes), Is.Empty);
        Assert.That(Browse(space, UaNodeIds.ServerCapabilitiesAggregateFunctions, UaNodeIds.Organizes), Has.Length.EqualTo(36));
    }

    /// <summary>
    /// 外部数组和声明可在启动后改变，已公布目录、快照及共同页上限仍保持原始合同。
    /// </summary>
    [TestCase(0u, 5u)]
    [TestCase(2u, 2u)]
    [TestCase(20u, 5u)]
    [TestCase(uint.MaxValue, 5u)]
    public void MutableDeclarationsAreCapturedWithTheActualCommonPageLimit(uint providerLimit, uint expected)
    {
        using var store = new UaMemoryHistoryStore();
        var ids = new[] { UaNodeIds.AggregateFunctionAverage };
        var provider = new DeclaredDataHistoryStore(store, new UaHistoryCapabilities
        {
            AccessHistoryData = true,
            AggregateFunctions = ids,
            MaxReturnDataValues = providerLimit
        });
        var space = new UaAddressSpace("urn:history-snapshot");
        var captured = UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions { PageSize = 5 }, provider, maximumSessions: 16);
        ids[0] = UaNodeIds.AggregateFunctionMaximum;
        provider.Capabilities = new UaHistoryCapabilities { InsertData = true };
        Assert.That(captured.AggregateFunctions, Is.EqualTo(new[] { UaNodeIds.AggregateFunctionAverage }));
        Assert.That(Browse(space, UaNodeIds.HistoryServerCapabilitiesAggregateFunctions, UaNodeIds.Organizes).Single().NodeId.NodeId,
            Is.EqualTo(UaNodeIds.AggregateFunctionAverage));
        Assert.That(Read(space, UaNodeIds.HistoryServerCapabilitiesMaxReturnDataValues).Value!.Value.GetUInt32(), Is.EqualTo(expected));
        Assert.That(Read(space, UaNodeIds.HistoryServerCapabilitiesInsertDataCapability).Value!.Value.GetBoolean(), Is.False);
        Assert.That(Read(space, UaNodeIds.HistoryServerCapabilitiesMaxReturnEventValues).Value!.Value.GetUInt32(), Is.Zero);
    }

    /// <summary>
    /// 声明非法时不发布任何半成品；同一个模型在修正输入后必须能正常安装并浏览函数。
    /// </summary>
    [TestCase("null")]
    [TestCase("missing-list")]
    [TestCase("duplicate")]
    [TestCase("null-id")]
    [TestCase("unknown")]
    [TestCase("event-read")]
    [TestCase("event-write")]
    [TestCase("annotation")]
    [TestCase("annotation-count")]
    [TestCase("too-many")]
    public void InvalidDeclarationsPreserveTheModelAndRecoverAfterCorrection(string partition)
    {
        using var store = new UaMemoryHistoryStore();
        var source = new UaHistoryCapabilities { AccessHistoryData = true };
        var invalid = partition switch
        {
            "null" => null!,
            "missing-list" => source with { AggregateFunctions = null! },
            "duplicate" => source with { AggregateFunctions = new[] { UaNodeIds.AggregateFunctionAverage, UaNodeIds.AggregateFunctionAverage } },
            "null-id" => source with { AggregateFunctions = new[] { default(UaNodeId) } },
            "unknown" => source with { AggregateFunctions = new[] { new UaNodeId("not-installed", 1) } },
            "event-read" => source with { AccessHistoryEvents = true },
            "event-write" => source with { DeleteEvent = true },
            "annotation" => source with { InsertAnnotation = true },
            "annotation-count" => source with { AggregateFunctions = new[] { UaNodeIds.AggregateFunctionAnnotationCount } },
            _ => source with { AggregateFunctions = new UaNodeId[1025] }
        };
        var provider = new DeclaredDataHistoryStore(store) { Capabilities = invalid };
        var space = new UaAddressSpace("urn:invalid-history-capabilities");
        var version = space.ModelVersion;
        if (partition == "unknown")
        {
            var failure = Assert.Throws<UaException>(() => UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions(), provider, maximumSessions: 16));
            Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadAggregateNotSupported));
        }
        else Assert.Throws<ArgumentException>(() => UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions(), provider, maximumSessions: 16));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.TryGetNode(UaNodeIds.ServerCapabilities, out _), Is.False);
        Assert.That(space.TryGetNode(UaNodeIds.AggregateFunctionAverage, out _), Is.False);
        provider.Capabilities = source with { AggregateFunctions = new[] { UaNodeIds.AggregateFunctionAverage } };
        UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions(), provider, maximumSessions: 16);
        Assert.That(Browse(space, UaNodeIds.HistoryServerCapabilitiesAggregateFunctions, UaNodeIds.Organizes).Single().NodeId.NodeId,
            Is.EqualTo(UaNodeIds.AggregateFunctionAverage));
    }

    /// <summary>
    /// 冲突可能发生在图首部或函数末部，两种路径都必须完整回滚，不能覆盖宿主节点或触发部分模型代次。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void StandardIdentityConflictsNeverOverwriteHostNodes(bool function)
    {
        using var store = new UaMemoryHistoryStore();
        var space = new UaAddressSpace("urn:capability-conflict");
        var id = function ? UaNodeIds.AggregateFunctionMaximum : UaNodeIds.ServerCapabilities;
        var original = new UaNode(id, NodeClass.Variable, new UaQualifiedName(0, "OwnedByHost"), new UaLocalizedText("OwnedByHost"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(73)));
        space.AddNode(original);
        var version = space.ModelVersion;
        var error = Assert.Throws<UaException>(() => UaServerCapabilitiesModel.Install(space, new UaSubscriptionOptions(), new UaHistoryOptions(), store, maximumSessions: 16));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.TryGetNode(id, out var retained), Is.True);
        Assert.That(retained, Is.SameAs(original));
        Assert.That(Read(space, id).Value!.Value.GetInt32(), Is.EqualTo(73));
        Assert.That(space.TryGetNode(UaNodeIds.HistoryServerCapabilities, out _), Is.False);
        Assert.That(space.TryGetNode(UaNodeIds.AggregateConfigurationType, out _), Is.False);
    }

    /// <summary>
    /// 标准目录和只读provider经过真实TCP，响应页遵守公布的较小上限，拒绝写入后原值及后继会话保持可用。
    /// </summary>
    [Test]
    public async Task NetworkPagesRespectPublishedLimitsAndReadOnlyFailuresPreserveTheArchive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, Enumerable.Range(1, 6).Select(index => HistoryStoreTests.Value(index, index * 10)).ToArray());
        var provider = new DeclaredDataHistoryStore(store, new UaHistoryCapabilities
        {
            AccessHistoryData = true,
            MaxReturnDataValues = 2,
            AggregateFunctions = new[] { UaNodeIds.AggregateFunctionAverage }
        });
        await using var server = new UaServer { HistoryStore = provider, HistoryOptions = new UaHistoryOptions { PageSize = 5 } };
        server.AddressSpace.AddNode(new UaNode(HistoryStoreTests.NodeId, NodeClass.Variable, new UaQualifiedName(1, "HistoryValue"),
            new UaLocalizedText("HistoryValue"), UaNodeIds.Int32, options: new UaNodeOptions
            { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var metadata = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesMaxReturnDataValues, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesInsertDataCapability, AttributeId = UaAttributeIds.Value }
        }
        }, timeout.Token);
        var metadataValues = metadata.Results!;
        Assert.That(metadataValues.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(metadataValues[0].Value!.Value.GetUInt32(), Is.EqualTo(2));
        Assert.That(metadataValues[1].Value!.Value.GetBoolean(), Is.False);
        var failed = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(
            new UpdateDataDetails { NodeId = HistoryStoreTests.NodeId, PerformInsertReplace = PerformUpdateType.Replace,
                UpdateValues = new[] { HistoryStoreTests.Value(1, 999) } }) }
        }, timeout.Token);
        Assert.That(failed.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadHistoryOperationUnsupported));
        provider.Capabilities = new UaHistoryCapabilities { AccessHistoryData = true, MaxReturnDataValues = 1 };
        var request = new HistoryReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 7)),
            NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId } }
        };
        for (var page = 0; page < 3; page++)
        {
            var result = (await client.HistoryReadAsync(request, timeout.Token)).Results!.Single();
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var values = ((HistoryData)UaMessageEncoding.DecodeExtension(result.HistoryData)!).DataValues!;
            Assert.That(values.Select(value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { page * 20 + 10, page * 20 + 20 }));
            Assert.That(values.Select(value => value.SourceTimestamp), Is.EqualTo(new[] { HistoryStoreTests.Origin.AddSeconds(page * 2 + 1), HistoryStoreTests.Origin.AddSeconds(page * 2 + 2) }));
            Assert.That(result.ContinuationPoint?.Length ?? 0, Is.EqualTo(page < 2 ? 16 : 0));
            request.NodesToRead![0].ContinuationPoint = result.ContinuationPoint;
        }
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
            { NodeId = UaNodeIds.HistoryServerCapabilitiesInsertDataCapability, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromBoolean(true)) } }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.BadNotWritable }));
        var after = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesInsertDataCapability, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(after.Results!.Single().Value!.Value.GetBoolean(), Is.False);
    }

    /// <summary>
    /// 首次启动声明失败不占用监听器，修正后同实例可完成会话和真实能力读取。
    /// </summary>
    [Test]
    public async Task InvalidStartupCanRetryAfterTheProviderDeclarationIsCorrected()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var store = new UaMemoryHistoryStore();
        var provider = new DeclaredDataHistoryStore(store, new UaHistoryCapabilities { AccessHistoryEvents = true });
        await using var server = new UaServer { HistoryStore = provider };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await Assert.ThrowsAsync<ArgumentException>(async () => await server.StartAsync(endpoint, timeout.Token));
        Assert.That(server.Endpoint, Is.Null);
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.HistoryServerCapabilities, out _), Is.False);
        provider.Capabilities = new UaHistoryCapabilities { AccessHistoryData = true };
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesAccessHistoryDataCapability, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Single().Value!.Value.GetBoolean(), Is.True);
    }

    /// <summary>
    /// 事件页使用独立上限且不受较小数据页限制，最后一页准确结束；目录和真实响应通过同一TCP会话核对。
    /// </summary>
    [Test]
    public async Task EventPagesUseTheirOwnProviderLimitAndRetainAllIdentities()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new UaMemoryHistoryStore();
        var provider = new DeclaredEventHistoryStore(store, new UaHistoryCapabilities
        { AccessHistoryData = true, AccessHistoryEvents = true, MaxReturnDataValues = 1, MaxReturnEventValues = 2 });
        await using var server = new UaServer { HistoryStore = provider, HistoryOptions = new UaHistoryOptions { PageSize = 5 } };
        server.AddressSpace.AddNode(new UaNode(HistoryEventTests.NotifierId, NodeClass.Object, new UaQualifiedName(1, "HistoryEvents"),
            new UaLocalizedText("HistoryEvents"), eventNotifier: EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite));
        var update = await HistoryEventTests.Update(store, server, PerformUpdateType.Insert,
            HistoryEventTests.Row(1, 1, 500, "one"), HistoryEventTests.Row(2, 2, 600, "two"), HistoryEventTests.Row(3, 3, 700, "three"));
        Assert.That(update.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.GoodEntryInserted, 3)));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var published = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.HistoryServerCapabilitiesMaxReturnEventValues, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(published.Results!.Single().Value!.Value.GetUInt32(), Is.EqualTo(2));
        var request = new HistoryReadRequest
        {
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryEventTests.Details()),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryEventTests.NotifierId } }
        };
        var first = (await client.HistoryReadAsync(request, timeout.Token)).Results!.Single();
        Assert.That(first.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(((HistoryEvent)UaMessageEncoding.DecodeExtension(first.HistoryData)!).Events!.Select(HistoryEventTests.Message),
            Is.EqualTo(new[] { "one", "two" }));
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        request.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var last = (await client.HistoryReadAsync(request, timeout.Token)).Results!.Single();
        Assert.That(last.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(HistoryEventTests.Message(((HistoryEvent)UaMessageEncoding.DecodeExtension(last.HistoryData)!).Events!.Single()), Is.EqualTo("three"));
        Assert.That(last.ContinuationPoint, Is.Null.Or.Empty);
    }

    /// <summary>
    /// 浏览只取正向标准关系，结果包含真实类型和身份以便核对声明与实例的区别。
    /// </summary>
    private static ReferenceDescription[] Browse(UaAddressSpace space, UaNodeId id, UaNodeId reference) => space.Browse(new BrowseDescription
    { NodeId = id, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = reference, ResultMask = UaBrowseResultMasks.All });

    /// <summary>
    /// 读取必须先核对完整品质，不将缺失节点的空值当成默认能力。
    /// </summary>
    private static UaDataValue Read(UaAddressSpace space, UaNodeId id)
    {
        Assert.That(space.TryGetNode(id, out var node), Is.True);
        var value = node!.Read(UaAttributeIds.Value);
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return value;
    }
}
