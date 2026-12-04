# TouchSocket 原生 WebSocket

WebSocket 位于可选项目 `TGateway.OpcUa.Https`，目标为 `net10.0`，依赖 `TouchSocket.Http 4.3.11`。TLS、HTTP 升级、帧编码与解析、方向掩码和实际收发均使用 TouchSocket 原生 API。驱动在同一读管线上检查分配前限额，负责 UA 消息边界、服务关联和生命周期。客户端不创建 `HttpClient` 或额外 TCP 连接。

| 子协议 | 正文与安全 | 客户端 | 服务端入口 |
| --- | --- | --- | --- |
| `opcua+uacp` | Binary，每条完整 WS 消息为一个 UACP 块；保留 HEL、UASC、应用安全与 Session | `UaClient.ConnectWebSocketAsync` | `UaWebSocketEndpoint.CreateAsync` |
| `opcua+uajson` | 现代 Compact JSON 文本，TLS / None；客户端每个请求拥有一条连接 | `UaWebSocketJsonClient`、`UaWebSocketJsonTransport` | `UaWebSocketJsonEndpoint.CreateAsync` |
| `opcua+openapi` | 现代 Compact JSON 文本，TLS / None；一个连接按 RequestHandle 多路复用 | 同上，显式指定 `OpenApiSubProtocol` | 同上，指定准确子协议 |

地址支持 `wss://` 与 `opc.wss://`，缺省端口为 443，不能包含用户信息或片段。路径与查询须匹配配置，匹配遵循 TouchSocket 已解码的 HTTP 请求目标。每个 UA 服务器实例发布一种实际 profile，客户端检查升级响应准确确认的子协议。升级不接受压缩扩展或请求正文。

## 原生宿主与客户端

JSON 服务器使用下面的入口；`tlsCertificate` 和 `token` 由宿主提供。替换为 `OpenApiSubProtocol` 可选择 OpenAPI；UACP 改用 `UaWebSocketEndpoint.CreateAsync`，并在创建入口前配置需要的 `server.Security`。

```csharp
using System.Net;
using TGateway.OpcUa;
using TGateway.OpcUa.Https;
using TouchSocket.Core;

const string endpoint = "wss://localhost:48495/ua";
await using var server = new UaServer("urn:example:server");
await using var entry = await UaWebSocketJsonEndpoint.CreateAsync(server, endpoint,
    new() { SubProtocol = UaWebSocketProfiles.UaJsonSubProtocol });
using var service = new UaHttpsService(tlsCertificate);
await service.SetupAsync(service.CreateConfiguration(new(new IPEndPoint(IPAddress.Loopback, 48495).ToString()))
    .ConfigurePlugins(plugins => plugins.Add(entry)));
await service.StartAsync(token);
```

注册时保留 `entry` 的具体入口类型。TouchSocket 的 `Add<TPlugin>` 按 `typeof(TPlugin)` 登记事件；将入口保存为 `PluginBase` 后注册会遗漏 HTTP 升级处理器。

UACP 使用原源生成服务和会话 API。TLS 根与 UA 应用身份分别配置：

```csharp
await using var client = new UaClient();
await client.ConnectWebSocketAsync(endpoint, new() { TrustedRoot = rootCertificate }, token);
await client.OpenSessionAsync(token);
var response = await client.ReadAsync(readRequest, token);
```

JSON 客户端须提供服务器实际 NamespaceArray / ServerArray 的 `UaTextEncodingContext`，不能猜测目录。普通服务、挂起 Publish、Republish、复杂类型和会话消费者复用原消息核心：

```csharp
await using var client = new UaWebSocketJsonClient(endpoint,
    new() { Transport = new() { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = context } },
    new() { TrustedRoot = rootCertificate }, UaWebSocketProfiles.OpenApiSubProtocol);
await client.OpenSessionAsync(token);
var captured = client.CaptureSession();
var response = await captured.ReadAsync(readRequest, token);
await client.ReactivateSessionAsync(token);
await client.CloseSessionAsync(token);
```

JSON 根字段为 `UaTypeId` 与内联服务字段，不额外包装 `Body`。固定 Token 或无会话调用用 `UaWebSocketJsonTransport`；服务端须显式启用对应 Sessionless 策略。

OpenAPI 支持 `opcua+openapi+<token>` 升级，客户端以 `bearerToken` 参数传入。服务端须配置 `BearerValidator` 和对应的 Sessionless 身份策略，返回经过验证的 `UaSessionlessIdentity` 及准确 `ExpiresAt`。拒绝或已到期凭据在 101 前失败；在线凭据到期会取消本连接在途业务并关闭连接。普通 OpenAPI 也可通过可信宿主 `UaHttpsIdentityProvider` 提供身份；UAJSON 不接收升级身份提供者。

`TrustedRoot` 保留主机名、用途和有效期验证，附加回调只能收紧基础验证。`ClientCertificate` 是可选 TLS 客户端叶；UACP 应用身份独立使用 `UaClient.Security` / `UaServer.Security`。停止时先释放 UA 根并等待入口与业务退出，再 `service.StopAsync`、释放原生服务，最后释放借用证书。

## 反向 UACP WSS

服务器主动进行 TLS / WS 拨号，接受端仍为 UA Client，UA 请求方向不变。在客户端原生 TLS 宿主安装 `UaWebSocketEndpoint.CreateReverseAsync(listener, listenerUrl)`，其中 `listener` 为原 `UaReverseConnectListener`。宿主启动后先登记精确服务器身份等待，再由已启动的 UACP WSS 服务器连接：

```csharp
var accepting = client.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri,
    server.ApplicationUri, token).AsTask();
await using var outgoing = await server.ConnectReverseWebSocketAsync(listener.Endpoint!.AbsoluteUri,
    new() { TrustedRoot = listenerRoot }, cancellationToken: token);
await accepting;
await client.OpenSessionAsync(token);
```

`outgoing` 成功表示 RHE、HEL 与首次 OPN 完成。持续目标使用 `server.AddReverseWebSocketConnection(options, tls)`，复用原非重入调度、封顶退避和根停机目录。失败不重放写入或方法。断线后显式重新 `ConnectReverseAsync`，再用最新快照 `RecoverSessionAsync`；`ReconnectAsync` 不替代反向等待。反向入口仅用于 UACP。

## 限额与取消

`UaWebSocketEndpointOptions` 限制全部升级连接和初始握手，尚未发送 HEL / RHE 的连接也占容量。JSON 入口另限制每连接在途消息数及原始请求与等待发送响应的累计字节。编码中间缓冲和原生 TLS 管线另受各自消息、并发与背压预算约束；保留字节限额不是完整进程内存上限。

单帧声明长度在原生正文分配前拒绝，完整消息限制累积分片字节、片数及完整接收期限。Ping/Pong 不重置未完成消息期限，完整业务后的正常空闲不套用首消息超时。OpenAPI 满额以标准临时资源不足状态关闭，原逻辑 Session 可在后继连接继续使用。

UACP 沿用原取消语义。UAJSON 取消独占请求连接，服务端取消该连接业务；OpenAPI 完整提交后的本地取消退休原句柄，并在同一连接尝试有界标准 Cancel，迟到响应清零丢弃。取消不承诺回滚远端副作用，失败请求不重发。明确的 Session 失效退休原代次，物理连接重建不冒充新 Session。

## 可执行示例

准备含 `localhost` / 回环 SAN 的 `tls.pfx` 和对应 `root.der`，在项目目录两个终端执行：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.HttpsServer -c Release -- wss-uacp wss://localhost:48495/ua <tls.pfx>
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -- wss-uacp-client wss://localhost:48495/ua <root.der>
```

分别替换为 `wss-json` / `wss-json-client` 或 `wss-openapi` / `wss-openapi-client` 可运行其它映射。每次重启服务器恢复初值；客户端校验 42→43、再读取、关闭和旧捕获拒绝，JSON 还校验原会话再激活。成功返回零，服务器用 Ctrl+C 排空；重定向输入时写入一行或关闭输入也会正常停止。

反向示例在有限期限内启动两个真实 TLS 入口，校验断线后恢复原 Session 和已写值：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -- wss-reverse-roundtrip wss://localhost:48495/ua wss://localhost:48496/reverse <tls.pfx> <root.der>
```

源码见 [SampleWebSocket](../samples/TGateway.OpcUa.QuickStart/SampleWebSocket.cs)、[SampleWebSocketReverse](../samples/TGateway.OpcUa.QuickStart/SampleWebSocketReverse.cs) 和 [独立 TLS 服务器](../samples/TGateway.OpcUa.HttpsServer/Program.cs)。
