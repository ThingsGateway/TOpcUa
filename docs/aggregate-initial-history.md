# 实时聚合的历史初值

独立服务器配置`HistoryStore`后，客户端可以从过去的`AggregateFilter.StartTime`开始创建实时聚合。服务器先按已修订网格读取原始历史及边界，再合并填充期间采样的实时值，把已完成区间加入普通Publish队列。该功能使用既有源生成AggregateFilter、HistoryRead模型和DataChangeNotification，不调用官方实现。

```csharp
using var history = new UaMemoryHistoryStore(historyOptions);
await using var server = new UaServer
{
    HistoryStore = history,
    HistoryOptions = historyOptions
};
```

变量须显式允许CurrentRead和HistoryRead，归档由宿主或HistoryUpdate提交；普通Write不自动归档。实际provider的逐变量Stepped和聚合品质同时用于实时计算，显式请求品质可以覆盖默认值。没有历史provider、缺少历史权限、Disabled或起点不早于当前时刻时使用当前采样。内部同步状态接口不启动无人完成的历史等待；真实服务使用异步入口。

完整可运行例子见[SampleAggregateInitialHistory](../samples/TGateway.OpcUa.Validation/SampleAggregateInitialHistory.cs)。它归档0、10、20、30、40五个一秒间隔值，从四秒前创建两秒Average区间，检查首次通知的5和25、完整品质及区间双时标，再删除自有订阅。先检查CreateMonitoredItems的逐项状态和AggregateFilterResult；新订阅的首个Publish可以合法返回空保活，继续消费实际通知。

初值查询固定开读时的终点，未来右边界不提前进入实时结果。来源时刻严格递增，历史和实时值同一来源时刻只计算一次，归档快照优先。填充期间继续有界采样，完成前不输出缺少历史的区间。原始数组和扩展正文保留独占所有权，IndexRange与普通节点读取使用同一实现，消费者修改通知不能污染Republish。

服务器和冻结provider能力的共同页长限制每页；样本、编码正文、快照成本和累计扫描分别有预算。空非末页、超页、事件或修改正文、缺失／倒序／重复来源时刻及持续未来数据都有明确坏品质。读取器成功、拒绝和取消均释放；读取失败不会伪装为空历史成功，后继实时区间仍可恢复。创建请求取消回收该请求的新监控项；删除项或订阅只归还已登记资源，在途开读额度等读取器真正返回后才释放，防止删除重建叠加慢读取。

异步I/O不持有连接或订阅状态锁。原订阅、原监控项和独立初值代次共同决定提交资格；替换过滤器、禁用、删除或关闭会话后，迟到结果不能进入新代次。等价修改保留原等待及已采样的值，不重复开读。禁用后重新启用从当前网格采样，不重放禁用期间的旧区间。

注释初值与更新见[AnnotationCount](aggregate-annotations.md)。
