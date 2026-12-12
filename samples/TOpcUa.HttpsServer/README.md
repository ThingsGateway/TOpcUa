# 独立 TouchSocket HTTPS 服务器

例子由 TouchSocket 4.3.11 直接承载 `UaServer`，以原生 HTTP 插件复用源生成 Binary/Compact JSON 服务与 AddressSpace，无需网关、ASP.NET Core 或额外 TCP 端口。

`wss-uacp`、`wss-json`、`wss-openapi <WSS端点> <tls.pfx> [密码]` 使用同一个 TouchSocket 原生宿主发布三种准确子协议，配套 QuickStart 分别为 `wss-uacp-client`、`wss-json-client`、`wss-openapi-client`。完整独立进程命令和反向 WSS 示例见 [WebSocket](https://common.thingsgateway.cn/docs/opcua/transports/)。每次重启恢复业务初值 42。

客户端例子使用 `UaHttpsConnectionPool` 直接发送 TouchSocket 请求并读取响应，连接池和TLS证书由宿主拥有。JSON模式使用 `json`，配套 `https-json-client`、`https-json-session`、`https-json-managed-session`；独立用户使用 `json-certificate-user`/`json-enhanced-certificate-user` 及对应客户端命令，完整参数与URI目录见[JSON用法](https://common.thingsgateway.cn/docs/opcua/transports/)。

`webapi <https-service-root> <tls.pfx> [pfx-password]` 启用源生成的28个标准服务路径和显式 `openapi.json`，配套 `webapi-client`、`webapi-session`、`webapi-managed-session`。正文使用无根信封的 `application/json`，嵌套类型身份继续保留。完整配置、命令和当前边界见 [WebApi](https://common.thingsgateway.cn/docs/opcua/transports/)。

`webapi-schemas` 使用相同参数，发布包含标准字段及组件引用的详细文档。`webapi-sessionless` 只公开规范八项业务和对应详细文档，显式允许示例节点匿名无会话读写；配套 QuickStart 同名命令直接读改写并回读，不创建 Session。身份提供者、准确权限和续点限制见 [Sessionless](https://common.thingsgateway.cn/docs/opcua/transports/#sessionless)。

提供包含私钥、有效主机名和服务器用途的 TLS PFX；例子只读取文件，不安装证书或修改系统信任。地址使用 `localhost` 或明确 IP。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.HttpsServer -c Release -f net10.0 -- https://localhost:48443/ua/binary E:/path/to/server.pfx
```

PFX 密码作为最后一个参数提供。成功后打印实际端点与业务节点，Ctrl+C 停止宿主并排空 UA。示例公开匿名可读写 `ns=1;s=HttpsSampleValue`，类型 Int32、初值 42。

另一个终端运行发现例子。系统已信任证书时省略最后参数；显式测试根只影响这个客户端，不改变机器配置。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- https-client https://localhost:48443/ua/binary E:/path/to/test-root.der
```

运行完整 Session 例子：创建并激活会话，读取业务值、加一写入并回读，关闭后再确认原认证令牌失效。该命令会修改示例节点。

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- https-session https://localhost:48443/ua/binary E:/path/to/test-root.der
```

托管会话例子自动处理创建、激活和认证，重新激活后核对原Session/Token及捕获句柄，关闭后核对旧句柄拒绝：

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- https-managed-session https://localhost:48443/ua/binary E:/path/to/test-root.der
```

以上命令为 None/TLS 端点。显式应用身份使用另一个启动模式：

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.HttpsServer -c Release -f net10.0 -- mutual-tls https://localhost:48443/ua/binary E:/path/server.pfx E:/path/root.der
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- https-mutual-session https://localhost:48443/ua/binary E:/path/client.pfx E:/path/server.der E:/path/root.der
```

服务器 SAN 应用 URI 为 `urn:TOpcUa:HttpsSample`，客户端为 `urn:TOpcUa:HttpsSampleClient`。双方叶具有各自 TLS 用途和应用签名/封装用途；示例根只作用于本进程，示例不查询 CRL。TouchSocket 允许无证书发现；创建、激活和业务均要求真实 TLS 客户端叶，UA 层另验应用签名和原会话叶。完整约束见[应用安全](https://common.thingsgateway.cn/docs/opcua/transports/)。

增强策略使用 `RSA_DH_AesGcm`，服务固定实际监听器 TLS 叶，客户端将精确双叶绑定接入真实 TLS 验证回调：

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.HttpsServer -c Release -f net10.0 -- enhanced-tls https://localhost:48443/ua/binary E:/path/server.pfx E:/path/root.der
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- https-enhanced-session https://localhost:48443/ua/binary E:/path/client.pfx E:/path/server.der E:/path/root.der
```

本例复用应用叶作为 TLS 叶；库也允许各叶独立，见[增强绑定合同](https://common.thingsgateway.cn/docs/opcua/transports/)。当前传输入口固定服务器 TLS 叶，换叶需建立新入口及会话。

None/TLS 独立证书用户使用 `certificate-user` 或 `enhanced-certificate-user`。二者均不请求 TLS 客户端证书，服务器应用叶为 RSA，用户分别为 RSA 和 P384：

```powershell
python -B eng/run_dotnet.py run --project samples/TOpcUa.HttpsServer -c Release -f net10.0 -- certificate-user https://localhost:48443/ua/binary E:/path/server.pfx E:/path/user-root.der
python -B eng/run_dotnet.py run --project samples/TOpcUa.QuickStart -c Release -f net10.0 -- https-certificate-user-session https://localhost:48443/ua/binary E:/path/user-rsa.pfx E:/path/server.der E:/path/user-root.der
```

增强用户分别换为 `enhanced-certificate-user`、`https-enhanced-certificate-user-session` 和 P384 用户 PFX。示例显式允许受信根签发的合法证书用户；实际宿主用 `UserCertificateAuthentication.Validator` 实现账户授权。完整独立信任、签名和原会话生命周期见[None/TLS证书用户](https://common.thingsgateway.cn/docs/opcua/transports/)。

读写、订阅、方法及历史使用普通 Binary 服务消息。客户端可用[UaHttpsClient](https://common.thingsgateway.cn/docs/opcua/transports/)托管Session，或显式CreateSession/ActivateSession并填写认证头。完整合同及用户名认证见 [HTTPS 服务端](https://common.thingsgateway.cn/docs/opcua/transports/)。
