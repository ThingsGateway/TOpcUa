# 官方原始参考应用互操作工具

此入口直接构建并运行冻结仓库自带的 `ConsoleReferenceClient` 和 `ConsoleReferenceServer`，不经过 `OfficialHost`，官方应用源码保持不变。参考提交为 `d6fa31bd32b222888396264408e3563f395b2603`。从本项目根目录执行：

```powershell
python tests/reference-apps/verify.py --client-mode all
```

前提是 .NET SDK 10.0.100、Foundation 包源和 Windows x64 原生工具链可用，参考 checkout 干净且处于冻结提交。首次冷构建官方应用约需数分钟；脚本为官方构建保留 420 秒预算。正常构建本库和默认 solution 无需参考应用。

默认仅运行新侧 JIT；`--client-mode all` 执行两个方向 × net10 × 新侧 JIT/win-x64 NativeAOT 的四组合，官方侧均为 net10 JIT。定向排错可以使用：

```powershell
python tests/reference-apps/verify.py --framework net10.0 --client-mode jit
python tests/reference-apps/verify.py --direction independent-client --client-mode aot
```

入口包含 None / Anonymous 的基础用法；完整工具参数见[互操作工具](../interop-reference/README.md)。

| Requirement | Evidence |
| --- | --- |
| 官方原始 Client 通过自身 Session 和递归 Browse 发现新 Server 的业务树 | `inspect_official_client` 检查完成后的真实 NodeInfo：Setpoint、Measurement、Add、InputArguments、OutputArguments；要求唯一节点、正确类别和浏览名称，完整断开后退出 0 |
| 新 Client 使用官方原始参考模型，不预设 namespace 索引 | `IndependentAppProbe.Program.VerifyReferenceServerAsync` 从 NamespaceArray 找唯一参考 URI，再读取、浏览真实 Scalar_Static 节点 |
| 精度、错误及无副作用 | 同方法写入 Int32.MaxValue 和 UInt64.MaxValue；混合未知节点得到 BadNodeIdUnknown；String 写 Int32 得到 BadTypeMismatch，随后精确回读原值及双方时标 |
| 同通道会话重建 | 同方法关闭后检查本地认证为空，新会话 Token 不同，再读原值并正常关闭 |
| 实际原生执行和来源 | `Program.VerifyIdentity` 检查自身 EXE 摘要和动态代码禁用；JIT 检查实际生产 DLL 摘要；运行前后核对全部初始运行包文件 |
| 四组合完整、正确退出 | `validate_results` 比较运行前 `expectedDirections` 的完整身份和执行字段；任何缺失、重复、异常退出、强退、运行包变化或缺少业务证据均失败 |

每组复制正式构建的完整运行包，独占端口和模型状态。只在配置副本中重定位证书/GDS/日志路径及 Server 的一个 TCP 地址；PKI、GDS 数据库、官方 FileSystem 的 TEMP 和日志均归本次目录，保留原始安全策略及服务实现。新侧模型链接 [QuickStart 模型](../../samples/TGateway.OpcUa.QuickStart/SampleModel.cs)，不引用官方类型。

服务器启动先检查所属端口，再以独立 HEL/ACK 确认 UA TCP 已可用；启动预算与业务请求期限分开，不能仅因官方初始化时已监听就提前启动业务。日志只在客户端结束后用于核对实际结果。新 Server 由标准输入关闭后异步释放；官方 Server 使用自己的 `--timeout` 正常进入 StopAsync；强制清理不得通过验收。证据写入任务目录 `verification/reference-apps-<UTC>-<id>/manifest.json`，包含命令、原始日志、源码快照、实际包摘要、配置变更、业务节点、原生发布输入、启动协商和退出状态。
