# 性能负载启动器

`TGateway.OpcUa.PerformanceLauncher` 在同一进程运行本库负载。选择、开始、停止和切换场景始终保持同一个 PID，可使用 Visual Studio Profiler、dotMemory、PerfView 等分析器持续附加。

## 启动

打开工作区的 `TAll.slnx` 或项目内的 `TGateway.OpcUa.slnx`，将 `TGateway.OpcUa.PerformanceLauncher` 设为启动项目，选择 **Release**，按 **Ctrl+F5** 启动。

也可以在 `TGateway.OpcUa` 目录执行：

```powershell
dotnet build tools/TGateway.OpcUa.PerformanceLauncher -c Release '-bl:artifacts/performance-launcher/build-{}.binlog'
dotnet run --project tools/TGateway.OpcUa.PerformanceLauncher -c Release --no-build
```

目标框架为 `net10.0`。完整工作区默认使用本地 Foundation 源码。启动器自身只运行本库，不需要构建官方对照宿主或 BenchmarkDotNet。

## 单项运行

1. 输入场景编号。用 `/关键字` 搜索，例如 `/XmlElement.Array1024`、`/UnionValue` 或 `/TCP`；`n`、`p` 翻页，`/` 清除搜索。搜索不改变编号。
2. TCP 场景选择安全配置，回车默认为 `None`。
3. 等待 `READY`，完成输入准备、连接和预热后，附加分析器。
4. 按回车开始，看到 `RUNNING` 后持续执行。再次按回车停止并释放资源，返回菜单。

在 `READY` 输入 `0` 放弃本次，在菜单输入 `0` 退出。`Ctrl+C` 会停止负载、释放资源并退出进程。

## 批量运行

在菜单输入 `b`，依次选择：

- 范围：`all` 为完整目录；`filter` 为当前搜索结果；`1-10` 等编号范围包含两端编号。
- 每个场景的正式运行次数：输入正整数，例如 `1000`。一次指完整调用该场景的负载方法；TCP 的 `Batch=100` 表示每次处理 100 项，运行次数与此批量参数分别计算。
- 若包含 TCP，选择本批共用的安全配置。

附加分析器后按一次回车开始。每个场景先准备和预热，再精确执行指定次数，释放资源后自动进入下一项。预热不计入正式次数。整个批次始终使用同一 PID。

批量过程中按回车取消整批；异常也会停止整批并释放当前资源。不会自动跳过失败场景继续运行。

## 场景目录

目录包含 18 类微基准的 2,610 个操作与参数组合，以及 212 个 TCP 业务与批量组合。输入 `/ServiceMessage` 可选择单点或批量标准读写请求的 Binary 编解码。输入 `/GuidRandom` 可选择每批 1 个或 256 个节点的随机 GUID 解码，两种规模均轮转 4,096 个确定性输入。每个 TCP 条目可选择 `None`，或三种 RSA 策略各自的 `Sign`、`SignAndEncrypt`，共七种安全配置。缺少外部元数据的八个 RawData 解码组合与原基准保持相同的排除范围。

使用 `--list` 输出全部编号。启动器显示场景状态、PID 和完成次数，性能指标由附加的专业分析器采集。TCP 证书使用启动目录的 `profiles/` 下独立临时子目录，场景结束时清理；`--output <目录>` 可指定其位置。

原有 `eng/run_benchmarks.py`、`eng/run_transport_benchmarks.py` 和测试入口继续用于自动运行及官方对比。
