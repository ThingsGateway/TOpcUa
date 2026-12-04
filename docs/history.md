# 独立历史存储

`UaServer.HistoryStore` 接受独立的 `IUaHistoryStore`。`UaMemoryHistoryStore` 提供有界内存归档；`UaFileHistoryStore` 在同一提交边界先写日志并落盘，再发布内存状态。两者均不依赖 Gateway 历史服务或数据库。

```csharp
var options = new UaHistoryOptions { PageSize = 1024 };
using var history = new UaMemoryHistoryStore(options);
await using var server = new UaServer { HistoryStore = history, HistoryOptions = options };
```

宿主拥有 provider，服务器拥有会话游标。先释放客户端和服务器，再释放 provider。变量通过 `UaNodeOptions.AccessLevel` 显式配置 `AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite`；静态 `UserAccessLevel` 不能超过总体访问位。`Historizing` 表示归档状态，当前由宿主或 HistoryUpdate 显式提交，普通 Write 不自动复制到历史存储。

完整可运行用法见 [SampleHistory.cs](../samples/TGateway.OpcUa.Validation/SampleHistory.cs)：源生成标准请求／响应及静态数值分派实际验证插入、替换、逐项错误、原始分页、修改记录、指定时刻插值、处理历史和注释。

原始读取使用 `ReadRawModifiedDetails`。起点、终点、每页数量至少指定两项。不同端点的正向范围为 `[StartTime, EndTime)`，反向范围为 `(EndTime, StartTime]`，相邻查询不会重复返回结束点；起点大于终点或只有终点时反向返回。相等端点读取该时刻，单端点读取保留精确锚点。`ReturnBounds` 增加真实相邻边界，也包含恰好位于结束点的原始值，缺界返回 `BadBoundNotFound`；修改历史不能请求 `ReturnBounds`，否则返回 `BadInvalidArgument`。NumValuesPerNode 限制页长；继续读取由 `ContinuationPoint` 驱动，首个非空页不代表完整结果。

继续请求保持原 NodeId、IndexRange、DataEncoding 和 TimestampsToReturn。Token 单次消费且归当前会话所有，关闭、到期或原节点退役后失效。显式释放时设 `ReleaseContinuationPoints = true`，可省略详情。数量和保留正文均有预算，打开／读取中的游标也占名额。空闲期限在后继历史请求到达时清理，不无条件启动定时任务。

`UpdateDataDetails` 支持 Insert、Replace 和 Update：Insert 拒绝已有时刻，Replace 拒绝缺失时刻，Update 区分 `GoodEntryInserted`／`GoodEntryReplaced`。每个值保留独立结果，不承诺批次整体回滚；来源时刻必需，类型／秩／维度按变量声明检查，历史修改不改变变量当前值。被替换／删除的旧值由 `HistoryModifiedData` 返回，保留作者、修改时间与操作；对应原始值设置 ExtraData 位。`DeleteAtTimeDetails` 返回逐时刻结果，`DeleteRawModifiedDetails` 使用 `[StartTime, EndTime)`，相等端点只删除该时刻；删除修改档案回收其预算。

`ReadAtTimeDetails` 保留原请求顺序和重复时刻。精确点保留原值及品质；其它点按逐变量配置选择阶梯保持或数值斜率，未覆盖时采用`UaHistoryOptions.Stepped`。`DataConfigurations`也固定该变量处理聚合的默认品质；用法、标准配置图与文件重开合同见[历史配置](history-capabilities.md)。简单边界不跨过最近坏值；好值边界跨越坏值时保留不确定品质。缺少前边界返回 `BadNoData`，末尾外推为不确定。十种数值都有直接生成入口，整数使用 Decimal 中间精度与偶数舍入，UInt64 不经 Double 缩窄；溢出或非有限计算明确失败。

文件 provider 接受路径和稳定的命名空间 URI 顺序。日志记录版本、命名空间、标准历史详情及作者／UTC 修改时间，每条有长度和 SHA256。新实例重放完整提交；只截回未完成的最后一条。完整记录校验失败、头损坏或命名空间不匹配时拒绝打开并保留证据。文件只有一个写入者，达到日志上限后拒绝新修改；当前没有自动压缩。

`ReadProcessedDetails` 现支持全部 37 个冻结基线函数，包括独立注释流的 AnnotationCount。`AggregateType` 与请求节点逐项对应；零处理间隔代表整个查询，正间隔以毫秒计，正反向分别使用自己的半开区间。页间固定函数、时间轴与配置，不受后续替换影响；同时限制原始记录数和区间总数。数值读取、精确比较、同类型差值与必要扩宽均进入源生成入口；经典函数和 `2` 版本分别保留品质及边界规则。

```csharp
var details = new ReadProcessedDetails
{
    StartTime = startUtc,
    EndTime = endUtc,
    ProcessingInterval = 10000,
    AggregateType = new[] { UaNodeIds.AggregateFunctionTimeAverage2 },
    AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
};
```

通过标准 `Annotations` 属性与父变量的唯一 `HasProperty` 关系访问注释，属性与父变量都必须允许历史访问。`UpdateStructureDataDetails` 按来源时刻与 `AnnotationTime` 的组合身份 Insert／Replace／Update／Remove；同一原始值可保留多条注释。`ReadAnnotationDataDetails` 按指定来源时间读回，原始详情支持范围分页。AnnotationCount 只计注释；原始数据与注释的联合覆盖范围用于区分零、Partial 与 BadNoData，不把创建时间当来源时间。注释与数据共用明确容量且独立修改。

事件归档使用 `IUaEventHistoryStore`，两个内置 provider 均实现此合同。来源对象或视图通过 `EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite` 显式开放访问。`UpdateEventDetails.Filter.SelectClauses` 固定一批的字段合同，`EventData` 逐行提交；插入／更新必须提供 EventType 与 Time，缺省 EventId 由服务器生成并持久化。EventId 的完整字节是替换／删除身份，同 Time 的多个事件保持独立；Replace 可只提供 EventId 和需修改的字段，未选字段保留，只有 Replace 接受字段 IndexRange。

`ReadEventDetails` 使用事件选择及条件过滤，`ReadEventDetails2.ReadModified` 返回带作者与修改时间的 `HistoryModifiedEvent`，`ReadEventDetailsSorted.SortClause` 支持稳定的多字段排序。不同端点的正向范围为 `[StartTime, EndTime)`，反向范围为 `(EndTime, StartTime]`，结束时刻的全部 EventId 一起排除；相等端点和单端点读取保留锚点的全部事件。空结果及过滤后的尾页直接结束。查询、旧正文及字段计划属于游标快照，后续替换不会改变已打开的读取；排序键数量、保存正文及会话游标均有预算。`DeleteEventDetails` 按 EventId 逐项删除并保存旧版本。完整例子见 [SampleEventHistory.cs](../samples/TGateway.OpcUa.Validation/SampleEventHistory.cs)。

两个独立进程的持久化例子见 [History 示例](../samples/TGateway.OpcUa.History/README.md)。标准HistoryServerCapabilities、provider显式声明及实际页上限见[能力发现](history-capabilities.md)，实时数据函数见[聚合监控](aggregate-monitoring.md)。
