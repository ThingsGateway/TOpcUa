# TCP 与 UACP 传输配额

`UaClient` 和 `UaServer` 通过实例的 `Limits`、`MaximumChunkLength`、`MaximumMessageChunks` 配置传输能力。必须在建立连接或启动服务器前设置；`UaEncodingLimits` 本身不可变，可以让多个实例复用同一份配置。

```csharp
var limits = new UaEncodingLimits(
    maxMessageLength: 400 * 1024 * 1024,
    maxByteStringLength: 4 * 1024 * 1024,
    maxArrayLength: 65535);

await using var server = new UaServer
{
    Limits = limits,
    MaximumChunkLength = 64 * 1024,
    MaximumMessageChunks = 8192
};
await server.StartAsync("opc.tcp://127.0.0.1:4840/plant", cancellationToken);

await using var client = new UaClient
{
    Limits = limits,
    MaximumChunkLength = 64 * 1024,
    MaximumMessageChunks = 8192,
    OperationTimeout = 6000000
};
await client.ConnectAsync("opc.tcp://127.0.0.1:4840/plant", cancellationToken);
await client.OpenSessionAsync(cancellationToken);
```

以上数值是显式配置示例。默认单条编码消息为 64 MiB，单个字符串或字节串为 16 MiB，单个数组为 1,000,000 个元素，嵌套深度为 100；默认接收块为 64 KiB、单条接收消息最多 1024 块。客户端操作超时默认 10000 毫秒，`OperationTimeout` 不等同于 Session 闲置期限。

`MaxMessageLength` 约束服务类型编号及服务正文，不包含每块 TCP/UASC 头。解码时它也限制估算的对象分配量，因此线上字节未超限不代表任意对象形状都可通过。`MaxByteStringLength` 同时限制字符串的 UTF-8 字节数、字节串和扩展正文；`MaxArrayLength` 限制元素数。业务数组与字节串是不同类型，不能用提高其中一项替代另一项。

`MaximumChunkLength` 包含完整 TCP/UASC 头，至少为 8192 字节。`MaximumMessageChunks` 为本地接收能力，包含最终块，至少为 1。增加消息字节限额时，也要为实际分块留足块数；安全头、签名和加密填充会减少每块有效正文。配置为 400 MiB 并不预分配 400 MiB 内存，实际在途消息仍占用对应资源。

HEL/ACK 公布本地能力，并按双方缓冲大小取较小值。对端公布的消息字节数和块数约束向对端发送的请求或响应，不会替代本地的接收配额。服务端 `CreateSession.MaxRequestMessageSize` 进一步收紧客户端发送上限，客户端 `CreateSession.MaxResponseMessageSize` 进一步收紧该会话的响应上限。超限服务响应返回 `BadResponseTooLarge`；不合法入站分块可能关闭对应物理连接。

UACP WebSocket 使用相同配置，原生 WebSocket 帧读取也受所属 UA 实例分块上限约束。反向连接还受 `UaReverseConnectListener.MaximumChunkLength` 的物理接收上限约束。HTTP/HTTPS 与 JSON WebSocket 的独立传输选项沿用各自接口。

`ReconnectAsync` 创建的新客户端保留这三项配置及操作超时，并在恢复 Session 时沿用原服务器最大请求长度。手工创建客户端再调用 `RecoverSessionAsync` 时，由调用方明确设置新客户端的本地接收配额。服务器返回的最大请求长度随恢复快照保留，不会因为更换物理通道而失效。

## 客户端在途请求限额

`UaClient.RequestLimits` 限制同一客户端实例的在途服务请求数量及待发送 Binary 正文总量。默认值为 `null`，需要限制并发积压时，在连接前显式配置：

```csharp
await using var client = new UaClient
{
    RequestLimits = new UaClientRequestLimits
    {
        MaximumPendingRequests = 32,
        MaximumPendingBodyBytes = 8 * 1024 * 1024,
        MaximumControlRequestsPerKind = 2,
        MaximumControlBodyBytesPerKind = 128 * 1024
    }
};
await client.ConnectAsync("opc.tcp://127.0.0.1:4840/plant", cancellationToken);
await client.OpenSessionAsync(cancellationToken);
```

四个属性都必须赋值。数量至少为 1，正文限额至少为 8 字节。示例数值需根据实际并发量和请求大小调整。

| 限额 | 占用与归还时机 |
| --- | --- |
| `MaximumPendingRequests` | 服务请求在编码及自动续期前占用，直到响应、取消及请求清理完成后归还。 |
| `MaximumPendingBodyBytes` | 编码写入前增量预留，编码完成后按实际正文长度计量，发送不再使用正文后归还。等待响应期间仍占用请求数量。 |
| `MaximumControlRequestsPerKind` | `OpenSecureChannel` 与 `Cancel` 分别拥有独立数量额度。 |
| `MaximumControlBodyBytesPerKind` | `OpenSecureChannel` 与 `Cancel` 分别拥有独立正文额度，归还规则与服务请求相同。 |

数量超限立即抛出状态为 `BadTooManyOperations` 的 `UaException`；正文额度不足抛出 `BadResourceUnavailable`。应用可减少并发或在请求完成后重试。此配置不增加等待队列，也不改变 `OperationTimeout`。

正文额度按 Binary 逻辑字节计量，不包含缓冲池容量余量、分块安全头、签名或加密填充，也不包含响应和调用方保留的业务对象。归还额度不代表缓冲池中的数组立即被垃圾回收，因此不能将该值作为进程物理内存上限。单条消息仍受 `Limits` 及对端公布的限制约束。`ReconnectAsync` 保留 `RequestLimits`；手工创建替代客户端时需重新配置。
