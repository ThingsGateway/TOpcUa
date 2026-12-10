# 与 UA-.NETStandard 互操作

在 TOpcUa 仓库根目录运行以下命令。需要 Python 3、.NET 10 SDK，以及位于 `../opencode/UA-.NETStandard` 的官方源码。检出参考版本清单中 `referenceCommit` 指定的提交，并保持该检出的源码干净。[参考版本清单](../../docs/baseline/protocol-data.json) · [OPC Foundation 源码](https://github.com/OPCFoundation/UA-.NETStandard)

```sh
python eng/verify_interop.py
```

默认使用 JIT、匿名会话和 `None` 安全模式。工具启动独立的客户端和服务端进程，先用官方客户端连接 TOpcUa 服务器，再用 TOpcUa 客户端连接官方服务器。只运行其中一个方向时使用 `--direction official-client` 或 `--direction independent-client`。直接使用官方示例应用的命令见[参考应用](../reference-apps/README.md)。

## 安全通道与会话

`--security` 支持 `None`、`Sign`、`SignAndEncrypt` 和 `all`。安全通道默认使用 `Basic256Sha256`，也可用 `--policy` 选择 `Aes128_Sha256_RsaOaep`、`Aes256_Sha256_RsaPss` 或 `all`。用户名与用户证书分别通过 `--identity UserName` 和 `--identity Certificate` 启用，需要显式选择安全通道。

```sh
python eng/verify_interop.py --security SignAndEncrypt --identity UserName
python eng/verify_interop.py --direction official-session-client --security SignAndEncrypt --session-subscriptions --session-recovery
```

`--session-client` 增加官方高层 Session 客户端。`--session-subscriptions` 运行 V2 和 Classic 两种自动 Publish 客户端，可与 `--session-recovery` 一起检查重连后的通知。`--subscription-transfer` 检查新会话接管订阅后的重传与后续通知。

## 服务

| 参数 | 操作 |
| --- | --- |
| `--event-services` | 订阅事件、选择字段、修改过滤器及确认事件通知 |
| `--history-services` | 在安全通道上更新历史、分页读取原始值与修改值、按时刻读取、查询事件及聚合 |
| `--node-management-services` | 创建和删除节点及引用、读写属性、注册和注销节点 |
| `--query-services` | 检查未实现查询引擎时 QueryFirst、QueryNext 的 `BadServiceUnsupported` 响应及同一会话的后续读取 |

```sh
python eng/verify_interop.py --security SignAndEncrypt --identity Certificate --event-services --history-services
python eng/verify_interop.py --node-management-services --query-services
```

在 Windows x64 上，安装 .NET NativeAOT 工具链后可选 `--client-mode aot` 或 `--client-mode all`。官方宿主使用 JIT。运行结果与各进程日志保存在 `.artifacts/verification/interop-*/`，可用 `OPCUA_TASK_ROOT` 更改输出根目录。
