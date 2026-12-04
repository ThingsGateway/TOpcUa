# 注释聚合监控

`AnnotationCount` 使用父变量的独立注释流。每条记录以 SourceTimestamp 和 Annotation.AnnotationTime 组成身份：同一来源可以有多条不同创建时刻的注释，相同组合键的替换不增加计数，删除只移除准确条目。普通 Value、原始历史和 Count 不被注释正文替换。

服务器须配置同时实现 `IUaHistoryStore` 和 `IUaAnnotationHistoryStore` 的 provider，例如 `UaMemoryHistoryStore` 或 `UaFileHistoryStore`。父变量及其标准 `Annotations` 属性分别开放历史权限；属性以 namespace0 的 BrowseName 和唯一反向 HasProperty 定位父变量，不依赖字符串 NodeId 的前缀。具备注释 provider 时，标准实时聚合目录包含全部37个函数；缺少该合同则不公布 AnnotationCount，创建该过滤器返回 BadAggregateNotSupported。

```csharp
var result = await client.HistoryUpdateAsync(new HistoryUpdateRequest
{
    HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(new UpdateStructureDataDetails
    {
        NodeId = annotationPropertyId,
        PerformInsertReplace = PerformUpdateType.Insert,
        UpdateValues = new[] { new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
            UaMessageEncoding.EncodeExtension(new Annotation
            {
                AnnotationTime = DateTime.UtcNow,
                Message = "操作员记录",
                UserName = "operator"
            })), SourceTimestamp: sourceTimestamp) }
    }) }
}, cancellationToken);
```

`annotationPropertyId` 是已安装的标准属性；先检查 Results 的服务状态及 OperationResults 的逐值状态。监控父变量的 Value，AggregateFilter.AggregateType 使用 `UaNodeIds.AggregateFunctionAnnotationCount`，其余创建、修改、发布、确认和释放步骤见[实时聚合](aggregate-monitoring.md)。Insert／Replace／Update／Remove 通过 HistoryUpdate 进入存储与监控的同一生产更新入口。宿主直接修改 provider 不产生这项服务通知，应通过正式服务提交需要立即反映在活动监控项中的变更。

区间采用前闭后开来源时间，返回 Int32、Calculated、准确区间来源时标和终点服务器时标。数据与注释的联合存在域内没有注释返回零；域外返回 BadNoData，实际不完整覆盖保留 Partial。已经发布的历史区间不因后继编辑重放，Republish 继续返回原始独占正文。

过去起点通过[历史初值](aggregate-initial-history.md)分别读取原始数据与独立注释页，允许同来源的不同创建时刻跨页，但组合身份必须严格递增。初值和已进入的注释更新共用异步顺序许可；删除不会被迟到快照重新加入，更新也不会在快照与实时两处重复计数。状态锁不跨 provider 等待，普通数据聚合不取得注释许可。

原始数据和注释身份共同受样本／字节预算约束。失去身份、未知提交结果或通知容量不足后保持明确坏品质，通过新过滤器和权威归档恢复；不静默丢失条目后返回正常零值。等待许可时取消不会调用 provider 或污染已经确认的计数。过滤器切换、Disabled、删除、节点退役和会话退场沿现有监控生命周期处理。

可运行例子：[SampleAnnotationMonitoring](../samples/TGateway.OpcUa.Validation/SampleAnnotationMonitoring.cs)。它通过真实 TCP 插入原始历史和独立注释，检查初值3／1、实时删除后的计数1、重传正文、普通 Value 和自有订阅清理：

```powershell
python eng/verify.py samples --sample Validation
```

| 行为 | 精确用例 |
| --- | --- |
| 组合身份与普通数据独立 | `CompositeAnnotationChangesKeepExactCountsWithoutChangingOrdinaryData` |
| 同来源注释跨初值页 | `PagedInitialAnnotationsPreserveRepeatedSourceTimesAndExactIntervalCounts` |
| 快照后删除不复活 | `RemovalWaitsForInitialSnapshotCommitAndCannotBeResurrected` |
| 先提交后快照不重复计数 | `InitialSnapshotWaitsForEarlierCommitAndDoesNotCountItsNotificationTwice` |
| 普通聚合不等待注释许可 | `OrdinaryInitialHistoryAndPublishingProceedWhileAnAnnotationCommitIsPaused` |
| 排队取消无 provider 副作用 | `CancelledQueuedUpdateDoesNotEnterTheProviderOrInvalidateConfirmedCounts` |
| 转换过滤器解除旧索引 | `ChangingToOrdinaryCountDetachesTheOldAnnotationConsumer` |
| 初值取消释放读取器与许可 | `CancelledInitialReadReturnsItsSnapshotAndAllowsTheNextUpdateAndItem` |
| 未知已提交结果与权威重载 | `UnknownCommittedOutcomeFaultsOnlyAnnotationConsumersUntilTheyReload` |
| 容量不足不伪报正常计数 | `AnnotationIdentityCapacityCannotSilentlyDropFutureEntries` |
| 类型／重复组合键／逆序页拒绝 | `AnnotationInitial_InvalidType`、`AnnotationInitial_DuplicateCompositeIdentity`、`AnnotationInitial_DescendingCreationTime` |
| 真实TCP初值、实时增删、拒绝和重传确认 | `StandardAnnotationUpdatesProduceExactInitialAndLiveCountsAndRecoverAfterRejectedValues` |
