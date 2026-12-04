# HTTPS None/TLS 独立证书用户

`UaHttpsClient` 和 `UaHttpsServerTransport` 支持在 `MessageSecurityMode.None` / `SecurityPolicy=None` 的 HTTPS Binary 端点上使用独立 X.509 用户证书。TLS 负责消息保护，用户证书负责用户私钥证明及独立账户授权。客户端无需 UA 应用私钥或 TLS 客户端证书；用户名、匿名和独立证书用户可在同一端点分别使用。

服务器通过 `UaHttpsServerTransportOptions.UserCertificateSecurityPolicyUri` 显式开启。必须配置 `UaServer.Security` 和 `UaServer.UserCertificateAuthentication`，并保持 `RequireClientCertificate = false`。没有 opt-in 时不广告或接受证书用户；与 mTLS 应用身份模式的配置冲突直接拒绝。

## 策略与身份

端点的 UA 安全模式和内容头继续为 None；客户端按既有约定省略 None 内容头。`UserTokenPolicy.SecurityPolicyUri` 单独广告用户签名策略。支持源生成目录的五条经典 RSA、四条经典 ECC、两条 RSA-DH 和八条 ECC AEAD 用户策略。此路径只使用签名，不依赖相应 UASC 策略的 DH 或 AEAD 平台可用性；实际用户公私钥及提供者仍须支持所选签名。

服务器应用证书与用户证书可以使用不同算法。例如 RSA 服务器应用叶可以搭配 P384 用户。客户端 `CertificateUserSecurity.SecurityPolicyUri` 指定用户签名；`ServerSecurityPolicyUri` 指定固定服务器应用证书的实际验证策略。二者不得由 None 端点隐式降级或互相替代。

服务器广告公共应用链，客户端构造时固定服务器公共链、应用 URI 和信任验证器；发现和创建响应必须匹配固定服务器叶及 URI。TLS 服务器链和主机名验证仍由宿主的真实 `HttpClient` 完成。UA 服务器信任、TLS 服务器信任、服务器对用户叶的信任与账户回调分别校验；测试根不安装到系统。

用户叶只要求所选签名算法、DigitalSignature 及允许客户端身份的可选 EKU，不要求应用 URI 或 RSA 密钥封装用途。用户身份通过独立信任和私钥证明后才调用账户验证器。客户端自述的 `ApplicationUri` 不获得应用角色。

## 精确签名合同

令 `S` 为创建该 Session 时服务器公共链的首叶 DER，`Ns` 为最新服务器会话挑战，`Nc` 为原客户端创建挑战，`H` 为用户策略的 SHA256 或 SHA384：

| 用户策略 | UserTokenSignature 的签名正文 |
| --- | --- |
| 经典 RSA / ECC | `S | Ns` |
| 增强 RSA-DH / ECC AEAD | `Ns | H(S) | Nc` |

不将整条服务器链、TLS 叶、UASC 摘要或客户端应用证书加入 None 用户证明。算法及签名格式由选中的用户策略决定。此公式按冻结官方 `SecurityPolicyInfo.GetUserTokenSignatureData(..., channelSecurityMode)` 核对，独立 BCL 验签检查线上证明；最终官方 Client/Server 双向运行仍在所有功能完成后统一执行。

`ReactivateSessionAsync` 消费最新挑战并保留原 SessionId、Token 和捕获句柄。错误用户策略、身份类型、DER、签名、信任或账户授权均不能消费原挑战；修正后可恢复原会话。损坏的成功响应或结果未知沿[托管生命周期](https-client.md)退休认证并清理已知 Token。

Session 保存创建时服务器公共链。在线应用证书轮换后，原 None 用户 Session 仍使用原链再激活；新 Session 必须明确固定新服务器叶。该行为与[具有应用证明的 mTLS Session](https-application-security.md)各自的证书生命周期保持一致。

## 客户端

```csharp
using System;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using TGateway.OpcUa;

/// <summary>宿主拥有可信TLS连接池，客户端独立拥有用户签名句柄和固定服务器公共身份。</summary>
static async Task RunAsync(Uri endpoint, HttpClient http, X509Certificate2 user,
    ReadOnlyMemory<byte> serverChain, UaCertificateValidator serverTrust, CancellationToken token)
{
    await using var client = new UaHttpsClient(endpoint, http, new()
    {
        ApplicationUri = "urn:example:client",
        CertificateIdentity = new() { Certificate = user },
        CertificateUserSecurity = new()
        {
            SecurityPolicyUri = UaSecurityPolicies.ECC_nistP384_AesGcm,
            ServerSecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
            ServerCertificate = serverChain,
            ServerApplicationUri = "urn:example:server",
            CertificateValidator = serverTrust
        }
    });
    await client.OpenSessionAsync(token);
    await client.ReactivateSessionAsync(token);
    await client.CloseSessionAsync(token);
}
```

上例的 `user` 须为具有私钥的 P384 用户叶，服务器应用叶为 RSA。宿主保留 BCL TLS 主机名和链检查；不配置客户端 TLS 证书即可使用。`CertificateUserSecurity` 与应用 `Security` 互斥，且必须伴随 `CertificateIdentity`；后者与用户名身份互斥。

构造复制用户私钥句柄、服务器公共链和语言数组；调用方随后释放原证书或修改原数组不会改变证明。客户端释放先排空本实例调用，再释放自己的证书与缓冲，不释放借用的 `HttpClient`。

## 独立进程例子

服务器叶的 SAN 应用 URI 为 `urn:TGateway.OpcUa:HttpsSample`，TLS SAN 包含实际主机名或 IP，具有服务器 TLS 和 UA 应用签名/封装用途。用户叶只用于签名及客户端身份，分别提供 RSA 与 P384 PFX。示例 `root.der` 是显式离线根。

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.HttpsServer -c Release -f net10.0 -- certificate-user https://localhost:48443/ua/binary E:/path/server.pfx E:/path/root.der
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- https-certificate-user-session https://localhost:48443/ua/binary E:/path/user-rsa.pfx E:/path/server.der E:/path/root.der
```

增强用户使用另一组模式；服务器应用证书继续为 RSA：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.HttpsServer -c Release -f net10.0 -- enhanced-certificate-user https://localhost:48443/ua/binary E:/path/server.pfx E:/path/root.der
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- https-enhanced-certificate-user-session https://localhost:48443/ua/binary E:/path/user-p384.pfx E:/path/server.der E:/path/root.der
```

每组从初值 42 开始，检查原 Session/Token 和捕获句柄、再激活、写 43 并回读、关闭和旧句柄拒绝。用 Ctrl+C 正常停止当前服务，再启动另一组。PFX 密码可作为各命令最后一个参数。

示例用户验证器显式信任根签发的合法用户并返回允许；实际宿主应将 `UserCertificateAuthentication.Validator` 接到自己的账户授权。可运行源码分别为 [SampleHttpsCertificateUser](../samples/TGateway.OpcUa.QuickStart/SampleHttpsCertificateUser.cs) 和 [TouchSocket 服务](../samples/TGateway.OpcUa.HttpsServer/Program.cs)。
