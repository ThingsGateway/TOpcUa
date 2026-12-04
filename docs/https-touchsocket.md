# TouchSocket HTTP 客户端与服务端

网络实现位于可选 `TGateway.OpcUa.Https`，依赖 `TouchSocket.Http 4.3.11`。客户端 `UaTouchSocketHttpHandler` 作为宿主 `HttpClient` 的消息处理器执行实际 TCP/TLS/HTTP；服务端 `UaHttpsService`、`UaHttpsSessionClient` 和 `UaHttpsEndpoint` 使用原生 HTTP 插件。核心 `UaHttpsTransport`、`UaHttpsClient` 继续复用源生成 Binary/JSON、Session 和业务运行时。当前示例不使用 `SocketsHttpHandler` 或 ASP.NET。

客户端固定完整 HTTPS 端点，仅发送带明确长度的 POST。`MaximumConnections` 限制连接槽，等待包含在上层期限内。响应头返回后仍持有连接，完整正文消费并释放才复用；提前释放、取消、失败和停止均销毁连接。禁止自动重定向及错误重发，收到 307 原样返回。`HttpClient` 是消息生命周期入口，网络完全由 TouchSocket 执行。处理器不实现代理、HTTP/2 或不定长请求上传；UA 源生成正文始终具有明确长度。

默认严格使用平台 TLS 验证。`TrustedRoot` 只为本处理器重建服务器用途链，保留主机名、有效期、扩展用途及可选撤销检查。`ClientCertificate` 是固定可选 mTLS 身份，`ServerCertificateValidation` 在基础验证通过后执行附加 pin 或增强双叶绑定；回调不能放行基础验证错误。借用证书须晚于处理器和服务器停止后释放。

原始 HTTP/1.1 头部在 TouchSocket 解析前借用同一管线预检，最多 16 KiB、100 个字段，拒绝重复 Content-Length、Transfer-Encoding、Content-Type、Host、OPCUA-SecurityPolicy、CL+TE 和非法字段名。服务端每个完整头部总期限为30秒；客户端使用原操作期限。超大服务端头返回431，其它无效头返回400，均关闭连接且不读取UA正文。首包和后继保活流水线均预检。解析器会 URI 解码请求目标，业务按解码后的完整路径和查询匹配，不宣称原始转义形式完全相同。

分块正文直接在同一 TouchSocket 管线上增量读取，验证大小、精确 CRLF、完整零块与尾字段；大小行/单尾字段最多1 KiB、尾部最多16 KiB和100字段。尾字段不能改变已验证的分帧、身份或媒体。整个UA消息仍受编码和分配配额约束，不缓存整份 HTTP 上传。服务端分块上传完成后关闭连接；正常定长请求复用。客户端完整分块响应及合法尾字段可复用，坏分帧或截断必须失败。缺少结束分帧的完整 Write 正文也不会提交。

没有Content-Length或Transfer-Encoding的有正文响应直接从同一TouchSocket管线读至真实EOF，不能采信框架补出的零长度，也不能复用该连接。原生连接生命周期保持到响应租约结束，远端FIN不会提前销毁尚未读取的TLS数据。分段、空正文及读取取消均沿同一所有权路径释放许可；I/O错误不能被吞成正常EOF。最终响应前最多接受8个无正文1xx，101升级、信息响应携带分帧、超限或缺少最终响应均拒绝，不重新发送请求。

[WebApi](webapi.md)以相同处理器和插件执行标准服务路径，处理器固定同源及准确基路径，只允许源生成的路由。正文媒体、具体类型和根信封规则与原单端点JSON分别固定，原Session和业务运行时共同复用。

服务端TLS回调通过单连接执行上下文与实际 `SslStream` 关联已验证公共叶，跨并发连接不能交换身份。不接受 `X-Forwarded-Proto` 或HTTP自述证书作为TLS证明。停止顺序为先UA准入/服务排空，再停止网络监听；取消不能回滚已经提交的业务副作用。
