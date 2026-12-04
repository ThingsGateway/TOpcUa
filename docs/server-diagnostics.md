# 服务器诊断

`UaServer.Diagnostics` 提供独立服务器的运行诊断。标准身份来自 `StandardIdentifiers.xml`，类型和字段声明由 `ConditionModel.xml` 源生成；字段投影、服务计数槽位与请求分派由 `ProtocolSchema.xml` 源生成。运行时不反射属性、不解析模型 XML、不引用官方 SDK。

当前已实现服务器汇总、会话诊断、安全诊断、动态会话对象、订阅详细诊断及各自的标准数组。采样周期诊断沿用冻结官方服务器不采集的行为，启用时返回有类型的空数组，禁用时拒绝读取。

## 读取与启禁

```csharp
var summary = server.Diagnostics.Summary;
Console.WriteLine($"Sessions={summary.CurrentSessionCount}; subscriptions={summary.CurrentSubscriptionCount}");
server.Diagnostics.Enabled = false;
server.Diagnostics.Enabled = true;
```

标准路径是 `Server/ServerDiagnostics`，包含 `ServerDiagnosticsSummary`、`EnabledFlag` 与 `SessionsDiagnosticsSummary`。汇总提供真实视图数、当前与累计会话/订阅数、不同发布周期数、超时、中止、拒绝请求及安全拒绝次数。生命周期计数使用 UInt32 饱和运算；禁用和重新启用不重置这些累计值。

`EnabledFlag` 可读，写入要求宿主通过现有角色解析明确授予 `SecurityAdmin` 或 `ConfigureAdmin`。错误类型、索引范围和权限拒绝均不改变采集状态。可信宿主可以直接设置 `Enabled`。

禁用后，静态诊断值返回 `BadNotReadable`，详细请求计数停止采集，动态会话节点移出地址空间。继续追踪存活会话及订阅，以便重新启用时恢复真实状态。恢复把所有存活会话的完整候选放入一次模型事务：任意身份冲突都拒绝全部恢复，不覆盖宿主节点。恢复后的 NodeId 与禁用前一致，原节点实例已退役，原监控项不会悄悄改绑新实例。

诊断读取按需取得快照，不创建后台诊断任务或隐藏订阅。普通服务直接使用连接已有的逻辑会话引用；跨通道激活才查询诊断目录。

## 会话与权限

单会话诊断对象使用公开 `SessionId`，子节点身份不包含认证令牌。诊断结构包含创建描述、语言、修订期限、联系时间、当前订阅/监控项/发布请求数量，以及全部标准业务服务的总数和错误数。`TotalRequestCount` 还覆盖成功或失败的激活和关闭请求。

逐项操作失败而服务头为 Good，计为成功处理的服务。真正的 ServiceFault 增加 ErrorCount；编码阶段降级成 `BadResponseTooLarge` 的故障按实际交付状态计数。失败激活不改变已认证身份历史或联系时间。成功用户历史保留最近 64 次不同的成功身份，重复激活同一身份不增加记录，不保存密码、签名、私有挑战或认证令牌。

会话可以读取自己的普通诊断。跨会话读取要求加密通道和宿主授予的 `SecurityAdmin`；安全诊断对拥有者同样要求 `SignAndEncrypt`。数组在编码前按当前请求会话筛选；Browse、单节点读取、采样和重传沿用当前所有权与动态角色检查。角色撤销后，后继读取立即收紧。

返回的结构、计数、客户端描述、语言和公共证书正文均独占，调用者修改快照不影响后继读取。动态诊断节点和相关引用不参与持久订阅的应用模型签名；真实应用节点的布局及本地引用仍严格绑定。

## 订阅与采样周期

`Server/ServerDiagnostics/SubscriptionDiagnosticsArray`、每个会话下的同名数组，以及动态 `SubscriptionDiagnostics` 变量提供同一目录的当前快照。完整31字段和逐字段变量来自源生成声明；`SessionId` 是公开会话身份，认证令牌不进入正文或节点身份。转移保留订阅诊断的原节点，更新会话引用并立即撤回原会话的读取许可；同编号新实例不能复用旧监控或重传权限。

累计值绑定真实 Modify、发布开关变化、Publish、Republish、转移、通知交付、缓存淘汰及数据/事件队列丢失。逐项失败不增加成功修改或成功重传计数；重复设置发布开关不增加变化次数。LATE按连续缺少Publish请求的一段时间计一次，恢复交付后再次迟到才产生新计数。监控项删除不会抹掉既有溢出累计值，事件溢出与数据溢出独立记录。当前项数、禁用项数、未确认消息、下个序号和寿命/保活计数在原订阅锁内取同一时刻的快照。

孤立订阅保留自己的累计值，正文会话身份为空；普通会话数组不包含它。持久检查点保存真实客户端应用URI，使重启后转移仍正确区分相同/不同应用；详细诊断计数在新进程重新开始，不伪造此前未持久化的运行统计。

禁用后移除动态会话和订阅节点、暂停详细累计采集，保留实际订阅、消息和生命周期汇总。重新启用将全部存活诊断放在一个模型事务中恢复，任何身份冲突都拒绝整批；原节点退役，旧监控项不能悄悄绑定新节点。普通服务只检查拓扑版本；目录未变化时不创建节点、数组或模型事务。安装事务不执行NodeSet导入值读取，访问检查读取原子的订阅身份快照，防止模型事务、事件入队和采样形成锁环。

## 使用例子

从项目目录执行，目标框架为 `net10.0`：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- diagnostics-roundtrip opc.tcp://127.0.0.1:48546/diagnostics
```

例子实际创建会话、订阅和监控项，发布及重传通知，核对公开身份、请求与通知计数、未确认消息、采样诊断空数组、停采恢复以及关闭后的资源归零。入口为 [SampleServerDiagnostics.cs](../samples/TGateway.OpcUa.QuickStart/SampleServerDiagnostics.cs)。
