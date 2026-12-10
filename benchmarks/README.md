# UA-.NETStandard 性能对比

该工程仅用于隔离比较，不被生产库引用。主基线是本地参考仓库提交 `d6fa31bd32b222888396264408e3563f395b2603`，不是 Foundation 传递的官方 2.0.2 包。当前使用 net10.0、Release 和相同进程环境；JIT 结果不能推导 NativeAOT 结果。

## 可复现执行

需要手动附加分析器时，可使用[交互性能采样启动项目](../tools/TGateway.OpcUa.PerformanceLauncher/README.md)。输入编号即可运行当前驱动的微基准和 TCP 场景，开始、停止及切换场景保持同一个 PID；下列自动对比入口继续保留。

在项目根目录运行：

```powershell
python eng/run_benchmarks.py --suite all --job Dry
python eng/run_benchmarks.py --suite all --job Quick
python eng/run_benchmarks.py --suite all --job Medium
```

`numeric` 选择数值数组，`datavalue` 选择批量数据值，`builtin` 选择完整内置值 Binary 形状，`text` 选择 JSON 三种映射和 XML，`diagnostic` 选择诊断信息，`security` 选择双方密钥派生，`identity` 选择用户名密码验证，`certificate` 选择用户证书证明验证，`nodeid` 选择节点文本格式化，`strings` 选择批量名称解码，`node-decode` 选择节点身份解码，`segmented-scalar` 选择跨段标量解码，`string-lifetime` 选择不同生命周期的字符串解码，`opaque-decode` 选择不同大小和分段边界的不透明节点解码，`localized` 选择本地化文本解码，`event-fields` 选择六字段事件解码，`union` 选择动态 Union 实例、Binary 编解码、复制与内容比较，`service-messages` 选择 1、100、1,000 个节点的完整 Read 和 Write 请求的 Binary 编解码，`all` 选择全部十八类。

Dry 只检查执行与数据等价。Quick 固定一个进程启动、三轮预热、五轮 100 毫秒测量，用于开发反馈；Short 使用 BDN 短作业，Medium 用于较长采样。全套 5,220 个基准用例的 Medium 作业可能需要数十小时；执行前按用例数、所选作业和机器负载安排预算，少量样本不能推导稳定的尾延迟或显著性结论。微基准用例数不代表协议能力或端到端性能覆盖完成。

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
| `node-decode` | 12种节点分布 × 每次1或256个节点 | 48 |
| `segmented-scalar` | 10种标量 × 3种分段大小，每次256个字段 | 60 |
| `string-lifetime` | 2种字符分布 × 2种字段数 × 5种生命周期 × 2种分段形状 | 80 |
| `opaque-decode` | 3种正文大小 × 4种分段形状 | 24 |
| `localized` | 9种文本分布，每次1或256个标量 | 36 |
| `event-fields` | 3种消息分布，每次1或256个六字段事件 | 12 |
| `union` | 3种字段规模 × 8类值操作 | 48 |
| `service-messages` | Read、Write 请求各 3 种节点规模 | 24 |

编码类每个输入分别计量双实现的编码与解码；安全类分别计量双实现的验证或派生。微基准结果只反映对应输入与操作，不能推导完整 Client/Server 的端到端延迟、吞吐或进程内存。

节点身份解码覆盖固定 GUID、两值交替、命名空间变化和四种跨批轮转输入。`GuidStreaming` 改变首字段，`GuidCollision` 让不同身份落入同一槽位，`GuidMixed` 交替读取数值节点和变化 GUID，`GuidRandom` 用固定种子生成全部 16 字节都可变化的 4,096 个身份。双方独立推进相同批次。`Decode` 通过本库的 `UaVariant.Value` 和官方的 `Variant.AsBoxedObject()` 取得节点对象，再拆箱读取命名空间。业务代码已经确认标量类型为 NodeId 时，可以直接使用 `variant.GetNodeId()` 取得节点值。

分段标量覆盖 Int16、UInt16、Int32、UInt32、Int64、UInt64、Float、Double、DateTime 和 Guid，每段分别为 1、7、64 字节。字符串生命周期覆盖报文内重复、交替、固定唯一、跨报文轮转唯一和长文本重复；ASCII 与 Unicode 各有连续和 7 字节分段输入。编码及分段节点在准备阶段构造，读取器和官方流包装的创建、解码与释放计入每次操作。

本地化文本覆盖空值、仅文本、仅语言、双字段、交替、三值循环、唯一文本、唯一双字段和 Unicode；事件字段依次为 EventId、EventType、SourceNode、Time、Message、Severity。两组均通过双方编码字节、完整解码内容和输入清空后的结果检查所有权。事件字段基准不包含 HistoryRead 服务帧、返回行集合或网络往返，完整历史查询另用下述 TCP 负载测量。

```powershell
python eng/run_benchmarks.py --suite localized --job Dry
python eng/run_benchmarks.py --suite localized --job Medium
python eng/run_benchmarks.py --suite event-fields --job Dry
python eng/run_benchmarks.py --suite event-fields --job Medium
python eng/run_benchmarks.py --suite union --job Dry
python eng/run_benchmarks.py --suite union --job Medium
```

动态 Union 使用双方各自的共享模型创建空实例或已选实例，并测量已有分支替换、首末分支往返切换、完整 Binary 编码与解码、深复制及内容比较。比较使用内容相同的独立副本，避免同一引用直接返回；字段数为 2、128、10000。每项操作的输入和模型准备在计量外，实例、编码器、解码器与返回存储的实际分配保留在计量内。候选复制与比较保留注册器的模型身份、深度和配额检查，官方使用其公开 `Clone` 与 `IsEqual`。这组不包含 JSON/XML 编解码、网络传输或整个地址空间占用。

执行过程：

1. 检查参考 HEAD 和干净状态，核对冻结标准输入摘要。
2. 使用 `reference/Reference.props`、`Reference.targets` 构建官方 Core 及其 Types 依赖；不修改参考源码，所有输出隔离。
3. 构建基准，核对官方 Core/Types/Core.Types/Certificates DLL 与源码产物的 SHA256；将完整运行输出固定到当前运行的 `runtime/`，BDN 子构建通过显式 DLL 引用加载被测库及同一份 Foundation、TUtility。
4. 每个 Setup 再核对双方**实际加载**的程序集版本及 SHA256，平台依赖按实际加载的 `runtimes/` 路径比较；身份场景另外核对用户令牌和证书所属程序集，不符则失败退出。子构建正常编译基准宿主，完成依赖复制后恢复固定的基础库，避免同版本传递包替换被测产物；不要全局设置 `BuildProjectReferences=false`。
5. 在计量外比较完整编码结果，并检查双方解码后的每个业务字段。Binary 内置值与诊断另执行全部 244 种输入的独立预检；文本另执行 960 种输入的自产及交叉解码预检，包括矩阵维度和破坏来源缓冲后的所有权检查。文本按映射允许的语义比较，不要求 XML 词法完全一致。
6. 执行选定 BDN 作业，保留日志、JSON/CSV/Markdown 原始结果、输入及二进制摘要；结束时重新枚举并核对完整运行快照、运行时源码、生成器、负载、工程配置和脚本输入，运行中变动则拒绝该次测量。

基准工程对官方 Types/Core 历史传递包排除 compile/runtime 资产，生产库的依赖不因此改变。Core 的日志初始化依赖显式声明与冻结源码一致的 Logging/Telemetry 及其 Diagnostics、Channels、Http、RateLimiting、Bcl.TimeProvider 依赖闭包，自动宿主正常继承这些运行资产；它们与 Foundation 的历史 10.x 传递资产分开处理。程序集身份校验专门防止包解析覆盖显式参考 DLL。

固定新库快照还防止 BDN 自动重编项目时改变被测编译身份。入口将 `OPCUA_CANDIDATE_ASSEMBLY` / `OPCUA_CANDIDATE_SHA256` 传给子进程，工程在 `UaBenchmarkRuntimeDll` 存在时选择 DLL 引用；常规构建仍用 ProjectReference。

## 当前工作负载

| 类 | 规模 | 内容与所有权 |
| --- | --- | --- |
| `NumericArrayBenchmarks` | 1 / 1024 / 262144 个 Int32 | 同一极值分布、相同配额；编码返回自有缓冲视图，解码返回自有数组视图 |
| `DataValueBenchmarks` | 1 / 100 / 1000 个 DataValue | UInt64 极值、Good/Uncertain、源/服务时标及两组皮秒；解码不增加人为 ToArray 或对象转换 |
| `BuiltInBinaryBenchmarks` | 240种合法类型与形状 | 全部内置值类别；标量、null/空数组、1/4/1024/16384项数组及二维矩阵分别计量，嵌套Variant限合法数组 |
| `BuiltInTextBenchmarks` | 960种映射与输入 | Compact/Verbose/RawData JSON 和 XML；使用各自合法输入，完整解码值及正文独占所有权一致 |
| `DiagnosticInfoBenchmarks` | 缺失 / 空 / 七字段 / 四层嵌套 | 不将DiagnosticInfo塞入非法Variant正文；双方完整字段、嵌套链和解码所有权相同 |
| `NodeIdFormattingBenchmarks` | Numeric / String / Guid / Opaque 的零与最大命名空间，另含1 KiB Opaque | 两侧从相同规范文本构造节点，格式化返回完整自有字符串，重新解析后保持身份 |
| `UnicodeDecodingBenchmarks` | 每次256个ASCII、中文、emoji或长名称 | 区分重复、交替、混合空值和不重复输入，逐字段检查完整内容与解码所有权 |
| `NodeIdentityDecodingBenchmarks` | 12种分布，每次1或256个Numeric / String / Guid / Opaque节点 | 双方从同一Variant标量流交付节点对象，核对完整线字节、节点值及源缓冲清空后的所有权 |
| `LocalizedTextDecodingBenchmarks` | 9 种分布，每次 1 或 256 个文本 | 双方从 Variant 对象入口取得本地化文本，逐项消费语言和正文 |
| `EventFieldDecodingBenchmarks` | 3 种消息分布，每次 1 或 256 条事件 | 类型节点、来源节点和消息文本均从对象入口取得。两侧读取各自独占的事件标识，消费相同的时标和严重度 |
| `SegmentedScalarDecodingBenchmarks` | 10种标量，每次256个字段，1 / 7 / 64字节分段 | 双方独立编码并逐字段比较；完整消费相同序列，官方流包装成本保留 |
| `StringLifetimeDecodingBenchmarks` | ASCII / Unicode，每次1 / 256个字段，5种生命周期及连续 / 分段输入 | 双方独立推进同一报文序列，轮转唯一值跨越4096个身份，分别记录固定输入与持续变化输入 |
| `OpaqueNodeIdDecodingBenchmarks` | 1 KiB / 64 KiB / 256 KiB不透明标识 | 连续、长度前缀跨段、正文跨段、尾字节跨段；官方连续输入使用数组入口，跨段使用同一输入的可定位流，流包装、读取器和独占结果均计入操作 |
| `UnionValueBenchmarks` | 2 / 128 / 10000 个声明字段 | 空/已选实例、分支替换、首末切换、Binary 编解码、深复制和内容比较；双方共享各自不可变模型，正文与选中分支逐项核对 |
| `SecurityKeyDerivationBenchmarks` | 双方 nonce 各 32 B，Basic 每方向 80 B / Aes128 每方向 64 B | 官方直接调用冻结通道使用的 `Utils.PSHA256`；新库调用真实内部原语；双方均分配两份最终独占数组并完整核对内容及所有权；PSS 与 Basic 的派生算法/材料长度相同 |

一次编码或解码操作处理一个完整输入：标量、数组、矩阵或诊断链。数组内部的逐字段循环属于真实编码工作，不是为了摊薄计时而重复同一个基准操作。上下文和输入准备在计量外，编码器、解码器、最终存储及其内部临时分配均保留在计量内。

JSON 编码的官方对照使用公开 `PooledBufferWriter`，两侧均在编码结束前取得完整独占 `byte[]`，并释放临时写入器与缓冲。最终结果可以在下一次编码后继续持有和修改；池化临时存储不改变该所有权。使用普通 `ArrayBufferWriter<byte>` 得到的结果应单独标明，不能与池化入口混为同一基线。

内置值还包含Unicode、整数极值、NaN和无穷、四种NodeId、远程ExpandedNodeId、未知Binary/XML扩展对象及完整DataValue。每个输入使用双方手工独立声明的同义模型，先核对线字节，再核对完整解码值和维度。冻结官方的公开LocalizedText模型会将空语言和空文本归一为空值，该边界采用独立黄金字节校验，不能把归一化后的不同正文当作配对性能。可单独选择：

```powershell
python eng/run_benchmarks.py --suite builtin --job Dry
python eng/run_benchmarks.py --suite diagnostic --job Quick
python eng/run_benchmarks.py --suite text --preflight-only
python eng/run_benchmarks.py --suite text --job Dry --input Xml.ExtensionObject.Matrix16384
python eng/run_benchmarks.py --suite nodeid --job Quick
python eng/run_benchmarks.py --suite strings --job Quick
python eng/run_benchmarks.py --suite node-decode --job Quick
python eng/run_benchmarks.py --suite segmented-scalar --job Dry
python eng/run_benchmarks.py --suite string-lifetime --job Dry
python eng/run_benchmarks.py --suite opaque-decode --job Quick
```

Binary 节点标量可用 `reader.ReadVariant().GetNodeId()` 取得完整节点值。持续轮转的随机 GUID 在类型化读取时只需保存完整标识，节点可在输入缓冲释放后继续使用。`node-decode` 中的 `FoundationDecode` 保留通用 `Value` 消费，测量包含取得节点对象的装箱成本。

`--preflight-only` 仅验证文本正确性，不运行 BDN，也不产生性能数据。`--input` 精确选择完整输入身份，不做前缀匹配。RawData 的非空 DataValue 不携带内部值类型，完整解码需要外部模型元数据；对应八种输入只比较编码，解码配对明确排除。NullArray 与 EmptyArray 仍同时比较编码和解码。Binary 的缺失字段、非零命名空间、空 QualifiedName 和文本不可表示字符等边界保留各自正确性检查，不能用文本可表示的输入替代它们。

安全类一次操作为两个方向的完整派生，不额外经过官方 provider 分派，不向官方输出添加复制。它对应通道初建/续期的一项原语成本，没有测量 OPN、受保护消息、证书或整个续期。可以只运行：

```powershell
python eng/run_benchmarks.py --suite security --job Dry
python eng/run_benchmarks.py --suite security --job Medium
```

`MemoryDiagnoser` 报告的是每操作累计托管分配及每千操作 GC 次数。它不衡量稳态托管堆、进程私有内存、RSS/Working Set 或峰值；这些必须用功能对等的独立宿主另外测量。

## 定位分配热点

总分配和 GC 次数用于筛选负载，具体优化点由分配类型与调用栈确定。Windows 下可以使用 `eng/AllocationProbe` 对已冻结的 JIT 传输基准运行包采样。该工具只属于诊断工程，运行时驱动不引用它。

先构建分析器，再将已成功完成的传输对比 `manifest.json` 和本次分析器 DLL 的绝对路径传入。`eng/run_dotnet.py` 会输出任务目录下的 DLL 路径：

```powershell
python eng/run_dotnet.py build eng/AllocationProbe/AllocationProbe.csproj -c Release
python eng/profile_transport_allocations.py --manifest <对比目录>/manifest.json --probe <输出目录>/AllocationProbe.dll --workload HistoryEvents --batch 1000 --role client --owner candidate --owner official
```

`--workload` 使用下方传输负载名称，`--batch` 为 1/100/1000；固定规模负载使用 1。`--role server` 固定官方客户端并对比服务器，`--role client` 固定官方服务器并对比客户端；`--owner` 可重复指定原始运行包中的版本名。默认每组执行 1000 次完整逻辑操作。不要与本任务的构建或其他测量并行运行。

工具在真实业务预热和起点 GC 后附加到选定进程，以完整业务操作划定窗口，并在报告 GC 之前停止。输出包含原始 `.nettrace`、类型及完整托管调用栈、采样对象大小范围、GC 原因、丢事件和缺栈计数，以及负载和程序集摘要。GC 堆历史还保留逐代存活量、碎片、预算、晋升和判代原因，全局事件保留回收策略与内存压力。输出目录位于任务根下的 `allocation-traces`。已有跟踪可离线分析，并可在最后一个参数限定原采集 PID：

```powershell
dotnet exec <输出目录>/AllocationProbe.dll analyze <跟踪文件>.nettrace <分析结果>.json <原采集PID>
```

实际回收代次采用 `Collections.Generation`；`HeapStatistics.HighestPromotedGeneration` 只是从晋升量推算的最高代，不能替代回收代次。未识别的事件版本不解码判代原因，缺少的可选字段保留为空。存活堆、提交堆与分配采样权重分别使用，不能相互代替。

将一次成功采集的类型排名、对象大小和完整调用栈整理为报告：

```powershell
python eng/report_transport_allocations.py --manifest <采集目录>/manifest.json --output <任务目录>/allocation-report --top 15
```

输出 `.md` 展示前 15 个类型与分配栈，`.json` 保留全部类型和完整栈。命令只读取采集文件，核对进程身份、原始跟踪摘要、样本总数、丢事件及缺栈；失败采集不能生成成功报告，输出文件必须使用新名称。

遇到缺栈时先核对原始事件是否携带栈；不要反复采样直到碰巧零缺栈。需要连续检查其他独立窗口时，可在采集命令加 `--retain-incomplete`，在报告命令加 `--include-incomplete`。缺栈或丢事件的窗口仍标记为 `incomplete`；未归因样本保留在类型和总权重中，缺栈事件另外列出时间、线程、对象大小和权重。可沿已有完整栈排查相应路径，但不能据此声称整个窗口已完整归因。

`EstimatedBytes` 是 `GCAllocationTick` 的采样权重，不是该类型的精确字节数。固定分配顺序会使占比偏斜；`SampledObjectBytes` 也仅累加被采到的对象。结合对象大小、调用频率和完整栈核实原因，修改后用同一负载复采，再关闭分析器运行正式对比。零采样或 reader 报告零丢失，均不能证明绝对零分配或捕获了所有分配。CPU 采样栈和存活堆快照不能替代分配调用栈。

用户名验证采用同一官方编码密文、接收证书和 nonce，双方均执行精确用户名/密码比较及短期明文清零。32 B 走传统 RSA 格式，1024 B 走 RSAEncryptedSecret；三种策略分别采样。完整负载见 [UserNameValidationBenchmarks.cs](UserNameValidationBenchmarks.cs)。它衡量密码处理器的完整验证成本，尚不包含应用签名、TCP 或完整会话激活。可单独执行 `python eng/run_benchmarks.py --suite identity --job Medium`；运行器对 Dry 和正式采样都核对完整参数及双实现身份集合。

用户证书验证采用相同证明、服务器证书和 nonce，分别使用 2048/4096 位 RSA 密钥与三个 RSA/SHA256 策略，检查准确证书身份、签名、用途、信任及有效期，并执行双方生产证书验证路径。负载见 [UserCertificateValidationBenchmarks.cs](UserCertificateValidationBenchmarks.cs)，可用 `python eng/run_benchmarks.py --suite certificate --job Dry` 检查执行与数据等价；它不包含完整会话或网络往返。

独占数组本身有必要的存储下界。例如 262144 项 Int32 正文已经需要 1048576 B，不能在保留独占结果的同时把累计分配降到这个数以下。报告保留完整 bytes/op，同时解释必要载荷与额外成本。复用缓冲的比较须双方采用相同生命周期并单独列出，不能用借用输出替换这里的独占输出。

## 报告与判定

任务临时目录下每次创建独立的 `benchmarks/<suite>-<job>-<时间>-<随机值>/`，包括：

- `manifest.json`：参考提交、命令、退出码、输入及程序集 SHA256。
- `reference-build.log`、`benchmark-build.log`：两侧构建记录。
- `benchmark.log`：完整 BDN 校准、预热、测量和诊断输出。
- `bdn/`：带时间目录的 Markdown、CSV、JSON 原始报告。

每个场景独立报告 Mean、Error、StdDev、Median、Ratio、分配与 GC。`Ratio` 与“双方均值之比”不是完全相同的统计量；高离散度或跨轮排名变化时保留不确定结论，不能挑选最有利的一轮。

内存目标为新库对应指标严格低于官方的 50%。分配、回收后存活堆、Private Bytes、Working Set 和峰值分别判定；双方均零分配时记录为零分配等价，比例未定义，不标记为低于 50%。必须保留未达项，不能用另一项指标或中位数掩盖某轮退化。

使用 `eng/report_benchmarks.py <测量目录> --output <报告.md>` 生成汇总；报告及同路径 JSON 应保存到本地已忽略的测量目录。每次测量使用新目录，并保留双方参数、实际程序集身份和完整结果。

## 独立进程 TCP 负载

在 Windows 上通过两个独立宿主比较真实 Client/Server。两侧使用同一 .NET SDK、目标框架 net10.0、Release、Workstation GC、显式选择的安全策略和相同编码限额，标准诊断均开启，客户端先读取 EnabledFlag 核对；官方宿主直接引用冻结源码，产品宿主引用新运行时。两个宿主只共享业务输入合同和计量器，各自构造模型、请求并校验响应。默认使用 None/Anonymous。

```powershell
python eng/run_transport_benchmarks.py --workload Read --batch 1 --operations 1000 --repetitions 1
python eng/run_transport_benchmarks.py --workload Read --batch 1000 --operations 1000 --repetitions 5 --security-policy all --security-mode all --runtime Jit
python eng/run_transport_benchmarks.py --workload SessionLifecycle --operations 1000 --repetitions 1 --security-policy Aes256_Sha256_RsaPss --security-mode SignAndEncrypt --runtime Jit
python eng/run_transport_benchmarks.py --workload concurrent-read --batch all --operations 1000 --repetitions 1 --runtime Jit
python eng/run_transport_benchmarks.py --workload history --batch all --operations 1000 --repetitions 1 --runtime Jit
python eng/run_transport_benchmarks.py --workload history-edges --batch all --operations 1000 --repetitions 1 --runtime Jit
python eng/run_transport_benchmarks.py --workload history-updates --batch all --operations 1000 --repetitions 1 --runtime Jit
python eng/run_transport_benchmarks.py --workload history-events --batch all --operations 1000 --repetitions 1 --runtime Jit
python eng/run_transport_benchmarks.py --workload events --batch all --operations 1000 --repetitions 1 --runtime Jit
python eng/run_transport_benchmarks.py --workload service-errors --batch all --operations 1000 --repetitions 1 --runtime Jit
python eng/run_transport_benchmarks.py --workload aggregates --operations 1000 --repetitions 5 --runtime Jit
python eng/run_transport_benchmarks.py --workload all --operations 1000 --repetitions 5 --runtime Jit
python eng/run_transport_benchmarks.py --workload all --operations 1000 --repetitions 5 --runtime Aot
```

`Aot` 会分别发布并运行双方原生宿主，需要 Windows x64 原生编译工具链。任一侧发布、执行或运行模式核对失败时，运行器返回非零，不生成成功配对。JIT和AOT分别形成独立测量，不能互相推导。

`--security-policy` 可选 `None`、`Basic256Sha256`、`Aes128_Sha256_RsaOaep`、`Aes256_Sha256_RsaPss` 或 `all`；`--security-mode` 可选 `None`、`Sign`、`SignAndEncrypt` 或 `all`。None 只与 None 配对，保护策略必须显式选择保护模式；两个 `all` 展开六种 RSA 组合，每个业务单元的方向数量相应乘六。用户身份固定为 Anonymous，应用证书固定为 2048 位 RSA；证书和显式对端信任在准备阶段建立，各轮使用独占副本。发现、会话和结果都保留所选策略与模式，SessionLifecycle 同时验证应用签名。`--workload all` 只展开业务负载，安全维度由这两个参数选择。

安全负载的分配诊断复用对应测量目录，在 `eng/profile_transport_allocations.py` 命令中传入相同的 `--security-policy`、`--security-mode`。采集器核对原测量证书及双方进程报告的安全身份；不同策略、模式或用户身份的结果分别配对，不能混入 None 的对照。

默认遇到失败立即结束。需要定位整批失败分布时增加 `--continue-on-failure`：每个失败方向保留原始结果，完成进程清理后继续其余方向；最终仍以非零退出，禁止生成成功性能报告。资源清理失败或总时限耗尽时始终停止，避免遗留进程影响后续测量。

最终对照使用五轮重复；单轮和三轮可用于开发反馈。当前运行器每轮包含206个业务单元和四种 Client/Server 组合，五轮共4120个方向。报告保留全部重复轮次，不使用最佳一轮代替完整结果。`--batch 1` 可先检查所有负载的单项流程，不能替代100/1000项批量测量。

`history` 包含三十七种历史流程各自的 1/100/1000 点规模及 37 个聚合，共 148 个业务单元、每轮 592 个方向；`history-edges` 选择其中十一种边界流程，`history-updates` 选择六种更新生命周期及六种逐项消费变体，`history-events` 选择十种事件历史流程，`aggregates` 单独选择全部 37 个函数。`concurrent-read` 选择 4/16 路并发各自的 1/100/1000 项批量，共六个业务单元、每轮24个方向。`events` 选择唯一、重复、交替消息发布、过滤和重传各自的 1/100/1000 条批量，共十五个业务单元、每轮60个方向。`service-errors` 选择混合读取和混合写入各自的 1/100/1000 组输入，共六个业务单元、每轮24个方向。读取负载的归档在准备阶段建立，这些准备写入不属于更新性能测量。206 个可执行单元不等同于 389 个场景族的全部维度，`all` 只选择本运行器下表列出的当前负载。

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
| `Call` | 使用变化的Int32参数调用求和方法，核对准确Int64输出 |
| `FindServers` / `GetEndpoints` | 真实发现请求，核对应用身份、描述、端点和匿名策略 |
| `SessionLifecycle` | 已有通道上创建、激活另一Session、实际读取、关闭，然后确认原Session仍可读取；每操作五次服务调用，连接仍在准备阶段建立 |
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

两个服务器均安装1000个可写变量和带参数元数据的方法。客户端先通过NamespaceArray按URI发现实际索引，再执行64次完整业务预热。每个业务单元及重复轮次运行四种Client/Server组合：新/新、官方/官方、新/官方、官方/新；相邻轮次反转方向顺序。请求构造及完整结果消费保留在计量内，任一请求失败均保留日志和原始结果，并停止成功性能配对。

预热和正式采样使用连续的业务编号，事件身份由编号和批内位置共同确定，同一会话不重复使用预热事件的身份。实时事件的预期消息在准备阶段生成，计量内仍逐字段校验返回内容；服务器每次生成并发布完整事件。

结果位于本地临时目录的 `transport-benchmarks/<模式>-<时间>-<随机值>/`。每次运行冻结完整宿主包，保存来源摘要、命令、退出码、原始Stopwatch延迟及两个完整进程的累计分配、CPU、分代GC、托管堆、Private Bytes与Working Set。自然快照、主动回收后快照及完整关闭后快照分别保存；主动GC和完整结果序列化不进入请求计时。25毫秒外部采样记录请求控制窗口的内存，可能漏过更短的尖峰；进程自启动历史峰值与该窗口采样峰值分开报告。

回收后的存活堆使用 `GCMemoryInfo.HeapSizeBytes - FragmentedBytes`，同时保留原始堆大小、碎片和GC序号。`GC.GetTotalMemory(false)` 只作为独立估计保存；运行时返回负估计时，不用于内存比值，也不归零掩盖原值。`TotalCommittedBytes` 是最近GC记录的提交堆，不能当作当前瞬时提交量。缺少有效回收快照的旧结果不能生成存活堆对比，需要使用当前计量器重新采样。

```powershell
python eng/report_transport_benchmarks.py <测量目录> --output <新的报告.md>
```

历史更新生命周期的每个样本包含建档、目标更新、读回验证及清理，所有请求和断言均计入，不作为单条更新RPC的耗时或分配。双方以相同数据规模运行，更新容量覆盖当前值及完整修改链，不依赖无限归档或日志淘汰。

报告分别比较固定官方 Server 时的 Client、固定官方 Client 时的 Server，以及双方整栈；保留全部方向和重复轮次。每客户端使用一个连接和基础 Session，`SessionLifecycle` 在同一通道中创建并关闭另一个 Session。并发读取的每逻辑操作包含4/16次完整读取及汇合，B/op与延迟不能当作单次RPC；其余负载串行请求。实时事件的B/op包含触发方法、事件构造、完整发布消费及必要重传，不能当作单独Publish请求的成本。未选择的安全策略及身份、其它传输、多连接并发、事件历史更新、故障恢复以及更大规模和冷启动需分别测量，不能由表中的读取、更新、基本订阅与节点生命周期推导。

报告中的内存判定表分别标记未达目标、重复不足或满足。所有重复都低于对照50%且至少五轮有效时，该项才标记满足；对照分配为零时比例未定义，不能判作低于50%。这些标记只适用于表中具体的负载、批量、角色和运行模式。
