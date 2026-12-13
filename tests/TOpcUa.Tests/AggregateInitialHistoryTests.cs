using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实订阅管理器、生产归档和受控异步边界验证聚合初值，期望值来自独立半开区间手算。
/// </summary>
public sealed class AggregateInitialHistoryTests
{
    /// <summary>
    /// 初值请求和发布均属于同一测试会话，不能借其它会话消费结果。
    /// </summary>
    private static readonly UaNodeId Session = new("aggregate-initial-session");
    /// <summary>
    /// 业务变量不使用任意标准数字身份。
    /// </summary>
    private static readonly UaNodeId SignalId = new("Aggregate.Initial.Signal", 1);
    /// <summary>
    /// 结果必须具有完整计算信息位，不能仅检查严重级别。
    /// </summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;
    /// <summary>
    /// 真实生产归档由用例持有，装饰器不接管其释放。
    /// </summary>
    private UaMemoryHistoryStore _store = null!;
    /// <summary>
    /// 暂停和故障发生在真实游标已取得之后，Opened和Released证明实际资源归还。
    /// </summary>
    private HistoryProviderProbe _probe = null!;
    /// <summary>
    /// 单调调度与来源时间采用同一个可控时钟。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 当前源、模型和订阅全部独占于本用例。
    /// </summary>
    private UaAddressSpace _space = null!;
    /// <summary>
    /// 当前值在同来源时刻故意不同于归档值，用于检出合并时错误覆盖或重复计数。
    /// </summary>
    private UaNode _node = null!;
    /// <summary>
    /// 唯一订阅管理器拥有本用例的TimerX，结束时统一停止。
    /// </summary>
    private UaSubscriptionManager _manager = null!;
    /// <summary>
    /// 所有同步点和发布都受该短超时约束，失败不能留下永久等待。
    /// </summary>
    private CancellationTokenSource _timeout = null!;
    /// <summary>
    /// 固定历史网格的起点，不使用系统时间计算预期结果。
    /// </summary>
    private DateTime _origin;
    /// <summary>
    /// 当前订阅身份由实际创建响应取得，测试不猜测数字ID。
    /// </summary>
    private uint _subscription;

    /// <summary>
    /// 归档0、10、20、30、40后推进到4秒；当前值999与归档末点具有相同来源时刻。
    /// </summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _clock = new HandshakeClock();
        _origin = _clock.GetUtcNow().UtcDateTime;
        _store = new UaMemoryHistoryStore();
        var result = await _store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = SignalId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 5).Select(second => Value(second, second * 10)).ToArray()
        }, HistoryStoreTests.Context);
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromSeconds(4));
        _space = new UaAddressSpace("urn:aggregate-initial-tests");
        _node = new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "Signal"), new UaLocalizedText("Signal"), UaNodeIds.Int32,
            Value(4, 999), options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead });
        _space.AddNode(_node);
        _probe = new HistoryProviderProbe(_store);
        _manager = CreateManager(_probe);
        _subscription = Subscribe();
    }

    /// <summary>
    /// 所有等待先取消，再停止调度和释放自有归档；暂停装饰器始终放行以便失败收尾。
    /// </summary>
    [TearDown]
    public void ReleaseState()
    {
        _probe.Resume();
        _timeout.Cancel();
        _manager.Dispose();
        _store.Dispose();
        _timeout.Dispose();
    }

    /// <summary>
    /// 一页一个值仍必须完整填充两个历史区间；同来源时刻的当前999不能覆盖归档40或被重复计数。
    /// </summary>
    [Test]
    public async Task PagedInitialHistoryAndDuplicateLiveTimeKeepExactIntervalValues()
    {
        var created = await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Check(await Changes(), new[] { 5.0, 25.0 }, _origin);
        Advance(1, 50);
        Advance(1, 60);
        Check(await Changes(), new[] { 45.0 }, _origin.AddSeconds(4));
        Assert.That(_probe.Opened, Is.EqualTo(1));
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// provider等待不阻塞调度，期间采样仍保留；初值完成前不能发布缺失历史的区间。
    /// </summary>
    [Test]
    public async Task PendingHistoryBuffersLiveSamplesAndDefersIncompleteNotifications()
    {
        ReplaceManager(pause: true);
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        var initialKeepAlive = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, _timeout.Token);
        Assert.That(initialKeepAlive.NotificationMessage.NotificationData, Is.Null.Or.Empty);
        var creation = _manager.CreateItemsAsync(CreateRequest(), _timeout.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        var publish = _manager.Publish(new PublishRequest { RequestHeader = Header() }, _timeout.Token).AsTask();
        Advance(1, 50);
        Advance(1, 60);
        Assert.That(creation.IsCompleted, Is.False);
        Assert.That(publish.IsCompleted, Is.False);
        _probe.Resume();
        Assert.That((await creation.WaitAsync(_timeout.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        _manager.ProcessDueWork();
        Check(Decode(await publish.WaitAsync(_timeout.Token)), new[] { 5.0, 25.0, 45.0 }, _origin);
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 首读真实故障产生准确坏品质，随后新区间仍能计算；不能把失败吞成空历史成功或使后继发布停止。
    /// </summary>
    [Test]
    public async Task ProviderFailureReleasesItsReaderAndRecoversToANormalLiveInterval()
    {
        ReplaceManager(fail: true);
        await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        var failed = await Changes();
        Assert.That(failed.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadUnexpectedError, UaStatusCodes.BadUnexpectedError }));
        Assert.That(failed.Select(value => value.Value), Is.All.Null);
        Assert.That(failed.Select(value => value.SourceTimestamp), Is.EqualTo(new[] { _origin, _origin.AddSeconds(2) }));
        Assert.That(_probe.Released, Is.EqualTo(1));
        Advance(1, 50);
        Advance(1, 60);
        Check(await Changes(), new[] { 524.5 }, _origin.AddSeconds(4));
    }

    /// <summary>
    /// 取消发生在已打开生产快照后，游标与监控配额都须归还；同订阅后继创建仍能取得真实历史。
    /// </summary>
    [Test]
    public async Task CancelledCreationDisposesTheSnapshotAndReturnsAllCreatedItemCapacity()
    {
        ReplaceManager(pause: true, options: new UaSubscriptionOptions { MaximumAggregateItems = 1 });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        var cancelled = _manager.CreateItemsAsync(CreateRequest(), cancellation.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        cancellation.Cancel();
        await Assert.ThatAsync(async () => await cancelled, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(_probe.Released, Is.EqualTo(1));
        var next = await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        Assert.That(next.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Check(await Changes(), new[] { 5.0, 25.0 }, _origin);
        Assert.That(_probe.Opened, Is.EqualTo(2));
        Assert.That(_probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 订阅删除只归还已登记项，仍在provider的读取额度不能提前复用；迟到结果不能进入新订阅。
    /// </summary>
    [Test]
    public async Task DeletedSubscriptionKeepsOutstandingReadBudgetUntilItsReaderActuallyReturns()
    {
        ReplaceManager(pause: true, options: new UaSubscriptionOptions { MaximumAggregateItems = 1 });
        var first = _manager.CreateItemsAsync(CreateRequest(), _timeout.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        Assert.That(_manager.Delete(new DeleteSubscriptionsRequest { RequestHeader = Header(), SubscriptionIds = new[] { _subscription } }).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
        _subscription = Subscribe();
        var limited = await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        Assert.That(limited.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var errors = await Changes();
        Assert.That(errors.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(_probe.Opened, Is.EqualTo(1));
        _probe.Resume();
        await first.WaitAsync(_timeout.Token);
        Assert.That(_probe.Released, Is.EqualTo(1));
        Assert.That(_manager.DeleteItems(new DeleteMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            MonitoredItemIds = new[] { limited.Results![0].MonitoredItemId }
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        Check(await Changes(), new[] { 5.0, 25.0 }, _origin);
        Assert.That(_probe.Opened, Is.EqualTo(2));
    }

    /// <summary>
    /// 新过滤器先完成自己的历史，先前迟到的Average不能覆盖Count通知或生成第二套结果。
    /// </summary>
    [Test]
    public async Task ReplacedFilterRejectsTheEarlierHistoryCompletion()
    {
        ReplaceManager(pause: true);
        var plain = CreateRequest();
        plain.ItemsToCreate![0].RequestedParameters.Filter = default;
        var id = _manager.CreateItems(plain).Results!.Single().MonitoredItemId;
        await Changes();
        var old = _manager.ModifyItemsAsync(ModifyRequest(id, UaNodeIds.AggregateFunctionAverage), _timeout.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        var count = await _manager.ModifyItemsAsync(ModifyRequest(id, UaNodeIds.AggregateFunctionCount), _timeout.Token);
        Assert.That(count.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        _probe.Resume();
        await old.WaitAsync(_timeout.Token);
        var values = await Changes();
        Assert.That(values.Select(value => value.Value!.Value.Type), Is.All.EqualTo(UaBuiltInType.Int32));
        Assert.That(values.Select(value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 2, 2 }));
        Assert.That(values.Select(value => value.StatusCode), Is.All.EqualTo(Calculated));
        Assert.That(_probe.Opened, Is.EqualTo(2));
        Assert.That(_probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 等价修改只改句柄外的相同合同，不能另开历史游标或清除已经缓冲的实时值。
    /// </summary>
    [Test]
    public async Task EquivalentModificationKeepsThePendingInitialHistoryGeneration()
    {
        ReplaceManager(pause: true);
        var plain = CreateRequest();
        plain.ItemsToCreate![0].RequestedParameters.Filter = default;
        var id = _manager.CreateItems(plain).Results!.Single().MonitoredItemId;
        await Changes();
        var first = _manager.ModifyItemsAsync(ModifyRequest(id, UaNodeIds.AggregateFunctionAverage), _timeout.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        var equivalent = await _manager.ModifyItemsAsync(ModifyRequest(id, UaNodeIds.AggregateFunctionAverage), _timeout.Token);
        Assert.That(equivalent.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_probe.Opened, Is.EqualTo(1));
        Assert.That(first.IsCompleted, Is.False);
        Advance(1, 50);
        Advance(1, 60);
        _probe.Resume();
        await first.WaitAsync(_timeout.Token);
        Check(await Changes(), new[] { 5.0, 25.0, 45.0 }, _origin);
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 禁用再启用保留同一个过滤器对象也必须撤销旧初值代次，不能恢复禁用前的历史区间或归档末值。
    /// </summary>
    [Test]
    public async Task DisabledAndReenabledItemRejectsHistoryFromItsEarlierGeneration()
    {
        ReplaceManager(pause: true);
        var plain = CreateRequest();
        plain.ItemsToCreate![0].RequestedParameters.Filter = default;
        var id = _manager.CreateItems(plain).Results!.Single().MonitoredItemId;
        await Changes();
        var old = _manager.ModifyItemsAsync(ModifyRequest(id, UaNodeIds.AggregateFunctionAverage), _timeout.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        foreach (var mode in new[] { MonitoringMode.Disabled, MonitoringMode.Reporting })
            Assert.That(_manager.SetMonitoring(new SetMonitoringModeRequest
            {
                RequestHeader = Header(),
                SubscriptionId = _subscription,
                MonitoringMode = mode,
                MonitoredItemIds = new[] { id }
            }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        _probe.Resume();
        await old.WaitAsync(_timeout.Token);
        Advance(1, 50);
        Advance(1, 60);
        Check(await Changes(), new[] { 524.5 }, _origin.AddSeconds(4));
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 不具历史读权限或从当前网格开始时只采当前值，不进入provider；后继实时区间仍可正常发布。
    /// </summary>
    [TestCase("permission", TestName = "AggregateInitialHistory_WithoutHistoryPermission")]
    [TestCase("current-start", TestName = "AggregateInitialHistory_StartingAtCurrentTime")]
    public async Task IneligibleHistoryFallsBackToCurrentSampling(string partition)
    {
        var request = CreateRequest();
        if (partition == "permission")
        {
            _node = new UaNode(new UaNodeId("Aggregate.CurrentOnly", 1), NodeClass.Variable, new UaQualifiedName(1, "CurrentOnly"),
                new UaLocalizedText("CurrentOnly"), UaNodeIds.Int32, Value(4, 40));
            _space.AddNode(_node);
            request.ItemsToCreate![0].ItemToMonitor.NodeId = _node.NodeId;
        }
        else
        {
            _node.UpdateValue(Value(4, 40));
            var filter = (AggregateFilter)UaMessageEncoding.DecodeExtension(request.ItemsToCreate![0].RequestedParameters.Filter)!;
            filter.StartTime = _origin.AddSeconds(4);
            request.ItemsToCreate[0].RequestedParameters.Filter = UaMessageEncoding.EncodeExtension(filter);
        }
        Assert.That((await _manager.CreateItemsAsync(request, _timeout.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_probe.Opened, Is.Zero);
        if (partition == "permission")
        {
            var missing = await Changes();
            Assert.That(missing.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadNoData, UaStatusCodes.BadNoData }));
            Assert.That(missing.Select(value => value.Value), Is.All.Null);
        }
        Advance(1, 50);
        Advance(1, 60);
        Check(await Changes(), new[] { 45.0 }, _origin.AddSeconds(4));
    }

    /// <summary>
    /// 空归档没有可制造的历史零值，仍须释放真实游标并只在后继实时区间恢复正常计算。
    /// </summary>
    [Test]
    public async Task EmptyArchiveReturnsMissingHistoricalIntervalsAndKeepsLiveSamplingUsable()
    {
        _store.Dispose();
        _store = new UaMemoryHistoryStore();
        ReplaceManager();
        _node.UpdateValue(Value(4, 40));
        await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        var missing = await Changes();
        Assert.That(missing.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadNoData, UaStatusCodes.BadNoData }));
        Assert.That(missing.Select(value => value.Value), Is.All.Null);
        Assert.That(_probe.Opened, Is.EqualTo(1));
        Assert.That(_probe.Released, Is.EqualTo(1));
        Advance(1, 50);
        Advance(1, 60);
        Check(await Changes(), new[] { 45.0 }, _origin.AddSeconds(4));
    }

    /// <summary>
    /// 历史扫描密度独立于采样周期，过密初值不能静默截断；坏区间后原始缓冲仍可恢复并释放读取器。
    /// </summary>
    [Test]
    public async Task DenseHistoryExceedsItsOwnSampleBudgetWithoutEvictingLiveValues()
    {
        var extra = Enumerable.Range(1, 15).Where(index => index % 4 != 0)
            .Select(index => new UaDataValue(UaVariant.FromInt32(index), SourceTimestamp: _origin.AddMilliseconds(index * 250))).ToArray();
        Assert.That((await _store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = SignalId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = extra
        }, HistoryStoreTests.Context)).OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        ReplaceManager(options: new UaSubscriptionOptions { MaximumAggregateSamplesPerItem = 8 });
        await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        var failed = await Changes();
        Assert.That(failed.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadTooManyOperations, UaStatusCodes.BadTooManyOperations }));
        Assert.That(failed.Select(value => value.Value), Is.All.Null);
        Assert.That(_probe.Released, Is.EqualTo(1));
        Advance(1, 50);
        Advance(1, 60);
        Check(await Changes(), new[] { 524.5 }, _origin.AddSeconds(4));
    }

    /// <summary>
    /// provider页合同和累计扫描预算独立检查，所有拒绝都须产生具体坏值并释放实际游标。
    /// </summary>
    [TestCase("empty-continuation", TestName = "AggregateInitialHistory_EmptyContinuation")]
    [TestCase("oversized-page", TestName = "AggregateInitialHistory_OversizedPage")]
    [TestCase("null-values", TestName = "AggregateInitialHistory_NullValues")]
    [TestCase("modified-page", TestName = "AggregateInitialHistory_ModifiedPage")]
    [TestCase("event-page", TestName = "AggregateInitialHistory_EventPage")]
    [TestCase("missing-time", TestName = "AggregateInitialHistory_MissingSourceTime")]
    [TestCase("descending", TestName = "AggregateInitialHistory_DescendingSourceTime")]
    [TestCase("duplicate", TestName = "AggregateInitialHistory_DuplicateSourceTime")]
    [TestCase("future-stream", TestName = "AggregateInitialHistory_BoundedFutureStream")]
    [TestCase("negative-bytes", TestName = "AggregateInitialHistory_NegativeSnapshotBytes")]
    [TestCase("snapshot-bytes", TestName = "AggregateInitialHistory_SnapshotByteBudget")]
    public async Task InvalidProviderPagesReturnExplicitFailuresWithoutRetainingReaders(string partition)
    {
        _manager.Dispose();
        var provider = new InitialHistoryPageStore(partition, _origin);
        _manager = CreateManager(provider, new UaSubscriptionOptions { MaximumAggregateSamplesPerItem = 8 });
        _subscription = Subscribe();
        await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        var expected = partition switch
        {
            "missing-time" or "descending" or "duplicate" => UaStatusCodes.BadInvalidTimestamp,
            "negative-bytes" or "snapshot-bytes" or "future-stream" => UaStatusCodes.BadTooManyOperations,
            _ => UaStatusCodes.BadContinuationPointInvalid
        };
        var failed = await Changes();
        Assert.That(failed.Select(value => value.StatusCode), Is.EqualTo(new[] { expected, expected }));
        Assert.That(failed.Select(value => value.Value), Is.All.Null);
        Assert.That(provider.Opened, Is.EqualTo(1));
        Assert.That(provider.Released, Is.EqualTo(1));
        Assert.That(provider.Reads, partition is "negative-bytes" or "snapshot-bytes" ? Is.Zero : Is.InRange(1, 11));
        Advance(1, 50);
        Advance(1, 60);
        Check(await Changes(), new[] { 524.5 }, _origin.AddSeconds(4));
    }

    /// <summary>
    /// 原始读取允许一个未来右边界，但它不能替换填充期间真实采集的同来源值或提前参与后继区间。
    /// </summary>
    [Test]
    public async Task FutureHistoricalBoundCannotReplaceLiveValuesAfterTheFixedSnapshotEnd()
    {
        Assert.That((await _store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = SignalId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { Value(6, 9999) }
        }, HistoryStoreTests.Context)).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        ReplaceManager(pause: true);
        var first = _manager.CreateItemsAsync(CreateRequest(), _timeout.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        Advance(1, 50);
        Advance(1, 60);
        _probe.Resume();
        await first.WaitAsync(_timeout.Token);
        Check(await Changes(), new[] { 5.0, 25.0, 45.0 }, _origin);
        Advance(1, 70);
        Advance(1, 80);
        Check(await Changes(), new[] { 65.0 }, _origin.AddSeconds(6));
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 时间平均的线性结果10／30与阶梯结果5／25独立手算，实时初值必须采用实际变量配置而非订阅全局默认值。
    /// </summary>
    [TestCase(false, TestName = "AggregateInitialHistory_LinearVariableDefaults")]
    [TestCase(true, TestName = "AggregateInitialHistory_SteppedVariableDefaults")]
    public async Task HistoricalVariableDefaultsDriveTheLiveTimeWeightedCalculation(bool stepped)
    {
        _manager.Dispose();
        _store.Dispose();
        _store = new UaMemoryHistoryStore(new UaHistoryOptions
        {
            DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
            { [SignalId] = new() { ConfigurationId = new UaNodeId("Aggregate.Initial.Configuration", 1), Stepped = stepped } }
        });
        await _store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = SignalId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 5).Select(second => Value(second, second * 10)).ToArray()
        }, HistoryStoreTests.Context);
        _manager = CreateManager(_store);
        _subscription = Subscribe();
        var request = CreateRequest();
        request.ItemsToCreate![0].RequestedParameters = Parameters(UaNodeIds.AggregateFunctionTimeAverage2);
        await _manager.CreateItemsAsync(request, _timeout.Token);
        Check(await Changes(), stepped ? new[] { 5.0, 25.0 } : new[] { 10.0, 30.0 }, _origin);
    }

    /// <summary>
    /// 每个区间一好一坏恰好50%，变量默认50%产生Good，显式100%覆盖后产生完整Uncertain品质。
    /// </summary>
    [TestCase(false, TestName = "AggregateInitialHistory_PerVariableQualityDefaults")]
    [TestCase(true, TestName = "AggregateInitialHistory_ExplicitQualityOverridesDefaults")]
    public async Task PerVariableQualityDefaultsAndExplicitOverridesKeepTheirExactBoundary(bool explicitOverride)
    {
        _manager.Dispose();
        _store.Dispose();
        _store = new UaMemoryHistoryStore(new UaHistoryOptions
        {
            DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
            { [SignalId] = new() { ConfigurationId = new UaNodeId("Aggregate.Initial.Quality", 1), AggregateConfiguration = new UaAggregateOptions { PercentDataGood = 50 } } }
        });
        await _store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = SignalId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = Enumerable.Range(0, 5).Select(second => Value(second, second * 10) with
            { StatusCode = second % 2 == 0 ? UaStatusCodes.Good : UaStatusCodes.BadNoData }).ToArray()
        }, HistoryStoreTests.Context);
        _manager = CreateManager(_store);
        _subscription = Subscribe();
        var parameters = Parameters(UaNodeIds.AggregateFunctionCount);
        if (explicitOverride)
        {
            var filter = (AggregateFilter)UaMessageEncoding.DecodeExtension(parameters.Filter)!;
            filter.AggregateConfiguration = new AggregateConfiguration { PercentDataBad = 100, PercentDataGood = 100, TreatUncertainAsBad = true };
            parameters.Filter = UaMessageEncoding.EncodeExtension(filter);
        }
        var request = CreateRequest();
        request.ItemsToCreate![0].RequestedParameters = parameters;
        var created = await _manager.CreateItemsAsync(request, _timeout.Token);
        var revised = (AggregateFilterResult)UaMessageEncoding.DecodeExtension(created.Results!.Single().FilterResult)!;
        Assert.That(revised.RevisedAggregateConfiguration.PercentDataGood, Is.EqualTo(explicitOverride ? 100 : 50));
        var values = await Changes();
        Assert.That(values.Select(value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 1, 1 }));
        Assert.That(values.Select(value => value.StatusCode), Is.All.EqualTo(Calculated | (explicitOverride ? UaStatusCodes.UncertainDataSubNormal : UaStatusCodes.Good)));
        Assert.That(values.Select(value => value.SourceTimestamp), Is.EqualTo(new[] { _origin, _origin.AddSeconds(2) }));
    }

    /// <summary>
    /// 历史数组和实时数组都经同一IndexRange合同选择，后继输入和通知数组修改不能污染重传正文。
    /// </summary>
    [Test]
    public async Task InitialHistoryAppliesTheMonitoredArrayRangeAndOwnsItsOutput()
    {
        var id = new UaNodeId("Aggregate.Initial.Array", 1);
        _space.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "Array"), new UaLocalizedText("Array"), UaNodeIds.Int32,
            new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 999, 999, 999, 999 }, true), SourceTimestamp: _origin.AddSeconds(4)),
            valueRank: UaValueRanks.OneDimension, options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead }));
        var source = new[] { 10, 20, 30, 40 };
        Assert.That((await _store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = id,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { new UaDataValue(new UaVariant(UaBuiltInType.Int32, source, true), SourceTimestamp: _origin),
                new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 50, 60, 70, 80 }, true), SourceTimestamp: _origin.AddSeconds(2)),
                new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 90, 100, 110, 120 }, true), SourceTimestamp: _origin.AddSeconds(4)) }
        }, HistoryStoreTests.Context)).OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        source[1] = -1;
        var request = CreateRequest();
        request.ItemsToCreate![0].ItemToMonitor = new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value, IndexRange = "1:2" };
        request.ItemsToCreate[0].RequestedParameters = Parameters(UaNodeIds.AggregateFunctionStart);
        await _manager.CreateItemsAsync(request, _timeout.Token);
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        var published = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, _timeout.Token);
        var values = Decode(published);
        Assert.That((int[])values[0].Value!.Value.Value!, Is.EqualTo(new[] { 20, 30 }));
        Assert.That((int[])values[1].Value!.Value.Value!, Is.EqualTo(new[] { 60, 70 }));
        Assert.That(values.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        ((int[])values[0].Value!.Value.Value!)[0] = -100;
        var replay = _manager.Republish(new RepublishRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
        });
        var repeated = (DataChangeNotification)UaMessageEncoding.DecodeExtension(replay.NotificationMessage.NotificationData![0])!;
        Assert.That((int[])repeated.MonitoredItems![0].Value.Value!.Value.Value!, Is.EqualTo(new[] { 20, 30 }));
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 会话清理退休原订阅后，晚到初值只释放自己的游标；后继同会话新订阅仍取得正确历史。
    /// </summary>
    [Test]
    public async Task ClosingSessionRetiresLateInitialHistoryWithoutAffectingTheNextSubscription()
    {
        ReplaceManager(pause: true);
        var first = _manager.CreateItemsAsync(CreateRequest(), _timeout.Token).AsTask();
        await _probe.Entered.WaitAsync(_timeout.Token);
        _manager.RemoveSession(Session, true);
        _subscription = Subscribe();
        _probe.Resume();
        await first.WaitAsync(_timeout.Token);
        await _manager.CreateItemsAsync(CreateRequest(), _timeout.Token);
        Check(await Changes(), new[] { 5.0, 25.0 }, _origin);
        Assert.That(_probe.Opened, Is.EqualTo(2));
        Assert.That(_probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 实际页长固定为1，强制跨页读取，不以一次大页掩盖续读遗漏。
    /// </summary>
    private UaSubscriptionManager CreateManager(IUaHistoryStore store, UaSubscriptionOptions? options = null)
        => new(_space, _clock, options ?? new UaSubscriptionOptions(), store, new UaHistoryOptions { PageSize = 1 });

    /// <summary>
    /// 替换测试自有管理器时先停旧调度，新装饰器只控制第一次实际开读。
    /// </summary>
    private void ReplaceManager(bool pause = false, bool fail = false, UaSubscriptionOptions? options = null)
    {
        _manager.Dispose();
        _probe = new HistoryProviderProbe(_store, pause, fail);
        _manager = CreateManager(_probe, options);
        _subscription = Subscribe();
    }

    /// <summary>
    /// 充分大的保活周期确保等待初值时不会用空保活冒充数据通知。
    /// </summary>
    private uint Subscribe() => _manager.Create(new CreateSubscriptionRequest
    {
        RequestHeader = Header(),
        RequestedPublishingInterval = 20,
        RequestedMaxKeepAliveCount = 1000,
        RequestedLifetimeCount = 10000,
        PublishingEnabled = true
    }).SubscriptionId;

    /// <summary>
    /// 不可变来源值明确指定UTC，节点当前值与历史都使用此时间网格。
    /// </summary>
    private UaDataValue Value(int second, int value) => new(UaVariant.FromInt32(value), SourceTimestamp: _origin.AddSeconds(second));

    /// <summary>
    /// 独立会话令牌属于测试源，不读取服务器内部身份字段。
    /// </summary>
    private static RequestHeader Header() => new() { AuthenticationToken = Session };

    /// <summary>
    /// 监控参数允许保留两个已完成历史区间及后继实时区间。
    /// </summary>
    private MonitoringParameters Parameters(UaNodeId function) => new()
    {
        ClientHandle = 91,
        SamplingInterval = 1000,
        QueueSize = 4,
        DiscardOldest = true,
        Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter
        {
            AggregateType = function,
            StartTime = _origin,
            ProcessingInterval = 2000,
            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
        })
    };

    /// <summary>
    /// 所有请求只监控同一变量的实际Value属性。
    /// </summary>
    private CreateMonitoredItemsRequest CreateRequest() => new()
    {
        RequestHeader = Header(),
        SubscriptionId = _subscription,
        TimestampsToReturn = TimestampsToReturn.Both,
        ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting, RequestedParameters = Parameters(UaNodeIds.AggregateFunctionAverage) } }
    };

    /// <summary>
    /// 修改使用响应返回的身份，其它参数与原过滤器完全一致以单独验证函数代次。
    /// </summary>
    private ModifyMonitoredItemsRequest ModifyRequest(uint id, UaNodeId function) => new()
    {
        RequestHeader = Header(),
        SubscriptionId = _subscription,
        TimestampsToReturn = TimestampsToReturn.Both,
        ItemsToModify = new[] { new MonitoredItemModifyRequest { MonitoredItemId = id, RequestedParameters = Parameters(function) } }
    };

    /// <summary>
    /// 时间推进与源值更新先于调度，同一刻度的重复TimerX回调不会制造额外来源样本。
    /// </summary>
    private void Advance(int seconds, int value)
    {
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        _node.UpdateValue(new UaDataValue(UaVariant.FromInt32(value), SourceTimestamp: _clock.GetUtcNow().UtcDateTime));
        _manager.ProcessDueWork();
    }

    /// <summary>
    /// 推进一个发布周期并消费实际通知，超时或空保活不能算作成功。
    /// </summary>
    private async Task<UaDataValue[]> Changes()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(20));
        var response = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, _timeout.Token);
        return Decode(response);
    }

    /// <summary>
    /// 必须为唯一数据通知正文且所有句柄准确，避免把错误对象或其它项的输出用于计算断言。
    /// </summary>
    private static UaDataValue[] Decode(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var changes = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0]) as DataChangeNotification;
        Assert.That(changes, Is.Not.Null);
        Assert.That(changes!.MonitoredItems!.Select(item => item.ClientHandle), Is.All.EqualTo(91));
        return changes.MonitoredItems!.Select(item => item.Value).ToArray();
    }

    /// <summary>
    /// 独立手算值同时核对精确类型、完整品质和每个固定两秒区间的双时标。
    /// </summary>
    private static void Check(UaDataValue[] actual, double[] expected, DateTime first)
    {
        Assert.That(actual.Select(value => value.Value!.Value.Type), Is.All.EqualTo(UaBuiltInType.Double));
        Assert.That(actual.Select(value => value.Value!.Value.GetDouble()), Is.EqualTo(expected));
        Assert.That(actual.Select(value => value.StatusCode), Is.All.EqualTo(Calculated));
        Assert.That(actual.Select(value => value.SourceTimestamp), Is.EqualTo(Enumerable.Range(0, expected.Length).Select(index => first.AddSeconds(index * 2))));
        Assert.That(actual.Select(value => value.ServerTimestamp), Is.EqualTo(Enumerable.Range(0, expected.Length).Select(index => first.AddSeconds((index + 1) * 2))));
    }
}
