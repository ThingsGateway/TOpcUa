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

在另一个终端启动客户端。客户端连接到 `opc.tcp://127.0.0.1:48491/quickstart`，读取 `Setpoint`、写入新值并读回确认。示例默认允许匿名访问。配置证书、用户名和加密策略的步骤见 [QuickStart](samples/TOpcUa.QuickStart/README.md)。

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

开发手册由 CommonDocs 提供：[中文](https://common.thingsgateway.cn/docs/opcua/) · [English](https://common.thingsgateway.cn/en/docs/opcua/) · [更新日志](https://common.thingsgateway.cn/docs/opcua/changelog/) · [Changelog](https://common.thingsgateway.cn/en/docs/opcua/changelog/)。

| 任务 | 指南 |
| --- | --- |
| 连接设备并管理会话 | [客户端读写](https://common.thingsgateway.cn/docs/opcua/client/) · [会话恢复](https://common.thingsgateway.cn/docs/opcua/sessions/) · [发现与反向连接](https://common.thingsgateway.cn/docs/opcua/discovery/) |
| 发布服务器与自定义数据模型 | [服务端](https://common.thingsgateway.cn/docs/opcua/server/) · [自定义类型](https://common.thingsgateway.cn/docs/opcua/custom-types-server/) · [模型源生成](https://common.thingsgateway.cn/docs/opcua/source-generation/) · [状态机与 Programs](https://common.thingsgateway.cn/docs/opcua/state-machines/) |
| 订阅、历史与告警 | [订阅](https://common.thingsgateway.cn/docs/opcua/subscriptions/) · [持久订阅](https://common.thingsgateway.cn/docs/opcua/durable-subscriptions/) · [历史访问](https://common.thingsgateway.cn/docs/opcua/history/) · [实时聚合](https://common.thingsgateway.cn/docs/opcua/aggregates/) · [告警](https://common.thingsgateway.cn/docs/opcua/alarms/) |
| 配置宿主、用户与访问权限 | [Generic Host](https://common.thingsgateway.cn/docs/opcua/hosting/) · [认证与授权](https://common.thingsgateway.cn/docs/opcua/authorization/) · [在线配置](https://common.thingsgateway.cn/docs/opcua/server-configuration/) |
| 使用 HTTPS、WebSocket 或文本编码 | [传输](https://common.thingsgateway.cn/docs/opcua/transports/) · [Binary、JSON 与 XML](https://common.thingsgateway.cn/docs/opcua/encoding/) · [限额与排障](https://common.thingsgateway.cn/docs/opcua/limits/) |
| 运行示例或测量性能 | [示例项目](samples) · [性能基准](benchmarks/README.md) · [交互性能采样](tools/TOpcUa.PerformanceLauncher/README.md) |

## 许可证

TOpcUa 采用 [Apache License 2.0](LICENSE)。
