# 独立 Client / Server 使用例子

`async-write-roundtrip <TCP地址>` 演示变量等待异步业务确认、并发读取和拒绝写入。配置及回调所有权见[变量异步业务写入](https://common.thingsgateway.cn/docs/opcua/server/)。

`json-defaults` 演示 Variant 的可空默认值编码，保留数值零、数组与结构身份。用法见[JSON 编码](https://common.thingsgateway.cn/docs/opcua/encoding/)。

`endpoint-options-roundtrip <TCP地址一> <TCP地址二> <证书目录> [accept-untrusted]` 在同一服务器上启用两个地址和三种安全策略，关闭匿名并以用户名跨地址读写。先执行 `security-pki <新证书目录>`；可选末参显式接纳有效未受信证书。`username-none-roundtrip <TCP地址>` 演示两端明确允许 None 用户名。配置和命令见[监听地址、策略与身份](https://common.thingsgateway.cn/docs/opcua/security/)。

`wss-uacp-client`、`wss-json-client`、`wss-openapi-client <WSS端点> [root.der]` 连接配套原生 TouchSocket 服务器，核对 42→43、读取、关闭及原捕获拒绝。JSON 模式还执行原 Session 再激活。`wss-reverse-roundtrip <server-wss> <listener-wss> <tls.pfx> <root.der> [密码]` 启动两个真实 TLS 入口并验证反向断线后的原会话恢复。完整服务端命令、URI 目录、证书及取消边界见 [WebSocket](https://common.thingsgateway.cn/docs/opcua/transports/)，源码见 [SampleWebSocket](SampleWebSocket.cs) 与 [SampleWebSocketReverse](SampleWebSocketReverse.cs)。

`tcp-sessionless-roundtrip <endpoint> SignAndEncrypt <identity-directory> [policy]` 使用进程内一次性访问令牌，通过真实加密 TCP 和源生成服务验证 41→42 读写、通道续期、普通 Session 共存及 `SessionRequired` 拒绝。先执行 `security-pki <新目录> [policy]`；完整配置、并发限额与无会话取消语义见 [Sessionless](https://common.thingsgateway.cn/docs/opcua/transports/#sessionless)，源码为 [SampleTcpSessionless.cs](SampleTcpSessionless.cs)。

`channel-sessions-roundtrip <端点>` 在同一 UASC 上创建两个显式 Session，逆序激活，再建立默认 Session；关闭其中一个后读取存活会话的 Setpoint，最终逐一关闭。示例显式选择 None/Anonymous，源码见 [SampleChannelSessions.cs](SampleChannelSessions.cs)。运行命令：

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- channel-sessions-roundtrip opc.tcp://127.0.0.1:48491/channel-sessions
```

`CreateSessionTransport()` 的空令牌用于创建，服务器返回的 `AuthenticationToken` 用于新的固定绑定。低层调用方负责应用签名、用户证明和恢复挑战，连接继续由 `UaClient` 拥有；重连后重新激活并重新绑定。各 Session 的取消、关闭、用户权限、响应配额、浏览/历史续点及订阅互相独立；`OpenSessionAsync` 的默认会话仍由原客户端管理。

`webapi-client <https-service-root> [测试根证书路径]`、`webapi-session`、`webapi-managed-session` 通过TouchSocket连接28路由的标准WebApi。后两项分别完成显式和托管Session读写、关闭及旧身份拒绝；托管模式还验证原会话重新激活。使用配套服务器 `webapi` 模式；命令、URI目录和OpenAPI边界见 [WebApi](https://common.thingsgateway.cn/docs/opcua/transports/)。

`webapi-sessionless <https-service-root> [测试根证书路径]` 配套服务器同名模式，直接读取 `ns=1;s=HttpsSampleValue`，加一写入并回读，不创建 Session；使用真实 TLS 和源生成 Read/Write。示例显式允许匿名，实际部署的令牌和上游认证配置见 [Sessionless](https://common.thingsgateway.cn/docs/opcua/transports/#sessionless)。源码为 [SampleHttpsSessionless.cs](SampleHttpsSessionless.cs)。

`https-client <https端点> [测试根证书路径]`以宿主拥有的 `UaHttpsConnectionPool` 提交源生成 Binary `GetEndpoints`，输出实际发现结果后退出。默认使用系统 TLS 信任；可选根只作用于此客户端的离线自定义链，不安装系统证书。源码见 [SampleHttpsBinary.cs](SampleHttpsBinary.cs)，完整命令及合同见 [HTTPS Binary](https://common.thingsgateway.cn/docs/opcua/transports/)。

`https-session <https端点> [测试根证书路径]` 使用相同 TLS 边界，显式创建/激活会话、读取 `ns=1;s=HttpsSampleValue`、将值加一写入并回读，关闭后确认旧令牌被拒绝。与 [独立 TouchSocket 服务器](../TOpcUa.HttpsServer/README.md)组合使用。

全部HTTPS示例通过 `UaHttpsConnectionPool` 直接使用 TouchSocket 请求和响应。连接池固定完整端点、严格验证TLS、限制连接并禁止自动重定向及失败重发；正文读完并释放后才复用连接。`https-json-client`、`https-json-session`、`https-json-managed-session`使用Compact JSON；`https-json-certificate-user-session`和`https-json-enhanced-certificate-user-session`使用独立RSA/P384用户，配套服务模式及URI目录见[JSON用法](https://common.thingsgateway.cn/docs/opcua/transports/)。

`https-managed-session <https端点> [测试根证书路径]`使用[UaHttpsClient](https://common.thingsgateway.cn/docs/opcua/transports/)自动托管Session和认证，先重新激活并核对原Session/Token与捕获句柄，再完成相同节点的读写、关闭及旧会话句柄拒绝。TLS证书和连接池继续归宿主，晚于使用它们的客户端释放，不自动重放失败业务。

`https-mutual-session <https端点> <client.pfx> <server.der> <root.der> [PFX密码]`同时发送真实 TLS 客户端叶和 UA 应用签名，固定服务器叶、应用 URI 及显式根，重新激活原会话后完成读写、关闭和旧句柄拒绝。源码见[SampleHttpsMutualTls.cs](SampleHttpsMutualTls.cs)，证书用途、SAN 和配套服务命令见[应用安全](https://common.thingsgateway.cn/docs/opcua/transports/)。

`https-enhanced-session <https端点> <client.pfx> <server.der> <root.der> [PFX密码]`使用相同流程及 `RSA_DH_AesGcm`，将 `UaHttpsTlsBinding` 接入真实 TLS 验证回调，与服务端 `enhanced-tls` 模式配套。服务器及客户端 TLS 双叶参与应用/用户证明；使用方法见[增强绑定](https://common.thingsgateway.cn/docs/opcua/transports/)。

`https-sign-session`和`https-enhanced-sign-session`使用相同参数和证书，分别匹配服务器`sign-tls`和`enhanced-sign-tls`模式。客户端固定准确UA `Sign`、保留完整TLS和应用/用户证明，再激活原Session/Token后读写、关闭并核对旧句柄拒绝。

`https-certificate-user-session <https端点> <user-rsa.pfx> <server.der> <root.der> [PFX密码]`在 None/TLS 端点使用独立 RSA 用户；`https-enhanced-certificate-user-session`使用 P384 用户及增强签名。无需客户端 UA 应用私钥或 TLS 客户端证书，均验证原会话再激活、42→43、关闭与旧句柄拒绝。源码见[SampleHttpsCertificateUser.cs](SampleHttpsCertificateUser.cs)，配套服务、证书用途及独立信任见[None/TLS证书用户](https://common.thingsgateway.cn/docs/opcua/transports/)。

`configuration-file-roundtrip <endpoint> SignAndEncrypt <identity-directory> <configuration-file> [policy]`通过真实加密Session验证标准二进制配置上传、准确版本、磁盘持久待确认、完全停止后重建提供者确认原Guid，以及不确认时的自动回滚。先用`security-pki <new-directory> [policy]`创建独立身份；示例只更新所选应用名称，JSON持久日志使用源生成。完整步骤见[配置文件](https://common.thingsgateway.cn/docs/opcua/server-configuration/)，源码为[SampleConfigurationFile](SampleConfigurationFile.cs)。

`configuration-audit-roundtrip <endpoint> SignAndEncrypt <identity-directory> [policy]` 通过真实订阅验证四种证书/TrustList配置专用审计、暂存与取消、秘密参数脱敏、证书/目录组合提交和新证书连接。先用 `security-pki <new-directory> [policy]` 创建独立身份。完整步骤见[配置审计](https://common.thingsgateway.cn/docs/opcua/server-configuration/)，源码为 [SampleConfigurationAudit](SampleConfigurationAudit.cs)。

`configuration-reset-roundtrip <端点> SignAndEncrypt <证书目录> [策略]`通过源生成标准方法执行一次真实供应商恢复，将示例目录中的 `reset-demo-mode.txt` 原子替换为默认模式，再核对关机原因和完整服务器退场。先执行 `security-pki <新证书目录> [策略]`；管理员只在本例显式创建。源码见[SampleConfigurationReset.cs](SampleConfigurationReset.cs)，完整合同及命令见[恢复默认配置](https://common.thingsgateway.cn/docs/opcua/server-configuration/)。

`server-configuration-roundtrip <端点> SignAndEncrypt <证书目录> [策略]`使用源生成客户端读取证书组告警，设置十四天预告窗口与三十天目录更新频率，然后执行未信任握手和证书组/根拒绝叶、CSR、目录暂存/取消、事务诊断、失败删除和自签轮换，再用新证书建立安全Session。先运行 `security-pki <新证书目录> [策略]`；示例显式初始化演示管理员，源码为[SampleServerConfiguration.cs](SampleServerConfiguration.cs)和[SampleCertificateGroupAlarms.cs](SampleCertificateGroupAlarms.cs)，完整命令和提交语义见[在线配置](https://common.thingsgateway.cn/docs/opcua/server-configuration/)。

`user-management-roundtrip <端点> SignAndEncrypt <证书目录> [策略]`通过源生成客户端执行标准用户四方法、显式可选首次改密、准确激活状态、真实角色限制与重新激活。先运行 `security-pki <新证书目录>`；完整命令和凭据生命周期见[用户管理](https://common.thingsgateway.cn/docs/opcua/authorization/)，入口为[SampleUserManagement.cs](SampleUserManagement.cs)。普通账户默认不强制首次改密，示例管理员和演示密码均显式初始化。

`roles-roundtrip <端点> SignAndEncrypt <证书目录> [策略]`通过源生成客户端执行八个角色方法、六属性、两标志、原会话撤权恢复和删除。先运行 `security-pki <新证书目录>`；准确命令与身份所有权见[标准角色管理](https://common.thingsgateway.cn/docs/opcua/authorization/)，入口为[SampleRoles.cs](SampleRoles.cs)。

`node-metadata-roundtrip <端点>` 在原节点上发布 Double 标量和 Int32 数组，已有监控项继续接收值。入口为 [SampleNodeMetadata.cs](SampleNodeMetadata.cs)，字段、失败和外部供值边界见[节点元数据更新](https://common.thingsgateway.cn/docs/opcua/custom-types-server/)。

`namespace-metadata-roundtrip <端点>`通过真实TCP读取自动及显式目录、撤销并恢复当前会话的命名空间权限、导出标准NamespaceFile并核对旧新读者快照和卸载。入口为[SampleNamespaceMetadata.cs](SampleNamespaceMetadata.cs)，用法见[命名空间元数据](https://common.thingsgateway.cn/docs/opcua/address-space/)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- namespace-metadata-roundtrip opc.tcp://127.0.0.1:48550/namespaces
```

`node-values-roundtrip <端点>`直接使用[Telemetry业务class](Telemetry.cs)初始化节点，再用JsonNode更新同一个结构变量，经TCP独立发现、读取和订阅ExtensionObject，验证独占输入、错误更新保持与后继恢复。类型从描述器直接安装AddressSpace，不使用NodeSet/XML，进程关闭JSON反射。入口为[SampleNodeValues.cs](SampleNodeValues.cs)，合同见[直接节点绑定](https://common.thingsgateway.cn/docs/opcua/custom-types-server/)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- node-values-roundtrip opc.tcp://127.0.0.1:48549/values
```

`alias-names-roundtrip <端点>` 经源生成客户端调用Part17全部四方法，核对Unicode递归、精确逐项状态、实际物化引用和删除后的业务目标存活。入口为[SampleAliasNames.cs](SampleAliasNames.cs)，默认权限与外部后端用法见[AliasNames](https://common.thingsgateway.cn/docs/opcua/address-space/#aliasnames)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- alias-names-roundtrip opc.tcp://127.0.0.1:48548/aliases
```

`server-model-roundtrip <端点>`浏览ServerStatus/BuildInfo，翻译嵌套路径，读取真实产品、运行状态、服务程度与会话容量，普通订阅显示最新UTC时间，拒绝在线状态写入并核对关闭。入口为[SampleServerModel.cs](SampleServerModel.cs)，配置和队列语义见[标准服务器模型](https://common.thingsgateway.cn/docs/opcua/server/)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- server-model-roundtrip opc.tcp://127.0.0.1:48547/server-model
```

`diagnostics-roundtrip <端点>` 读取真实服务器、会话和订阅诊断，实际发布和重传通知，核对计数、停采恢复和最终资源归零。完整入口为 [SampleServerDiagnostics.cs](SampleServerDiagnostics.cs)，授权、拓扑与计数合同见[服务器诊断](https://common.thingsgateway.cn/docs/opcua/limits/)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- diagnostics-roundtrip opc.tcp://127.0.0.1:48546/diagnostics
```

`owned-programs-roundtrip <端点>` 让父程序的Running状态拥有专用加工程序，TCP验证父状态进入/退出、父子控制及诊断隔离、结果在父状态重入时保留、真实Start清除结果并累计重复、客户端单删拒绝及宿主原组卸载。完整入口为 [SampleOwnedPrograms.cs](SampleOwnedPrograms.cs)，用法见[状态所属Programs](https://common.thingsgateway.cn/docs/opcua/state-machines/)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- owned-programs-roundtrip opc.tcp://127.0.0.1:48545/owned
```

`component-programs-roundtrip <端点>` 创建普通容器中的三个独立Programs，通过源生成控制读取真实诊断和最终结果；客户端删除第一个后第二个继续运行，第三个自动删除后容器和第二个仍存活。Reset保留最终结果，最后卸载容器并检查目录归零。入口为 [SampleComponentPrograms.cs](SampleComponentPrograms.cs)，容量、默认配置及删除边界见[组件程序合同](https://common.thingsgateway.cn/docs/opcua/state-machines/)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- component-programs-roundtrip opc.tcp://127.0.0.1:48544/components
```

`machine-members-roundtrip <端点>` 创建程序及两个同类型业务组件，真实TCP写入/读回独立值，调用继承方法并省略可选尾参数，再驱动组件内独立状态机，核对兄弟保持停用、外层程序控制诊断仍为Start。入口为 [SampleMachineMembers.cs](SampleMachineMembers.cs)，完整成员、独立机器及生命周期合同见[成员与组件机器](https://common.thingsgateway.cn/docs/opcua/state-machines/)。

`programs-roundtrip <端点>` 通过五个源生成控制方法运行真实程序，验证七个TCP转换事件、最终结果保留/清除、真实会话诊断、重复次数及终态删除。源码为 [SamplePrograms.cs](SamplePrograms.cs)，完整生命周期和派生签名合同见 [Programs](https://common.thingsgateway.cn/docs/opcua/state-machines/)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart/TOpcUa.QuickStart.csproj -c Release -f net10.0 -- programs-roundtrip opc.tcp://127.0.0.1:48493/programs
```

`hierarchical-machines-roundtrip <端点>` 定义设备与加工子机，经TCP调用两级类型方法、读取完整路径上的规范状态Id，再用跨层原因返回父初态并核对子机坏品质。入口为[SampleHierarchicalStateMachines.cs](SampleHierarchicalStateMachines.cs)，合同见[层级状态机](https://common.thingsgateway.cn/docs/opcua/state-machines/)。`state-machines-roundtrip <端点>` 保留表达式联锁、实例写入和标准字段例子，见[SampleStateMachines.cs](SampleStateMachines.cs)。两个例子均在两框架使用与337项关联测试相同的产品运行通过。

`alarm-effects-roundtrip <端点>` 使用四种标准转换效果控制告警，TCP读回Enabled/Suppressed/Retain并用原EventId确认，见[SampleAlarmEffects.cs](SampleAlarmEffects.cs)和[合同](https://common.thingsgateway.cn/docs/opcua/alarms/)。`alarm-types-roundtrip`同时包含TrustListOutOfDate的到期、更新恢复及标准元数据读取。两框架均已使用与127项关联测试相同的产品程序集运行通过。

`alarm-summary-roundtrip <端点>` 安装标准 `AlarmStateVariableType`，经真实 TCP 解析属性并读取活动数、历史未确认数和最高严重程度；源生成客户端确认旧分支后保持当前代次，再更新严重程度过滤并核对正常后继。入口为 [SampleAlarmSummary.cs](SampleAlarmSummary.cs)，来源范围、分支计数口径、只读过滤合同和命令见[标准汇总](https://common.thingsgateway.cn/docs/opcua/alarms/)。

`alarm-metrics-roundtrip <端点>` 安装标准自动指标，经真实TCP解析字段路径，核对激活计数、重新告警峰值、Rate分钟元数据，并调用源生成的`ResetMetricsAsync`。例子继续验证真实告警状态保持和后继计数；尚未完成一分钟区间时速率准确为零。入口为[SampleAlarmMetrics.cs](SampleAlarmMetrics.cs)，配置、完整周期语义和命令见[标准指标](https://common.thingsgateway.cn/docs/opcua/alarms/)。

`alarm-types-roundtrip <端点>` 演示独立宿主评估证书到期、实际目标变量的连续偏差，以及TCP静音、声音恢复、声音来源和延时字段读取。可执行入口为 [SampleAlarmTypes.cs](SampleAlarmTypes.cs)，完整配置和命令见[告警类型](https://common.thingsgateway.cn/docs/opcua/alarms/)。OnDelay/OffDelay描述宿主策略，实际采集调度由宿主拥有；例子不创建Gateway。

`durable-write <端点> <身份目录> <检查点文件>` 与 `durable-read` 分别在独立进程中写入和恢复安全订阅，验证标准持久方法、原句柄、未确认消息原字节、接管后的确认及新数据，最后删除订阅并保存。两阶段使用相同`security-pki`身份；完整命令和检查点边界见[持久订阅](https://common.thingsgateway.cn/docs/opcua/durable-subscriptions/)，入口为[SampleDurableSubscriptions.cs](SampleDurableSubscriptions.cs)。

`subscription-methods-roundtrip <端点>` 演示标准GetMonitoredItems句柄配对、ResendData不变值重发、新序号与精确Republish，以及异常路径独立期限清理。入口为[SampleSubscriptionMethods.cs](SampleSubscriptionMethods.cs)，完整命令与行为合同见[订阅标准方法](https://common.thingsgateway.cn/docs/opcua/subscriptions/)。

同一 `roundtrip <端点>` 还会用标准AddNodes创建变量、TCP读回17、接收自动模型通知，再用DeleteNodes删除并验证旧身份拒绝。方法在[SampleModelChanges.cs](SampleModelChanges.cs)，提交边界、清理期限和命令见[单项管理通知](https://common.thingsgateway.cn/docs/opcua/address-space/)。

普通 `roundtrip <端点>` 的 [SampleModelChanges.cs](SampleModelChanges.cs) 同时演示可选标准 NodeVersion：真实方法提交类型事务、TCP读取前后不透明字符串、模型事件使同一装载器重新发现，以及旧描述器值拒绝。安装合同和可复制命令见 [NodeVersion](https://common.thingsgateway.cn/docs/opcua/address-space/)。

`files-roundtrip <端点> <已存在产物父目录>` 演示标准文件/目录方法、分块上传下载精确正文、定位与断线恢复原Session/句柄/游标、复制/移动/删除，以及单文件内容提交和临时磁盘暂存的提交/放弃。仅创建唯一自有子目录；命令和预算见[文件系统](https://common.thingsgateway.cn/docs/opcua/files/)、[临时文件](https://common.thingsgateway.cn/docs/opcua/files/)，入口为[SampleFileSystem.cs](SampleFileSystem.cs)和[SampleTemporaryFileProvider.cs](SampleTemporaryFileProvider.cs)。

`reverse-roundtrip <业务端点> <客户端监听端点>` 演示反向TCP、持续目标、Setpoint精确写读及原Session断线恢复。命令和生命周期见[反向连接](https://common.thingsgateway.cn/docs/opcua/discovery/)，入口为[SampleReverseConnect.cs](SampleReverseConnect.cs)。

`recovery-roundtrip <端点>` 演示实际断线后恢复原 Session、订阅与精确重传，再次迁移并读取写入值。`ReconnectAsync` 返回新客户端，调用方负责两个实例的生命周期；快照需要释放且成功后应重新捕获。命令、配置与边界见[会话恢复](https://common.thingsgateway.cn/docs/opcua/sessions/)，入口为[SampleSessionRecovery.cs](SampleSessionRecovery.cs)。

`discovery-roundtrip <业务端点> <LDS端点>` 向实际 LDS 注册、续租，并在有限宿主结束时检查离线确认，同时通过真实会话读取业务运行状态。配置和命令见[发现注册](https://common.thingsgateway.cn/docs/opcua/discovery/)；普通示例 `server` 不维护 LDS 注册目录。

新增 `authorization-roundtrip`：使用真实 `SignAndEncrypt` 用户名会话验证角色、属性专属权限、拒绝无副作用、动态撤权和恢复。

增强RSA-DH支持`RSA_DH_AesGcm`、`RSA_DH_ChaChaPoly`，使用相同的`security-pki`、`secure-*`、`username-*`和`certificate-*`入口。

本例通过 `TOpcUa` 使用 TCP 和 HTTPS 客户端，通过 `TOpcUa.Https` 承载 HTTPS 服务端和 WebSocket 传输；业务 class 绑定由 `TOpcUa.Generators` 生成，不启动 Gateway。实现入口是 [Program.cs](Program.cs)，业务节点与方法安装在 [SampleModel.cs](SampleModel.cs)。所有命令在项目根目录执行。

## 运行基本闭环示例

```powershell
python eng/verify.py samples
```

脚本在 net10.0 运行自动退出的 `roundtrip` 模式，包含读写、方法、复杂类型、订阅、事件及模型变更。其他独立入口使用各节列出的命令运行。也可以直接运行并明确指定目标框架：

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- roundtrip
```

`server` 模式保留服务器直到 Ctrl+C；`client` 模式连接已有服务器并校验，20 秒内未完成则失败退出。最后一个参数可以覆盖端点：

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- server opc.tcp://127.0.0.1:48497/demo
```

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- client opc.tcp://127.0.0.1:48497/demo
```

## 示例模型

运行时 NodeSet 模型装卸使用独立入口：

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- nodeset-roundtrip
```

[SampleNodeSets.cs](SampleNodeSets.cs) 用同一 TCP 会话验证安装、替换、卸载后 BadNodeIdUnknown 和重新安装；模型 URI 位置不变，旧节点实例明确退役。文件读取与多模型事务用法见[运行时 NodeSet](https://common.thingsgateway.cn/docs/opcua/address-space/)。

命名空间索引 1 对应 `urn:TOpcUa:QuickStart`。这里的字符串身份由示例宿主定义，标准类型及属性使用源生成常量。

| NodeId | 用途 |
| --- | --- |
| `ns=1;s=Setpoint` | 可写的 Double 变量，初始值 42.5 |
| `ns=1;s=Add` | Objects 对象下的方法，两个 Int32 输入，一个 Int64 输出 |
| `ns=1;s=Add.InputArguments` | 标准 Argument 数组，客户端可浏览/读取 |
| `ns=1;s=Add.OutputArguments` | 输出签名的 Argument 数组 |
| `ns=1;s=Measurement` | 运行时结构变量，含 Double 值与可选 String 标签 |
| `ns=1;s=MeasurementType` | 带 DataTypeDefinition 的数据类型 |
| `ns=1;s=MeasurementType.DefaultBinary` | Binary 编码身份，与 DataTypeId 分开 |
| `ns=1;s=RaiseEvent` | Server 下的事件方法，输入 UInt16 严重度，输出真实 ByteString EventId |
| `ns=1;s=ReloadableType` | 在线可替换布局的数据类型，Number 从 Int32 变为 Int64 |
| `ns=1;s=ChangeModelWidth` | Server 下的模型事务方法，输入 Boolean，输出已提交模型版本 |

## Server 安装与生命周期

[SampleModelChanges.cs](SampleModelChanges.cs)

`roundtrip` 还实际执行数据变化订阅和事件订阅。完整公开用法分别在 [SampleSubscriptions.cs](SampleSubscriptions.cs) 与 [SampleEvents.cs](SampleEvents.cs)：事件筛选 Severity ≥ 500，方法依次产生 700、400、800，客户端按方法返回的 EventId 核对只收到 700 和 800。示例检查业务句柄、字段类型和正文，结束删除自有订阅，不把空保活当作成功事件。预期输出包含 `PASS: event filter Severity >= 500; matched EventIds at 700 and 800; excluded 400.`。

```csharp
await using var server = new UaServer(SampleModel.ApplicationUri);
SampleModel.Install(server);
await server.StartAsync("opc.tcp://127.0.0.1:48491/quickstart", cancellationToken);
```

先安装模型，再启动监听。`UaNode` 变量显式给出类型、初值与写权限；`AddMethod` 一次安装方法、参数属性和双向引用，签名非空时显式提供参数属性身份。方法委托在地址空间模型锁外执行，并接收请求取消令牌。

`Setpoint` 和 `Measurement` 通过 Organizes 引用挂在 Objects 下，客户端可从 Root 浏览到这两个变量。创建自己的变量后，使用 `AddReference` 将它加入浏览层级。

普通 `server` 公布 None / Anonymous；`secure-server` 显式选择已实现策略及 Sign 或 SignAndEncrypt。`username-server` 还公布显式用户名认证。权限配置见[授权](https://common.thingsgateway.cn/docs/opcua/authorization/)，断线恢复见[会话恢复](https://common.thingsgateway.cn/docs/opcua/sessions/)。

## 显式证书和安全连接

`security-pki` 在全新目录创建两份七天有效的自签应用身份和 PFX，使用本机回环 SAN；已有目录不会被覆盖。示例 PFX 没有密码，生产宿主自行提供私钥和信任/撤销配置。下面路径可替换为自己的新目录：

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- security-pki ./sample-security
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- secure-roundtrip opc.tcp://127.0.0.1:48497/demo SignAndEncrypt ./sample-security
```

分开运行时，先启动服务器，再在另一个终端执行客户端；两个进程显式信任相同目录内的对端 DER：

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- secure-server opc.tcp://127.0.0.1:48497/demo SignAndEncrypt ./sample-security
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- secure-client opc.tcp://127.0.0.1:48497/demo SignAndEncrypt ./sample-security
```

把模式改成 `Sign` 可验证只签名模式。安全命令第五个参数选择 `Basic256Sha256`、`Aes128_Sha256_RsaOaep`、`Aes256_Sha256_RsaPss`、`Basic128Rsa15`、`Basic256`，或四个 ECC CBC 策略 `ECC_nistP256`、`ECC_nistP384`、`ECC_brainpoolP256r1`、`ECC_brainpoolP384r1`。省略时为 Basic256Sha256；分开运行的两个进程必须选择相同策略和模式。ECC 使用 `security-pki <新目录> <ECC策略名>` 创建相应曲线的应用和用户证书，RSA 证书目录不能用于 ECC。例如：

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- secure-roundtrip opc.tcp://127.0.0.1:48497/demo SignAndEncrypt ./sample-security Aes256_Sha256_RsaPss
python eng/verify.py samples --security all --policy all
python eng/verify.py aot --security all --policy all
```

`--policy` 也接受单个策略名称；`all` 逐项运行五个 RSA 策略和四个 ECC CBC 策略，`--security all` 逐项运行两个模式。ECC 需要本机密码提供程序支持对应曲线。安全配置由 [SampleSecurity.cs](SampleSecurity.cs) 通过生产公开 API 的 `SecurityPolicyUri` 构建，不依赖官方 SDK 或测试夹具；安全服务端 URI 为 `urn:TOpcUa:SecureServer`，因此其业务命名空间一对应这个 URI。默认模式继续使用 `SampleModel.ApplicationUri`。

## Client 读写及方法

用户名示例使用 `username-server`、`username-client` 或自动退出的 `username-roundtrip`，参数与 `secure-*` 相同。它先验证应用证书，再用会话 nonce 加密用户密码。示例账户为 `demo-operator`，密码是源码中公开的演示数据，见 [凭据所有权示例](SampleUserName.cs)。实际宿主通过 `UaClient.UserIdentity` 提供 UTF-8 密码，通过 `UaServer.UserNameValidator` 接入自己的账户验证；回调只同步借用密码，不持有请求缓冲。

```powershell
python eng/verify.py samples --security all --policy all --identity UserName
python eng/verify.py aot --sample QuickStart --security all --policy all --identity UserName
```

这两个入口运行所选 RSA 策略和保护模式。手动运行时，先用上面的 `security-pki` 创建一个新目录，再将 `secure-roundtrip` 替换为 `username-roundtrip`。密码验证不代替角色或节点权限。

证书用户示例使用 `certificate-server`、`certificate-client` 或 `certificate-roundtrip`，安全模式、策略和目录参数相同。新建 `security-pki` 目录包含独立的 `user.der` 与 `user.pfx`；服务器只加载公开叶，客户端借用用户私钥，用户证书无需应用 SAN 或密钥封装用途。

```powershell
python eng/verify.py samples --sample QuickStart --security all --policy all --identity Certificate
python eng/verify.py aot --sample QuickStart --security all --policy all --identity Certificate
```

Client 先 `ConnectAsync`，再 `OpenSessionAsync`。读写请求传入明确的 `UaAttributeIds.Value`，返回后逐项检查状态。示例写入前值加一，再读回核对，不把写入响应当作数据已正确保存的唯一证据。

完成一轮业务后，可以关闭会话并在同一通道新建会话：

```csharp
await client.CloseSessionAsync(new CloseSessionRequest
{
    DeleteSubscriptions = true
}, cancellationToken);
await client.OpenSessionAsync(cancellationToken);
```

成功关闭会清除客户端认证。明确的会话关闭或无效响应也会撤销对应旧认证，宿主随后可重新打开会话；已经提交但结果不确定的 Write/Call 不会自动重放。数据变化及事件订阅已经接入，关闭会话时根据 `DeleteSubscriptions` 删除或保留已有订阅；持久恢复用法见[持久订阅](https://common.thingsgateway.cn/docs/opcua/durable-subscriptions/)。

方法的输入、输出是具备明确 `UaBuiltInType` 的 `UaVariant` 数组。输入个数、类型、秩与维度在调用业务前验证；业务失败、异常或错误输出在当前方法结果中返回。示例用 `Int32.MaxValue + 1` 检查 Int64 输出精度。

```csharp
var result = await client.CallAsync(new CallRequest
{
    MethodsToCall = new[]
    {
        new CallMethodRequest
        {
            ObjectId = UaNodeIds.ObjectsFolder,
            MethodId = SampleModel.AddId,
            InputArguments = new[]
            {
                UaVariant.FromInt32(int.MaxValue),
                UaVariant.FromInt32(1)
            }
        }
    }
}, cancellationToken);
```

示例通过 HasProperty 浏览 `InputArguments` 和 `OutputArguments`。详细参数发现和混合错误断言见 [MethodTransportTests](../../tests/TOpcUa.Tests/MethodTransportTests.cs)。

数值标量优先使用源生成的 `UaVariant.FromInt32`、`FromUInt64`、`FromDouble` 等工厂，以及 `GetInt32`、`GetUInt64`、`GetDouble` 等静态类型访问器。这条路径在构造和编解码时保留内联数值。通用 `Value` 属性仍可使用；访问内联数值的 `Value` 会按需装箱，适合不知道类型时使用。String、数组、ExtensionObject 等继续用带类型的构造函数。

## 运行时复杂类型

客户端先读取变量的 DataType 和 Value，再加载描述器：

```csharp
using var loader = new UaComplexTypeLoader(client);
await loader.LoadAsync(dataTypeId, cancellationToken);
var value = loader.Registry.Decode(extensionObject)!;
value["Value"] = 25.0;
value["Label"] = "updated";
var encoded = loader.Registry.Encode(value);
```

把 `encoded` 包在 `UaVariant(UaBuiltInType.ExtensionObject, encoded)` 中执行 Write。示例随后重新读取、解码并核对两个成员。可选字段“未出现”与“已出现但值为 null”分别保留；Union、矩阵和嵌套结构的更多边界在 Validation 和测试中演示。

这里的未知结构使用固定值容器，不创建运行时 CLR 类型。`UaComplexTypeLoader`、Client、Server 分别拥有自己的资源，按各自生命周期释放。

需要查看跨实现的复杂模型用法时，见 [IndependentHost](../../tests/interop-independent/IndependentHost/Program.cs) 的 `VerifyComplexValuesAsync`：从官方 Server 在线发现三个类型，检查可选字段存在位及 null/空、切换 Union、修改嵌套结构和数组后写回。

## 外部历史数据源

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart/TOpcUa.QuickStart.csproj -c Release -f net10.0 -- external-history-roundtrip opc.tcp://127.0.0.1:48546/external-history
```

[SampleExternalHistory](SampleExternalHistory.cs) 通过 TCP 读取两页时间点结果、四种聚合及筛选后的历史事件，并演示续点释放和整请求拒绝后的继续查询。[SampleExternalHistoryStore](SampleExternalHistoryStore.cs) 只负责固定标量档案与事件范围；插值、品质、聚合、字段选择和会话续点使用 SDK 的公开能力。

本例借用宿主保持不变的内存档案，查询只创建有限页面。接入数据库时，把 [SampleHistoryDataSource](SampleHistoryDataSource.cs) 的范围和相邻值查询替换为同一只读事务，保留稳定排序及准确的 `RetainedBytes`。可变数组和扩展正文必须取得独占所有权，不能直接照搬本例标量值的浅复制。事件源使用不可变 `UaEvent`；页数组归组合游标，取消或失败后释放源。完整合同见[历史用法](https://common.thingsgateway.cn/docs/opcua/history/)。

## 条件与告警

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart/TOpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- conditions-roundtrip opc.tcp://127.0.0.1:48497/conditions
```

[SampleConditions](SampleConditions.cs)建立真实TCP Session、事件监控项和现有Publish流，使用`UaConditionClient`及`UaConditionCache`完成显式刷新、确认、复核、再次激活、宿主重新告警、运行控制否决、转换元数据和删除清除。检查原EventId、条件身份和Retain；所有等待共用25秒期限，失败返回非零。容量、权限、搁置和当前剩余范围见[条件说明](https://common.thingsgateway.cn/docs/opcua/alarms/)。

宿主已掌握告警状态时，运行 [SampleConditionImport](SampleConditionImport.cs)：

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart/TOpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- condition-import-roundtrip opc.tcp://127.0.0.1:48545/condition-import
```

示例一次导入状态、业务时间、接收时间、消息和注释，通过标准刷新读取，再由标准确认回调通知宿主，回调结束后导入宿主确认结果，最后提交恢复完成状态。历史消息的原EventId及双阶段确认规则见[导入说明](https://common.thingsgateway.cn/docs/opcua/alarms/)。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart/TOpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- alarm-groups-roundtrip opc.tcp://127.0.0.1:48499/alarm-groups
```

[SampleAlarmGroups](SampleAlarmGroups.cs)动态安装抑制组及首发组，真实TCP核对标准成员方法和FirstInGroupFlag，验证多来源交接无假边沿、人工解除不清除规则来源、删除成员即时可查及滑动窗口计数复位。规则由宿主显式Evaluate，不启动设备轮询。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart/TOpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- filtered-retain-roundtrip opc.tcp://127.0.0.1:48498/filtered-retain
```

[SampleFilteredRetain](SampleFilteredRetain.cs)显式启用`SupportsFilteredRetain`，运行两个独立TCP Session，分别筛选严重度700以上和全部条件。两轮进入/退出均核对原EventId、甲的`Retain=false`、乙和服务器仍保留，以及后继范围外事件不会重复清除。使用公开`UaConditionEvent.Decode`和独立缓存，共享25秒期限，失败返回非零。

## 用户证书组

先用 `security-pki <new-directory>` 创建显式示例证书，再运行：

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- user-token-group-roundtrip opc.tcp://127.0.0.1:48563/user-group SignAndEncrypt <identity-directory>
```

[SampleUserTokenGroup](SampleUserTokenGroup.cs) 使用标准 `UaTrustListIds.UserInstance` 管理用户信任，演示暂存、取消、统一生效、会话撤权、组拒绝记录，以及恢复信任后重新认证原 Session。应用证书与管理员连接继续使用原身份；用户组没有应用私钥槽。配置和持久化用法见[在线服务器配置](https://common.thingsgateway.cn/docs/opcua/server-configuration/)。

## HTTPS 证书组

用 `security-pki <new-directory>` 创建 Basic256Sha256 应用身份后运行：

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- https-group-roundtrip https://localhost:48564/ua/group <identity-directory>
```

[SampleHttpsCertificateGroup](SampleHttpsCertificateGroup.cs) 在同一个 TouchSocket 原生 HTTPS 宿主上运行管理员会话，演示独立 TLS 服务器证书暂存、取消、`ApplyChanges` 和轮换后的新 Session。示例另建两个只声明监听主机和服务器用途的 TLS 叶，UA 应用证书继续使用目录中的 `server.pfx`；客户端的 `client.pfx` 同时满足应用与 mTLS 身份。示例显式创建临时演示管理员，不向机器证书存储安装证书。

自定义宿主在 `EnableServerConfiguration` 时设置 `HttpsCertificate` 的 `Certificate`、可选 `CertificateChain`、独立 `CertificateValidator` 及 `RequestClientCertificate`，再把返回的配置交给 `UaHttpsService`。更新和目录操作使用源生成常量 `UaServerConfigurationIds.DefaultHttpsGroup`、`UaServerConfigurationIds.HttpsCertificateType`、`UaTrustListIds.HttpsInstance`；配置持久化同时保存应用与 TLS 身份以及三个信任目录。

## NativeAOT

```powershell
python eng/verify.py aot --sample QuickStart
```

脚本发布并执行 win-x64 原生 EXE。更多示例见 [Validation](../TOpcUa.Validation/Program.cs)，包含范围、Union、矩阵、方法错误隔离、标准 Cancel、UTF-8 字节边界及总响应超限后的恢复。

方法回调需保持返回的数组和嵌套存储稳定，直到响应编码完成。字段错误只拒绝对应方法；总响应超限返回服务故障，可能已有方法执行完成。处理该错误时先核对业务状态，不能假设整批回滚。
