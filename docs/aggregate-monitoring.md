# 实时聚合监控

独立服务器可以把普通变量的 Value 按固定区间聚合，结果通过标准 `DataChangeNotification` 进入既有 Publish、确认与 Republish 路径，不要求安装历史存储。服务消息、AggregateFilter 与 AggregateFilterResult 都使用增量源生成 codec。

```csharp
var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
{
    SubscriptionId = subscription.SubscriptionId,
    TimestampsToReturn = TimestampsToReturn.Both,
    ItemsToCreate = new[] { new MonitoredItemCreateRequest
    {
        ItemToMonitor = new ReadValueId { NodeId = signalId, AttributeId = UaAttributeIds.Value },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new MonitoringParameters
        {
            ClientHandle = 1, SamplingInterval = 100, QueueSize = 10, DiscardOldest = true,
            Filter = UaMessageEncoding.EncodeExtension(new AggregateFilter
            {
                AggregateType = UaNodeIds.AggregateFunctionAverage,
                StartTime = DateTime.UtcNow, ProcessingInterval = 1000,
                AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
            })
        }
    } }
}, cancellationToken);
```

`signalId` 是已安装的变量，`subscription` 由 CreateSubscription 返回。先检查每项 StatusCode，再解码成功项的 FilterResult，使用 RevisedStartTime、RevisedProcessingInterval、RevisedAggregateConfiguration。可运行例子见 [SampleAggregateMonitoring](../samples/TGateway.OpcUa.Validation/SampleAggregateMonitoring.cs)。

处理间隔至少为修订采样间隔的两倍和 `UaSubscriptionOptions.MinimumProcessingInterval`，缺省下界1000毫秒。过早的 StartTime 按原网格修订到队列可保留窗口；不满足样本预算的处理间隔明确拒绝。监控项复制品质配置和原始编码正文，调用方后续修改过滤器、原始数组或通知数组不会改变已经保留的样本。

完成区间使用前闭后开的来源时间范围。SourceTimestamp 保留各函数的标准含义，ServerTimestamp 为区间终点。相同或倒序来源时间不重复计数；没有有效来源时间时使用采样UTC。周期调度大幅落后时只计算队列可保留的边缘，并按队列合同报告Overflow，不循环计算数万个即将丢弃的区间。队列、原始正文和聚合项数量各自受限，不以静默裁剪原始值换取正常品质。

等价过滤修改保留尚未完成的时间轴；非法修改保留现有过滤器和队列。Disabled清理原始状态，重新启用从当前网格恢复。MonitoringMode.Sampling、SetTriggering、确认及重传复用普通数据通知的生命周期。

已接入[历史初值填充](aggregate-initial-history.md)：真实异步服务对过去起点分页读取原始历史，填充期间继续采样，合并去重后输出完成区间；历史变量采用实际provider的逐变量插值和品质默认值。原订阅、项和独立初值代次防止迟到结果污染后继配置；等价修改保留等待，取消、故障、删除和会话关闭均有独立验证。

当前已实现36种数据函数及具备provider时的独立[AnnotationCount](aggregate-annotations.md)。注释初值与归档更新按异步许可顺序提交，普通数据聚合不取得此许可；准确组合身份、增删、未知提交故障和真实TCP重传均有独立用例。TimeAverage／Total／Interpolative已保留末尾非坏边界并按配置保持值或斜率外推，简单边界及原始统计不伪造新数据。历史与实时目录只公布当前输入可执行的函数。
