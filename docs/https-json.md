# HTTPS Compact JSON

`UaHttpsTransportOptions.MessageEncoding = UaServiceMessageEncoding.Json` 与服务端同名选项固定现代 Compact JSON，媒体类型为 `application/opcua+uajson`，Profile 为 `http://opcfoundation.org/UA-Profile/Transport/https-uajson`。每条消息使用标准 `UaTypeId` 信封，源生成 `UaServices` 直接转换完整服务模型，不把 Binary 字节冒充 JSON。Verbose/RawData 仍是已有独立编解码模式，当前 HTTPS 映射固定 Compact。

JSON 端点使用 UA `None` 模式和真实 TLS；匿名、用户名及独立 X.509 用户均可用。显式 UA 应用 `Sign`/`SignAndEncrypt` 配置直接拒绝，不自动降级。独立用户支持已有十九种签名策略，TLS 与用户证书各自验证，见[证书用户](https-certificate-users.md)。

```csharp
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TGateway.OpcUa;
using TGateway.OpcUa.Https;
using TGateway.OpcUa.Protocol;

/// <summary>固定实际服务器的URI目录，所有网络I/O由TouchSocket执行，认证及服务模型继续使用共同运行时。</summary>
static async Task ReadAsync(Uri endpoint, UaTextEncodingContext context, CancellationToken token)
{
    using var handler = new UaTouchSocketHttpHandler(endpoint);
    using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    await using var client = new UaHttpsClient(endpoint, http, new()
    {
        Transport = new() { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = context }
    });
    await client.OpenSessionAsync(token);
    var result = await client.ReadAsync(new()
    {
        NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } }
    }, token);
    if (result.Results is not { Length: 1 } || result.Results[0].StatusCode != UaStatusCodes.Good)
        throw new InvalidOperationException("The JSON namespace read did not succeed.");
    await client.CloseSessionAsync(token);
}
```

客户端 `JsonContext` 是真实 NamespaceArray/ServerArray 和业务 codec 的不可变快照。服务器未显式配置时使用 AddressSpace 当前原子目录；业务结构通过 `new UaTextEncodingContext(namespaceUris, serverUris, modelCodecs: codecs)` 显式注册，再设置 `UaHttpsServerTransportOptions.JsonContext`。源生成模型和动态描述器均使用准确数据类型/编码身份；业务 class、Union、Int64/UInt64 极值和 ExtensionObject 保留类型及独占正文。Namespace 索引不能按经验猜测；目录改变后读取真实目录并创建新上下文，已有 Session 可以继续使用。

服务端和客户端共用原服务、方法、订阅及重传运行时。源生成普通服务直接使用 JSON 模型；显式使用原 Binary decoder 委托的泛型入口仍会执行该委托，通过临时 Binary 正文桥接并清零，计入最终性能成本。共享请求对象和 RequestHeader 不会被认证覆盖写回。

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.HttpsServer -c Release -f net10.0 -- json https://localhost:48443/ua/json E:/path/server.pfx
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- https-json-managed-session https://localhost:48443/ua/json E:/path/root.der
```

`https-json-client` 发现，`https-json-session` 显式会话，`https-json-managed-session` 托管会话。独立用户服务模式为 `json-certificate-user`、`json-enhanced-certificate-user`，客户端模式分别为 `https-json-certificate-user-session`、`https-json-enhanced-certificate-user-session`，参数与 Binary 证书用户例子一致。
