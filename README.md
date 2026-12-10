# TOpcUa

TOpcUa 是面向 .NET 10 的 OPC UA 客户端与服务器库。客户端可浏览地址空间、读写节点、调用方法、订阅数据变化和事件、查询历史数据。服务器可发布自定义节点、方法和复杂类型，提供历史访问与告警服务。核心库支持 OPC TCP，HTTPS 与 WebSocket 由扩展包提供。

## 安装

在 .NET 10 应用中引用核心包。

```sh
dotnet add package TOpcUa
```

| 包 | 用途 |
| --- | --- |
| `TOpcUa` | 客户端、服务器、订阅、历史访问、复杂类型及 Binary、JSON、XML 编解码 |
| `TOpcUa.Hosting` | 将客户端或服务器接入 .NET Generic Host、配置和依赖注入 |
| `TOpcUa.Https` | 基于 TouchSocket 的 HTTPS 与 WebSocket 传输 |
| `TOpcUa.Generators` | 为业务模型生成类型、编解码器和注册代码 |

也可以从源码运行示例。安装 .NET 10 SDK，取得仓库。

```sh
git clone https://gitee.com/ThingsGateway/TOpcUa.git
cd TOpcUa
```

## 读写第一个节点

在一个终端启动示例服务器。

```sh
dotnet run --project samples/TOpcUa.QuickStart -c Release -- server
```

在另一个终端启动客户端。客户端连接到 `opc.tcp://127.0.0.1:48491/quickstart`，读取 `Setpoint`、写入新值并读回确认。示例默认允许匿名访问。配置证书、用户名和加密策略的步骤见 [QuickStart](https://gitee.com/ThingsGateway/TOpcUa/blob/master/samples/TOpcUa.QuickStart/README.md)。

```sh
dotnet run --project samples/TOpcUa.QuickStart -c Release -- client
```

在自己的应用中，可以通过 `UaClient` 打开会话并读取同一节点。示例服务器的 `Setpoint` 是命名空间索引 1 下的 Double 变量。

```csharp
using TOpcUa;
using TOpcUa.Protocol;

await using var client = new UaClient();
await client.ConnectAsync("opc.tcp://127.0.0.1:48491/quickstart");
await client.OpenSessionAsync();

var response = await client.ReadAsync(new ReadRequest
{
    TimestampsToReturn = TimestampsToReturn.Both,
    NodesToRead = [new ReadValueId
    {
        NodeId = new UaNodeId("Setpoint", 1),
        AttributeId = UaAttributeIds.Value
    }]
});

var result = response.Results![0];
if (result.StatusCode != UaStatusCodes.Good)
    throw new UaException(result.StatusCode, "Read of Setpoint failed.");

Console.WriteLine(result.Value!.Value.GetDouble());
```

## 文档

| 任务 | 指南 |
| --- | --- |
| 连接设备并管理会话 | [端点选择](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/endpoint-selection.md) · [会话恢复](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/session-recovery.md) · [传输配额](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/transport-limits.md) |
| 发布服务器与自定义数据模型 | [服务器模型](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/server-model.md) · [节点值](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/node-values.md) · [复杂类型](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/complex-types.md) · [源生成](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/source-generation.md) |
| 订阅事件、读取历史和计算聚合 | [订阅](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/subscription-methods.md) · [持久订阅](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/durable-subscriptions.md) · [历史访问](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/history.md) · [实时聚合](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/aggregate-monitoring.md) · [告警与条件](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/conditions.md) |
| 配置宿主、用户与访问权限 | [Generic Host](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/hosting.md) · [授权](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/authorization.md) · [角色](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/roles.md) · [在线服务器配置](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/server-configuration.md) |
| 使用 HTTPS、WebSocket 或 JSON | [HTTPS 客户端](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/https-client.md) · [HTTPS 应用安全](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/https-application-security.md) · [WebSocket](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/websocket.md) · [WebApi](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/webapi.md) · [JSON 编码](https://gitee.com/ThingsGateway/TOpcUa/blob/master/docs/json-encoding.md) |
| 运行示例或测量性能 | [示例项目](https://gitee.com/ThingsGateway/TOpcUa/tree/master/samples) · [性能基准](https://gitee.com/ThingsGateway/TOpcUa/blob/master/benchmarks/README.md) · [交互性能采样](https://gitee.com/ThingsGateway/TOpcUa/blob/master/tools/TOpcUa.PerformanceLauncher/README.md) |

## 许可证

TOpcUa 采用 [Apache License 2.0](https://gitee.com/ThingsGateway/TOpcUa/blob/master/LICENSE)。
