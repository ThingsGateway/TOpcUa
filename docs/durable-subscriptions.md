# 持久订阅与进程重启

独立 Server 支持标准 `SetSubscriptionDurable`，Client 使用 `UaSubscriptionClient.SetSubscriptionDurableAsync`。签名由 [ServerMethods.xml](../schema/ServerMethods.xml) 增量源生成，标准身份由 [StandardIdentifiers.xml](../schema/StandardIdentifiers.xml) 生成；线上消息、监控定义及检查点中的标准正文复用生成的 Binary codec。实现不引用官方 SDK，不使用反射构造、动态代码或运行时 JSON 序列化。

标准输入依次为 `UInt32 SubscriptionId`、`UInt32 LifetimeInHours`，输出为非零 `UInt32 RevisedLifetimeInHours`。先创建订阅，在添加任何监控项之前调用此方法。请求零或超过配置上限时修订为该上限，默认 24 小时；实际生命周期至少包含三个保活周期，周期数以 UInt32 饱和运算计算。未知订阅、其它 Session、已有监控项、无稳定认证身份及无存储分别返回准确错误，不改变原订阅。

## 宿主配置

```csharp
await using var store = new UaFileDurableSubscriptionStore(checkpointPath);
await using var server = new UaServer(applicationUri)
{
    Security = serverSecurity,
    DurableSubscriptions = new UaDurableSubscriptionOptions
    {
        Store = store,
        MaximumLifetimeInHours = 24,
        CheckpointInterval = 1000,
        MaximumSnapshotBytes = 64 * 1024 * 1024
    }
};
InstallModel(server.AddressSpace);
await server.StartAsync(endpoint, cancellationToken);
```

安装相同模型后，`StartAsync` 在监听前恢复；损坏、模型不匹配、配置容量不足、取消或读取错误会使启动失败。只有不存在的文件作为空存储，权限错误不等同于空档案。宿主必须先停止服务器，再释放存储；Server 借用 provider，不接管其生命周期。

`UaMemoryDurableSubscriptionStore` 适用于同一进程中的实例重建。跨进程使用 `UaFileDurableSubscriptionStore` 或自行实现 `IUaDurableSubscriptionStore`。文件 provider 使用同目录独占租约、完整长度及 SHA256 校验、临时文件刷盘后原子替换；保存失败保留前次检查点。自定义 provider 必须遵守独占读取正文、原子替换及失败保持旧值的合同。

```csharp
var methods = new UaSubscriptionClient(client);
var revisedHours = await methods.SetSubscriptionDurableAsync(subscriptionId, 1, cancellationToken);
await server.SaveSubscriptionCheckpointAsync(cancellationToken);
```

持久模式启用后由一个非重入 TimerX 周期保存；未配置持久化时不创建该任务。显式保存等待实际存储提交。正常异步停止撤销准入及采样，等待在途保存，再保存最终状态，失败继续清理连接和监听并向宿主报告。`DurableSubscriptionStatus` 区分最近成功时刻、累计失败数和当前错误；后台保存失败不冒充成功。

检查点保存不是逐请求日志。异常进程终止后仅保证恢复最后一次成功提交的内容；提交后尚未保存的采样、确认、删除或配置可能丢失或重复。默认保存周期为 1 秒，可按业务选择显式提交。运行时不为每次普通采样执行磁盘 I/O。

### 重传额度

在 `UaServer.SubscriptionOptions` 中，`MaximumRetransmissionBytesPerSubscription` 控制单个订阅的重传额度，`MaximumRetransmissionBytes` 控制服务器上全部订阅的共享额度。单位是逻辑保留字节，包含通知正文、重传索引及授权记录。两项默认均为零，表示关闭相应的字节限制。`MaximumRetransmissionMessages` 继续限制每个订阅的条数，默认为 128。

新消息需要腾出空间时，服务器按发送顺序淘汰该订阅最旧的未确认消息。即使释放该订阅全部旧消息也容纳不了新消息时，服务器保留旧消息并正常发布新消息。客户端可从 Publish 响应的 `AvailableSequenceNumbers` 查看当前可重传序号。请求已淘汰或未保留的序号时，Republish 返回 `BadMessageNotAvailable`。

进程重启后，服务器用当前的单订阅和共享额度核验检查点中的未确认消息。下调额度可能导致仍有效的检查点整体恢复失败。

## 恢复合同

保存内容包含稳定所有者键、原订阅与监控句柄、修订配置、计时余量、触发关联、数据/事件队列、溢出位置、原 EventId、聚合网格与原始输入，以及未确认消息的原序号、时间和独占正文。不保存 Session Token、密码、私钥、连接、回调或在途历史读取器。

恢复绑定同一应用 URI、NamespaceArray 及节点声明/本地引用图签名。相同 NodeId 下改变结构字段宽度、名称或秩也会拒绝；实时值和当前角色配置允许变化。当前格式不迁移不同模型布局，不承诺其它版本检查点兼容。全部候选校验完成后一次提交，失败没有半恢复目录，也不覆盖未成功读取的存储。

新进程以新 Session 调用 `TransferSubscriptions`，仅相同稳定身份可接管；匿名还要求相同应用 URI 和受保护通道。转移前重新检查当前节点权限。等待接管时不采样、不接收事件或注释更新；成功后登记路由并继续发布。离线时间计入生命周期，过期订阅不恢复。删除后重建相同 NodeId 不能取得原节点已经退休的监控/重传资格。

```csharp
var transfer = await client.TransferSubscriptionsAsync(new TransferSubscriptionsRequest
    { SubscriptionIds = new[] { subscriptionId }, SendInitialValues = false }, cancellationToken);
var replay = await client.RepublishAsync(new RepublishRequest
    { SubscriptionId = subscriptionId, RetransmitSequenceNumber = sequenceNumber }, cancellationToken);
```

恢复的未确认消息保持原字节，后继 Publish 可正常确认和取得新值。实时聚合的离线采样缺口或中断初始历史读取以 `BadDataLost` 报告受影响区间；后继拥有完整输入的普通数据聚合恢复正常品质。独立 AnnotationCount 缺少权威注释输入时持续报告 `BadDataLost`，重新创建过滤器/监控项并重新取得历史输入后恢复；不猜测离线注释增删，也不把旧计数或零值作为正常结果。

## 可执行跨进程例子

[SampleDurableSubscriptions.cs](../samples/TGateway.OpcUa.QuickStart/SampleDurableSubscriptions.cs) 的两个阶段各运行一台独立服务器和一个 `Basic256Sha256 / SignAndEncrypt` 客户端。第一进程写文件并正常退出；第二进程重新加载文件，以新 Session 接管，核对句柄、完整旧通知字节和原序号，确认旧消息，发布新值 99，删除订阅并保存空目录。客户端回执采用有界 Binary codec，不借用前一进程内存。

在项目根目录依次执行，身份目录和检查点选择新路径：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- security-pki ./sample-output/manual-durable/pki
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- durable-write opc.tcp://127.0.0.1:48496/durable ./sample-output/manual-durable/pki ./sample-output/manual-durable/subscriptions.bin
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- durable-read opc.tcp://127.0.0.1:48496/durable ./sample-output/manual-durable/pki ./sample-output/manual-durable/subscriptions.bin
```

写入阶段拒绝覆盖已有检查点或回执。读阶段使用相同证书、应用 URI 和模型，30 秒总期限内未完成则非零退出。两阶段完成后保留检查点和 `.receipt` 便于核对，`.lock` 的独占句柄随存储释放。
