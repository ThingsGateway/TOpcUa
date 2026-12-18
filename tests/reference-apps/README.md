# 使用官方参考应用

此工具启动 UA-.NETStandard 的 `ConsoleReferenceClient` 和 `ConsoleReferenceServer`，分别与 TOpcUa 服务器和客户端通信。安装 Python 3 和 .NET 10 SDK，将 [OPC Foundation 源码](https://github.com/OPCFoundation/UA-.NETStandard) 检出到 `../opencode/UA-.NETStandard`，使用[参考版本清单](../../eng/baseline/protocol-data.json) 中的 `referenceCommit` 并保持工作区干净。然后在 TOpcUa 仓库根目录运行下列命令。

```sh
python tests/reference-apps/verify.py
```

默认运行两个 JIT 方向，使用 `None` 安全模式和匿名身份。

| 参数 | 连接与操作 |
| --- | --- |
| `--direction official-client` | 官方客户端浏览 TOpcUa 服务器，发现 Setpoint、Measurement、Add 方法及其输入和输出参数 |
| `--direction independent-client` | TOpcUa 客户端按命名空间 URI 找到官方标量节点，执行读写，检查错误类型写入后的原值，重新建立会话后再次读取 |

在 Windows x64 上，安装 .NET NativeAOT 工具链后，可用 `--client-mode aot` 运行 TOpcUa 原生应用，或用 `--client-mode all` 同时运行 JIT 和原生应用。每个方向的客户端、服务端日志和结果清单保存在 `.artifacts/verification/reference-apps-*/`。可通过 `OPCUA_TASK_ROOT` 指定输出根目录。
