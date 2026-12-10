# 独立历史存储

`UaServer.HistoryStore` 接受独立的 `IUaHistoryStore`。`UaMemoryHistoryStore` 提供有界内存归档；`UaFileHistoryStore` 在同一提交边界先写日志并落盘，再发布内存状态。两者均不依赖 Gateway 历史服务或数据库。

```csharp
var options = new UaHistoryOptions { PageSize = 1024 };
using var history = new UaMemoryHistoryStore(options);
await using var server = new UaServer { HistoryStore = history, HistoryOptions = options };
```

宿主拥有 provider，服务器拥有会话游标。先释放客户端和服务器，再释放 provider。变量通过 `UaNodeOptions.AccessLevel` 显式配置 `AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite`；静态 `UserAccessLevel` 不能超过总体访问位。`Historizing` 表示归档状态，当前由宿主或 HistoryUpdate 显式提交，普通 Write 不自动复制到历史存储。

完整可运行用法见 [SampleHistory.cs](../samples/TGateway.OpcUa.Validation/SampleHistory.cs)：源生成标准请求／响应及静态数值分派实际验证插入、替换、逐项错误、原始分页、修改记录、指定时刻插值、处理历史和注释。

历史请求中的标准详情可用 `UaExtensionObject.FromModel(details)`，让 Binary 编码直接读取源生成模型并写入发送缓冲。发送完成前保持详情和数组内容稳定；需要立即固定正文时使用 `UaMessageEncoding.EncodeExtension(details)`。两种生命周期见[发送标准模型](standard-types.md#发送标准模型)。

原始读取使用 `ReadRawModifiedDetails`。起点、终点、每页数量至少指定两项。不同端点的正向范围为 `[StartTime, EndTime)`，反向范围为 `(EndTime, StartTime]`，相邻查询不会重复返回结束点；起点大于终点或只有终点时反向返回。相等端点读取该时刻，单端点读取保留精确锚点。`ReturnBounds` 增加真实相邻边界，也包含恰好位于结束点的原始值，缺界返回 `BadBoundNotFound`；修改历史不能请求 `ReturnBounds`，否则返回 `BadInvalidArgument`。NumValuesPerNode 限制页长；继续读取由 `ContinuationPoint` 驱动，首个非空页不代表完整结果。

继续请求保持原 NodeId、IndexRange、DataEncoding 和 TimestampsToReturn。Token 单次消费且归当前会话所有，关闭、到期或原节点退役后失效。显式释放时设 `ReleaseContinuationPoints = true`，可省略详情。数量和保留正文均有预算，打开／读取中的游标也占名额。空闲期限在后继历史请求到达时清理，不无条件启动定时任务。

`UpdateDataDetails` 支持 Insert、Replace 和 Update：Insert 拒绝已有时刻，Replace 拒绝缺失时刻，Update 区分 `GoodEntryInserted`／`GoodEntryReplaced`。每个值保留独立结果，不承诺批次整体回滚；来源时刻必需，类型／秩／维度按变量声明检查，历史修改不改变变量当前值。被替换／删除的旧值由 `HistoryModifiedData` 返回，保留作者、修改时间与操作；对应原始值设置 ExtraData 位。`DeleteAtTimeDetails` 返回逐时刻结果，`DeleteRawModifiedDetails` 使用 `[StartTime, EndTime)`，相等端点只删除该时刻；删除修改档案回收其预算。

`ReadAtTimeDetails` 保留原请求顺序和重复时刻。精确点保留原值及品质；其它点按逐变量配置选择阶梯保持或数值斜率，未覆盖时采用`UaHistoryOptions.Stepped`。`DataConfigurations`也固定该变量处理聚合的默认品质；用法、标准配置图与文件重开合同见[历史配置](history-capabilities.md)。简单边界不跨过最近坏值；好值边界跨越坏值时保留不确定品质。缺少前边界返回 `BadNoData`，末尾外推为不确定。十种数值都有直接生成入口，整数使用 Decimal 中间精度与偶数舍入，UInt64 不经 Double 缩窄；溢出或非有限计算明确失败。

需要限制批量指定时刻查询时，设置 `MaximumAtTimeValuesPerRequest`。总量按有效历史节点项数乘 `ReqTimes` 数量计算，重复节点分别计入；未知和未授权节点保留各自错误，不占其他节点的预算。超量时有效项返回 `BadTooManyOperations`，释放已有续点仍可执行。此选项默认 `0`，保持逐节点准入。

`AtTimePageSize` 可为指定时刻响应设置独立页长。例如 `PageSize = 500, AtTimePageSize = 512` 允许一次返回512个指定时刻的结果，普通历史和外部源的原始读取仍按500条分页。此选项默认 `0`，沿用普通页长及历史能力上限；正值覆盖这两项输出限制。外部数据源通过 `UaHistoryProcessing.OpenAtTimeAsync` 使用同一配置即可。

文件 provider 接受路径和稳定的命名空间 URI 顺序。日志记录版本、命名空间、标准历史详情及作者／UTC 修改时间，每条有长度和 SHA256。新实例重放完整提交；只截回未完成的最后一条。完整记录校验失败、头损坏或命名空间不匹配时拒绝打开并保留证据。文件只有一个写入者，达到日志上限后拒绝新修改；当前没有自动压缩。

`ReadProcessedDetails` 现支持全部 37 个冻结基线函数，包括独立注释流的 AnnotationCount。`AggregateType` 与请求节点逐项对应；零处理间隔代表整个查询，正间隔以毫秒计，正反向分别使用自己的半开区间。页间固定函数、时间轴与配置，不受后续替换影响；同时限制原始记录数和区间总数。数值读取、精确比较、同类型差值与必要扩宽均进入源生成入口；经典函数和 `2` 版本分别保留品质及边界规则。

默认情况下，`AggregateConfiguration` 中的好坏百分比按显式值处理，包括 `0/0`；空配置会被拒绝。需要采用 Historian 的默认配置规则时，在该历史 provider 的 `UaHistoryOptions` 中设置 `UseHistorianAggregateConfiguration = true`：请求配置为空、五个字段全部为零或 `false`，或者选择 `UseServerCapabilitiesDefaults` 时，使用该节点的默认聚合配置。默认值来自 `DataConfigurations` 中对应节点的配置；未配置节点时使用 `UaHistoryOptions.AggregateConfiguration`。其余非空请求配置按显式值处理。实际选中的 `PercentDataGood` 和 `PercentDataBad` 必须各自不超过 100，且两者之和至少为 100；非法组合返回 `BadAggregateInvalidInputs`。该选项默认关闭，仅作用于历史读取，实时 `AggregateFilter` 保持原有配置规则。

`HistorianPartial` 根据原始数据的实际覆盖范围和对应函数的边界规则确定。最后一个处理区间仅因请求终点被截短，不会自动带上该标志；实际历史首尾覆盖不足时仍按函数规则设置。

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

`ReadEventDetails` 使用事件选择及条件过滤，`ReadEventDetails2.ReadModified` 返回带作者与修改时间的 `HistoryModifiedEvent`，`ReadEventDetailsSorted.SortClause` 支持稳定的多字段排序。不同端点的正向范围为 `[StartTime, EndTime)`，反向范围为 `(EndTime, StartTime]`，结束时刻的全部 EventId 一起排除；相等端点和单端点读取保留锚点的全部事件。空结果及过滤后的尾页直接结束。查询、旧正文及字段计划属于游标快照，后续替换不会改变已打开的读取；排序键数量、保存正文及会话游标均有预算。游标预算包含快照保留的全部字段，未选入响应的字段同样计入。`DeleteEventDetails` 按 EventId 逐项删除并保存旧版本。完整例子见 [SampleEventHistory.cs](../samples/TGateway.OpcUa.Validation/SampleEventHistory.cs)。

直接调用内置 provider 的 `IUaHistoryReader.ReadAsync` 时，每页事件字段及其可变数组由调用方独占；修改已读页面不会改变归档或其他游标。取消读取不会推进该游标，之后可继续读取原位置。自定义 provider 应保持相同的页面所有权约定，并准确报告 `RetainedBytes`，供服务器执行会话总预算检查。

客户端只需逐行处理当前事件页时，可直接消费 `HistoryReadResult.HistoryData`，避免构造整页 `HistoryEventFieldList` 和字段数组：

```csharp
var rowCount = UaProtocolCodec.ReadHistoryEventSequence(
    result.HistoryData,
    (index, isNull, fields) =>
    {
        if (isNull) return;
        foreach (var field in fields)
            Console.WriteLine($"{index}: {field.Type}");
    },
    cancellationToken: cancellationToken);
```

该入口接受 Binary 编码的 `HistoryEvent`，字段顺序由请求的 `SelectClauses` 决定。`fields` 只在同步回调内有效；需要保留整行时调用 `fields.ToArray()`。返回值为当前页的行数，`-1` 表示外层空引用。

原始值使用 `ReadHistoryDataSequence`，每次直接取得一个 `UaDataValue`。修改历史使用两个回调，按线上顺序先交付全部旧值，再交付修改记录的完整字段：

```csharp
var counts = UaProtocolCodec.ReadHistoryModifiedDataSequence(
    result.HistoryData,
    (index, value) => Console.WriteLine($"{index}: {value.Value}"),
    (index, modificationTime, updateType, userName) =>
        Console.WriteLine($"{index}: {modificationTime:O} {updateType} {userName}"),
    cancellationToken: cancellationToken);

if (counts.DataValues != counts.ModificationInfos)
    throw new InvalidOperationException("History values and modification records do not match.");
```

`ReadHistoryModifiedEventSequence` 同样先交付事件行，再交付修改字段，分别返回 `Events` 与 `ModificationInfos` 数量。多数组返回各自原始长度，不隐藏空引用或数量不一致；调用方按业务合同检查对应关系。值中已解码的可变数据归调用方所有，后续回调不会改写它们；只有事件行的外层 `fields` 缓冲在回调后复用。

这些入口由同一协议声明生成，调用结束前检查整页格式、尾随字节和原逻辑配额。取消或失败后已经执行的回调不会回滚；具有事务要求的消费者应先缓存业务结果，再在成功返回后提交。分页仍由原响应的 `ContinuationPoint` 驱动。需要独立可变整页模型或 XML 正文时，使用 `UaMessageEncoding.DecodeExtension`。

完整模型的 `HistoryData.DataValues` 是 `UaHistoryValues`，`HistoryModifiedData.ModificationInfos` 是 `UaHistoryModifications`。两个字段均可为 `null`，存在时可用 `Length`、索引和 `foreach` 访问。修改记录按值读取，编辑后写回相应索引即可更新本地模型。将更新提交到服务器需调用相应历史更新服务。

```csharp
if (UaMessageEncoding.DecodeExtension(result.HistoryData) is HistoryModifiedData
    { ModificationInfos: { Length: > 0 } records })
{
    var first = records[0];
    first.UserName = "reviewer";
    records[0] = first;
}
```

订阅通知中，`EventNotificationList.Events` 的每条 `EventFieldList` 通过 `EventFields` 提供同样的索引和遍历用法。字段顺序对应监控项的选择子句。保存任一行后仍可读取和替换字段，字节串类型的事件标识由对应事件独立持有。

## 外部数据库计算与事件过滤

外部 provider 可以把一次稳定的数据快照交给 `UaHistoryProcessing`，复用 SDK 的时间点插值、Count、Minimum、Maximum 和 Average。工厂返回普通 `IUaHistoryReader`，可直接从 `IUaHistoryStore.OpenReaderAsync` 返回，续点仍由服务器管理：

```csharp
return details switch
{
    ReadAtTimeDetails atTime => UaHistoryProcessing.OpenAtTimeAsync(
        OpenDataSnapshot(nodeId), atTime, historyOptions, cancellationToken),
    ReadProcessedDetails processed => UaHistoryProcessing.OpenProcessedAsync(
        OpenDataSnapshot(nodeId), processed, historyOptions, cancellationToken),
    _ => OpenRawReaderAsync(nodeId, details, cancellationToken)
};
```

`OpenDataSnapshot` 由 provider 实现，返回 `IUaHistoryDataSource`。范围读取包含两端，按来源时间升序交付有限页；前边界取最后一条、后边界取第一条，同时间记录保持稳定顺序。`nonBadOnly` 排除 Bad 严重度并保留 Uncertain。范围、边界和整个档案的 `FirstTimestamp`、`LastTimestamp` 必须属于同一次只读快照；不能把当前查询窗口的首末值当成整个档案的覆盖范围。

工厂接管数据源，并在返回或失败前释放源和范围游标。返回的结果游标拥有独立正文，可在数据库事务关闭后继续分页；调用方在结束时释放结果游标。时间点查询只取需要的边界，四种聚合只取当前时间窗口，原始记录数、区间数、输出页长和字节预算均受 `UaHistoryOptions` 限制，超限明确失败。

事件 provider 返回 `IUaEventHistorySource`，再通过 `UaHistoryProcessing.OpenEvents(source, details, addressSpace, historyOptions)` 创建组合游标。源按请求方向的 Time/EventId 稳定顺序提供业务范围内的不可变事件及独占页数组；SDK 只编译一次标准过滤计划，跨页执行 where 和字段选择。过滤为空的中间页会继续读取，只有实际存在下一条匹配事件才发出续点。非空自定义 SortClause 当前明确返回不支持。

源的 `RetainedBytes` 固定计入额外索引、工作区和可能交付的最大页面。事件源随组合游标结束而释放；读取取消或失败后也会关闭，不再继续使用该游标。图遍历过滤器为可能增长的工作区预留整个会话字节额度；此额度限制保留和准入，不是瞬时进程内存峰值限制。普通字段过滤器按固定计划及源的保守大小计入。

provider 还可实现 `IUaHistoryRequestValidator.ValidateReadAsync`，在处理任何新节点读取前验证整请求的业务时间跨度或时间点数。此入口抛出的 `UaException` 返回 ServiceFault；节点打开或读取中的错误保持逐节点状态。纯续点消费、释放不重复验证，未实现接口时保留逐节点处理。

完整用法见 [外部历史示例](../samples/TGateway.OpcUa.QuickStart/README.md#外部历史数据源)。

两个独立进程的持久化例子见 [History 示例](../samples/TGateway.OpcUa.History/README.md)。标准HistoryServerCapabilities、provider显式声明及实际页上限见[能力发现](history-capabilities.md)，实时数据函数见[聚合监控](aggregate-monitoring.md)。
