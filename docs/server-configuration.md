# 在线服务器配置

`UaServer.EnableServerConfiguration` 显式安装 Part12 证书配置、DefaultApplicationGroup、TrustList 和事务诊断，可通过 `EnableUserTokenGroup` 管理独立的用户证书目录。运行时直接构建 AddressSpace，`schema/ServerConfiguration.xml` 只作为编译期输入，生成标准身份、字段、方法签名与强类型客户端。当前使用一个实际应用监听证书槽，支持 RSA 与四条 ECC 曲线；没有默认管理员、自动证书签发或系统证书目录写入。

## 启用与使用

先提供宿主的 `UaServerSecurityOptions`，在监听前启用：

```csharp
var configuration = server.EnableServerConfiguration(new()
{
    CertificateFile = certificateFile,
    CertificatePassword = storagePassword,
    InApplicationSetup = false
});
await server.StartAsync(endpoint, cancellationToken);
```

`CertificateFile` 为空时采用内存模式。文件模式持有独占租约，保存 PFX、准确公开证书链、应用 TrustList 以及已启用的用户 TrustList，准备临时文件后原子替换；不自动回退到内存。恢复包含用户目录的文件时必须同时启用用户组及用户证书认证，缺少消费者会明确失败。密码只用于宿主的 PFX 存储，不能通过标准属性读回。`InApplicationSetup` 是宿主显式报告的阶段，默认不挂载该可选属性，与首次改密策略无关。

远端复用已经激活的 `UaClient` 或 `IUaServiceTransport`：

```csharp
var remote = new UaServerConfigurationClient(client);
var capabilities = await remote.ReadCapabilitiesAsync(cancellationToken);
var active = await remote.GetCertificatesAsync(default, cancellationToken);
var type = active.CertificateTypeIds.Single();

await remote.DeleteCertificateAsync(default, type, cancellationToken);
byte[] publicDer = await remote.CreateSelfSignedCertificateAsync(
    default, type, null, new[] { "localhost" }, new[] { "127.0.0.1" },
    365, 0, cancellationToken);
var staged = await remote.ReadTransactionDiagnosticsAsync(cancellationToken);
await remote.ApplyChangesAsync(cancellationToken);
```

`default` 选择 DefaultApplicationGroup；未知组不会被重定向。`publicDer` 只有公开 DER，私钥留在服务器。自签创建要求槽位已暂存删除，不能直接覆盖占用槽。暂存期间 `GetCertificates` 返回原生效身份；提交后新连接使用新身份。客户端应按自己的信任策略接纳新证书，不自动信任远端返回的材料。

管理方法要求真实 SecurityAdmin、Session 和签名通道，`UpdateCertificate`、`CreateSigningRequest` 进一步要求加密。可信宿主可直接调用同名同步方法。远端客户端检查完整服务头、逐项结果、参数与输出形状，变更只发送一次，不在坏响应或取消后隐式重放。

## 证书与目录

`CreateSigningRequest` 支持当前密钥或带至少32字节 nonce 的换钥请求。RSA CSR 使用 SHA256；ECC 使用匹配曲线的摘要。服务器保留待签密钥，后续 `UpdateCertificate` 可上传公开签发结果，不必往返私钥。导入私钥支持 PEM、PFX，临时副本在处理后清理。对应用证书组，Part12 §7.10.5明确要求忽略 `IssuerCertificates` 参数，所需签发者必须先进入关联TrustList；可在同一事务暂存目录再更新证书，方法参数本身不授予信任。

证书类型由宿主显式策略及初始公钥确定，槽类型在换钥后保持固定。RsaMin 允许1024/2048位；RsaSha256允许2048/3072/4096位。传统 Basic128Rsa15/Basic256 的2048位身份使用 RsaMin 槽。四条 ECC 曲线要求准确曲线及位数。自签 RSA 证书使用 SHA256，不能把传统通道的 SHA1 消息保护当作证书签名策略。

自签至少提供一个 DNS 或 IP，校验名称、IPv6作用域和数量。默认365日，到期时间从调用时刻计算；按 Part12 要求，生效起点在调用前一天。默认最多256个主机、单项253字符、主题4096字符。证书/私钥、完整目录、文件及块预算见 `UaServerConfigurationOptions`，错误参数在密码处理前拒绝。主机、URI、用途、时间和私钥仍经过真实监听身份校验。

`UaTrustListClient` 支持掩码读取、分块写入、CloseAndUpdate、单证书增删及标准文件方法。候选目录经过完整证书/CRL验证；提交前握手继续使用原验证器。只关闭文件不提交其内容。写句柄未关闭时，Apply 返回 `BadInvalidState` 并保留原事务，关闭后可继续提交。

`GetCertificateGroupRejectedListAsync`读取指定证书组的标准`GetRejectedList`，空组身份选择DefaultApplicationGroup，方法按标准浏览名解析。应用组返回安全握手拒绝的公开叶；启用的用户组返回用户信任验证拒绝的公开叶，两组分别限额、去重和淘汰。根`GetRejectedListAsync`返回两组的去重合集。不包含私钥、上送的整链或CSR，每次返回独占数组。类型及声明有准确签名但不可执行，实例要求当前SecurityAdmin、Session及签名通道，支持Sign与SignAndEncrypt。

宿主通过 `configuration.RemoveRejectedCertificate(thumbprint)` 删除指定拒绝记录。指纹是叶证书 DER 的 SHA-1，即 `X509Certificate2.Thumbprint` 的 40 位十六进制字符串，大小写均可。方法从应用、用户及 HTTPS 拒绝目录中移除同一证书，确实删除才返回 `true`；没有记录返回 `false`，格式错误返回 `BadInvalidArgument`。删除不改变信任策略，同证书后续再次被拒绝仍会重新登记。管理授权与拒绝记录的文件持久化由宿主负责。

```csharp
var rejected = configuration.GetRejectedList();
if (rejected.Length != 0)
{
    using var certificate = X509CertificateLoader.LoadCertificate(rejected[0]);
    bool removed = configuration.RemoveRejectedCertificate(certificate.Thumbprint);
}
```

## 用户证书组

服务器先配置 `UserCertificateAuthentication`，再调用 `EnableServerConfiguration(new() { EnableUserTokenGroup = true })`。初始目录来自用户认证自己的 `CertificateValidator`，不会继承应用证书根、应用链或应用私钥。宿主通过 `configuration.UserTokenTrustList` 暂存修改；远端通过以下入口访问标准用户目录：

```csharp
using TGateway.OpcUa;
using TGateway.OpcUa.Protocol;

var users = new UaTrustListClient(client, UaTrustListIds.UserInstance);
var original = await users.ReadAsync(cancellationToken: cancellationToken);
await users.RemoveCertificateAsync(thumbprint, true, cancellationToken);
await new UaServerConfigurationClient(client).ApplyChangesAsync(cancellationToken);
```

用户组的 `Purpose` 为 `UserCertificateType`，`CertificateTypes` 和 `GetCertificates` 返回空数组。CSR、应用证书更新、自签创建和删除不能通过该组访问应用私钥。用户目录支持与应用目录相同的掩码、十个文件/证书方法、块预算及原 Session 句柄；两个目录共用事务拥有者、Apply/Cancel 和原子持久化边界。任一目录仍有写句柄时，统一提交拒绝并保留候选。

新激活和恢复使用已提交的用户信任。已激活证书用户在目录变化后，下一次请求、数据授权或订阅采样会重新验证；仍可信的身份继续使用，并按实际新证书链重算 CA 角色。被撤权的激活返回 `BadIdentityTokenRejected`，应用连接与其它用户 Session 继续运行。重新添加证书不会自动恢复已经撤权的旧授权，客户端须重新激活原 Session 或建立新 Session；关闭 Session 仍可执行。账户授权回调继续在证书及签名验证后执行，目录信任本身不授予账户权限。

## 事务与诊断

每个服务器最多一个活动事务，拥有者为实际 Session，两个同名管理员也分别隔离。其它 Session 修改返回 `BadTransactionPending`，Apply/Cancel 返回 `BadSessionIdInvalid`。可信本地宿主可参与已有远端事务。

方法参数错误保留先前暂存变更。Apply 的一致性或持久化失败丢弃整批候选，原生效身份、目录和文件保持原值；恢复后需要重新暂存再提交。没有事务时，Apply 和 Cancel 返回 `BadNothingToDo`。Cancel 清除证书、CSR密钥、删除标记和目录候选，诊断结果为 `BadRequestCancelledByClient`。拥有 Session 关闭或到期时自动取消，物理断线保留仍有效、可恢复的逻辑 Session。

事务诊断包含 StartTime、EndTime、Result、AffectedTrustLists、AffectedCertificateGroups、Errors。没有事务历史时，六字段品质均为 `BadOutOfService`；进行中 Result 品质为 `BadInvalidState`，EndTime 为最小时间；完成后 Result 品质为 Good，值为实际结果。客户端快照的 `HasStarted`、`IsActive` 保留这些语义，不能只凭 Result 值判断是否完成。错误数组使用源生成的 `TransactionErrorType`，不包含私钥、密码或本地异常路径。客户端通过标准浏览路径解析字段，允许合法的自定义实例身份。

应用证书或应用信任变更给响应发送保留宽限，随后受影响通道重新建立安全连接。用户信任变更按身份检查收窄对应会话和订阅，单独修改用户目录不触发应用通道退场。原会话与订阅的恢复遵守现有[会话恢复](session-recovery.md)合同。

## 可运行例子与当前边界

在项目根执行，证书目录使用新的任务路径：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki ./sample-output/configuration-example/pki
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- server-configuration-roundtrip opc.tcp://127.0.0.1:48562/configuration SignAndEncrypt ./sample-output/configuration-example/pki
```

[SampleServerConfiguration](../samples/TGateway.OpcUa.QuickStart/SampleServerConfiguration.cs) 显式创建演示管理员，演示未信任身份拒绝、拒绝记录删除和重新登记、CSR、TrustList取消、失败诊断、自签证书轮换及新身份握手。目标框架为net10.0，支持可选策略参数；示例凭据不是部署默认值。

同一示例证书目录可运行独立的用户组例子：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- user-token-group-roundtrip opc.tcp://127.0.0.1:48563/user-group SignAndEncrypt ./sample-output/configuration-example/pki
```

[SampleUserTokenGroup](../samples/TGateway.OpcUa.QuickStart/SampleUserTokenGroup.cs) 演示管理员与证书用户的独立 Session、暂存与取消、撤权及拒绝记录、恢复目录后重新认证原 Session。应用身份始终保留，示例成功后正常退出。

九个标准方法均有运行实现，其中 `ResetToServerDefaults` 通过显式 `ResetProvider` 启用；未配置提供者仍准确返回 `BadNotSupported`。恢复在完整响应后公告关机、等待宽限、执行供应商配置并真实停止服务器，失败/取消与等待合同见[恢复供应商默认配置](configuration-reset.md)。[配置专用审计](configuration-audit.md)按实际目录报告请求和成功变更；失败、取消与相同正文不冒充生效，例子为 `configuration-audit-roundtrip`。完整配置文件见[ConfigurationFile](configuration-file.md)。独立 HTTPS 证书组、附加证书组及配置组专用告警生命周期仍在实施。
