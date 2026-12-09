# 端点选择与多地址发现

`UaEndpointSelector` 提供直接广告选择和多发现地址查询，复用现有 Foundation 客户端与源生成 GetEndpoints。现有 `UaClient` 的默认配置不变；选择结果不授予证书信任，也不会自动发送用户凭据。

## 显式选择

```csharp
var selected = UaEndpointSelector.Select(discoveryUrl, response.Endpoints,
    new UaEndpointSelectionOptions
    {
        SecurityPolicies = new[]
        {
            UaSecurityPolicies.Aes256_Sha256_RsaPss,
            UaSecurityPolicies.Basic256Sha256
        },
        SecurityModes = new[] { MessageSecurityMode.SignAndEncrypt },
        UserTokenType = UserTokenType.UserName,
        ServerApplicationUri = "urn:factory:server"
    });
```

没有匹配广告时 `Select` 返回空。默认仅接受三种现代 RSA 和 SignAndEncrypt；None 须同时明确列入策略和模式，不会因为没有安全匹配项而自动降级。未知或本机无法执行的密码计划即使位于首选位置也不能胜出。策略能力来自现有源生成目录，通过密码计划的 `IsSupported` 合同判断，不按 ECC／RSA 的具体类型集中分支。

排序先比较策略数组位置，再比较同策略下的模式位置，再用广告 SecurityLevel 区分同等级候选，完全相同则保留原顺序。服务端自报的高 SecurityLevel 不能覆盖调用方的显式策略偏好。

只接受实际已接入的 `opc.tcp`／TCP Binary transport profile；同形 URL 的 OpenAPI、未知映射、缺少 profile、无端口、凭据、query／fragment 或不完整的服务器描述都不会成为候选。HTTP／HTTPS／WSS 的后继接入不能通过放宽这里的筛选伪称完成。

## 用户身份和快照

候选必须有实际可用的目标身份策略及非空 PolicyId。匿名不要求用户密码算法；用户名和证书身份默认要求受保护通道。用户名 None 用户策略默认仅在 SignAndEncrypt 通道内允许，证书身份不能选择 None。空用户策略 URI 继承通道策略，未实现或本机不可用的用户算法会被跳过。身份筛选与 `UaClient.OpenSessionAsync` 共用同一业务判断，选择后仍由实际握手和激活校验凭据。

需要在 None 通道使用用户名时，服务端、选择器和客户端分别显式开启 `AllowUnsecuredUserName`。该模式直接发送 UTF-8 密码；服务端仍须配置 `UserNameValidator` 或用户目录。三个选项默认都为 `false`，该选择不会允许 None 用户证书，也不改变 HTTPS 的独立配置。

```csharp
await using var server = new UaServer("urn:factory:server")
{
    AllowAnonymous = false,
    AllowUnsecuredUserName = true,
    UserNameValidator = ValidateUser
};
await server.StartAsync(endpoint, cancellationToken);

var selected = await UaEndpointSelector.DiscoverAsync(new[] { endpoint },
    new UaEndpointSelectionOptions
    {
        SecurityPolicies = new[] { UaSecurityPolicies.None },
        SecurityModes = new[] { MessageSecurityMode.None },
        UserTokenType = UserTokenType.UserName,
        AllowUnsecuredUserName = true
    }, cancellationToken);

await using var client = new UaClient
{
    AllowUnsecuredUserName = true,
    UserIdentity = credentials
};
await client.ConnectAsync(selected.ConnectUrl.AbsoluteUri, cancellationToken);
await client.OpenSessionAsync(cancellationToken);
```

`ValidateUser` 是宿主提供的 `UaUserNameValidator`，`credentials` 是宿主持有的 `UaUserNameIdentity`。密码缓冲由调用方拥有；在会话创建、恢复和重连期间保持可用。客户端只为本次激活创建独占令牌副本并在结束后清零。None 密码最多为 1024 个有效 UTF-8 字节，空密码是否有效由凭据验证器决定。

`UaServer.AllowAnonymous` 默认 `true`，同时控制 TCP 发现列表和实际匿名激活。设为 `false` 后，空身份或错误 PolicyId 不会回退为匿名。该选项也适用于安全 TCP 端点；HTTPS 使用 `UaHttpsServerTransportOptions.AllowAnonymous`。

返回的 `UaEndpointSelection` 分别保留：

| 属性 | 合同 |
| --- | --- |
| `DiscoveryUrl` | 提供当前广告的真实发现地址 |
| `ConnectUrl` | 后继客户端应使用的连接地址 |
| `Endpoint` | 独占证书、应用描述、发现 URL 和用户策略数组的广告快照 |
| `UserTokenPolicy` | 当前身份下选中的独占策略，同时属于快照中的身份数组 |

修改原始广告数组不会改变结果。默认完整保留广告 URL；`UseDiscoveryHost = true` 明确用发现地址的主机替换广告主机，保留广告端口及转义路径，同时保留原始广告描述。该选项不改变证书的应用 URI／主机验证要求，不能用它绕过信任。

## 多地址发现

```csharp
var selected = await UaEndpointSelector.DiscoverAsync(
    discoveryUrls,
    new UaEndpointSelectionOptions
    {
        ApplicationUri = clientApplicationUri,
        DiscoverySecurity = trustedDiscoverySecurity,
        ServerApplicationUri = expectedServerApplicationUri,
        LocaleIds = new[] { "zh-CN", "en-US" },
        OperationTimeout = 10000
    }, cancellationToken);
```

先固定全部地址和选项数组，再依次建立独立客户端；GetEndpoints 不创建 Session，认证 Token 为空，明确请求已实现的 TCP Binary profile。一个地址的握手和请求共享总预算，单位毫秒。发现安全配置复制公共证书链；本地私钥仍由调用方持有，须在整个发现操作完成前保持可用。

不匹配广告、服务失败和传输故障可进入下一显式地址；只重试无副作用的发现调用。全部失败时 `AggregateException.InnerExceptions` 按地址顺序保留每项实际错误，无匹配为 `BadNoMatch`，超时为 `BadTimeout`。非 Good 的服务结果（包括 `Uncertain`）不能产生成功选择。调用方取消直接结束操作，不再接入下一个地址；每个客户端在返回或继续前完整释放。

对选定广告建立实际业务连接时，继续显式配置 `UaClientSecurityOptions`、用户身份和信任验证。可使用 `selected.Endpoint` 的协议身份核对配置；广告证书不是受信根来源。

## 可执行例子

以下示例明确选择回环 None，执行 GetEndpoints 后继续完整 Session、批量读写、方法和运行时类型闭环：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- discover-client-roundtrip opc.tcp://127.0.0.1:48493/discovery
```

目标框架为 net10.0。已有示例服务器可运行 `discover-client <发现地址> [后继地址 ...]`，地址按给定顺序尝试；最终业务不符合示例模型时失败返回非零，不能只凭选出 URL 打印通过。
