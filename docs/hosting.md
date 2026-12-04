# 独立配置、DI 与 Generic Host

`TGateway.OpcUa.Hosting` 是可选装配项目。协议核心不引用 Generic Host，也不依赖网关进程。配置通过 `UaHostingJsonContext` 的编译期 JSON 类型信息读取，具名实例通过显式工厂创建；没有程序集扫描、动态激活或反射配置绑定。

## 配置与使用

```json
{
  "servers": [
    {
      "name": "plant",
      "endpointUrl": "opc.tcp://127.0.0.1:48548/plant",
      "maximumSessions": 16,
      "information": { "productName": "Plant OPC UA" }
    }
  ],
  "clients": [
    { "name": "plant", "endpointUrl": "opc.tcp://127.0.0.1:48548/plant" }
  ]
}
```

读取 UTF-8 文件后调用 `UaHostingConfiguration.Parse(bytes)`，再以 `builder.Services.AddOpcUa(configuration)` 注册到 Generic Host。完整可运行入口见 [Hosted 例子](../samples/TGateway.OpcUa.Hosted/README.md)。Host 按配置顺序启动 Server，再启动 Client；停止时按相反顺序退场。启用 Host 的并发启动时，服务间的就绪依赖由宿主显式协调。

运行后使用 `host.Services.GetOpcUaServer("plant")` 或 `GetOpcUaClient("plant")` 借用实例。相同角色的名称按 Ordinal 区分大小写；Client 和 Server 可以同名。默认 Client 连接后建立 Session；发现专用连接设置 `openSession: false`。正常停止关闭活动 Session，`deleteSubscriptionsOnStop` 控制关闭会话的标准参数。

配置只包含部署值。证书、凭据、权限、实际历史存储、订阅存储和业务模型通过 `AddOpcUaServer(options, factory)`、`AddOpcUaClient(options, factory)` 显式装配。工厂可调用 `options.CreateServer(timeProvider)` / `CreateClient(timeProvider)` 后设置对应核心合同；默认工厂自动取得容器中已注册的 `TimeProvider`。工厂创建的协议资源移交拥有者，业务方借用时不单独释放。自定义工厂抛错前自行释放尚未返回的资源。

## 校验与生命周期

JSON 上限为一 MiB，单份配置 Server/Client 合计最多 256 个。未知字段、重复 JSON 属性、错误类型、不可空成员的 null、非法容量和同角色重名均拒绝；数组中的 null 元素由业务验证拒绝。整份配置在注册前验证，与容器已有具名注册冲突也不会留下半份新注册。注册时复制外层数组，调用者随后修改原数组不改变已注册集合。

当前端点为带显式端口的 `opc.tcp`，禁止嵌入凭据、query 和 fragment。HTTP/HTTPS/WSS 属于后续功能，配置不会把它们静默降级。未加入的标准对象、证书在线更新和其他传输不因 Hosting 可用而视为完成。

`UaHostedInstance<T>` 是唯一资源拥有者。并发 Start 共用首次结果；失败启动先释放，不自动重试可能有副作用的初始化。需要重试时创建新的实例或新的 Host。Stop 先取消在途启动，排空后优雅关闭并最终 Dispose；关闭失败仍释放资源，多个错误保留原异常。取消某个 Stop 调用者只放弃该次等待，清理继续，最终 Dispose 等待清理。`shutdownTimeout` 是优雅协议关闭的取消预算，底层必须遵守取消；资源不会在仍有回调执行时被抢先释放。

容器拥有同一对象的 keyed 注册和 `IHostedService` 别名。重复停止和容器最终异步释放不会重复协议副作用。宿主需要异步释放容器或 Host；手动调用 Start 失败后也要在 finally 中释放 Host，释放已启动的其他实例。Hosting 不重放业务请求、不重建未知订阅，也不改变协议核心的安全默认策略。
