# TouchSocket HTTPS 服务端

`UaServer.CreateHttpsTransportAsync` 初始化独立运行时并返回 `UaHttpsServerTransport`。项目 `TGateway.OpcUa.Https` 使用 `TouchSocket.Http 4.3.11`：`UaHttpsService` 拥有真实 HTTP/TLS 连接，`UaHttpsEndpoint` 作为原生 `IHttpPlugin` 处理 Binary 或 Compact JSON。库、示例和当前测试均不依赖 ASP.NET Core。

原始头部预算、重复字段、严格分块分帧及客户端连接池见[TouchSocket合同](https-touchsocket.md)；JSON及业务模型用法见[Compact JSON](https-json.md)。

HTTPS 与 TCP 使用同一源生成服务分派、AddressSpace、Session 目录、授权、订阅、历史、标准对象及审计。没有伪造的 `IClientChannel`、HEL/ACK 或 UASC 握手。当前一个 `UaServer` 选择一个 TCP 或外部 HTTPS 入口；创建 HTTPS 入口不会额外打开 TCP 监听。

显式`UaServerSecurityOptions.SecurityMode`可选`Sign`或`SignAndEncrypt`。端点广告、会话元数据和角色端点规则均保存准确模式；宿主TLS在两者下继续加密消息并绑定原客户端叶。

当前支持 `SecurityPolicy=None` 的匿名/用户名 TLS 映射、[None/TLS 独立证书用户](https-certificate-users.md)，以及显式经典/增强 RSA/ECC mTLS 应用签名和证书用户，详见 [应用安全](https-application-security.md)。匿名可显式禁用，用户名使用 `UserNameValidator` 或标准用户管理目录。[UaHttpsClient](https-client.md)提供托管会话、自动认证及原会话隔离。HTTP/JSON/OpenAPI/WSS 继续实现。

## 使用

```csharp
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using TGateway.OpcUa;
using TGateway.OpcUa.Https;
using TouchSocket.Core;

/// <summary>显式借用TLS证书并等待调用方停止，先排空UA业务，再停止所属TouchSocket监听。</summary>
static async System.Threading.Tasks.Task RunAsync(X509Certificate2 certificate, CancellationToken stopping)
{
    await using var server = new UaServer("urn:example:opcua:https");
    var transport = await server.CreateHttpsTransportAsync("https://localhost:48443/ua/binary");
    using var service = new UaHttpsService(certificate);
    await service.SetupAsync(service.CreateConfiguration("127.0.0.1:48443")
        .ConfigurePlugins(plugins => plugins.Add(new UaHttpsEndpoint(transport))));
    await service.StartAsync(stopping);
    try { await System.Threading.Tasks.Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, stopping); }
    catch (System.OperationCanceledException) when (stopping.IsCancellationRequested) { }
    finally
    {
        await transport.DisposeAsync();
        var result = await service.StopAsync();
        if (!result.IsSuccess) throw new System.InvalidOperationException(result.Message);
    }
}
```

完整网络宿主及 `https-session` 显式 Session 读写/关闭例子见 [TouchSocket 例子](../samples/TGateway.OpcUa.HttpsServer/README.md)。记录早期宿主候选；不能将其改写为当前 TouchSocket 的验证结果。入口在正文读取前检查真实 TLS、POST、完整路径和查询、固定媒体类型与单一安全策略头；不匹配返回 HTTP 400/405/404/415，不重定向。路径和查询使用 TouchSocket 解析后的完整 URL 与发布地址的 URI 解码值作序数比较，不按查询字典、Host 或消息内 EndpointUrl 选择入口。`X-Forwarded-Proto` 不能把明文监听变成 TLS 身份。

`ProcessAsync` 是共用的有界协议入口，当前网络宿主统一使用 TouchSocket。`UaHttpRequestStream` 直接调用请求的异步读取，不使用 `GetContentAsync` 整包缓存；响应在借用期间写入 TouchSocket 的发送管线。服务编解码仍来自源生成目录，不扫描程序集或运行时生成类型。

客户端 TLS 验证可由 `UaHttpsService` 的可选回调显式提供。宿主在 `NewClient` 的单连接执行上下文中关联实际 `SslStream`，验证允许后保存该次握手的公共 DER，绝不根据 HTTP 头、最近到达证书或其他连接推断。无客户端证书可允许发现；创建/激活/业务是否要求原叶继续由 UA 策略判断。服务器证书归调用方，须在服务停止后释放。

## Session 与身份

客户端可使用 `UaHttpsClient` 自动托管，或通过普通 CreateSession/ActivateSession/CloseSession 服务显式管理并传入认证令牌。Session 绑定逻辑 HTTPS 入口，HTTP 连接重用或新 TLS 连接不会代替会话激活，也不会退休已有 Session。并发 Session 分别保留认证、期限、续点、订阅及响应预算。当前宿主网络验证使用 HTTP/1.1，不将库中存在 HTTP/2 类型计为已经验证多路复用。

同一 Token 重新激活会退休原授权代次，旧异步结果发送前仍复核。闲置期限使用同一服务器单调时钟；错误凭据不能刷新期限。关闭或到期后旧令牌失效，不同服务器的令牌不能互换；HTTPS Session 不能迁移到无保护 TCP 通道。

None/TLS 用户名只接受广告的 `username`、空 EncryptionAlgorithm 和有限 UTF-8 密码字节。TLS 已加密整个消息，验证器只在同步回调期间借用密码。显式 mTLS 用户名使用选定应用策略的加密与挑战绑定，独立用户证书另验用户信任及签名。验证后清理独占密码副本和请求扩展正文，错误身份不替换原激活状态。标准用户管理目录的首次改密及受限身份沿用现有可选策略。

TLS 满足节点签名/加密传输限制，None/TLS 端点的 UA MessageSecurityMode 仍准确保留 None。TLS 服务器认证不能证明客户端自述的 ApplicationUri；应用角色规则和匿名订阅转移不会因此获得应用信任。显式 mTLS 应用通过链、URI、TLS 原叶及私钥证明后，按实际 HTTPS 端点和应用身份匹配角色。

## 配额、取消和停止

`MaximumPendingRequests` 包括正文上传、业务执行及响应发送，满额立即拒绝。`OperationTimeout` 覆盖完整 UA 操作；普通服务还沿用请求 TimeoutHint 及原服务期限。连接断开取消原请求，总期限返回 BadRequestTimeout，停止返回 BadConnectionClosed。响应尚未开始时 TouchSocket 插件将繁忙/关闭/期限映射为 503/503/504，已开始响应的故障中止本次连接。

Content-Length 在租用前检查，包含超过 32 位的长度；未知长度有界倍增，到上限额外探测一个字节。完整解码检查字段、数组、深度、近似分配预算、类型、截断、长度不符及尾随字节。错误正文能够读取公共头前缀时回显句柄，前缀也截断时使用零句柄。池缓冲清理包括异常前可能写入但未报告的区域。宿主流不由入口释放。

Session 响应预算只能收紧入口限额。服务级故障和逐项结果保持标准语义。响应独占数组写入发送管线后清零，客户端返回模型拥有自己的正文。前置拒绝、超限或取消导致正文没有读完时，发送完整响应后关闭传输，避免框架继续排空攻击者尚未完成的上传；正常请求保持连接可重用。发送失败只尝试一次，不重放业务；Write/Call 的本地失败不表示已提交副作用回滚。

跨请求 Cancel 同时比较原 Session 和 RequestHandle，取消不交叉取得其它请求的连接锁。Publish 继续使用原订阅调度和重传缓存，不阻塞其它请求。停止先拒绝准入及取消在途，再等待真实服务和发送退出；忽略取消的业务仍在运行时不会伪报排空。重复 Dispose 共用完成任务，排空后退休所属 Session。入口不释放网络宿主，服务器释放会停止入口。

当前每个请求建立独立服务上下文，Cancel 对有界活动集取快照。最终性能必须计入这些对象、锁、计时器、池增长/清理、TouchSocket、TLS、Foundation、握手上下文关联及全部依赖；尚无优于官方的性能或内存结论。
