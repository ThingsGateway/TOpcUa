# 发现注册

独立 `UaServer` 可向显式选择的 Local Discovery Server（LDS）注册自己。监听成功后才开始注册；LDS 暂时不可用时，业务端点保持运行。默认 `DiscoveryRegistration = null`，不产生外部注册请求。

这里实现的是应用服务器的注册生命周期。普通 `UaServer` 不维护 LDS 注册目录、不广播 mDNS，对会话外 `RegisterServer`／`RegisterServer2` 准确返回 `BadServiceUnsupported`。客户端已有源生成的发现服务入口；不把这些入口或普通服务器的准确拒绝计为 LDS 功能。

## 配置

```csharp
await using var server = new UaServer("urn:factory:collector")
{
    DiscoveryRegistration = new UaDiscoveryRegistrationOptions
    {
        EndpointUrl = "opc.tcp://127.0.0.1:4840/",
        RegistrationInterval = 600000,
        InitialRetryDelay = 1000,
        MaximumRetryDelay = 60000,
        OperationTimeout = 10000,
        ServerNames = new[] { new UaLocalizedText("采集服务", "zh-CN") },
        MdnsServerName = "Factory.Collector",
        ServerCapabilities = new[] { "DA" }
    }
};
await server.StartAsync("opc.tcp://127.0.0.1:48493/collector", cancellationToken);
```

全部时长以毫秒计，必须为正，最大退避不得小于首次延迟。mDNS 配置可完全省略；配置能力标记时必须同时提供名称。名称的 UTF-8 正文必须为 1～63 字节，不能用字符数代替字节数。显式服务器名称数组不能为空，每个名称须有正文；能力标记须非空且不重复。

启动前复制服务器名称、能力标记及证书链。`Security` 使用现有 `UaClientSecurityOptions`，显式配置策略、模式、本地私钥证书、远端证书和信任验证器。组件在监听前取得独占本地身份，调用方可在 `StartAsync` 成功后释放原应用证书或修改原链数组。信任和本地身份配置错误先于监听暴露，不会退回 None。未配置安全的示例使用显式回环 None 发现地址。

注册的 `ServerUri` 是本实例的 `ApplicationUri`，`DiscoveryUrls` 是实际启动的业务端点。产品身份与 `GetEndpoints` 一致；不发送虚构网关 URI、未拥有的 semaphore 文件或额外监听地址。每次尝试使用新的客户端，只完成 HEL／OPN，不创建 Session，注册请求的 `AuthenticationToken` 为空。

## 续租、失败和停止

首次尝试使用 `RegisterServer2`。仅服务级 `BadServiceUnsupported` 才在同一通道回退 `RegisterServer`，后继续租及离线也保持基础服务。认证、网络、普通 `BadNotSupported`、mDNS 单项结果（包括单项 `BadServiceUnsupported`）均不得触发降级。基础服务不能提交 mDNS 配置，快照通过 `UsesLegacyService` 明确报告此选择。

服务结果必须为 Good 严重级别。`Uncertain` 不确认注册成功。RegisterServer2 的配置结果数量必须与提交数量相等，每个提交项也必须为 Good；服务已接受与配置失败分别记录。失败按首次延迟二倍退避至上限，完整成功后恢复正常续租间隔并重置退避。每次完整连接及注册共享一个总截止时间。

组件使用 Foundation 已有的 `TimerX` 默认调度器和可等待 ValueTask 回调，保持非重入。没有常驻 `Task.Delay` 维护循环，每台服务器不创建专用调度线程；配置正文只编码一次。网络、客户端及状态快照属于低频冷路径，不据此宣称吞吐或内存优于官方实现。

停止先禁止后续调度，再取消并等待本实例的在途在线请求。只要可能已提交过在线注册，就用新的独立超时预算发送离线请求；不能借用已取消的服务器令牌跳过注销。在线客户端排空后才建立离线客户端，避免迟到续租覆盖离线状态。最后释放独占身份及业务监听。尚未完成握手、没有提交过注册时不虚构离线写入。

`DiscoveryRegistrationStatus` 是不可变快照，停止后仍可读取：

| 字段 | 含义 |
| --- | --- |
| `RegistrationAttempts` | 已开始的在线周期数，包括连接失败，不包含注销 |
| `ConsecutiveFailures`／`NextAttemptDelay` | 连续失败及实际安排延迟；操作中、停止后延迟为空 |
| `LastServiceResult`／`LastConfigurationResult` | 服务和配置分别记录；无远端服务结果时为空，期限超时映射 `BadTimeout` |
| `LastError` | 最近失败的诊断，完整成功后清空 |
| `LastRegistrationTime` | 最近完整在线注册成功时间 |
| `LastConfirmedOnline` | 最近成功服务响应的在线标志；不代表 LDS 当前可达或租约尚未过期 |
| `RegistrationMayExist` | 已提交在线操作而未得到成功离线确认；这是保守的不确定状态 |
| `IsStopping`／`IsStopped` | 是否停止接纳，以及本地工作和身份是否已收尾 |
| `UnregistrationAttempted` | 是否真正开始过独立预算的离线尝试 |

LDS 离线或拒绝注销时，`DisposeAsync` 仍在预算内结束本地生命周期，失败留在最终状态。宿主须检查 `LastError`／`RegistrationMayExist`，不能用本地 Dispose 完成推断远端已经撤销。

## 可执行例子

先启动拥有注册服务的 LDS，再在项目根目录运行：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- discovery-roundtrip opc.tcp://127.0.0.1:48493/registered opc.tcp://127.0.0.1:4840/
```

目标框架为 net10.0。入口是 `SampleDiscoveryRegistration.cs`：真实业务会话读取运行状态，保留有限时间观察续租，退出时检查离线确认。没有两次在线尝试、在线成功或离线确认，均返回非零；普通 QuickStart `server` 不充当 LDS。
