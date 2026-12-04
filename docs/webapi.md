# TouchSocket WebApi 与 OpenAPI

`UaHttpServiceMapping.WebApi` 使用 Part 6 G.3 的 28 个标准服务路径、`application/json` 和 `https-uajson-openapi` Profile。网络由可选的 `TGateway.OpcUa.Https` 项目通过 TouchSocket 4.3.11 承载，核心仍是原来的 AddressSpace、Session、权限、订阅和源生成服务。运行时不扫描程序集，也不通过反射创建协议对象。

路由由 `ProtocolSchema.xml` 源生成；请求 BinaryEncodingId、请求 DataTypeId 和响应 DataTypeId 都使用同轮生成的具名常量。未知厂商服务不能自动进入公开路径，`TranslateBrowsePathsToNodeIds` 的标准路径是 `/translate`。服务路径大小写不敏感，部署基路径按原大小写匹配。

服务器初始化：

```csharp
using TGateway.OpcUa;
using TGateway.OpcUa.Https;

await using var server = new UaServer("urn:Example:OpcUa");
var transport = await server.CreateHttpsTransportAsync("https://localhost:48443/ua/api", new()
{
    MessageEncoding = UaServiceMessageEncoding.Json,
    ServiceMapping = UaHttpServiceMapping.WebApi,
    ExposeOpenApiDocument = true
});
```

随后将 `new UaHttpsEndpoint(transport)` 注册到 `UaHttpsService` 的插件集合；证书、监听及正常停止的完整例子在 [HttpsServer](../samples/TGateway.OpcUa.HttpsServer/Program.cs)。`ExposeOpenApiDocument` 默认关闭，显式启用后可 GET `/ua/api/openapi.json`。默认文档为 OpenAPI 3.0.3 的最小 object 正文；再设置 `IncludeOpenApiSchemas = true`，即可发布编译期生成的标准结构、枚举、继承字段和 Compact 内置类型 schemas。请求和响应引用实际组件，所有本地引用均可解析；服务错误由 `ResponseHeader.ServiceResult` 表达。服务器地址使用相对 `.`，不采信请求 Host 改写部署地址。

`WebApiServiceSet` 默认是 `AllServices`。显式配置 `Sessionless` 选项后，可将它设为 `UaWebApiServiceSet.Sessionless`，只公开 `/read`、`/write`、`/historyread`、`/historyupdate`、`/call`、`/browse`、`/browsenext`、`/translate` 八条路径。实际路由、最小文档和详细文档共用同一源生成子集；未公开路径在读取正文前返回 404。无会话认证、角色和游标边界见 [Sessionless](sessionless.md)。

客户端需同时固定处理器和协议传输的 WebApi 映射：

```csharp
using System.Net.Http;
using TGateway.OpcUa;
using TGateway.OpcUa.Https;

var endpoint = new Uri("https://localhost:48443/ua/api");
using var handler = new UaTouchSocketHttpHandler(endpoint, new()
{
    ServiceMapping = UaHttpServiceMapping.WebApi
});
using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
await using var client = new UaHttpsClient(endpoint, http, new()
{
    Transport = new()
    {
        MessageEncoding = UaServiceMessageEncoding.Json,
        ServiceMapping = UaHttpServiceMapping.WebApi
    }
});
await client.OpenSessionAsync();
```

业务结构需要固定实际命名空间、服务器 URI 目录及源生成 codecs；通过 `Transport.JsonContext` 提供 `UaTextEncodingContext`。服务端默认沿用 AddressSpace 当前目录。根请求/响应由路由确定具体类型，不带 `UaTypeId` 信封；嵌套 Variant、DataValue 和 ExtensionObject 继续保留准确类型身份。不能通过全局 `SuppressArtifacts` 删除嵌套身份。结构、Union、Int64 极值和 null 分支沿用 [JSON 合同](json-encoding.md)。

请求 `Content-Type: application/json; encoding=compact|verbose` 选择编码偏好；明确的 Accept encoding 优先，没有则沿用 Content-Type。未知 encoding 回到 Compact。客户端目前发送 Compact。普通服务错误返回 HTTP 200，并由 `ResponseHeader.ServiceResult` 表达；损坏 JSON 返回 400，未知路径 404，错误方法 405，错误媒体 415，超限正文 413。客户端验证句柄和响应类型，不自动重发 Write/Call。

可运行例子：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.HttpsServer -c Release -f net10.0 -- webapi https://localhost:48443/ua/api E:/path/to/server.pfx
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- webapi-client https://localhost:48443/ua/api E:/path/to/test-root.der
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- webapi-session https://localhost:48443/ua/api E:/path/to/test-root.der
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- webapi-managed-session https://localhost:48443/ua/api E:/path/to/test-root.der
```

显式 Session 例子读写 `ns=1;s=HttpsSampleValue` 并验证关闭后的旧 Token 拒绝；托管例子还验证重新激活保留原 Session/Token 和捕获句柄，最终拒绝退休句柄。根证书参数仅影响当前客户端，不修改系统信任；服务器用 Ctrl+C 排空并正常停止。

服务器模式 `webapi-schemas` 发布 28 路由详细文档，客户端命令保持相同。`webapi-sessionless` 发布八路由详细文档，并显式允许示例节点的匿名无会话读写；配套客户端命令同名，完整命令见 [Sessionless](sessionless.md)。

缺省普通业务仍要求激活 Session；只有显式启用无会话选项才接受对应凭据，失效 Session 不能降级为匿名。注册/UASC/NodeManagement/Query/FindServersOnNetwork 不属于这 28 个标准 HTTP 路由。WebSocket 的独立消息映射见 [TouchSocket 原生 WSS](websocket.md)。
