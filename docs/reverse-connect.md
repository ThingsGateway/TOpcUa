# 反向TCP连接

反向连接使用 Foundation TCP：服务器主动连接客户端监听器并发送 `ReverseHello`，客户端接纳后发送 HEL、OPN，再显式创建或恢复 Session。TCP拨号方向变化不会交换 UA Client/Server 角色，线上请求仍进入同一套源生成模型、编解码、安全通道和服务分派。

## 一次连接

```csharp
await using var listener = new UaReverseConnectListener();
await listener.StartAsync("opc.tcp://127.0.0.1:48495/reverse", cancellationToken);
await using var client = new UaClient();
var accepting = client.ConnectReverseAsync(listener, serverEndpoint,
    serverApplicationUri, cancellationToken).AsTask();
await using var reverse = await server.ConnectReverseAsync(listener.Endpoint!.AbsoluteUri,
    cancellationToken: cancellationToken);
await accepting;
await client.OpenSessionAsync(cancellationToken);
```

先启动服务器和客户端监听器，再登记客户端等待，最后由服务器发起反向连接。`ConnectReverseAsync` 不会主动连接业务端点；服务器必须已启动，RHE公布的是服务器业务端点，目标拨号地址则是客户端监听地址。成功返回服务器句柄表示首次OPN完整完成，仍需客户端显式创建或恢复Session。单次失败或取消回收本次服务器通道；调用方释放成功句柄。

监听器只接纳精确 `ServerUri`、端点匹配的已登记等待者；没有消费者的RHE立即拒绝。RHE本身不证明服务器身份，安全端点仍要求客户端显式配置 `Security`、应用证书/信任和服务器叶身份。反向目标的应用URI与安全配置冲突会在等待登记前拒绝，不自动降为None。用户名和用户证书继续按原Session策略认证。

## 持续目标

```csharp
await using var registration = server.AddReverseConnection(new UaReverseConnectOptions
{
    ListenerUrl = listenerEndpoint,
    ReconnectInterval = 15000,
    InitialRetryDelay = 1000,
    MaximumRetryDelay = 60000,
    OperationTimeout = 10000
});
var state = registration.Status;
```

每个目标由一个非重入 `TimerX` 维护，一个目标最多保留一个活动通道。在线维护不会重新连接或刷新Session；断线后在维护周期重建，失败按二倍退避至配置上限，完整OPN成功归零。`Status` 保留尝试次数、连续失败、准确协议状态、英文诊断及下次延迟；`IsConnected` 仅说明安全通道当前在线，不能当作Session已激活。

停止登记会取消并排空在途握手、关闭其拥有的通道，独立普通监听与其它目标继续工作。服务器停机先停止接纳并取消全部目标，再释放应用身份。`MaximumReverseConnections` 默认256，分别限制持续目标与尚未释放的单次句柄，包含正在握手的连接。

## 生命周期与配额

监听器 `MaximumConnections` 默认256，分别约束物理接受连接及待配对客户端数。`HandshakeTimeout` 默认10000毫秒，限制TCP接入至首次RHE；一个非重入维护任务按单调期限回收静默连接。HEL/OPN使用客户端 `OperationTimeout` 总预算。等待取消、客户端释放和监听器释放会结束对应等待并回收槽位。

RHE的两个字段按UTF-8分别小于4096字节；超长、空/相对/非TCP端点、非法UTF-8、截断和多余正文分别拒绝。错误ERR在有限预算内排空发送后关闭，不能只将错误入队即关闭。接纳后的连接仍由Foundation监听服务承载，监听器须存活至相应客户端结束；释放监听器会关闭这些连接并退休本地认证。

重新建立反向通道后，客户端可以调用[RecoverSessionAsync](session-recovery.md)恢复原Session与订阅；持续目标不自动创建Session或重放写入/方法。当前 `ReconnectAsync` 便利入口仍是普通主动拨号；反向恢复要显式再次调用 `ConnectReverseAsync`，然后恢复最新快照。

## 可执行例子

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- reverse-roundtrip opc.tcp://127.0.0.1:48494/reverse-server opc.tcp://127.0.0.1:48495/reverse-listener
```

[SampleReverseConnect.cs](../samples/TGateway.OpcUa.QuickStart/SampleReverseConnect.cs) 使用持续目标，实际写入47.5、断线、再次接受反向通道、恢复原Token并精确读回，最后分别释放目标、客户端、监听器和服务器。预期输出 `PASS: reverse TCP preserved the server/client roles, Setpoint 47.5 and the original session after reconnect.`。
