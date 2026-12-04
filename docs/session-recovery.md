# 跨通道会话恢复

服务器将逻辑 Session 与 Foundation 物理连接分别管理。连接断开后，尚未到期的 Session 保留身份、认证 Token、订阅及重传正文；新通道重新发送 `ActivateSession`，不会重新执行 `CreateSession`。创建后尚未激活的 Session 只能在原创建通道激活。

## 使用

```csharp
await using var first = new UaClient();
await first.ConnectAsync(endpoint, cancellationToken);
await first.OpenSessionAsync(cancellationToken);
using var recovery = first.CaptureSessionRecovery();
await first.DisposeAsync();

await using var second = new UaClient();
await second.ConnectAsync(endpoint, cancellationToken);
await second.RecoverSessionAsync(recovery, cancellationToken);
```

安全端点需要在两个客户端配置相同的 `ApplicationUri`、`Security` 和用户身份。应用叶证书、服务器叶证书、保护模式、策略及目标端点必须与原会话一致；服务器重新验证应用证明、完整用户认证及同一稳定用户身份，失败不挤走原通道。

匿名身份使用 `Sign` 时，规范禁止把原 Session 迁移到另一条通道，返回 `BadIdentityChangeNotSupported`。此组合需要在新通道创建新的 Session；原通道上的重新激活仍然合法。匿名 `SignAndEncrypt` 及具备相同有效用户身份的安全会话可按上述流程恢复。

已有客户端还可以显式执行：

```csharp
await using var next = await second.ReconnectAsync(cancellationToken);
```

`ReconnectAsync` 返回新 `UaClient`，沿用原实例的配置。调用方分别拥有旧、新客户端，应释放旧实例，并将后续业务及通知消费绑定到新实例。恢复失败释放本次创建的新客户端；不会自动创建替代 Session，也不会重放读写或方法调用。取消可能与服务器完成激活竞争，调用方应重新确认状态，不把超时等同于服务器未执行。

`UaSessionRecovery` 是可释放的独占快照，不含密码和私钥，包含认证 Token、公共证书和挑战，应作为会话恢复凭据保管。成功激活会轮换挑战，需要从新客户端重新捕获快照；旧快照不能再次接管会话。断线保留本地恢复输入，显式关闭、会话失效或释放客户端会清除其拥有的输入，调用方已捕获的独立副本不受影响。

## 服务端期限与资源

`UaServer.MaximumSessions` 默认 1024，包含在线和离线但未到期的 Session。容量满时先清理到期项；普通请求仍检查精确单调期限，错误认证不刷新期限。首个 Session 才启动一个非重入维护任务，目录为空停止任务，服务器停止回收全部 Session。普通服务使用当前绑定，不增加每请求目录查找。

迁移保留订阅身份、确认/重传、浏览续点和空闲历史续点。历史续点的正文预算一起转移，旧在途历史操作继续归旧授权代次，不能向新连接发布迟到结果。成功迁移后旧通道访问原 Session 返回 `BadSecureChannelIdInvalid`。到期或显式关闭清理会话资源。服务器进程重启后需要新建 Session，再接管已保存的[持久订阅](durable-subscriptions.md)；Session Token 不持久化。

一条 UASC 通道可承载多个独立 Session。使用 `UaClient.CreateSessionTransport()` 创建会话，再通过 `CreateSessionTransport(authenticationToken)` 绑定生成的服务调用；各 Session 独立管理身份、限额、续点和订阅，关闭其中一个不影响其它会话。该低层传输借用原物理通道，应用签名、用户证明和恢复挑战由调用方管理。可运行用法见 [SampleChannelSessions.cs](../samples/TGateway.OpcUa.QuickStart/SampleChannelSessions.cs)。

## 可执行例子

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- recovery-roundtrip opc.tcp://127.0.0.1:48494/recovery
```

[SampleSessionRecovery.cs](../samples/TGateway.OpcUa.QuickStart/SampleSessionRecovery.cs) 使用真实回环 TCP：创建监控项、保存通知、实际断线、恢复原 Token、核对重传序号和精确正文，再写入 45.5、迁移一次并读回，最后显式关闭。预期包含 `PASS: disconnected recovery kept the session, subscription and exact replay; a second channel recovered Setpoint 45.5.`。
