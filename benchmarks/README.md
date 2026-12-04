# UA-.NETStandard 性能对比

该工程仅用于隔离比较，不被生产库引用。主基线是本地参考仓库提交 `d6fa31bd32b222888396264408e3563f395b2603`，不是 Foundation 传递的官方 2.0.2 包。当前使用 net10.0、Release 和相同进程环境；JIT 结果不能推导 NativeAOT 结果。

## 可复现执行

在项目根目录运行：

```powershell
python eng/run_benchmarks.py --suite all --job Dry
python eng/run_benchmarks.py --suite all --job Quick
python eng/run_benchmarks.py --suite all --job Medium
```

`numeric` 选择数值数组，`datavalue` 选择批量数据值，`builtin` 选择完整内置值Binary形状，`diagnostic` 选择诊断信息，`security` 选择双方密钥派生，`identity` 选择用户名密码验证，`certificate` 选择用户证书证明验证，`all` 选择全部七类。

Dry默认只检查执行与数据等价。Quick固定一个进程启动、三轮预热、五轮100毫秒测量，保留全部参数，用于开发反馈；Short使用BDN短作业，Medium用于较长采样。全套548个基准用例的Medium作业通常需要数小时；执行前按用例数、所选作业和机器负载安排预算，少量样本不能推导稳定的尾延迟或显著性结论。

| 选择 | 独立输入 | 基准用例数 |
| --- | ---: | ---: |
| `numeric` | 3种数组规模 | 12 |
| `datavalue` | 3种批量规模 | 12 |
| `builtin` | 120种类型与形状 | 480 |
| `diagnostic` | 4种诊断形状 | 16 |
| `security` | 2种材料长度 | 4 |
| `identity` | 3种策略 × 2种密码长度 | 12 |
| `certificate` | 3种策略 × 2种密钥长度 | 12 |

编码类每个输入分别计量双实现的编码与解码；安全类分别计量双实现的验证或派生。微基准结果只反映对应输入与操作，不能推导完整 Client/Server 的端到端延迟、吞吐或进程内存。

执行过程：

1. 检查参考 HEAD 和干净状态，核对冻结标准输入摘要。
2. 使用 `reference/Reference.props`、`Reference.targets` 构建官方 Core 及其 Types 依赖；不修改参考源码，所有输出隔离。
3. 构建基准，核对官方 Core/Types/Core.Types/Certificates DLL 与源码产物的 SHA256；将完整运行输出固定到当前运行的 `runtime/`，BDN 子构建通过显式 DLL 引用加载被测库及同一份 Foundation、TUtility。
4. 每个 Setup 再核对双方**实际加载**的程序集版本及 SHA256，平台依赖按实际加载的 `runtimes/` 路径比较；身份场景另外核对用户令牌和证书所属程序集，不符则失败退出。子构建正常编译基准宿主，完成依赖复制后恢复固定的基础库，避免同版本传递包替换被测产物；不要全局设置 `BuildProjectReferences=false`。
5. 在计量外逐字节比较编码结果，并检查双方解码后的每个业务字段。内置值与诊断另执行全部124种输入的独立预检，包括矩阵维度和破坏来源缓冲后的所有权检查。
6. 执行选定 BDN 作业，保留日志、JSON/CSV/Markdown 原始结果、输入及二进制摘要；结束时重新枚举并核对完整运行快照、运行时源码、生成器、负载、工程配置和脚本输入，运行中变动则拒绝该次测量。

基准工程对官方 Types/Core 历史传递包排除 compile/runtime 资产，生产库的依赖不因此改变。Core 的日志初始化依赖显式声明与冻结源码一致的 Logging/Telemetry 及其 Diagnostics、Channels、Http、RateLimiting、Bcl.TimeProvider 依赖闭包，自动宿主正常继承这些运行资产；它们与 Foundation 的历史 10.x 传递资产分开处理。程序集身份校验专门防止包解析覆盖显式参考 DLL。

固定新库快照还防止 BDN 自动重编项目时改变被测编译身份。入口将 `OPCUA_CANDIDATE_ASSEMBLY` / `OPCUA_CANDIDATE_SHA256` 传给子进程，工程在 `UaBenchmarkRuntimeDll` 存在时选择 DLL 引用；常规构建仍用 ProjectReference。

## 当前工作负载

| 类 | 规模 | 内容与所有权 |
| --- | --- | --- |
| `NumericArrayBenchmarks` | 1 / 1024 / 262144 个 Int32 | 同一极值分布、相同配额；编码返回自有缓冲视图，解码返回自有数组视图 |
| `DataValueBenchmarks` | 1 / 100 / 1000 个 DataValue | UInt64 极值、Good/Uncertain、源/服务时标及两组皮秒；解码不增加人为 ToArray 或对象转换 |
| `BuiltInBinaryBenchmarks` | 120种合法类型与形状 | 全部内置值类别；标量、null数组、空数组、四值数组和二维矩阵分别计量，嵌套Variant限合法数组 |
| `DiagnosticInfoBenchmarks` | 缺失 / 空 / 七字段 / 四层嵌套 | 不将DiagnosticInfo塞入非法Variant正文；双方完整字段、嵌套链和解码所有权相同 |
| `SecurityKeyDerivationBenchmarks` | 双方 nonce 各 32 B，Basic 每方向 80 B / Aes128 每方向 64 B | 官方直接调用冻结通道使用的 `Utils.PSHA256`；新库调用真实内部原语；双方均分配两份最终独占数组并完整核对内容及所有权；PSS 与 Basic 的派生算法/材料长度相同 |

一次编码或解码操作处理一个完整输入：标量、数组、矩阵或诊断链。数组内部的逐字段循环属于真实编码工作，不是为了摊薄计时而重复同一个基准操作。上下文和输入准备在计量外，编码器、解码器、最终存储及其内部临时分配均保留在计量内。

内置值还包含Unicode、整数极值、NaN和无穷、四种NodeId、远程ExpandedNodeId、未知Binary/XML扩展对象及完整DataValue。每个输入使用双方手工独立声明的同义模型，先核对线字节，再核对完整解码值和维度。冻结官方的公开LocalizedText模型会将空语言和空文本归一为空值，该边界采用独立黄金字节校验，不能把归一化后的不同正文当作配对性能。可单独选择：

```powershell
python eng/run_benchmarks.py --suite builtin --job Dry
python eng/run_benchmarks.py --suite diagnostic --job Quick
```

安全类一次操作为两个方向的完整派生，不额外经过官方 provider 分派，不向官方输出添加复制。它对应通道初建/续期的一项原语成本，没有测量 OPN、受保护消息、证书或整个续期。可以只运行：

```powershell
python eng/run_benchmarks.py --suite security --job Dry
python eng/run_benchmarks.py --suite security --job Medium
```

`MemoryDiagnoser` 报告的是每操作累计托管分配及每千操作 GC 次数。它不衡量稳态托管堆、进程私有内存、RSS/Working Set 或峰值；这些必须用功能对等的独立宿主另外测量。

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

使用 `eng/report_benchmarks.py <测量目录> --output <报告.md>` 生成汇总；报告及同路径 JSON 应保存到本地已忽略的测量目录。每次测量使用新目录，并保留双方参数、实际程序集身份和完整结果。

## 独立进程 TCP 负载

在 Windows 上通过两个独立宿主比较真实 Client/Server。两侧使用同一 net10.0 SDK、Release、Workstation GC、None/Anonymous 和相同编码限额；官方宿主直接引用冻结源码，产品宿主引用新运行时。两个宿主只共享业务输入合同和计量器，各自构造模型、请求并校验响应。

```powershell
python eng/run_transport_benchmarks.py --workload Read --batch 1 --operations 1000 --repetitions 1
python eng/run_transport_benchmarks.py --workload all --operations 1000 --repetitions 5 --runtime Jit
python eng/run_transport_benchmarks.py --workload all --operations 1000 --repetitions 5 --runtime Aot
```

`Aot` 会分别发布并运行双方原生宿主，需要 Windows x64 原生编译工具链。任一侧发布、执行或运行模式核对失败时，运行器返回非零，不生成成功配对。JIT和AOT分别形成独立测量，不能互相推导。

最终对照使用五轮重复；单轮和三轮可用于开发反馈。完整负载每轮包含八个业务单元和四种Client/Server组合，五轮共160个方向。报告保留全部重复轮次，不使用最佳一轮代替完整结果。

| 负载 | 每逻辑操作的完整工作 |
| --- | --- |
| `Read` | 一次读取1/100/1000个Double，核对每项状态、类型、顺序、值与约定时标 |
| `WriteRead` | 先真实写入不同位置的确定值，再真实读回全部变量；每逻辑操作包含两个服务 |
| `Browse` | 完整返回并核对1000个唯一引用的身份、方向、名称、节点类和类型定义 |
| `Call` | 使用变化的Int32参数调用求和方法，核对准确Int64输出 |

两个服务器均安装1000个可写变量和带参数元数据的方法。客户端先通过NamespaceArray按URI发现实际索引，再执行64次完整业务预热。每个业务单元及重复轮次运行四种Client/Server组合：新/新、官方/官方、新/官方、官方/新；相邻轮次反转方向顺序。请求构造及完整结果消费保留在计量内，任一请求失败均保留日志和原始结果，并停止成功性能配对。

结果位于本地临时目录的 `transport-benchmarks/<模式>-<时间>-<随机值>/`。每次运行冻结完整宿主包，保存来源摘要、命令、退出码、原始Stopwatch延迟及两个完整进程的累计分配、CPU、分代GC、托管堆、Private Bytes与Working Set。自然快照、主动回收后快照及完整关闭后快照分别保存；主动GC和完整结果序列化不进入请求计时。25毫秒外部采样记录请求控制窗口的内存，可能漏过更短的尖峰；进程自启动历史峰值与该窗口采样峰值分开报告。

回收后的存活堆使用 `GCMemoryInfo.HeapSizeBytes - FragmentedBytes`，同时保留原始堆大小、碎片和GC序号。`GC.GetTotalMemory(false)` 只作为独立估计保存；运行时返回负估计时，不用于内存比值，也不归零掩盖原值。`TotalCommittedBytes` 是最近GC记录的提交堆，不能当作当前瞬时提交量。缺少有效回收快照的旧结果不能生成存活堆对比，需要使用当前计量器重新采样。

```powershell
python eng/report_transport_benchmarks.py <测量目录> --output <新的报告.md>
```

报告分别比较固定官方Server时的Client、固定官方Client时的Server，以及双方整栈；保留全部方向和重复轮次。此负载采用串行请求、每客户端一个连接和一个Session；安全、其它传输、并发、订阅、历史和生命周期需要分别测量，不能由该负载推导。
