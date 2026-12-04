# HTTPS 应用身份和 mTLS

HTTPS Binary 的显式应用安全已接入 `UaHttpsClient`、`UaHttpsServerTransport` 和 TouchSocket 客户端/服务端。当前支持五条经典 RSA、四条经典 ECC、两条 RSA-DH 和八条 ECC AEAD 策略的 `Sign`、`SignAndEncrypt` 端点；整套应用密码计划须受当前平台支持。匿名、加密用户名、独立 X.509 用户证书共用原应用签名和源生成服务。TLS 处理消息传输保护，应用签名证明会话双方持有各自应用私钥。

服务器通过 `UaHttpsServerTransportOptions.RequireClientCertificate = true` 显式开启。必须同时配置 `UaServer.Security`。默认 None/TLS 行为保持原配置；发现服务允许没有客户端证书，业务必须使用精确的安全策略内容头。

## 身份绑定

`UaHttpsService` 在真实TLS回调中把 `SslStream` 绑定到唯一 `UaHttpsSessionClient`，该连接的 `TlsClientCertificate` 只在验证成功后保存公共叶。经典策略要求 CreateSession 的客户端应用链首叶等于该叶；增强策略分别处理 TLS 叶与 UA 应用链。应用 URI 必须匹配应用证书 SAN，再用服务器当前显式信任验证完整链。CreateSession/ActivateSession 按所选策略签验精确证明与新鲜挑战。用户名按广告策略加密；ECC 使用已有签名临时密钥合同。X.509 用户证书分别校验私钥证明、独立信任与账户回调。

每个后继业务、Cancel、Close 和重新激活都绑定原 TLS 叶。HTTP 池换连接不会改变 Session；另一个同样受信、甚至具有相同 ApplicationUri 的证书也不能借用 Token。None/TLS 自述应用 URI 不授予应用角色；mTLS 应用角色使用真实 HTTPS 地址、策略和已证明的应用 URI。

在线 TrustList 提交后，下一个业务重新验证原完整链；信任拒绝不消费或替换会话身份。应用证书轮换后原应用证明会话返回 `BadSessionClosed`，客户端退休原状态，新客户端须明确固定新服务器叶。普通业务只比较原叶、身份代次和不可变信任快照，创建/激活才复制私钥和解析证书；成本纳入全量性能清单。

其它 HTTP 宿主使用 `ProcessAsync(..., tlsClientCertificate, cancellationToken)` 重载，参数只能来自可信的真实 TLS 连接。HTTP 头、正文证书或未经信任的代理转发值不能充当 TLS 身份来源。宿主拥有 TLS 监听器、服务器 TLS 证书、HttpClient 和连接池。

## 客户端配置

```csharp
using System;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using TGateway.OpcUa;

/// <summary>宿主已配置可信TLS及同一客户端叶，UA客户端额外固定服务器应用与自己的签名私钥。</summary>
static async Task OpenAsync(Uri endpoint, HttpClient http, X509Certificate2 application,
    ReadOnlyMemory<byte> serverChain, UaCertificateValidator trust, CancellationToken token)
{
    await using var client = new UaHttpsClient(endpoint, http, new()
    {
        ApplicationUri = "urn:example:client",
        Security = new()
        {
            ApplicationCertificate = application,
            ServerCertificate = serverChain,
            ServerApplicationUri = "urn:example:server",
            CertificateValidator = trust,
            SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256
        }
    });
    await client.OpenSessionAsync(token);
    await client.CloseSessionAsync(token);
}
```

`UaHttpsClientOptions.Security` 使用已有 `UaClientSecurityOptions`，构造固定应用私钥句柄、链、服务器 URI 与信任目标。经典策略的宿主必须在实际 TLS 握手发送相同客户端叶；增强策略的 TLS 叶按下述配置单独固定。调用方之后释放证书不破坏自有快照，释放客户端不影响宿主 HttpClient。

`CertificateIdentity = new UaUserCertificateIdentity { Certificate = userCertificate }` 选择独立用户身份，和 `UserIdentity` 互斥。用户私钥句柄也由构造快照单独拥有。未选用户时使用端点明确广告的匿名策略；显式 Security 的策略自动用于内容头，冲突配置在 HTTP 前拒绝。

`ReactivateSessionAsync` 自动使用原会话最新挑战重新签署应用及用户证明，保留原 Session 和 Token；用户名重载可使用本次新密码。并发激活、拒绝后重试、坏成功证明、通信结果未知及释放按[会话合同](https-client.md#用户名与重新激活)处理。

显式应用配置的 `SecurityMode` 可选择 `Sign` 或 `SignAndEncrypt`，客户端选项须与服务器广告准确一致。TLS在两种模式下都保护完整消息；角色端点规则仍按实际UA模式匹配，不能互换。[None/TLS 独立证书用户](https-certificate-users.md)的用户签名策略独立于 None 端点及服务器应用证书算法，无需客户端应用私钥或 TLS 客户端证书。附加 HTTPS/UserToken 证书配置组及其它 HTTP/JSON/OpenAPI/WSS 映射仍需完成。

## 增强策略的 TLS 双叶

服务器在 `CreateHttpsTransportAsync` 的选项中同时配置 `RequireClientCertificate = true` 和 `TlsServerCertificate = tlsServer.RawDataMemory`。后者必须是宿主监听器实际选择的服务器 TLS 单叶 DER，不能传完整链；入口构造时有界复制，不持有私钥。该入口固定 TLS 服务器叶，更换叶证书需要建立新传输入口和新会话；当前不支持一个入口动态切换 SNI 叶。

客户端创建 `new UaHttpsTlsBinding(endpoint, tlsServer, tlsClient)`，将同一对象的 `ValidateServerCertificate` 接入借用的同一个 `HttpClient` 的 TLS 验证回调，并设置 `UaHttpsClientOptions.TlsBinding`。宿主还须实际发送 `tlsClient`。绑定只增加精确端点/主机及服务器叶检查，保留 BCL 原有链、用途和主机名验证结果；发现请求完成后，未观察到成功 TLS 回调就拒绝发送 CreateSession 和用户身份。

```csharp
var binding = new UaHttpsTlsBinding(endpoint, tlsServer, tlsClient);
using var handler = new TGateway.OpcUa.Https.UaTouchSocketHttpHandler(endpoint, new()
{
    ClientCertificate = tlsClient,
    ServerCertificateValidation = binding.ValidateServerCertificate
});
using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
await using var client = new UaHttpsClient(endpoint, http, new()
{
    ApplicationUri = "urn:example:client",
    TlsBinding = binding,
    Security = new()
    {
        ApplicationCertificate = application,
        ServerCertificate = serverApplicationChain,
        ServerApplicationUri = "urn:example:server",
        CertificateValidator = applicationTrust,
        SecurityPolicyUri = UaSecurityPolicies.RSA_DH_AesGcm
    }
});
await client.OpenSessionAsync(token);
```

上例使用系统 TLS 信任；本地测试根通过 `UaTouchSocketHttpOptions.TrustedRoot` 显式配置，仍保留主机、用途及有效期验证。`tlsClient`、`tlsServer`、双方 UA 应用证书及用户证书可以各不相同；TLS 双叶固定副本只用于通道绑定，应用和用户私钥继续分别签名。回调必须属于该处理器的真实 TLS 握手，不能由宿主手工调用来冒充验证。

冻结官方实现的 HTTPS `ChannelThumbprint` 为空；本实现不伪造 UASC 摘要。令 `H` 为策略 SHA256 或 SHA384，三个证明分别为：

| 角色 | 精确签名输入 |
| --- | --- |
| 服务器 | `ClientNonce | H(TLS服务器叶) | H(TLS客户端叶) | ServerNonce` |
| 客户端应用 | `ServerNonce | H(UA服务器应用叶) | H(TLS服务器叶) | H(TLS客户端叶) | ClientNonce` |
| 证书用户 | `ServerNonce | H(UA服务器应用叶) | H(TLS服务器叶) | H(UA客户端应用叶) | H(TLS客户端叶) | ClientNonce` |

三个证明的用途不能互换；重新激活始终消费最新挑战。原 Token 仍绑定实际 TLS 客户端叶，另一受信客户端不能盗用。

## 可运行例子

证书 SAN 中服务器 URI 为 `urn:TGateway.OpcUa:HttpsSample`，客户端 URI 为 `urn:TGateway.OpcUa:HttpsSampleClient`；服务器叶同时具备服务器用途、签名和 RSA 封装用途，客户端叶具有客户端用途和相应应用私钥。以下示例使用显式本地根，示例不读取 CRL；完整撤销列表由生产宿主在验证器中配置。

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.HttpsServer -c Release -f net10.0 -- mutual-tls https://localhost:48443/ua/binary E:/path/server.pfx E:/path/root.der
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- https-mutual-session https://localhost:48443/ua/binary E:/path/client.pfx E:/path/server.der E:/path/root.der
```

PFX 密码可作为各命令最后参数。客户端自动创建、验证和激活应用，实际读取 `ns=1;s=HttpsSampleValue`，重新激活并核对原 Session/Token 和句柄，再加一写入并读回，最后关闭并确认旧句柄拒绝；服务器 Ctrl+C 正常排空。原 None/TLS 命令继续可运行。

增强策略例子共用这组显式证书文件，将服务模式替换为 `enhanced-tls`、客户端模式替换为 `https-enhanced-session`：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.HttpsServer -c Release -f net10.0 -- enhanced-tls https://localhost:48443/ua/binary E:/path/server.pfx E:/path/root.der
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- https-enhanced-session https://localhost:48443/ua/binary E:/path/client.pfx E:/path/server.der E:/path/root.der
```

使用Sign模式时，经典服务/客户端命令分别为`sign-tls`和`https-sign-session`；增强命令分别为`enhanced-sign-tls`和`https-enhanced-sign-session`。其余参数、TLS和应用证书要求相同，客户端额外打印实际`Sign`模式并核对准确广告。
