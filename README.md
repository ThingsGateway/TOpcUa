<p align="center">
  <img src="logo.svg" width="112" height="112" alt="TOpcUa" />
</p>

<h1 align="center">TOpcUa - .NET OPC UA 客户端与服务端</h1>

<div align="center">

[![License](https://img.shields.io/badge/license-Apache%202-4EB1BA.svg)](https://www.apache.org/licenses/LICENSE-2.0.html)
[![NuGet](https://img.shields.io/nuget/v/TOpcUa.svg)](https://www.nuget.org/packages/TOpcUa)
[![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/)

**用 C# 连接 OPC UA 设备，或把应用里的变量、方法和事件发布给其他客户端。**

**TGateway** 生态系统中的 **OPC UA** 客户端与服务端组件。

[中文手册](https://common.thingsgateway.cn/docs/opcua/) · [English](https://common.thingsgateway.cn/en/docs/opcua/) · [快速开始](https://common.thingsgateway.cn/docs/opcua/quickstart/) · [示例索引](https://common.thingsgateway.cn/docs/opcua/examples/) · [API 参考](https://common.thingsgateway.cn/docs/opcua/reference/) · [更新日志](https://common.thingsgateway.cn/docs/opcua/changelog/) · [Changelog](https://common.thingsgateway.cn/en/docs/opcua/changelog/)

</div>

## 项目简介

TOpcUa 面向 .NET 10。采集端可用 `UaClient` 浏览地址空间、批量读写节点、调用方法和订阅变化。设备模拟器或业务服务可用 `UaServer` 定义地址空间，向多个客户端提供实时值、历史数据和告警。

| 需求 | 引用的 NuGet 包 | 示例 |
| --- | --- | --- |
| 通过 OPC TCP 读写节点、订阅事件，使用 Binary、JSON 或 XML 编码 | [TOpcUa](https://www.nuget.org/packages/TOpcUa) | [客户端与服务端](samples/TOpcUa.QuickStart/README.md) · [历史访问](samples/TOpcUa.History/README.md) |
| 将客户端或服务端接入 .NET Generic Host，使用配置和依赖注入 | [TOpcUa.Hosting](https://www.nuget.org/packages/TOpcUa.Hosting) | [宿主示例](samples/TOpcUa.Hosted/README.md) |
| 通过 TouchSocket 使用 HTTPS 或 WebSocket | [TOpcUa.Https](https://www.nuget.org/packages/TOpcUa.Https) | [HTTPS 服务端](samples/TOpcUa.HttpsServer/README.md) |
| 从业务模型生成类型、编解码器和注册代码 | [TOpcUa.Generators](https://www.nuget.org/packages/TOpcUa.Generators) | [模型源生成](https://common.thingsgateway.cn/docs/opcua/source-generation/) |

## 快速开始

下面两种方式任选一种。两者都会在本机发布一个可写的 `Double` 变量 `Setpoint`，然后读取、写入并回读。准备 .NET 10 SDK 或更高版本，确保本机 TCP 端口 `48491` 空闲。

### 从源码运行示例

```sh
git clone https://gitee.com/ThingsGateway/TOpcUa.git
cd TOpcUa
dotnet run --project samples/TOpcUa.QuickStart -c Release -p:OtherTargetFrameworks=net10.0 -- roundtrip
```

`roundtrip` 在同一进程内启动服务端和客户端。控制台出现 `PASS: Setpoint 42.5 -> 43.5.` 表示写入值已读回。示例随后调用方法、读取复杂类型、验证订阅，完成后自动退出。

需要连接自己的客户端时，在仓库根目录用 `server` 模式保持服务端运行。看到 `Listening` 后，在另一个终端运行 `client` 命令，或连接 `opc.tcp://127.0.0.1:48491/quickstart`，读取 `ns=1;s=Setpoint`。示例客户端在读写和订阅阶段各将设定值加 1，首次完整运行后值为 `44.5`。按 `Ctrl+C` 停止服务端。

```sh
# 终端一
dotnet run --project samples/TOpcUa.QuickStart -c Release -p:OtherTargetFrameworks=net10.0 -- server
```

```sh
# 终端二
dotnet run --project samples/TOpcUa.QuickStart -c Release -p:OtherTargetFrameworks=net10.0 -- client
```

### 在自己的项目里读写节点

只需安装核心包。已有控制台项目可直接执行最后一条命令。

```sh
dotnet new console -n OpcUaDemo -f net10.0
cd OpcUaDemo
dotnet add package TOpcUa
```

将以下代码保存为 `Program.cs`。服务端把变量放到 `Objects` 下，客户端打开会话后检查每次读写的节点状态。

```csharp
using TOpcUa;
using TOpcUa.Protocol;

const string endpoint = "opc.tcp://127.0.0.1:48491/demo";
var id = new UaNodeId("Setpoint", 1);

// 在 Objects 下发布初始值为 42.5 的可写变量。
await using var server = new UaServer("urn:example:opcua:demo");
server.AddressSpace.AddNode(new UaNode(
    id, NodeClass.Variable, new UaQualifiedName(1, "Setpoint"),
    new UaLocalizedText("Setpoint"), UaNodeIds.Double,
    new UaDataValue(UaVariant.FromDouble(42.5)), writable: true));
server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, id);
await server.StartAsync(endpoint);

await using var client = new UaClient();
await client.ConnectAsync(endpoint);
await client.OpenSessionAsync();

// 读取当前值，加 1 后写回，再从服务端读取实际值。
var before = await ReadSetpointAsync();
var written = await client.WriteAsync(new WriteRequest
{
    NodesToWrite = [new WriteValue
    {
        NodeId = id,
        AttributeId = UaAttributeIds.Value,
        Value = new UaDataValue(UaVariant.FromDouble(before + 1))
    }]
});
var status = written.Results![0];
if (status != UaStatusCodes.Good)
    throw new UaException(status, "Writing Setpoint failed.");

Console.WriteLine($"Setpoint {before} -> {await ReadSetpointAsync()}");

// 单个节点可能读取失败，先检查状态再按声明类型取值。
async Task<double> ReadSetpointAsync()
{
    var read = await client.ReadAsync(new ReadRequest
    {
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = [new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value }]
    });
    var result = read.Results![0];
    if (result.StatusCode != UaStatusCodes.Good)
        throw new UaException(result.StatusCode, "Reading Setpoint failed.");

    return result.Value!.Value.GetDouble();
}
```

运行 `dotnet run`，预期输出 `Setpoint 42.5 -> 43.5`。

示例仅在本机使用匿名会话和 `None` 安全策略。接入实际设备时，先[发现端点](https://common.thingsgateway.cn/docs/opcua/discovery/)，按服务端要求配置[证书、消息安全模式与用户身份](https://common.thingsgateway.cn/docs/opcua/security/)，再[浏览地址空间](https://common.thingsgateway.cn/docs/opcua/browsing/)确认目标节点的命名空间、标识符、数据类型和写权限。

## 开发指南

| 任务 | 指南 |
| --- | --- |
| 连接设备并管理会话 | [客户端读写](https://common.thingsgateway.cn/docs/opcua/client/) · [会话恢复](https://common.thingsgateway.cn/docs/opcua/sessions/) · [客户端复杂类型](https://common.thingsgateway.cn/docs/opcua/custom-types-client/) |
| 发布服务器与自定义数据模型 | [服务端](https://common.thingsgateway.cn/docs/opcua/server/) · [自定义类型](https://common.thingsgateway.cn/docs/opcua/custom-types-server/) · [地址空间](https://common.thingsgateway.cn/docs/opcua/address-space/) · [状态机与 Programs](https://common.thingsgateway.cn/docs/opcua/state-machines/) |
| 订阅、历史与告警 | [订阅](https://common.thingsgateway.cn/docs/opcua/subscriptions/) · [持久订阅](https://common.thingsgateway.cn/docs/opcua/durable-subscriptions/) · [历史访问](https://common.thingsgateway.cn/docs/opcua/history/) · [实时聚合](https://common.thingsgateway.cn/docs/opcua/aggregates/) · [告警](https://common.thingsgateway.cn/docs/opcua/alarms/) |
| 配置宿主、用户与访问权限 | [Generic Host](https://common.thingsgateway.cn/docs/opcua/hosting/) · [认证与授权](https://common.thingsgateway.cn/docs/opcua/authorization/) · [在线配置](https://common.thingsgateway.cn/docs/opcua/server-configuration/) |
| 使用 HTTPS、WebSocket 或文本编码 | [传输](https://common.thingsgateway.cn/docs/opcua/transports/) · [Binary、JSON 与 XML](https://common.thingsgateway.cn/docs/opcua/encoding/) · [限额与排障](https://common.thingsgateway.cn/docs/opcua/limits/) |
| 运行示例或测量性能 | [示例项目](samples) · [性能基准](benchmarks/README.md) · [交互性能采样](tools/TOpcUa.PerformanceLauncher/README.md) |

## 源码与构建

在 [TOpcUa 源码仓库](https://gitee.com/ThingsGateway/TOpcUa) 根目录执行以下命令可单独构建核心库。存在同级 `TUtility` 源码时会引用本地项目，缺少时使用 NuGet 包。

```sh
dotnet build src/TOpcUa/TOpcUa.csproj -c Release -p:OtherTargetFrameworks=net10.0
```

[运行时与生成器](src) · [协议与模型定义](schema) · [示例项目](samples) · [自动化测试](tests/TOpcUa.Tests)

## 许可证

TOpcUa 采用 [Apache License 2.0](LICENSE)。
