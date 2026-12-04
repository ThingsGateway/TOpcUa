# 标准用户管理

`UaServer.EnableUserManagement` 在监听前显式启用独立 Part18 目录，原子安装标准类型、实例、四属性和四方法。普通服务器默认不启用、不创建账户，与外部 `UserNameValidator` 互斥。账户、角色和节点权限分别配置，不依赖网关。

```csharp
await using var server = new UaServer { Security = serverSecurity };
var users = server.EnableUserManagement(new UaUserManagementOptions { CredentialFile = credentialPath });
users.AddUser("administrator", administratorPassword);
server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new IdentityMappingRuleType
{
    CriteriaType = IdentityCriteriaType.UserName,
    Criteria = "administrator"
});
await server.StartAsync(endpoint, cancellationToken);
```

安全配置、路径和初始密码由宿主明确提供。已有文件恢复原账户，宿主按自己的初始化流程决定何时新增；重复用户名返回 `BadAlreadyExists`。用户名精确 Ordinal 比较，不裁剪或折叠大小写。

## 可选首次改密

Part18 定义 `SupportInitialPasswordChange` 和 `MustChangePassword`，没有要求所有账户第一次登录必须改密。默认 `AddUser` 配置为零，只有显式设置后才受限：

```csharp
users.AddUser("temporary", initialPassword, UserConfigurationMask.MustChangePassword);
```

改密前仅获 Anonymous，宿主和角色目录的附加角色均不能越过限制。激活返回 `GoodPasswordChangeRequired`，客户端通过 `SessionActivationStatus` 读取。用户加密调用 `ChangePasswordAsync` 成功后清位，原受限激活仍需重新激活才能升权。管理员后设要求也立即收窄权限，观察到限制的旧上下文不因清位自动升权。

自助改密只接受管理器实际验证的 UserName 身份，不按同名证书主体或 Subject 猜账户。错误旧密码为 `BadIdentityTokenInvalid`，相同新密码为 `BadAlreadyExists`，策略不满足为 `BadOutOfRange`，MustChangePassword 与 NoChangeByUser 冲突为 `BadConfigurationError`。

## 客户端与方法

```csharp
var users = new UaUserManagementClient(connectedClient);
var configuration = await users.ReadAsync(cancellationToken);
var publicPolicy = await users.ReadPasswordPolicyAsync(cancellationToken);
await users.AddUserAsync("worker", initialPassword, default, "Production observer", cancellationToken);
await users.ModifyUserAsync("worker", false, null, false, default, true, "Updated observer", cancellationToken);
await users.RemoveUserAsync("worker", cancellationToken);
```

自助改密在用户自己的会话调用 `ChangePasswordAsync(oldPassword, newPassword, cancellationToken)`。四方法均要求加密；Add/Modify/Remove 和 Users 属性要求实际 SecurityAdmin。策略可公开读取，类型声明不执行真实变更。Modify 的 false 选择位忽略对应占位值；未知位、未广告能力、自身禁用/删除、NoDelete 和 NoChangeByUser 保留准确标准状态。

客户端检查唯一完整本地浏览目标、必选/可选属性、结构数组、Range、UInt32、LocalizedText 及服务/方法/逐参数结果。可选说明缺失允许默认；坏包拒绝后可恢复。变更只发送一次，取消或坏响应后不隐式重放；迟到取消不保证远端提交回滚。

## 策略、凭据和生命周期

默认密码长度8～256个 UTF16 代码单元，公开为标准 Range。大小写和数字要求按 ASCII；特殊字符按完整 Unicode 标量的非字母数字判断，不把补充平面字母代理对误当符号。严格 UTF8 拒绝非法代理。PasswordOptions 声明实际能力，PasswordRestrictions 补充说明。

当前后端为内存或文件，没有可插拔数据库接口。不可变字典发布，认证不进入管理写锁。文件持有唯一 `.lock` 租约，停止排空后释放，启用失败也归还。每账户独立32字节随机盐、32字节 PBKDF2-SHA256 散列，默认210000次，允许10000～1000000。临时密码字节和栈散列清零；输入 .NET 字符串仍归调用方和协议对象拥有。

文件只保存盐、散列、迭代、用户名、配置、说明及版本，无明文密码。JSON 使用源生成并拒绝未知字段；坏版本、重复用户、尺寸/预算/迭代错误整体拒绝，不覆盖成空目录。默认1024账户、单项文本4096 UTF8字节、文件16MiB。

先准备同目录有界临时文件并 Flush(true)，再复核取消、原认证、原图和目录代次；原子替换后只发布已准备快照。失败保持旧文件/内存。共享 ServerConfiguration 根核对类别、名称、类型和父关系；原节点/引用退役后旧方法不能继续写凭据。

普通密码/说明更新保留账户身份；禁用/删除撤销全部会话及保留/脱离会话订阅。重新启用或同名重建产生新身份，旧证明不能复活。在途激活提交复核原凭据。Auditing 开启后真实 Call 产生 AuditUpdateMethodEventType，保留实际状态、方法、用户和关联；密码和坏请求额外参数清空，宿主直接配置不伪造远端审计。

撤销只等待目标账户会话锁，无关会话的慢操作不阻塞账户退场。角色回调结束后再次核对实际账户身份，类型层级的公开可见性也不能绕过已经退役的证明。

## 可运行例子

项目根执行，证书目录须为新的任务路径：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki ./sample-output/user-example/pki
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- user-management-roundtrip opc.tcp://127.0.0.1:48561/users SignAndEncrypt ./sample-output/user-example/pki
```

[SampleUserManagement](../samples/TGateway.OpcUa.QuickStart/SampleUserManagement.cs) 显式创建演示管理员，真实加密执行四方法、首次改密、准确激活状态、业务权限、重新激活、元数据更新和删除。演示密码不是库的部署默认值，目标框架为 net10.0。

UserManagement.xml 仅为源生成输入，运行时直接建 AddressSpace。`python -B eng/verify_user_management.py` 独立核对四属性、四签名、两 masks、结构、41身份、3状态及访问声明。
