# 监听地址、策略与身份

一个 `UaServer` 可以同时监听多个 TCP 地址，共用地址空间、会话、订阅、历史和诊断。启动时传入完整地址列表：

```csharp
await using var server = new UaServer("urn:example:server");
await server.StartAsync(new[]
{
    "opc.tcp://127.0.0.1:4840/primary",
    "opc.tcp://127.0.0.1:4841/secondary",
    "opc.tcp://127.0.0.1:4840/alias"
});
```

地址在启动时复制、校验和去重，顺序以第一次出现为准。相同物理绑定的不同路径共用监听器；不同端口分别建立监听器。任一监听启动失败或取消会回收本批已启动的监听。释放服务器会关闭所有监听；单地址 `StartAsync(string)` 继续可用。HTTPS、WebSocket仍使用各自的启动入口。

## 同地址发布多种安全策略

`SecurityPolicyUri` 是主策略，`AdditionalSecurityPolicyUris` 按顺序追加；重复URI只发布一次，空数组保留单策略行为。全部策略共用配置的消息安全模式和当前应用证书，证书必须支持每项策略：

```csharp
await using var server = new UaServer("urn:example:server")
{
    Security = new UaServerSecurityOptions
    {
        ApplicationCertificate = serverCertificate,
        CertificateValidator = clientCertificateValidator,
        SecurityMode = MessageSecurityMode.SignAndEncrypt,
        SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
        AdditionalSecurityPolicyUris = new[]
        {
            UaSecurityPolicies.Aes128_Sha256_RsaOaep,
            UaSecurityPolicies.Aes256_Sha256_RsaPss
        }
    }
};
await server.StartAsync(endpointUrls);
```

发现结果包含每个地址和每项策略的组合。客户端在自己的 `UaClientSecurityOptions` 中选择其中一项，通道续期保持该策略。在线证书更新须满足全部已发布策略与端点主机，失败保留原配置。

## 匿名与用户名

`UaServer.AllowAnonymous` 默认 `true`；设为 `false` 后，端点不公布匿名策略，也拒绝匿名激活。用户名仍需配置 `UserNameValidator` 或用户目录；证书用户使用 `UserCertificateAuthentication`。

None用户名需要服务端、客户端分别启用，默认均为 `false`。该选择适用于TCP，不改变HTTPS自身的身份配置。None通道不加密密码，按部署需求显式使用：

```csharp
await using var server = new UaServer("urn:example:server")
{
    AllowAnonymous = false,
    AllowUnsecuredUserName = true,
    UserNameValidator = ValidateUser
};
await server.StartAsync(endpointUrl);

await using var client = new UaClient
{
    AllowUnsecuredUserName = true,
    UserIdentity = new UaUserNameIdentity { UserName = userName, PasswordUtf8 = passwordUtf8 }
};
await client.ConnectAsync(endpointUrl);
await client.OpenSessionAsync();
```

使用自动发现时，同时设置 `UaEndpointSelectionOptions.UserTokenType = UserTokenType.UserName` 和 `AllowUnsecuredUserName = true`。原会话恢复与 `ReconnectAsync` 保留客户端的身份选择；调用方负责密码原始缓冲的生命周期。

## 显式接纳有效未受信证书

每个应用或用户证书验证器可以独立配置：

```csharp
var validator = new UaCertificateValidator(new UaCertificateValidationOptions
{
    AcceptUntrustedCertificates = true
});
```

此选项默认 `false`，只放宽证书链的信任归属；期限、签名、完整链、用途、应用URI、端点主机及所配置的撤销规则继续验证，不自动写入系统证书库。应用验证器与用户证书验证器分别配置。`CheckRevocation` 保持原默认值；链内签发者和所需CRL由宿主按已有配置提供。

## 可运行例子

客户端的 `ApplicationName`、`ProductUri`、`SessionName` 和 `RequestedSessionTimeout` 可以逐实例配置；`RevisedSessionTimeout` 返回服务器实际采用的毫秒数。`ReconnectAsync` 保留这些选项，恢复原会话则继续采用原修订期限。完整说明见[会话恢复](session-recovery.md)。

在项目根目录创建一套示例身份，再运行两地址三策略例子。`pki-demo`须是尚不存在的目录：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki pki-demo
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- endpoint-options-roundtrip opc.tcp://127.0.0.1:4840/a opc.tcp://127.0.0.1:4841/b pki-demo
```

在最后追加 `accept-untrusted`，两端将使用空信任列表和显式接纳选项；仍验证上述身份约束。None用户名例子使用公开演示凭据，关闭匿名：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- username-none-roundtrip opc.tcp://127.0.0.1:4842/user
```

示例源码为 [SampleEndpointConfiguration.cs](../samples/TGateway.OpcUa.QuickStart/SampleEndpointConfiguration.cs) 和 [SampleSecurity.cs](../samples/TGateway.OpcUa.QuickStart/SampleSecurity.cs)。
