# Sessionless

无会话业务直接使用 AddressSpace、源生成服务、现有角色策略和方法处理器，不创建临时 Session。支持加密 TCP、HTTPS Binary、固定端点 Compact JSON 和 WebApi。缺省行为继续要求已激活 Session。

## TCP

在 `UaServer.Sessionless` 中显式配置 `UaTcpSessionlessOptions`。访问令牌放在零命名空间 String NodeId 中，服务器只在实际 UASC `SignAndEncrypt` 通道接受它；`Sign` 和 `None` 会在认证后端执行前返回 `BadSecurityModeInsufficient`。客户端创建传输时也执行相同预检。应用证书、信任和安全策略的配置沿用[端点选择](endpoint-selection.md)和[授权](authorization.md)。

```csharp
await using var server = new UaServer(applicationUri)
{
    Security = serverSecurity,
    Sessionless = new()
    {
        ValidateAccessToken = ValidateDeploymentTokenAsync,
        MaximumPendingRequests = 64,
        MaximumPendingRequestsPerChannel = 16
    }
};
await server.StartAsync(endpointUrl, cancellationToken);

await using var client = new UaClient { Security = clientSecurity };
await client.ConnectAsync(endpointUrl, cancellationToken);
var service = client.CreateSessionlessTransport(new UaNodeId(accessToken));
var response = await service.ReadAsync(new ReadRequest
{
    NodesToRead = new[] { new ReadValueId
    {
        NodeId = new UaNodeId("Temperature", 1),
        AttributeId = UaAttributeIds.Value
    } }
}, cancellationToken);
```

这些安全对象和令牌验证函数由宿主提供；`ApplicationUri` 必须与应用证书 SAN 一致。`CreateSessionlessTransport()` 的空凭据只在服务器明确启用 `Sessionless.AllowAnonymous` 时有效；安全服务器继续要求可信应用通道，不能从其 `None` 发现通道进入业务。匿名端点可使用 `None`，同样需要明确开启。无效令牌、未知 Session 身份和身份后端失败不会降级为匿名。

同一通道可以同时使用多个固定凭据的传输和普通 Session。每个请求独立保存主体、到期和角色上下文，方法的 `SessionId`、用户 `SessionToken` 及应用 URI 为空，不能取得受信应用角色或借用普通 Session 的权限、诊断和续点。凭据失效只拒绝该请求；异步业务结束及响应发送前仍检查原身份。两层限额从认证之前持续占用到完整响应结束，超额返回 `BadServerTooBusy`，不排队；失败、期限和停止均归还容量。

返回的 `IUaServiceTransport` 绑定原物理通道和凭据，复用生成的服务与正常 UASC 续期；调用方负责关闭 `UaClient`。它不会创建 Session、自动重连或重放业务。原通道关闭后，旧传输不能继续使用。无会话的本地取消只结束本地等待，不发送依赖 Session 所有权的远端 `Cancel`；远端按原 `RequestHeader.TimeoutHint`、通道关闭或服务器停止取消。已开始的写入和方法可能已经产生副作用，调用方应使用自己的业务关联与结果查询。

可运行加密闭环：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki E:/path/to/new-sessionless-pki
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- tcp-sessionless-roundtrip opc.tcp://127.0.0.1:48491/sessionless SignAndEncrypt E:/path/to/new-sessionless-pki
```

[SampleTcpSessionless.cs](../samples/TGateway.OpcUa.QuickStart/SampleTcpSessionless.cs) 在当前进程生成一次性凭据，验证无 Session 读写、真实通道续期和普通 Session 共存。生产部署应接入自己的令牌校验和凭据生命周期。

## HTTPS 与 WebApi

只在可信 HTTPS 宿主配置 `UaHttpsServerTransportOptions.Sessionless` 后启用。匿名还需同时满足 `Sessionless.AllowAnonymous` 和入口 `AllowAnonymous`。访问令牌放在 `RequestHeader.AuthenticationToken` 的零命名空间 String NodeId 中；宿主通过 `ValidateAccessToken` 验证它，返回 `UaSessionlessIdentity`，包含实际认证种类、稳定主体和准确到期时刻。库不签发令牌，也不内置密码、JWT 密钥或认证服务器。

```csharp
var transport = await server.CreateHttpsTransportAsync(endpointUrl, new()
{
    Sessionless = new()
    {
        ValidateAccessToken = ValidateDeploymentTokenAsync,
        MaximumPendingRequests = 64,
        MaximumPendingRequestsPerPeer = 16
    }
});
```

`ValidateDeploymentTokenAsync` 是部署自己实现的凭据校验函数，签名为 `ValueTask<UaSessionlessIdentity?> (string, CancellationToken)`。返回空值表示拒绝访问令牌；普通后端异常转换为 `BadIdentityTokenRejected`。过期证明返回 `BadIdentityTokenInvalid`，异步操作结束和发送前仍会检查有效期。正文令牌最多 16,384 个 UTF16 字符。用户名、证书或颁发令牌身份可作为已验证主体；匿名身份由入口选项决定。

客户端可直接创建 `UaHttpsTransport`，通过 `UaHttpsTransportOptions.AuthenticationToken = new UaNodeId(accessToken)` 固定凭据，调用源生成 Read/Write 等入口。使用 WebApi 时，TouchSocket 处理器和协议传输都需选择 `UaHttpServiceMapping.WebApi`，并提供部署真实的 `UaTextEncodingContext`；完整配置见 [WebApi](webapi.md)。客户端不会自动重发具有副作用的业务。

HTTP Bearer、平台身份或其他上游认证通过 `new UaHttpsEndpoint(transport, identityProvider)` 接入。`UaHttpsIdentityProvider` 获得真实 TouchSocket 连接、当前 HTTP 上下文和总期限令牌；必须验证实际凭据。无上游凭据时返回空值，存在但无效的凭据应抛出 `UaException(BadIdentityTokenRejected, ...)`，避免将认证失败解释为没有身份。不可直接信任 `X-User`、自述角色或转发头。核心宿主适配可传 `UaHttpsRequestContext`，来源地址须来自可信连接。

上游和正文凭据同时存在时，两者独立验证，身份种类和主体必须完全一致，采用较早的到期时间；冲突返回 `BadIdentityChangeNotSupported`。GUID、Opaque、非零命名空间和其他不合法 Token 不能触发认证回退。已有 Session 仍走原激活及原 TLS 叶绑定，不能通过 HTTP 上游证明替换其身份。

认证提供者、业务和响应发送共同占用入口全局及真实来源地址两层限额，超额返回 `BadServerTooBusy`，不排队也不调用认证提供者。地址最后一个请求退出时移除索引。正文、认证、业务和发送共用 `OperationTimeout`；取消、失败和停机均归还原请求预算，停机取消并排空在途认证。

无会话主体沿用当前角色规则和方法 `User`，SessionId/SessionToken 为空，不伪造应用 URI 或授予受信应用角色。TLS 满足签名和加密限制，`SessionRequired` 仍拒绝；显式 mTLS 入口继续要求实际 TLS 客户端叶及当前信任校验。历史更新使用已验证主体作为作者。

允许 Read、Write、HistoryRead、HistoryUpdate、Call、Browse、BrowseNext、Translate 和原消息入口的 NodeManagement；Query 沿现有调度器返回不支持。订阅、注册节点和 Cancel 等依赖 Session 的操作返回 `BadServiceUnsupported`。WebApi 八路由子集只公开规范列出的八项，完整 28 路由仍是缺省值。

无会话请求不保留跨请求续点。Browse 或 HistoryRead 需要分页时返回 `BadNoContinuationPoints`；历史 provider 的快照在本次请求结束前释放，不能消费其他 Session 的续点。完整读取与路径转换正常工作，确需持续游标或订阅时使用普通 Session。

独立示例：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.HttpsServer -c Release -f net10.0 -- webapi-sessionless https://localhost:48443/ua/api E:/path/to/server.pfx
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- webapi-sessionless https://localhost:48443/ua/api E:/path/to/test-root.der
```

服务器显式允许示例节点匿名读写并公开八路由详细文档。客户端直接读取 `ns=1;s=HttpsSampleValue`，加一写入并回读，不执行发现或创建 Session。TLS 根只作用于当前进程，Ctrl+C 正常排空服务器。真实 TLS、认证、权限和生命周期的验证范围。
