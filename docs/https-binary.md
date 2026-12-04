# HTTPS Binary 客户端传输

`UaHttpsTransport` 实现 Part6 HTTPS Binary 客户端映射，使用现有 `IUaServiceTransport` 和源生成 Binary 服务编解码。宿主提供并拥有 `HttpClient` 消息管线；`TGateway.OpcUa.Https` 的 `UaTouchSocketHttpHandler` 实际执行 TouchSocket 网络I/O、TLS及有界连接池。正文是标准 Binary 编码身份和服务结构，没有 UA TCP 消息头或 UASC 分块。

[HTTPS 服务端](https-server.md)使用 TouchSocket；[UaHttpsClient](https-client.md)提供托管会话、认证、原会话捕获和内建消费者失效。[应用安全](https-application-security.md)支持经典/增强 RSA/ECC mTLS 和独立证书用户，[Compact JSON](https-json.md)共用同一服务及会话。

## 使用

```csharp
using System;
using System.Net.Http;
using System.Threading;
using TGateway.OpcUa;
using TGateway.OpcUa.Https;
using TGateway.OpcUa.Protocol;

/// <summary>宿主拥有HTTP连接池，传输只取消和释放自己的在途请求。</summary>
static async System.Threading.Tasks.Task DiscoverAsync(Uri endpoint, CancellationToken token)
{
    using var handler = new UaTouchSocketHttpHandler(endpoint);
    using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    await using var transport = new UaHttpsTransport(endpoint, http, new()
    {
        OperationTimeout = TimeSpan.FromSeconds(10),
        MaximumPendingRequests = 32,
        Limits = new UaEncodingLimits(1024 * 1024, 256 * 1024)
    });
    var response = await transport.GetEndpointsAsync(new GetEndpointsRequest
    {
        EndpointUrl = endpoint.AbsoluteUri
    }, token);
    foreach (var discovered in response.Endpoints ?? [])
        Console.WriteLine(discovered.EndpointUrl);
}
```

`UaServices` 的源生成扩展方法可直接用于该传输，包括 Read/Write、Browse、Call、订阅和历史等服务；服务要求的已激活 Session 和服务端能力仍须真实存在。`OpenSecureChannel`/`CloseSecureChannel` 在 HTTP 提交前返回 `BadServiceUnsupported`；HTTPS 使用 TLS。

有会话服务在请求的 `RequestHeader.AuthenticationToken` 提供令牌；显式配置的 `UaHttpsTransportOptions.AuthenticationToken` 非空时覆盖每次编码的令牌，空值保留每请求令牌。传输不创建、激活、续期或切换 Session。原请求及头不被回写，共享请求的业务字段由调用方保持稳定。

请求保留原端点的路径及查询参数，单次 POST 使用 `application/octet-stream`。`SecurityPolicyUri` 默认 `None` 并省略 `OPCUA-SecurityPolicy`；显式的已实现策略写入该内容头，仍不产生 UASC 消息签名/加密。TLS 验证由宿主 HTTP handler 实施，UA 应用/用户证书验证另按 Session 服务执行。

借用客户端的自动重定向策略由宿主配置。示例关闭重定向；传输若观察到最终响应地址改变便拒绝结果，这个检查不能撤回 handler 已向重定向目标发送的请求。

## 配额和生命周期

期限取 `OperationTimeout` 与正数 `TimeoutHint` 的较小值，包含编码、发送、读取及完整解码。`TimeProvider` 提供 UTC 时间及期限定时器。宿主若设置更短的 `HttpClient.Timeout`，仍能提前结束发送/首部阶段。

达到 `MaximumPendingRequests` 立即返回 `BadTooManyOperations`，不建立等待队列。已知 `Content-Length` 在读取前检查，包含超出 32 位的长度；未知长度按有界倍增读取，精确上限后只探测一个额外字节。长度不符、截断、尾随字节、错误媒体类型、编码身份或请求句柄均拒绝。解码继续执行字段、数组、嵌套及近似分配预算；正文未超限也可能因模型成本返回 `BadEncodingLimitsExceeded`。

服务层错误抛出准确 UA 状态；逐项坏结果及品质、时标、诊断保留给调用方。ServiceFault 必须具有原句柄及 Bad 严重度。失败、取消和超时不自动重放；已提交 Write/Call 的本地取消不表示远端副作用已回滚。

调用方取消保留其取消令牌；期限结束返回 `BadRequestTimeout`；传输停止取消在途请求返回 `BadConnectionClosed`。HTTP 429/503 映射 `BadServerTooBusy`，401/403 映射 `BadUserAccessDenied`，413 映射 `BadRequestTooLarge`，408/504 映射 `BadRequestTimeout`，其它非成功状态映射 `BadUnknownResponse`。TLS 失败映射 `BadSecurityChecksFailed`，其它网络/流错误映射 `BadCommunicationError`。

本次编码独占的请求数组在调用结束后清理。响应池缓冲在增长和退出时清理可能写入区域，包含异常前写入但未报告的字节；返回模型拥有自己的可变正文副本。`DisposeAsync` 停止准入、取消自身请求并等待排空；重复释放共享完成任务。取消回调抛错时仍先排空再报告错误。共享 `HttpClient` 继续归宿主使用和释放。

## 可运行例子

[SampleHttpsBinary.cs](../samples/TGateway.OpcUa.QuickStart/SampleHttpsBinary.cs) 默认使用系统 TLS 信任，成功后列出实际发现端点：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- https-client https://localhost:48443/ua/binary
```

可选第三参数提供显式测试根 DER/PEM，只影响该客户端的自定义根链；主机名、用途及有效期仍由 TLS/BCL 校验。此离线测试模式关闭证书下载和撤销查询，部署时由宿主配置所需撤销策略，不安装系统证书：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- https-client https://localhost:48443/ua/binary E:/path/to/test-root.der
```
