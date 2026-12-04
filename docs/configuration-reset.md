# 恢复供应商默认配置

`UaServerConfiguration` 已实现 OPC 10000-12 §7.10.13 的 `ResetToServerDefaults`。方法签名、标准身份、方法元数据和强类型客户端继续由 `schema/ServerConfiguration.xml` 源生成。运行时直接使用 AddressSpace 和 Foundation TCP，不依赖官方 SDK 或网关。

恢复的内容由供应商定义。驱动不推测出厂密码、不创建默认用户、不自行删除证书或网关配置。宿主显式提供恢复者：

```csharp
var configuration = server.EnableServerConfiguration(new()
{
    ResetProvider = vendorResetProvider,
    ResetShutdownDelay = TimeSpan.FromSeconds(10)
});
```

`vendorResetProvider` 实现 `IUaServerConfigurationResetProvider.ResetToServerDefaultsAsync`。调用方拥有该对象；实现必须遵守取消，失败保持原配置，成功后由驱动停止服务器。提供者不能等待同一服务器的停止，否则会与驱动的供应商调用排空互相等待。重启及重新部署属于宿主职责。

宽限允许零至一天，默认十秒。零仍然等待本次完整响应提交；它不提供额外的客户端接收宽限。参数错误在模型安装之前拒绝，普通配置没有恢复提供者时准确返回 `BadNotSupported`。

## 调用与状态

远端使用已经激活的真实 Session：

```csharp
var remote = new UaServerConfigurationClient(client);
await remote.ResetToServerDefaultsAsync(cancellationToken);
```

方法要求 SecurityAdmin、签名通道和 Session，与现有管理权限一致。两个同名管理员的 Session 独立：其它 Session 拥有配置事务时返回 `BadTransactionPending`。同一拥有者可以请求恢复，原候选在恢复失败时保留，在实际停机时释放。

恢复先保留本次操作，完整 Call 响应发送后才重新核对原认证和模型、公布 `ServerState.Shutdown`、凭据可能失效的 `ShutdownReason` 与 `SecondsTillShutdown`。倒计时按实例单调时钟计算，向上取整至秒；完整状态和字段使用相同状态快照。TimerX 早到时重新安排剩余时间，不能提前执行供应商操作。

如果批次取消、响应编码超限、发送失败、原逐项结果被授权复核替代，恢复保留会释放。普通逐项错误不取消同一完整响应中已经返回的成功恢复项。返回成功之后，客户端关闭或取消等待不能当作恢复回滚；结果不确定时禁止自动重放。

恢复保留、宽限和执行期间，重复恢复及其它配置变更返回 `BadInvalidState`，防止重复副作用和配置竞争。提供者成功后服务器真实排空并关闭。提供者失败时保持原配置，有条件撤回本次公告并恢复 Running；并发真实停机不会被错误地恢复为 Running。

可信宿主可以直接调用 `configuration.ResetToServerDefaults()`，并通过以下入口观察本次恢复及实际服务器停机：

```csharp
await configuration.WaitForResetAsync(cancellationToken);
```

取消这个等待只结束等待者。供应商异常、响应未提交或最后一次认证/模型复核失败由该入口准确抛出。普通停机取消未执行的恢复，并等待在途提供者及其取消回调退出；提供者调用退场与它触发的服务器停机分别等待，避免自等待。远端成功响应表示接受恢复，供应商之后的失败不通过重放方法补救。

## 可运行例子

在项目根执行，并为示例选用新的证书目录：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki ./sample-output/reset-example/pki
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- configuration-reset-roundtrip opc.tcp://127.0.0.1:48563/reset SignAndEncrypt ./sample-output/reset-example/pki
```

例子显式建立演示管理员，通过源生成客户端调用恢复，将所选目录中的 `reset-demo-mode.txt` 从 `configured` 原子替换为 `vendor-default`，再核对一次真实供应商调用、关机原因及完整服务器退场。它只修改自己的模式文件。目标框架为 net10.0，支持可选策略参数，入口见 [SampleConfigurationReset](../samples/TGateway.OpcUa.QuickStart/SampleConfigurationReset.cs) 与 [供应商提供者](../samples/TGateway.OpcUa.QuickStart/SampleConfigurationResetProvider.cs)。
