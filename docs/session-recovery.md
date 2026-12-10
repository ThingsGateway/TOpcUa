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

消息、字段及分块的实例配置见 [TCP 与 UACP 传输配额](transport-limits.md)。

### 随客户端重连恢复订阅

在已激活的 TCP 客户端上创建一个 `UaPublishStream`，通过流登记发布设置、监视地址、过滤器和客户端句柄。使用 `registration.Items` 检查每个位置的服务端编号和状态。对于迟到节点等临时拒绝，停止发布读取后可调用 `stream.RetryMissingItemsAsync(registration.SubscriptionId, token)`。这些设置和监视定义在登记期间须保持不变。

```csharp
var stream = new UaPublishStream(first.CaptureSession());
var registration = await stream.CreateSubscriptionAsync(new CreateSubscriptionRequest
{
    RequestedPublishingInterval = 250, RequestedMaxKeepAliveCount = 10,
    RequestedLifetimeCount = 100, PublishingEnabled = true
}, [new MonitoredItemCreateRequest
{
    ItemToMonitor = new() { NodeId = nodeId, AttributeId = UaAttributeIds.Value },
    MonitoringMode = MonitoringMode.Reporting,
    RequestedParameters = new() { ClientHandle = 1, SamplingInterval = 100, QueueSize = 8, DiscardOldest = true }
}], cancellationToken: token);
```

平时从 `stream.ReadAllAsync(token)` 消费通知。连接所有者发现断线、发布读取失败或需要切换通道后，先结束原读取器，再调用下面的重连入口。网关采集驱动会自动触发这一步。独立应用自行决定断线检测和重试时机，逐组核实、转移或重建由 SDK 完成。

```csharp
var recovered = await first.ReconnectSubscriptionsAsync(stream, token);
await using var current = recovered.Client;
await first.DisposeAsync();
var active = recovered.Subscriptions[registration.SubscriptionId];
await using (var reader = recovered.Stream.ReadAllAsync(token).GetAsyncEnumerator())
{
    if (await reader.MoveNextAsync())
        Console.WriteLine(reader.Current.Message.SequenceNumber);
}
await recovered.Stream.RemoveSubscriptionAsync(active.SubscriptionId, token);
await current.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, token);
```

返回目录以**旧订阅编号**为键。保留或成功转移的订阅继续原游标和待确认项。订阅失效或服务端不支持转移时，SDK 按登记的定义重建。遇到无法重传的通知或对端终止通知，发布读取报告协议状态，`UnrecoverableSubscriptionId` 标出受影响的组。重建后从新初值开始，已经丢失的历史通知需要业务另行处理。权限拒绝会原样返回。显式退订先撤销本地恢复资格，再删除远端编号。使用原始服务请求建立的订阅仍由调用方持有定义和管理游标。

如果还调用过 `WatchModelChanges`，请在读取新流之前重新登记监听。新流始终绑定到替代客户端的会话传输，即使原会话已重新激活也是如此。用 `new UaComplexTypeLoader(recovered.Stream.Transport)` 创建装载器，再把返回目录中的订阅编号、原客户端句柄和新装载器传给 `recovered.Stream.WatchModelChanges`。监听期间保留装载器，消费结束后释放。

显式启用的 None 用户名会话也可恢复。`ReconnectAsync` 保留 `AllowUnsecuredUserName`；手工创建恢复客户端时必须重新显式设置该选项，并提供相同用户名和有效密码。恢复快照不保存密码或该许可，默认客户端不能仅凭快照发送明文凭据。

`UaSessionRecovery` 是可释放的独占快照，不含密码和私钥，包含认证 Token、公共证书和挑战，应作为会话恢复凭据保管。成功激活会轮换挑战，需要从新客户端重新捕获快照；旧快照不能再次接管会话。断线保留本地恢复输入，显式关闭、会话失效或释放客户端会清除其拥有的输入，调用方已捕获的独立副本不受影响。

## 取消与服务错误

需要取消长时间等待的 Publish，同时保留通道继续替换订阅时，可显式设置：

```csharp
await using var client = new UaClient
{
    CompleteMessageOnCancellation = true
};
```

默认值为 `false`，保留消息发送中取消后退役通道的行为。启用后，编码或排队阶段仍响应调用方取消；普通服务消息开始构帧后，在原请求剩余期限及连接有效期内完成全部帧，再取消响应等待。真实发送失败、期限耗尽和连接关闭仍可终止发送。这个选项不用于 OpenSecureChannel 或显式 Cancel；`ReconnectAsync` 会保留该选项。

`UaException.IsServiceResponse` 为 `true` 表示 SDK 已完整验证对端返回的坏服务状态，包括请求句柄及正文。调用方可据此处理 `StatusCode` 并继续使用有效会话；该属性不表示操作成功。畸形正文、错句柄、传输异常和调用方转换产生的错误不会被标记为已确认的服务响应。逐项状态仍从 Read、Write 等服务的结果列表处理。

## 服务端期限与资源

TCP 客户端可按实例设置创建会话的描述和申请期限：

```csharp
await using var client = new UaClient
{
    ApplicationUri = "urn:factory:client",
    ApplicationName = "Factory client",
    ProductUri = "https://runtime.thingsgateway.cn/",
    SessionName = "Production line",
    RequestedSessionTimeout = 600000
};
await client.ConnectAsync(endpoint, cancellationToken);
await client.OpenSessionAsync(cancellationToken);
var actualTimeout = client.RevisedSessionTimeout;
```

`RequestedSessionTimeout` 和 `RevisedSessionTimeout` 的单位均为毫秒。申请值须为有限正数，服务器可按自身范围修订；成功会话返回的实际期限可从 `RevisedSessionTimeout` 读取。`ApplicationName` 默认 `TGateway.OpcUa`，`ProductUri` 默认 `urn:TGateway.OpcUa`，`SessionName` 未指定时使用 `ApplicationUri`，申请期限默认 60000。名称须非空白，产品 URI 须为绝对 URI。独立客户端配置互不影响；`ReconnectAsync` 保留这些配置，恢复原会话沿用原修订期限，之后新建会话仍发送该实例的申请值。

`UaServer.MaximumSessions` 默认 1024，包含在线和离线但未到期的 Session。容量满时先清理到期项；普通请求仍检查精确单调期限，错误认证不刷新期限。首个 Session 才启动一个非重入维护任务，目录为空停止任务，服务器停止回收全部 Session。普通服务使用当前绑定，不增加每请求目录查找。

迁移保留订阅身份、确认/重传、浏览续点和空闲历史续点。历史续点的正文预算一起转移，旧在途历史操作继续归旧授权代次，不能向新连接发布迟到结果。成功迁移后旧通道访问原 Session 返回 `BadSecureChannelIdInvalid`。到期或显式关闭清理会话资源。服务器进程重启后需要新建 Session，再接管已保存的[持久订阅](durable-subscriptions.md)；Session Token 不持久化。

一条 UASC 通道可承载多个独立 Session。使用 `UaClient.CreateSessionTransport()` 创建会话，再通过 `CreateSessionTransport(authenticationToken)` 绑定生成的服务调用；各 Session 独立管理身份、限额、续点和订阅，关闭其中一个不影响其它会话。该低层传输借用原物理通道，应用签名、用户证明和恢复挑战由调用方管理。可运行用法见 [SampleChannelSessions.cs](../samples/TGateway.OpcUa.QuickStart/SampleChannelSessions.cs)。

## 可执行例子

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- recovery-roundtrip opc.tcp://127.0.0.1:48494/recovery
```

[SampleSessionRecovery.cs](../samples/TGateway.OpcUa.QuickStart/SampleSessionRecovery.cs) 使用真实回环 TCP：创建监控项、保存通知、实际断线、恢复原 Token、核对重传序号和精确正文，再写入 45.5、迁移一次并读回，最后显式关闭。预期包含 `PASS: disconnected recovery kept the session, subscription and exact replay; a second channel recovered Setpoint 45.5.`。
