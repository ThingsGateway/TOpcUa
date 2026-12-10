# TGateway.OpcUa

独立的 OPC UA Client、Server 与复杂类型库，基于 Foundation，可在独立宿主中使用，不依赖 TGateway 主程序或插件。

项目目标框架为 `net10.0`，使用本机支持该目标框架的 .NET SDK 构建。源生成器目标为 `netstandard2.0`。

## NuGet 包

| 包 | 用途 |
| --- | --- |
| `TGateway.OpcUa` | OPC UA Client、Server、协议编解码与复杂类型 |
| `TGateway.OpcUa.Hosting` | 宿主配置与依赖注入 |
| `TGateway.OpcUa.Https` | TouchSocket HTTPS 与 WebSocket 传输 |
| `TGateway.OpcUa.Generators` | 业务模型与协议的编译期源生成器 |

在项目根目录打包：

```powershell
dotnet pack TGateway.OpcUa.slnx -c Release -p:UseLocalWorkspaceReferences=false -p:GeneratePackageOnBuild=false
```

包输出到上一级 `nupkgs` 目录。完整工作区默认引用本地 Foundation 源码；上述命令改用 `TGateway.Foundation` NuGet 包。Release 构建也会自动打包产品库。

消费者按需引用宿主与传输包；需要生成业务模型时，另行引用 `TGateway.OpcUa.Generators` 并设置 `PrivateAssets="all"`。模型编译输入见[源生成指南](docs/source-generation.md#配置编译输入)。

## 快速开始

准备 Python 3 和支持 .NET 10 的 SDK，在本项目根目录的两个终端中分别运行服务器和客户端。HTTPS 与 WebSocket 使用原版 TouchSocket 4.3.11；`eng/run_dotnet.py` 负责统一启动环境：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- server
```

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- client
```

默认端点为 `opc.tcp://127.0.0.1:48491/quickstart`，可通过第二个示例参数覆盖。服务器使用 Ctrl+C 停止。默认示例使用 None / Anonymous；安全连接和独立证书配置见 [QuickStart](samples/TGateway.OpcUa.QuickStart/README.md)。

## 使用指南

| 功能 | 文档 |
| --- | --- |
| 固定 PID、编号选择与分配调用栈采样 | [交互性能采样](tools/TGateway.OpcUa.PerformanceLauncher/README.md) |
| 独立宿主、配置与依赖注入 | [Hosting](docs/hosting.md) |
| 客户端端点选择与会话恢复 | [端点选择](docs/endpoint-selection.md)、[会话恢复](docs/session-recovery.md) |
| TCP、UACP 的消息、字段和分块配额 | [传输配额](docs/transport-limits.md) |
| 业务模型、复杂类型与节点值 | [源生成](docs/source-generation.md)、[复杂类型](docs/complex-types.md)、[节点值](docs/node-values.md) |
| HTTPS 与 WebApi | [HTTPS 客户端](docs/https-client.md)、[应用安全](docs/https-application-security.md)、[WebApi](docs/webapi.md)、[Sessionless](docs/sessionless.md) |
| WebSocket 与反向 WSS | [TouchSocket 原生 UACP、UAJSON、OpenAPI 与完整示例](docs/websocket.md) |
| TCP 无会话调用 | [固定凭据传输、Session 共存与取消语义](docs/sessionless.md#tcp) |
| JSON 与 XML 编码 | [JSON](docs/json-encoding.md)、[XML](docs/xml-encoding.md) |
| 权限与管理 | [授权](docs/authorization.md)、[角色](docs/roles.md)、[用户](docs/user-management.md)、[在线配置](docs/server-configuration.md) |
| 订阅与历史 | [订阅方法](docs/subscription-methods.md)、[持久订阅](docs/durable-subscriptions.md)、[历史](docs/history.md)、[实时聚合](docs/aggregate-monitoring.md) |
| 告警与状态机 | [条件与告警](docs/conditions.md)、[状态机](docs/state-machines.md)、[Programs](docs/programs.md) |
| 文件与标准对象 | [文件系统](docs/file-system.md)、[临时传输](docs/temporary-files.md)、[服务器模型](docs/server-model.md)、[诊断](docs/server-diagnostics.md) |
| 变量业务写入 | [异步处理、权限和取消](docs/async-value-write.md) |

历史读取支持完整页和逐项回调。通过 `UaMessageEncoding.DecodeExtension` 取得的历史值页、修改记录页和订阅事件字段支持索引、遍历和逐项替换，可以在会话关闭后继续使用。历史回调的用法见[历史读取](docs/history.md)。

## 在独立宿主中使用

通过项目引用使用运行时库：

```xml
<ProjectReference Include="../TGateway.OpcUa/src/TGateway.OpcUa/TGateway.OpcUa.csproj" />
```

```csharp
using TGateway.OpcUa;
using TGateway.OpcUa.Protocol;

var setpointId = new UaNodeId("Setpoint", 1);
await using var client = new UaClient();
await client.ConnectAsync("opc.tcp://127.0.0.1:48491/quickstart");
await client.OpenSessionAsync();
var response = await client.ReadAsync(new ReadRequest
{
    TimestampsToReturn = TimestampsToReturn.Both,
    NodesToRead = new[]
    {
        new ReadValueId
        {
            NodeId = setpointId,
            AttributeId = UaAttributeIds.Value
        }
    }
});
var value = response.Results![0];
if (value.StatusCode != UaStatusCodes.Good)
{
    throw new UaException(value.StatusCode, "Read failed.");
}
Console.WriteLine(value.Value?.Value);
```

`ConnectAsync` 建立传输与安全通道，`OpenSessionAsync` 激活会话。调用方检查每项结果；服务层成功不代表每项成功。Client 和 Server 使用 `await using` 结束自有通道与挂起业务。取消已提交请求会尝试标准 Cancel；它不表示远端副作用已经回滚。

同一 UASC 可承载多个独立 Session。低层调用方使用 `client.CreateSessionTransport()` 发送 CreateSession，再用返回的 `AuthenticationToken` 调用 `client.CreateSessionTransport(token)`，通过生成的 ActivateSession、Read、Call、Publish 和 CloseSession 操作该会话。绑定固定原物理通道与令牌，不改变 `OpenSessionAsync` 管理的默认会话；每个 Session 独立拥有用户、响应上限、续点和订阅。应用签名、用户证明及最新恢复挑战由低层调用方管理；跨通道须先用最新挑战重新激活并在目标客户端重新绑定。传输借用客户端连接，关闭它所在的 Session 不关闭其它会话。可运行的 None/Anonymous 示例见 [SampleChannelSessions.cs](samples/TGateway.OpcUa.QuickStart/SampleChannelSessions.cs)：`channel-sessions-roundtrip <端点>`。

客户端按 ACK 的消息和块数预算在首块之前拒绝超限请求，返回 `BadRequestTooLarge` 并保留连接。调用前或等待发送许可时取消保留连接；已经构造块但整条消息尚未成功提交时，取消或发送失败会关闭通道，排队请求失败；完整提交后取消等待保留连接并隔离迟到响应。结果不确定的请求不自动重放。

方法回调返回的数据在响应编码完成前必须保持稳定。非法 UTF-16、超出字段字节数或数组元素配额的结果返回逐项 `BadUnexpectedError`；整条响应超过 HEL 消息/块数或 Session 接收预算时返回 `BadResponseTooLarge` 服务故障。已执行业务可能产生副作用，调用方不能将该故障当作回滚或自动重放依据。

用户证书信任可通过标准 DefaultUserTokenGroup 独立管理，支持暂存、统一提交、持久化及现有会话撤权；用法与可运行例子见[在线服务器配置](docs/server-configuration.md#用户证书组)。

HTTPS 与 WSS 宿主可通过 `UaServerConfigurationOptions.HttpsCertificate` 启用标准 `DefaultHttpsGroup`，再使用 `new UaHttpsService(configuration)` 消费已提交的 TLS 身份。TLS 叶只需覆盖监听主机及服务器用途，不要求 UA 应用 URI；应用、用户和 TLS 客户端分别使用各自的信任目录。证书更新、CSR、自签、删除及三个目录共用暂存、取消、统一提交和原子持久化；中间 CA 随真实 TLS 握手发送。轮换和客户端撤权保留至少一秒响应宽限，后继连接使用新配置。具名身份使用 `UaServerConfigurationIds.DefaultHttpsGroup`、`UaServerConfigurationIds.HttpsCertificateType` 和 `UaTrustListIds.HttpsInstance`。完整初始化和远端更新例子见 [HTTPS 证书组](samples/TGateway.OpcUa.QuickStart/README.md#https-证书组)。

启用在线配置后，各实际证书组自动安装标准 `CertificateExpired` 和 `TrustListOutOfDate` 条件，事件可从 Server 订阅并通过 ConditionRefresh 获取。证书默认提前十四天预告，到期时提高严重度；信任列表的更新频率默认为零，正值表示期望更新间隔，严格超过期限才告警。`ExpirationLimit` 和 `UpdateFrequency` 通过标准 Write 配置，单位为毫秒，要求已签名的 SecurityAdmin 会话。暂存、取消和失败提交不改变生效输入；成功提交刷新证书及目录元数据，相同状态的周期检查不重复报告事件。三个组共用 `CertificateAlarmCheckInterval` 调度周期，默认一分钟。源生成身份和可运行读写例子见 [SampleCertificateGroupAlarms.cs](samples/TGateway.OpcUa.QuickStart/SampleCertificateGroupAlarms.cs)。

## 源生成与 NativeAOT

标准模型、Binary/JSON/XML 编解码、服务代理、分派和类型注册使用 Roslyn 增量生成器。标准 NodeId、状态码和属性由具名目录提供。未知复杂类型通过描述器与 `UaStructureValue` 发现和编解码。

已知标量类型可使用生成的 `UaVariant.From...` / `Get...` 入口，避免通用对象访问带来的装箱；本地化消息示例见[读取本地化文本](docs/node-values.md#读取本地化文本)。

发送标准结构或服务详情时，`UaExtensionObject.FromModel(model)` 可以将源生成模型直接写入发送缓冲，调用方须在本次发送完成前保持模型及其字段稳定。需要立即取得独占二进制快照时使用 `UaMessageEncoding.EncodeExtension(model)`；两种入口的生命周期与用法见[标准类型](docs/standard-types.md#发送标准模型)。

读取已知的 Binary 扩展类型时，可使用 `UaBinaryReader.ReadExtensionObject` 的源生成委托重载直接取得模型，示例见[直接读取扩展正文](docs/standard-types.md#直接读取已知的-binary-扩展正文)。

NativeAOT 发布需要目标平台的原生编译工具链。安全、历史、配置和 HTTPS 的宿主用法分别见上方指南；性能测量工具见[基准说明](benchmarks/README.md)。
