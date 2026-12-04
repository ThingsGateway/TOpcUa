# 独立 Generic Host 例子

这个例子在真正 Generic Host 中启动两组具名 Server/Client，使用源生成 JSON 序列化和配置解析，真实读取各自产品信息与标准运行状态，再检查全部 Session 和运行状态已退场。项目关闭默认 JSON 反射，进程启动时也检查该开关。

从仓库 `TGateway.OpcUa` 目录执行，选择本机未占用的两个端点：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.Hosted/TGateway.OpcUa.Hosted.csproj -c Release -f net10.0 -- opc.tcp://127.0.0.1:48548/hosted-first opc.tcp://127.0.0.1:48549/hosted-second
```

目标框架为 `net10.0`。此命令使用任务隔离输出和进程级环境，不需要网关。退出码 0 且输出 PASS 表示真实协议校验及停止完成；端口冲突、读取不符和资源退场错误均返回失败。例子有 25 秒整体预算，finally 异步释放 Host。

`Program.cs` 演示完整代码：配置声明、`UaHostingJsonContext` 序列化、`UaHostingConfiguration.Parse`、`AddOpcUa`、`GetOpcUaClient`/`GetOpcUaServer`、启动/停止/异步释放。外部配置文件可先读取 UTF-8 字节再调用相同 Parse 入口，格式和所有权合同见 [独立配置与Hosting](../../docs/hosting.md)。

Client 与 Server 的同名仅代表各自角色内的名字，两个角色拥有独立资源。使用显式工厂可装配证书、身份、业务节点和实际存储；不要把凭据或私钥放进本例 JSON。NativeAOT 由最终统一发布验收运行，当前 JIT 成功不代表 AOT 已完成。
