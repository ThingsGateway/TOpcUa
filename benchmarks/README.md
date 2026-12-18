# TOpcUa 性能基准

这些基准比较 TOpcUa 和 UA-.NETStandard 的协议编解码、客户端请求、服务器响应与完整 TCP 业务流程。运行需要 Python 3 和 .NET 10 SDK。TCP 计量器使用 Windows 进程内存计数器。

从 TOpcUa 仓库根目录执行命令。TCP 业务负载通过 NuGet 还原官方对照宿主的依赖，版本由 [PackageVersions.props](../PackageVersions.props) 中的 `OpcUaOfficialVersion` 指定。

仅采样 TOpcUa 时，可直接使用[交互性能启动器](../tools/TOpcUa.PerformanceLauncher/README.md)。

## 编解码与模型操作

运行这组微基准前，将 [OPC Foundation 源码](https://github.com/OPCFoundation/UA-.NETStandard) 检出到 `../opencode/UA-.NETStandard`，使用[参考版本清单](../eng/baseline/protocol-data.json) 中的 `referenceCommit` 并保持工作区干净。

```sh
python eng/run_benchmarks.py --suite node-decode --job Quick
python eng/run_benchmarks.py --suite channel-messages --job Quick
python eng/run_benchmarks.py --suite text --preflight-only
python eng/run_benchmarks.py --suite all --job Quick
```

`Dry` 适合检查用例是否可执行。`Quick` 对每个实现用例启动一个进程，预热三次，计量五次，每次目标 100 ms。`Short` 和 `Medium` 使用 BenchmarkDotNet 对应的作业配置。`all` 展开 2,642 个操作与参数组合，每个组合运行两个实现。可用 `--input` 为 `builtin` 或 `text` 指定具体输入。

| 选择 | 独立输入 | 基准用例数 |
| --- | ---: | ---: |
| `numeric` | 3种数组规模 | 12 |
| `datavalue` | 3种批量规模 | 12 |
| `builtin` | 240种类型与形状 | 960 |
| `text` | 4种映射 × 240种类型与形状 | 3824 |
| `diagnostic` | 4种诊断形状 | 16 |
| `security` | 2种材料长度 | 4 |
| `identity` | 3种策略 × 2种密码长度 | 12 |
| `certificate` | 3种策略 × 2种密钥长度 | 12 |
| `nodeid` | 10种身份和正文规模 | 20 |
| `strings` | 8种名称分布，每次256个字段 | 16 |
| `node-decode` | 12种节点分布 × 每次1或256个节点 × 对象或类型化交付 | 96 |
| `segmented-scalar` | 10种标量 × 3种分段大小，每次256个字段 | 60 |
| `string-lifetime` | 2种字符分布 × 2种字段数 × 5种生命周期 × 2种分段形状 | 80 |
| `opaque-decode` | 3种正文大小 × 4种分段形状 | 24 |
| `localized` | 9种文本分布，每次1或256个标量 | 36 |
| `event-fields` | 3种消息分布，每次1或256个六字段事件 | 12 |
| `union` | 3种字段规模 × 8类值操作 | 48 |
| `service-messages` | Read、Write 请求各 3 种节点规模 | 24 |
| `channel-messages` | 首次签发与续期请求、含令牌和服务端 nonce 的响应、关闭请求 | 16 |

在 `node-decode` 中，`Decode` 返回通用对象，`DecodeTyped` 使用 `GetNodeId()`。含非空 DataValue 的八个 RawData 解码输入需要外部类型元数据，目录仅为这些输入提供编码操作。

## TCP 业务负载

```powershell
python eng/run_transport_benchmarks.py --workload Read --batch 1 --operations 1000 --repetitions 5 --runtime Jit
python eng/run_transport_benchmarks.py --workload service-errors --batch all --operations 1000 --repetitions 5 --runtime Jit
python eng/run_transport_benchmarks.py --workload concurrent-read --batch all --operations 1000 --repetitions 5 --runtime Jit
```

每个方向独立启动客户端和服务器。四个方向包括两套实现各自的客户端与服务器组合，以及两个交叉组合。默认使用 `None` 和匿名会话。要测量受保护的通道，可同时指定 `--security-policy` 与 `--security-mode`，例如 `--security-policy Basic256Sha256 --security-mode SignAndEncrypt`。

`--workload all --batch all` 在一种安全配置下展开 217 个业务与批量组合，五轮共 4,340 个方向窗口。可选择 `history`、`history-edges`、`history-updates`、`history-events`、`aggregates`、`events`、`service-errors` 或 `concurrent-read` 运行其中一组，也可以按下表选择具名业务流程。

| 负载 | 每逻辑操作的完整工作 |
| --- | --- |
| `Read` | 一次读取1/100/1000个Double，核对每项状态、类型、顺序、值与约定时标 |
| `ReadConcurrent4` / `ReadConcurrent16` | 同一Session同时提交4/16个读取，每个请求包含1/100/1000个Double并使用不同的节点起点；逐项校验全部响应，等待所有请求完成后才进入下一次操作 |
| `ReadNamespaceSlice` | 在已有会话上以 `IndexRange=0` 读取 NamespaceArray，校验单元素字符串数组和标准命名空间 URI。使用 `--batch 1` |
| `ReadAttributeEncoding` | 读取 BrowseName 属性时指定 Default Binary，校验 `BadDataEncodingInvalid`、空值和无时标。使用 `--batch 1` |
| `ReadDiagnosticsFlag` | 读取标准节点 ServerDiagnostics.EnabledFlag，核对 Boolean 标量的值和时标。使用 `--batch 1` |
| `WriteRead` | 先真实写入不同位置的确定值，再真实读回全部变量；每逻辑操作包含两个服务 |
| `ReadMixed` | 每组输入读取正常值、缺失节点和不适用于变量的属性，检查准确逐项状态、空错误正文与顺序，再完整读取正常批次；每逻辑操作包含两个服务 |
| `WriteMixed` | 每组输入依次写入正常值、缺失节点和正常节点的错误类型，逐项核对成功及拒绝；随后完整读回正常值，确认失败项没有污染成功项且原会话可继续使用 |
| `Browse` | 完整返回并核对1000个唯一引用的身份、方向、名称、节点类和类型定义 |
| `BrowsePaged` | 每页100项，真实调用 BrowseNext 消费全部1000项，检查跨页唯一性与最终续点释放 |
| `Translate` | 翻译1/100/1000条相对路径，逐项核对准确目标及完整路径消费 |
| `RegisterRead` | 注册1/100/1000个节点，使用返回身份真实读回，最后注销全部身份 |
| `QueryFirst` / `QueryNext` / `QueryNextRelease` | 分别请求首次查询、继续或释放未知游标。每次核对 `BadServiceUnsupported`，再从同一会话读取并验证一个 Double 值。每项使用 `--batch 1` |
| `FindServersOnNetworkRefused` / `RegisterServerRefused` / `RegisterServer2Refused` | 向普通应用服务器请求网络发现或注册，核对 `BadServiceUnsupported` 后，在同一会话读回一个 Double 值。每项使用 `--batch 1` |
| `Call` | 使用变化的Int32参数调用求和方法，核对准确Int64输出 |
| `FindServers` / `GetEndpoints` | 真实发现请求，核对应用身份、描述、端点和匿名策略 |
| `SessionLifecycle` | 已有通道上创建、激活另一Session、实际读取、关闭，然后确认原Session仍可读取；每操作五次服务调用，连接仍在准备阶段建立 |
| `CancelUnmatched` | 在已有会话上取消一个未提交的请求句柄，校验取消数为零，随后读回一个完整 Double 值 |
| `TransferRetainedOwnership` | 依次请求转移本会话拥有的订阅和一个不存在的订阅，校验两项状态、顺序及空重传序列，再由原会话改变发布模式 |
| `SubscriptionLifecycle` | 创建、修改、启停发布和删除订阅，核对生命周期及发布间隔修订 |
| `MonitoredItemLifecycle` | 1/100/1000项创建、修改、采样模式切换、触发链接增删及删除，订阅在准备阶段创建 |
| `DataChange` | 写入1/100/1000项新值、完整消费对应通知并确认前一消息，检查值、句柄和时间戳 |
| `DataChangeRepublish` | 数据变更完整流程加真实 Republish，核对原始消息身份与完整正文 |
| `Events` / `EventsFiltered` / `EventsRepublish` | 真实 Call 触发整批事件，完整消费 Publish 并确认前一消息；过滤负载交错生成双倍高低严重度事件，只接收匹配的一半；重传负载另调用 Republish，核对原始消息及全部六字段 |
| `EventsRepeat` / `EventsAlternating` | 经过相同的 Call 和 Publish 链路，分别使用同一消息或交替的 ASCII、中文及 emoji 消息；每个事件仍有独立身份和时间，逐项校验全部字段 |
| `NodeLifecycle` | 1/100/1000个变量创建、初值读取、引用增删、浏览副作用、删除和不存在校验 |
| `HistoryRaw` / `HistoryReverse` | 从独立1001点归档正向/反向读取1/100/1000点，逐点核对值、品质及来源/服务时标 |
| `HistoryPaged` / `HistoryPagedReverse` | 同样范围正向/反向按100点分页，真实消费全部历史续点并确认终页 |
| `HistoryBounds` / `HistoryBoundsReverse` | 起止时刻位于两个样本之间，正向/反向读取范围内数据及两个真实边界，逐点核验 |
| `HistoryAtTime` | 1/100/1000个半秒时刻的线性插值，核对值、时间和插值品质位 |
| `HistoryAtTimeExact` / `HistoryAtTimeMixed` | 精确命中以及无数据、倒序、重复、插值混合请求，保持输入位置并逐项核验品质 |
| `HistoryModified` / `HistoryModifiedPaged` / `HistoryModifiedReverse` / `HistoryModifiedPagedReverse` | 经真实替换产生旧值，正反向完整/分页读取，并核验每个旧值与修改类型、提交时间的关联 |
| `HistoryRelease` / `HistoryReuse` | 读取首个1/100/1000点页面后释放或耗尽续点、验证重用被拒绝，再完整读取新查询 |
| `HistoryInsertLifecycle` / `HistoryReplaceLifecycle` / `HistoryUpsertLifecycle` | 实际插入、替换或混合已有/缺失点更新；读回全部值和修改标记，再用标准服务清空当前及修改档案 |
| `HistoryDeleteAtTimeLifecycle` / `HistoryDeleteRangeLifecycle` | 建立同规模数据，实际按时刻或范围删除，验证当前范围为空及每条删除审计记录，再清理档案 |
| `HistoryDeleteModifiedLifecycle` | 建立替换档案后删除修改记录，验证当前值仍在且ExtraData消失，再清理剩余数据 |
| `HistoryInsertConsumeLifecycle` / `HistoryReplaceConsumeLifecycle` / `HistoryUpsertConsumeLifecycle` / `HistoryDeleteAtTimeConsumeLifecycle` / `HistoryDeleteRangeConsumeLifecycle` / `HistoryDeleteModifiedConsumeLifecycle` | 执行对应完整更新生命周期；候选通过源生成回调逐项验证当前值和修改字段，官方解码后逐项验证相同内容。独立报告这组遍历合同，不能代替原物化结果的指标 |
| `HistoryEvents` / `HistoryEventsPaged` / `HistoryEventsReverse` / `HistoryEventsPagedReverse` | 从1001条独立事件归档读取1/100/1000条范围，正反向及完整分页，逐项核对六个字段和顺序 |
| `HistoryEventsFiltered` / `HistoryEventsFilteredPaged` / `HistoryEventsFilteredReverse` / `HistoryEventsFilteredPagedReverse` | 同范围交错高低严重度，实际执行WhereClause筛选；校验全部匹配项，并有界消费官方过滤后的空页 |
| `HistoryEventsConsume` / `HistoryEventsConsumePaged` | 读取相同事件及六个字段并逐行消费后丢弃；新库使用源生成的同步行回调，官方使用其公开响应模型，完整校验相同内容。两侧不向业务层保留整页，原有整页物化场景单独保留 |
| `Aggregate.<函数名>` | 全部37个标准函数逐项测量；六点Int32向量、十秒窗口，每项核对结果类型、数值、品质及来源时间 |

## 查看结果

运行器默认将结果保存在仓库的 `.artifacts/` 下，并打印本次运行的目录。可用 `OPCUA_TASK_ROOT` 指定其他输出根目录。使用下列命令生成 Markdown 和 JSON 报告。

```sh
python eng/report_benchmarks.py <微基准结果目录> --output <报告.md>
python eng/report_transport_benchmarks.py <TCP结果目录> --output <报告.md>
```

微基准报告给出每项耗时和分配量。TCP 报告分别比较客户端、服务端与整栈，保存每个方向的操作次数、分配量、分代 GC、完整回收后存活堆、Private Bytes、Working Set、峰值、CPU 和耗时。B/op 的分母是表中的一次完整业务操作，例如并发读取包含一组请求及结果汇合，历史更新包含写入、读回和清理。

需要查看分配类型和调用栈时，可在[分配采样启动器](../tools/TOpcUa.AllocationLauncher/README.md)中运行一个场景。对 TCP 测量目录使用 `eng/profile_transport_allocations.py --help` 查看可选的进程角色、实现及安全配置。
