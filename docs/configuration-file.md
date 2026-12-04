# 应用配置文件

`UaServer.EnableServerConfiguration` 可以显式安装 Part 12 的 `ConfigurationFile`。运行时对象属于 AddressSpace；`schema/ConfigurationFile.xml` 只在编译期生成标准身份、四级类型/声明/实例布局及八个方法，不在启动时解析 XML。没有提供者时保留完整类型与可选声明，不安装不可执行的实例。

宿主决定配置正文的实际含义，驱动负责文件传输、真实 Session 资源、版本、权限、事务互斥和恢复生命周期。示例用源生成 Binary codec 编解码 `UABinaryFileDataType`，其中 Body 是 `ApplicationConfigurationDataType`；其依赖的 `DataTypeSchemaHeader` 和类型说明结构也有静态 codec。

```csharp
// 提供者由宿主创建、拥有并持久保存实际配置。
var configuration = server.EnableServerConfiguration(new UaServerConfigurationOptions
{
    ConfigurationFile = new UaConfigurationFileOptions
    {
        Provider = provider,
        MaximumBytes = 16 * 1024 * 1024,
        MaximumBlockBytes = 64 * 1024,
        MaximumOpenFiles = 8
    }
});
```

所有文件方法要求已激活的真实 Session、SecurityAdmin 和 SignAndEncrypt；正文可能包含凭据，Sign 通道不能操作。用户、角色及证书继续由现有身份配置决定，不隐式创建管理员。写句柄从打开到关闭、应用及最终确认/回滚始终独占 Push 配置事务，不能与证书、TrustList 或另一个写者交错。

| 方法/属性 | 行为 |
| --- | --- |
| Open、Close | 只允许 Read 或 Write\|EraseExisting；句柄绑定原 Session，物理流退出才归还容量 |
| Read、Write | 每块和完整文件分别限额；读到 EOF 返回空 ByteString |
| GetPosition、SetPosition | 复用 FileType 的串行 UInt64 游标及 EOF 定位语义 |
| CloseAndUpdate | 校验当前版本、全部目标与期限；有效写句柄无论更新成功或失败均关闭 |
| ConfirmUpdate | 只接受准确且已生效的 UpdateId；同实例重复成功确认幂等 |
| Size | 按标准返回 BadNotSupported，下载按 EOF 结束 |
| CurrentVersion、LastUpdateTime | 来自真实生效配置，验证和暂存不能提前改变 |
| SupportedDataType 及八项能力 | 安装时固定宿主公布的真实能力，数组取得独占副本 |

普通 `IUaConfigurationFileProvider` 实现读取、逐目标验证和原子应用。验证不改变生效配置，`Targets` 没选中的内容不能顺带应用。任何非 Good 的逐目标结果使方法返回 Uncertain、零 NewVersion 和空 UpdateId，整项不应用。验证计划的 NewVersion 必须与原版本不同，并且与实际应用后的 CurrentVersion 相同。提供者抛出异常必须保留原配置；驱动不能替宿主回滚已被部分写坏的外部系统。

需要确认或会中断 Session 的更新必须实现 `IUaRecoverableConfigurationFileProvider`。宿主原子保存旧文件、已合并目标的候选和准确事务。延迟更新先保存 `ResponsePending`：完整 Call 响应发送成功，并复核原授权和模型后，才调用 ReadyAsync 保存实际期限；RestartDelayTime 从该响应完成计算。同批其它项普通失败不撤销已完整返回的成功项，取消或发送失败则放弃候选。重启遇到尚未持久就绪的候选只能放弃，不能推测客户端曾收到成功。

启动监听前读取持久事务；已过回滚期限的候选优先回滚，不先短暂应用。已应用且待确认的事务保留原 UpdateId，重连后明确确认。RevertAfterTime 为零表示不自动回滚；RestartDelayTime 仅对会中断 Session 的更新生效。准确到期及到期后的确认均拒绝并先尝试回滚；存储失败保留事务和独占，后台失败通过 `LastBackgroundError` 观察，后继维护重试。宿主不能把 ApplyPendingAsync 实现为同步停止并等待当前服务器排空，否则会等待自己正在执行的操作；需要重启时由宿主在更新完成后协调监听生命周期。

文件空闲关闭使用单调时间，持久期限使用 UTC；只有打开句柄或待完成事务时才按需创建单次 TimerX，空闲实例不轮询。服务器停止取消提供者 I/O，等待流与在途调用退出；已持久事务留给下次恢复。提供者由宿主拥有，必须先等待服务器停止，再释放其文件、数据库或独占租约。

客户端复用现有传输和 FileType，不自动登录或重放管理副作用：

```csharp
// transport 是调用方已激活的真实 Session。
var file = new UaConfigurationFileClient(transport);
var version = await file.ReadVersionAsync(cancellationToken);
var bytes = await file.ReadAsync(cancellationToken);
// configurationBytes 是宿主生成的标准配置文件正文。
var result = await file.WriteAsync(configurationBytes, version,
    new[] { new ConfigurationUpdateTargetType
    {
        Path = "ApplicationIdentity",
        UpdateType = ConfigurationUpdateType.Replace
    } }, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
if (result.StatusCode == UaStatusCodes.Good && result.UpdateId != Guid.Empty)
    await file.ConfirmUpdateAsync(result.UpdateId, cancellationToken);
```

Convenience Read/Write 使用分块、累计预算和失败后的有界关闭；原始句柄操作可通过 `file.Files` 使用。逐目标拒绝应读取全部 TargetResults，不能把 Uncertain 当成已成功应用。方法与属性沿标准 BrowsePath 解析，支持通过构造参数指定其它合法实例；远端、部分、重复路径及残缺响应均拒绝。

在项目根运行磁盘持久恢复例子，目录均为本例显式创建：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki ./sample-output/configuration-file-example/pki
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- configuration-file-roundtrip opc.tcp://127.0.0.1:48565/configuration SignAndEncrypt ./sample-output/configuration-file-example/pki ./sample-output/configuration-file-example/state.json
```

[完整示例](../samples/TGateway.OpcUa.QuickStart/SampleConfigurationFile.cs)先更新并保留待确认状态，完全停止服务器、释放旧提供者，再从磁盘重建提供者确认原 Guid；第二次故意不确认，核对自动回滚后的准确版本和应用名称。[提供者](../samples/TGateway.OpcUa.QuickStart/SampleConfigurationFileProvider.cs)使用源生成 JSON 日志、独占租约、同目录临时文件刷新和原子替换，只合并选中的 ApplicationIdentity，不修改证书身份 URI。`Auditing = true` 时报告标准 ConfigurationUpdatedAuditEventType 及真实 OldVersion/NewVersion，正文不进入审计。
