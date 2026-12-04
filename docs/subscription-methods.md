# 标准订阅方法

`UaServer` 在监听前安装 `ServerType` 声明和 `Server` 实例上的 `GetMonitoredItems`、`ResendData`，后继加入的 `SetSubscriptionDurable` 见[持久订阅](durable-subscriptions.md)。声明来自 [ServerMethods.xml](../schema/ServerMethods.xml)，由独立增量生成器产生参数签名及普通委托绑定；业务代码不解析 XML、不反射调用，也不复制官方 SDK 实现。安装不推进初始 `ModelVersion`，无订阅时不创建订阅管理器或采样定时器。

来源为冻结官方模型 `d6fa31bd32b222888396264408e3563f395b2603` 的 `StandardTypes.xml` / `StandardTypes.csv`。`python -B eng/verify_server_methods.py` 独立按 ServerType 的 MethodType 反查签名，并检查三方法的类型/实例具名身份；清单见 [server-methods.json](baseline/server-methods.json)。具名常量来自 `StandardIdentifiers.xml`，标准数字不散落在业务实现中。

| 方法 | 输入 | 输出 |
| --- | --- | --- |
| GetMonitoredItems | UInt32 SubscriptionId | UInt32[] ServerHandles、UInt32[] ClientHandles |
| ResendData | UInt32 SubscriptionId | 无 |

`GetMonitoredItems` 返回同一订阅锁内取得的独立快照，相同索引对应同一监控项。包括 Reporting、Sampling、Disabled、事件及聚合项；重复 ClientHandle 原样保留，不能按它去重。成功修改或删除项后，新快照反映当前目录，已返回的快照不变化。

`ResendData` 只选择 Reporting 数据项，包含监控聚合。有待发数据时沿原队列消费，不插入重复末值、不挤掉槽位或移动溢出标记；队列为空时重发最后数据输出。聚合重发的是最后已计算结果，不是原始采样值；首次计算尚未完成时不制造默认值。请求不强制重新采样、不重设死区基线、不移动采样周期或聚合网格；多次尚未交付的请求合并为一次资格。显式派发只清理本会话过期/取消的Publish并交付已就绪通知，不运行其它订阅的采样；正常共享调度照常执行到期采样。

事件不重放，Sampling 项不因请求被触发，Disabled 项不接收重发。离开 Reporting 撤销待重发资格。暂停发布仍保留请求和正常队列，恢复后由普通 Publish 交付。通知沿原 TimestampsToReturn 裁剪，产生正常新序号，可确认、Republish，并继续受现行队列及重传预算约束。

两个方法需要真实已激活逻辑 Session，并持有同一 Session 的订阅。未知订阅返回 `BadSubscriptionIdInvalid`；其它 Session 或孤立订阅返回 `BadUserAccessDenied`。类型声明不可直接执行；通过 Server 对象调用类型方法身份时解析到实例实现。宿主无 Session 的本地 Call 返回 `BadSessionIdInvalid`。数据重发与旧重传也重新检查当前节点读取权限，不复活撤权前正文。

## 客户端和例子

`UaSubscriptionClient` 借用已经建立会话的 `IUaServiceTransport`，不接管连接或订阅生命周期。结果 `UaMonitoredItemHandles` 以 `ReadOnlyMemory<uint>` 暴露独占解码数组，按索引配对；验证方法输出数量、UInt32 数组标签、维度和对应长度，保留远端准确错误及取消。

```csharp
var methods = new UaSubscriptionClient(client);
var handles = await methods.GetMonitoredItemsAsync(subscriptionId, cancellationToken);
await methods.ResendDataAsync(subscriptionId, cancellationToken);
var notification = await client.PublishAsync(new PublishRequest(), cancellationToken);
```

真实独立例子为 [SampleSubscriptionMethods.cs](../samples/TGateway.OpcUa.QuickStart/SampleSubscriptionMethods.cs)。它建立 Server/Client、创建监控、核对完整句柄配对、初值 17、重发后的新序号与精确正文、Republish，最后独立五秒期限删除自有订阅。

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- subscription-methods-roundtrip opc.tcp://127.0.0.1:48496/subscription-methods
```
