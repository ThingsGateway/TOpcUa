using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实归档、监控和Publish验证注释组合身份、初值顺序、未知提交、容量及退场。
/// </summary>
public sealed class AnnotationMonitoringTests
{
    /// <summary>
    /// 父变量与会话均使用明确业务身份，不以标准裸编号定位数据。
    /// </summary>
    private static readonly UaNodeId SignalId = new("AnnotationSignal", 1);
    /// <summary>
    /// 所有发布及订阅操作属于同一个自有会话。
    /// </summary>
    private static readonly UaNodeId SessionId = new("AnnotationOwner");
    /// <summary>
    /// 两类监控结果使用不同客户端句柄，防止把普通数据计数冒充注释。
    /// </summary>
    private const uint AnnotationHandle = 61, DataHandle = 62;
    /// <summary>
    /// 完整结果状态同时包含信息类型与Calculated位。
    /// </summary>
    private const uint Calculated = UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated;
    /// <summary>
    /// 真实生产归档由用例拥有，故障装饰器只控制外部等待。
    /// </summary>
    private UaMemoryHistoryStore _store = null!;
    /// <summary>
    /// 时钟、来源与区间网格都由当前测试主动推进。
    /// </summary>
    private HandshakeClock _clock = null!;
    /// <summary>
    /// 所有时间预期相对于该固定UTC起点计算。
    /// </summary>
    private DateTime _origin;
    /// <summary>
    /// 当前源和模型归本用例所有。
    /// </summary>
    private UaAddressSpace _space = null!;
    /// <summary>
    /// 普通源读取与注释提交分开，节点值不会被注释修改。
    /// </summary>
    private UaNode _node = null!;
    /// <summary>
    /// 当前管理器拥有调度器，替换provider时先释放原实例。
    /// </summary>
    private UaSubscriptionManager _manager = null!;
    /// <summary>
    /// 全部异步路径都受同一短预算约束，失败不能留下无限等待。
    /// </summary>
    private CancellationTokenSource _timeout = null!;
    /// <summary>
    /// 真实Create返回的订阅身份用于后续所有操作。
    /// </summary>
    private uint _subscription;
    /// <summary>
    /// 暂停夹具在收尾时总会放行。
    /// </summary>
    private AnnotationHistoryProbe? _probe;

    /// <summary>
    /// 建立带历史权限的父变量，未把Annotations正文塞进普通Value。
    /// </summary>
    [SetUp]
    public void CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _clock = new HandshakeClock();
        _origin = _clock.GetUtcNow().UtcDateTime;
        _store = new UaMemoryHistoryStore();
        _space = new UaAddressSpace("urn:annotation-monitor-tests");
        _node = new UaNode(SignalId, NodeClass.Variable, new UaQualifiedName(1, "Signal"), new UaLocalizedText("Signal"), UaNodeIds.Int32, Value(0),
            options: new UaNodeOptions { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite });
        _space.AddNode(_node);
        _manager = Manager(_store);
        Subscribe();
    }

    /// <summary>
    /// 先取消自有等待并放行所有暂停，再释放管理器和归档。
    /// </summary>
    [TearDown]
    public void ReleaseState()
    {
        _timeout.Cancel();
        _probe?.ResumeRead.TrySetResult();
        _probe?.ResumeUpdate.TrySetResult();
        _manager.Dispose();
        _store.Dispose();
        _timeout.Dispose();
    }

    /// <summary>
    /// 普通数据有两个原始点，注释按独立组合身份增改删；晚端条目只进入下个区间。
    /// </summary>
    [Test]
    public async Task CompositeAnnotationChangesKeepExactCountsWithoutChangingOrdinaryData()
    {
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        await CreateItem(UaNodeIds.AggregateFunctionCount, DataHandle);
        var first = await Update(PerformUpdateType.Insert, Annotation(0, 100), Annotation(0, 200), Annotation(1, 100), Annotation(2, 300));
        Assert.That(first.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.Good, 4)));
        Assert.That((await Update(PerformUpdateType.Insert, Annotation(0, 100))).OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadEntryExists }));
        Assert.That((await Update(PerformUpdateType.Replace, Annotation(0, 100))).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await Update(PerformUpdateType.Remove, Annotation(0, 200))).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await Update(PerformUpdateType.Update, Annotation(1, 100))).OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryReplaced }));
        Tick(1);
        Tick(2);
        var firstValues = await Publish();
        Check(firstValues.Single(value => value.ClientHandle == AnnotationHandle).Value, 2, 0, 2);
        Check(firstValues.Single(value => value.ClientHandle == DataHandle).Value, 2, 0, 2);
        Assert.That(_node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(2));
        Assert.That((await Update(PerformUpdateType.Update, Annotation(3, 400))).OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted }));
        Tick(3);
        Tick(4);
        var secondValues = await Publish();
        Check(secondValues.Single(value => value.ClientHandle == AnnotationHandle).Value, 2, 2, 4);
        Check(secondValues.Single(value => value.ClientHandle == DataHandle).Value, 2, 2, 4);
    }

    /// <summary>
    /// 初值分页允许同来源不同创建时刻，完整区间和实时后继分别使用真实独立注释。
    /// </summary>
    [Test]
    public async Task PagedInitialAnnotationsPreserveRepeatedSourceTimesAndExactIntervalCounts()
    {
        await Archive(0, 1, 2, 3, 4);
        await _store.UpdateAnnotationsAsync(Details(PerformUpdateType.Insert,
            Annotation(0, 100), Annotation(0, 200), Annotation(1, 100), Annotation(3, 100), Annotation(4, 100)), Context());
        Tick(4);
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        var values = await Publish();
        Assert.That(values, Has.Length.EqualTo(2));
        Check(values[0].Value, 3, 0, 2);
        Check(values[1].Value, 1, 2, 4);
        Tick(5);
        Tick(6);
        Check((await Publish()).Single().Value, 1, 4, 6);
    }

    /// <summary>
    /// 初值快照包含固定终点的全部注释身份，前一刻归入已完成区间，后一刻不能提前进入实时窗口。
    /// </summary>
    [Test]
    public async Task InitialSnapshotIncludesExactEndIdentitiesWithoutImportingTheNextTick()
    {
        await Archive(0, 1, 2, 3, 4);
        var end = _origin.AddSeconds(4);
        var inserted = await _store.UpdateAnnotationsAsync(Details(PerformUpdateType.Insert,
            Annotation(4, 100) with { SourceTimestamp = end.AddTicks(-1) },
            Annotation(4, 200), Annotation(4, 300),
            Annotation(4, 400) with { SourceTimestamp = end.AddTicks(1) }), Context());
        Assert.That(inserted.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.Good, 4)));
        Tick(4);
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        var initial = await Publish();
        Assert.That(initial, Has.Length.EqualTo(2));
        Check(initial[0].Value, 0, 0, 2);
        Check(initial[1].Value, 1, 2, 4);
        Tick(5);
        Tick(6);
        Check((await Publish()).Single().Value, 2, 4, 6);
    }

    /// <summary>
    /// 已取得快照期间的新删除等待初值提交，随后只移除未完成区间的准确身份。
    /// </summary>
    [Test]
    public async Task RemovalWaitsForInitialSnapshotCommitAndCannotBeResurrected()
    {
        await Archive(0, 1);
        await _store.UpdateAnnotationsAsync(Details(PerformUpdateType.Insert, Annotation(0, 100)), Context());
        Tick(1);
        Rebind(new AnnotationHistoryProbe(_store) { PauseRead = true });
        var creating = CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        await _probe!.ReadEntered.Task.WaitAsync(_timeout.Token);
        var removing = Update(PerformUpdateType.Remove, Annotation(0, 100)).AsTask();
        Assert.That(_probe.Updates, Is.Zero);
        Assert.That(removing.IsCompleted, Is.False);
        _probe.ResumeRead.TrySetResult();
        await creating;
        Assert.That((await removing).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Tick(2);
        Check((await Publish()).Single().Value, 0, 0, 2);
        Assert.That(_probe.Opened, Is.EqualTo(1));
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 先进入provider的提交必须先结束，再打开初值；快照和实时重复身份仍只计算一次。
    /// </summary>
    [Test]
    public async Task InitialSnapshotWaitsForEarlierCommitAndDoesNotCountItsNotificationTwice()
    {
        await Archive(0, 1);
        Tick(1);
        Rebind(new AnnotationHistoryProbe(_store) { PauseUpdate = true });
        var update = Update(PerformUpdateType.Insert, Annotation(0, 100)).AsTask();
        await _probe!.UpdateEntered.Task.WaitAsync(_timeout.Token);
        var creating = CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        Assert.That(_probe.Opened, Is.Zero);
        Assert.That(creating.IsCompleted, Is.False);
        _probe.ResumeUpdate.TrySetResult();
        Assert.That((await update).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await creating;
        Tick(2);
        Check((await Publish()).Single().Value, 1, 0, 2);
    }

    /// <summary>
    /// 注释提交暂停时普通数据初值仍完成并发布，注释专用许可不能阻塞无关的数据聚合链路。
    /// </summary>
    [Test]
    public async Task OrdinaryInitialHistoryAndPublishingProceedWhileAnAnnotationCommitIsPaused()
    {
        await Archive(0, 1, 2);
        Tick(2);
        Rebind(new AnnotationHistoryProbe(_store) { PauseUpdate = true });
        var update = Update(PerformUpdateType.Insert, Annotation(0, 100)).AsTask();
        await _probe!.UpdateEntered.Task.WaitAsync(_timeout.Token);
        await CreateItem(UaNodeIds.AggregateFunctionCount, DataHandle).WaitAsync(_timeout.Token);
        Assert.That(update.IsCompleted, Is.False);
        Assert.That(_probe.Opened, Is.Zero);
        Check((await Publish()).Single().Value, 2, 0, 2);
        _probe.ResumeUpdate.TrySetResult();
        Assert.That((await update).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Tick(3);
        Tick(4);
        Check((await Publish()).Single().Value, 2, 2, 4);
    }

    /// <summary>
    /// 等待注释许可的请求取消时没有进入provider，现有计数保留已确认结果且后继请求仍可提交。
    /// </summary>
    [Test]
    public async Task CancelledQueuedUpdateDoesNotEnterTheProviderOrInvalidateConfirmedCounts()
    {
        Rebind(new AnnotationHistoryProbe(_store) { PauseUpdate = true });
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        var first = Update(PerformUpdateType.Insert, Annotation(1, 100)).AsTask();
        await _probe!.UpdateEntered.Task.WaitAsync(_timeout.Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        var queued = _manager.UpdateAnnotationsAsync(Details(PerformUpdateType.Insert, Annotation(1, 200)), Context(), cancellation.Token).AsTask();
        Assert.That(queued.IsCompleted, Is.False);
        cancellation.Cancel();
        var cancelled = await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
        Assert.That(cancelled!.CancellationToken, Is.EqualTo(cancellation.Token));
        Assert.That(_probe.Updates, Is.EqualTo(1));
        _probe.ResumeUpdate.TrySetResult();
        Assert.That((await first).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Tick(1);
        Tick(2);
        Check((await Publish()).Single().Value, 1, 0, 2);
        Assert.That((await Update(PerformUpdateType.Insert, Annotation(3, 300))).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Tick(3);
        Tick(4);
        Check((await Publish()).Single().Value, 1, 2, 4);
        Assert.That(_probe.Updates, Is.EqualTo(2));
    }

    /// <summary>
    /// 从注释转换为普通计数后旧来源索引必须退场，后继未知注释提交不污染数据通知。
    /// </summary>
    [Test]
    public async Task ChangingToOrdinaryCountDetachesTheOldAnnotationConsumer()
    {
        Rebind(new AnnotationHistoryProbe(_store));
        var id = await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        var modified = await _manager.ModifyItemsAsync(new ModifyMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToModify = new[] { new MonitoredItemModifyRequest { MonitoredItemId = id,
                RequestedParameters = Parameters(UaNodeIds.AggregateFunctionCount, DataHandle) } }
        }, _timeout.Token);
        Assert.That(modified.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        _probe!.AfterCommit = () => throw new UaException(UaStatusCodes.BadUnexpectedError, "The annotation result was lost after its commit.");
        var error = await Assert.ThrowsAsync<UaException>(async () => await Update(PerformUpdateType.Insert, Annotation(1, 100)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        Tick(1);
        Tick(2);
        var value = (await Publish()).Single();
        Assert.That(value.ClientHandle, Is.EqualTo(DataHandle));
        Check(value.Value, 2, 0, 2);
    }

    /// <summary>
    /// 初值取消归还游标与异步许可，后继提交和新监控项必须继续正常工作。
    /// </summary>
    [Test]
    public async Task CancelledInitialReadReturnsItsSnapshotAndAllowsTheNextUpdateAndItem()
    {
        await Archive(0, 1);
        Tick(1);
        Rebind(new AnnotationHistoryProbe(_store) { PauseRead = true });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        var creating = CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle, cancellation.Token);
        await _probe!.ReadEntered.Task.WaitAsync(_timeout.Token);
        cancellation.Cancel();
        var cancelled = await Assert.CatchAsync<OperationCanceledException>(async () => await creating);
        Assert.That(cancelled!.CancellationToken, Is.EqualTo(cancellation.Token));
        Assert.That(_probe.Opened, Is.EqualTo(1));
        Assert.That(_probe.Released, Is.EqualTo(1));
        Assert.That((await Update(PerformUpdateType.Insert, Annotation(1, 100))).OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        Tick(2);
        Check((await Publish()).Single().Value, 1, 0, 2);
    }

    /// <summary>
    /// 归档提交后结果丢失保持坏品质，不能返回旧计数成功；新项以真实归档重新取得权威结果。
    /// </summary>
    [Test]
    public async Task UnknownCommittedOutcomeFaultsOnlyAnnotationConsumersUntilTheyReload()
    {
        Rebind(new AnnotationHistoryProbe(_store));
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        await CreateItem(UaNodeIds.AggregateFunctionCount, DataHandle);
        _probe!.AfterCommit = () => throw new UaException(UaStatusCodes.BadUnexpectedError, "The owned provider lost its committed response.");
        var error = await Assert.ThrowsAsync<UaException>(async () => await Update(PerformUpdateType.Insert, Annotation(1, 100)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        _probe.AfterCommit = null;
        Tick(1);
        Tick(2);
        var values = await Publish();
        var failed = values.Single(value => value.ClientHandle == AnnotationHandle).Value;
        Assert.That(failed.Value, Is.Null);
        Assert.That(failed.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        Check(values.Single(value => value.ClientHandle == DataHandle).Value, 2, 0, 2);
        await Archive(0, 1, 2);
        const uint ReloadedHandle = 63;
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, ReloadedHandle);
        Check((await Publish()).Single(value => value.ClientHandle == ReloadedHandle).Value, 1, 0, 2);
    }

    /// <summary>
    /// 数量超限使后续计数保持明确故障，不能丢失身份后再次报告正常零值。
    /// </summary>
    [Test]
    public async Task AnnotationIdentityCapacityCannotSilentlyDropFutureEntries()
    {
        _manager.Dispose();
        _manager = Manager(_store, new UaSubscriptionOptions { MaximumAggregateSamplesPerItem = 6 });
        Subscribe();
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        var inserted = await Update(PerformUpdateType.Insert, Enumerable.Range(0, 8).Select(index => Annotation(1, 100 + index)).ToArray());
        Assert.That(inserted.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        Tick(2);
        var first = (await Publish()).Single().Value;
        Assert.That(first.Value, Is.Null);
        Assert.That(first.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        Tick(4);
        var second = (await Publish()).Single().Value;
        Assert.That(second.Value, Is.Null);
        Assert.That(second.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
    }

    /// <summary>
    /// 畸形注释页独立于父变量快照拒绝，读取器全部释放，不能把错误正文当成一条注释。
    /// </summary>
    [TestCase("type", UaStatusCodes.BadTypeMismatch, TestName = "AnnotationInitial_InvalidType")]
    [TestCase("duplicate", UaStatusCodes.BadInvalidTimestamp, TestName = "AnnotationInitial_DuplicateCompositeIdentity")]
    [TestCase("descending", UaStatusCodes.BadInvalidTimestamp, TestName = "AnnotationInitial_DescendingCreationTime")]
    public async Task InvalidAnnotationSnapshotsFailExplicitlyAndReleaseTheirReaders(string partition, uint status)
    {
        await Archive(0, 1, 2);
        Tick(2);
        var records = partition == "type" ? new[] { new UaHistoryRecord(Value(0)) }
            : partition == "duplicate" ? new[] { new UaHistoryRecord(Annotation(0, 100)), new UaHistoryRecord(Annotation(0, 100)) }
            : new[] { new UaHistoryRecord(Annotation(0, 200)), new UaHistoryRecord(Annotation(0, 100)) };
        Rebind(new AnnotationHistoryProbe(_store) { AnnotationReaderFactory = _ => new UaMemoryHistoryReader(records.AsSpan().ToArray(), false) });
        await CreateItem(UaNodeIds.AggregateFunctionAnnotationCount, AnnotationHandle);
        var result = (await Publish()).Single().Value;
        Assert.That(result.Value, Is.Null);
        Assert.That(result.StatusCode, Is.EqualTo(status));
        Assert.That(result.SourceTimestamp, Is.EqualTo(_origin));
        Assert.That(result.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(2)));
        Assert.That(_probe!.Opened, Is.EqualTo(1));
        Assert.That(_probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 监控仍从正式Create返回身份，所有参数通过源生成AggregateFilter编码。
    /// </summary>
    private async Task<uint> CreateItem(UaNodeId function, uint handle, CancellationToken cancellationToken = default)
    {
        var result = await _manager.CreateItemsAsync(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = SignalId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = Parameters(function, handle)
            } }
        }, cancellationToken == default ? _timeout.Token : cancellationToken);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.Results![0].MonitoredItemId;
    }

    /// <summary>
    /// 创建和修改使用同一真实过滤合同，函数切换仍通过源生成扩展正文执行。
    /// </summary>
    private MonitoringParameters Parameters(UaNodeId function, uint handle) => new()
    {
        ClientHandle = handle,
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
    /// 新订阅只拥有本测试的源，长保活避免人为等待中的会话退场。
    /// </summary>
    private void Subscribe() => _subscription = _manager.Create(new CreateSubscriptionRequest
    {
        RequestHeader = Header(),
        RequestedPublishingInterval = 20,
        RequestedMaxKeepAliveCount = 1000,
        RequestedLifetimeCount = 10000,
        PublishingEnabled = true
    }).SubscriptionId;

    /// <summary>
    /// 注释初值使用单值页，明确覆盖同来源组合键跨页。
    /// </summary>
    private UaSubscriptionManager Manager(IUaHistoryStore store, UaSubscriptionOptions? options = null)
        => new(_space, _clock, options ?? new UaSubscriptionOptions(), store, new UaHistoryOptions { PageSize = 1 });

    /// <summary>
    /// provider切换仅发生在测试自己管理器生命周期边界，不修改已活动实例的依赖。
    /// </summary>
    private void Rebind(AnnotationHistoryProbe probe)
    {
        _manager.Dispose();
        _probe = probe;
        _manager = Manager(probe);
        Subscribe();
    }

    /// <summary>
    /// 原始数据归档通过真实生产入口完成，不把监控采样隐式当作归档。
    /// </summary>
    private async Task Archive(params int[] seconds)
    {
        var result = await _store.UpdateAsync(new UpdateDataDetails
        {
            NodeId = SignalId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = seconds.Select(Value).ToArray()
        }, Context(), _timeout.Token);
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 业务来源与调度都推进到绝对时间，普通值明确保留独立来源时刻。
    /// </summary>
    private void Tick(int second)
    {
        _clock.Advance(_origin.AddSeconds(second) - _clock.GetUtcNow().UtcDateTime);
        _node.UpdateValue(Value(second));
        _manager.ProcessDueWork();
    }

    /// <summary>
    /// 在实际发布周期消费通知，合法空保活不代替期望的数据断言。
    /// </summary>
    private async Task<MonitoredItemNotification[]> Publish()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(20));
            _manager.ProcessDueWork();
            var published = await _manager.Publish(new PublishRequest { RequestHeader = Header() }, _timeout.Token);
            if (published.NotificationMessage.NotificationData is not { Length: > 0 } bodies) continue;
            return ((DataChangeNotification)UaMessageEncoding.DecodeExtension(bodies.Single())!).MonitoredItems!;
        }
        Assert.Fail("Expected annotation data notifications, but only keep-alives were returned.");
        return Array.Empty<MonitoredItemNotification>();
    }

    /// <summary>
    /// 数据样本只携带整数，不具备注释身份。
    /// </summary>
    private UaDataValue Value(int second) => new(UaVariant.FromInt32(second), SourceTimestamp: _origin.AddSeconds(second));

    /// <summary>
    /// 创建时刻与来源时刻独立，同源条目用创建时间区分。
    /// </summary>
    private UaDataValue Annotation(int source, int created) => new(new UaVariant(UaBuiltInType.ExtensionObject,
        UaMessageEncoding.EncodeExtension(new Annotation { AnnotationTime = _origin.AddSeconds(created), Message = "annotation", UserName = "author" })),
        SourceTimestamp: _origin.AddSeconds(source));

    /// <summary>
    /// 所有提交经过管理器的实际归档和监控更新事务，不直接调用过滤器。
    /// </summary>
    private ValueTask<HistoryUpdateResult> Update(PerformUpdateType mode, params UaDataValue[] values)
        => _manager.UpdateAnnotationsAsync(Details(mode, values), Context(), _timeout.Token);

    /// <summary>
    /// 宿主及内部路由均使用父变量身份，协议Annotations属性路由另由TCP验证。
    /// </summary>
    private static UpdateStructureDataDetails Details(PerformUpdateType mode, params UaDataValue[] values)
        => new() { NodeId = SignalId, PerformInsertReplace = mode, UpdateValues = values };

    /// <summary>
    /// 业务更新上下文固定作者及当前服务器时刻。
    /// </summary>
    private UaHistoryUpdateContext Context() => new("author", _clock.GetUtcNow().UtcDateTime);

    /// <summary>
    /// 各请求独立创建协议头，不借用调用后可修改的共享对象。
    /// </summary>
    private static RequestHeader Header() => new() { AuthenticationToken = SessionId };

    /// <summary>
    /// 每个计数都核对完整类型、品质和区间双时标。
    /// </summary>
    private void Check(UaDataValue value, int expected, int start, int end)
    {
        Assert.That(value.Value, Is.Not.Null);
        Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(value.Value.Value.GetInt32(), Is.EqualTo(expected));
        Assert.That(value.StatusCode, Is.EqualTo(Calculated));
        Assert.That(value.SourceTimestamp, Is.EqualTo(_origin.AddSeconds(start)));
        Assert.That(value.ServerTimestamp, Is.EqualTo(_origin.AddSeconds(end)));
    }
}
