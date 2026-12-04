# HTTPS 托管会话客户端

`UaHttpsClient` 在宿主拥有的可信 TLS 和 `HttpClient` 消息管线上管理 HTTPS Binary/Compact JSON Session。正式网络承载使用 `UaTouchSocketHttpHandler`，实际TCP/TLS/HTTP均由TouchSocket执行。发现、创建、激活和全部业务复用源生成模型及 `UaServices`；不执行 UASC，不依赖网关，不使用运行时反射生成类型。

当前完成 `SecurityPolicy=None` 的匿名/用户名 TLS 映射，以及显式经典 RSA/ECC、十条增强策略的 mTLS 应用签名和独立证书用户，配置及可运行例子见 [应用安全](https-application-security.md)。增强策略使用宿主真实 TLS 回调确认的通道双叶，允许 TLS 与 UA 应用证书分别配置。其余映射继续实现。

[None/TLS 独立证书用户](https-certificate-users.md)使用 `CertificateIdentity` 和 `CertificateUserSecurity`，支持十九条签名策略及独立 RSA/ECC 用户。客户端固定服务器应用身份和信任，无需客户端应用或 TLS 私钥；用户证明只在创建/再激活时生成，普通业务沿原会话执行。

显式应用安全准确支持`Sign`及`SignAndEncrypt`，以`UaClientSecurityOptions.SecurityMode`选择；发现广告和角色端点规则保留实际模式，错模式在发送CreateSession或用户身份前拒绝。TLS在两种模式下都提供消息加密。

## 基本使用

```csharp
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TGateway.OpcUa;
using TGateway.OpcUa.Https;
using TGateway.OpcUa.Protocol;

/// <summary>宿主负责可信TLS，客户端负责认证Token，业务请求无需手动填认证头。</summary>
static async Task<UaDataValue> ReadAsync(Uri endpoint, UaNodeId nodeId, CancellationToken token)
{
    using var handler = new UaTouchSocketHttpHandler(endpoint);
    using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    await using var client = new UaHttpsClient(endpoint, http, new()
    {
        ApplicationUri = "urn:example:opcua:https:client",
        RequestedSessionTimeout = 60000,
        Transport = new() { MaximumPendingRequests = 32 }
    });
    await client.OpenSessionAsync(token);
    var response = await client.ReadAsync(new ReadRequest
    {
        NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
    }, token);
    await client.CloseSessionAsync(token);
    if (response.Results is not { Length: 1 }) throw new InvalidOperationException("An exact single-node response is required.");
    return response.Results[0];
}
```

业务逐项状态仍由调用方处理，HTTP 成功和成功服务包络不保证每个 Read/Write/Call 结果成功。共享请求的业务字段须保持稳定；客户端只为每次编码生成独占认证、句柄和时间头，不修改调用方请求或头。

`GetEndpoints`/`FindServers` 等发现服务在未打开 Session 时也可用，并清除外部请求自带的认证身份。`OpenSessionAsync` 比较发现与 CreateSession 返回的实际地址、传输 Profile、显式选定的模式/策略、用户策略及应用 URI；mTLS 还核对固定服务器叶和签名，不根据远端广告改拨另一个 URL。泛型 `CreateSession` 要求使用托管入口，防止产生无人管理的会话；UASC 服务明确返回 `BadServiceUnsupported`。

## 用户名与重新激活

`UaHttpsClientOptions.UserIdentity` 使用现有 `UaUserNameIdentity`。构造时复制 UTF-8 密码和语言数组，原缓冲继续归调用方；密码副本在客户端全部操作退出后清零。None/TLS用户名使用端点明确广告的 None 用户策略；显式 mTLS 使用所选应用策略加密用户名。None/TLS自述 ApplicationUri 不作为客户端应用证明。

`SessionActivationStatus` 保留 `GoodPasswordChangeRequired`；普通账户不自动要求首次改密。配置为 `MustChangePassword` 的账户可通过 `UaUserManagementClient.ChangePasswordAsync` 改密，再调用 `ReactivateSessionAsync(newIdentity, token)` 更新原会话授权和成功状态。客户端根据最近成功的服务器挑战自动生成应用签名、加密用户名或独立用户证书签名；ECC 用户名使用经过验证的后继签名临时公钥。

```csharp
await client.ReactivateSessionAsync(token);
await client.ReactivateSessionAsync(new UaUserNameIdentity
{
    UserName = "operator",
    PasswordUtf8 = newPasswordUtf8
}, token);
```

无身份参数时继续使用构造时固定的身份。用户名重载仅适用于原本配置了用户名的客户端，可更换本次用户名或密码；输入在第一个异步等待前复制，结束清零，不修改调用方缓冲，也不替换构造时的初始密码。之后重新建立会话仍使用初始配置，需要新密码时创建配置了新身份的客户端。匿名和证书用户通过无身份参数入口重新证明原身份，不隐式切换身份类型。

成功后保持原 SessionId、Token、`CaptureSession()` 句柄和类型缓存。两个并发重新激活串行消费最新挑战；Nonce、ECC 公钥及公开返回响应分别拥有自己的数组，调用方修改返回值不影响后继证明。泛型 `ActivateSessionAsync` 仍可接收调用方自己签署的请求，并沿同一个生命周期门验证、更新响应；不自动重签外部请求，排队前签署的旧挑战可能被服务器拒绝。外部请求和 Token 的内存继续归调用方。

## 原会话与失效

每次完整激活发布独立的逻辑会话状态和固定 Token 传输，`AuthenticationToken`、`SessionId`、`RevisedSessionTimeout` 只反映当前活动状态。`CaptureSession()` 固定多步骤操作的原会话，关闭或切换后返回 `BadSessionClosed`，不会借用后继身份。

临时文件便利客户端自动捕获原会话；ComplexTypes 装载器在真正发布、关闭或失效时清空模型代次；通知流在会话变化后不推进旧游标，也不向新会话发送旧确认。普通 HTTP/TLS 连接重建或单次通信错误不会触发这些逻辑失效。

明确的 `BadSessionClosed`/`BadSessionIdInvalid` 只退休该请求捕获的原状态，迟到旧请求不能清除后继。普通业务的通信故障、请求超时及调用方取消保留活动会话。重新激活在等待门时取消同样保留原会话；明确的身份拒绝保留原身份和挑战，正确身份可重试。激活一旦交给传输，通信中断、取消或损坏成功证明可能已改变远端身份，因此退休本地认证，后继 Open 先清理已知旧 Token。不自动建立新 Session，不重放 Write/Call 或 Activate；本地失败也不表示远端已提交副作用回滚。

## 容量、期限及释放

全局 `MaximumPendingRequests` 包含发现、业务和生命周期门等待者，满额立即拒绝。Open 的一个总预算覆盖门等待、发现、创建及激活；重新激活和 Close 同样使用完整操作预算，泛型请求保留更短的正数 `TimeoutHint`。调用方取消保留原令牌；内部期限映射 `BadRequestTimeout`，停止映射 `BadConnectionClosed`。必须等待已开始的 HTTP 操作真实退出，不能以提前返回冒充排空。

关闭先退休本地状态并排空原传输，再发送远端 CloseSession。关闭未确认或激活失败时，剩余预算内尽力清理；已耗尽预算则保留一个待清理 Token，后继 Open 必须先完成清理。清理失败会阻止不断创建新 Session，避免无界积累远端状态。Dispose 取消并排空全部已准入操作，再在有限操作预算内清理活动和已知待清理 Token。若服务端已创建会话但通信中断使客户端从未收到 Token，客户端无法猜测身份，只能由远端闲置期限回收。

重复 Close 在无活动会话时不发请求；重复 Dispose 等待同一个完整释放任务。传输、密码和生命周期资源由客户端拥有，`HttpClient`、TLS handler、信任、代理及连接池继续归宿主；两个托管客户端可以借用同一个 HttpClient。宿主应显式配置重定向及证书信任，不能用接受任意证书替代 TLS 验证。

## 可运行例子

先运行 [TouchSocket 服务器](../samples/TGateway.OpcUa.HttpsServer/README.md)，再执行：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- https-managed-session https://localhost:48443/ua/binary E:/path/to/test-root.der
```

例子托管创建和激活，读取 `ns=1;s=HttpsSampleValue`，重新激活并核对原 Session/Token 与捕获句柄，再加一写入并回读、关闭后验证旧会话句柄拒绝。`https-mutual-session` 共用同一流程并签署真实 mTLS 应用证明，`https-enhanced-session` 另以 `RSA_DH_AesGcm` 绑定真实 TLS 双叶。系统已信任证书时省略最后参数；显式测试根只影响该客户端，不安装系统证书。原 `https-session` 显式 Token 例子继续保留。

性能成本登记在，当前没有优于官方的性能或内存结论。
