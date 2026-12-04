# 临时文件传输

独立 `UaTemporaryFileTransfer` 发布标准 TemporaryFileTransferType 根对象及三个方法：GenerateFileForRead、GenerateFileForWrite、CloseAndCommit。标准参数、顺序及身份由 `schema/FileMethods.xml` 增量源生成；`BaseDataType` 参数保留完整 Variant，不通过反射或运行时生成代码绑定。实现复用普通文件的流、会话句柄、串行游标和实际资源释放引擎。

```csharp
await using var transfer = server.CreateTemporaryFileTransfer(provider,
    new UaTemporaryFileTransferOptions
    {
        Name = "ExportImport",
        MaximumByteStringLength = 4096,
        MaximumFileSize = 1024 * 1024,
        ClientProcessingTimeout = TimeSpan.FromMinutes(1)
    });

var temporary = new UaTemporaryFileTransferClient(client, transfer.RootId,
    new UaTemporaryFileClientOptions { BlockSize = 4096 });
await temporary.UploadAsync(source, maximumBytes: 1024 * 1024,
    cancellationToken: cancellationToken);
await temporary.DownloadAsync(destination, maximumBytes: 1024 * 1024,
    cancellationToken: cancellationToken);
```

宿主实现 `IUaTemporaryFileProvider`：读生成返回可定位的独立快照流，写生成返回独立暂存流，Commit 借用游标归零的暂存流及原 GenerateOptions。返回流归传输对象；provider、客户端传输、源流和目标流仍归调用方。生成失败前尚未交付的资源由 provider 清理。

## 提交与放弃

普通 FileType.Close、`UaTemporaryFile.DisposeAsync`、会话退役、处理超时和服务器停止只释放暂存，不发布未提交内容。只有 CloseAndCommit／`CommitAsync` 调用业务提交回调。需要手动控制时可按块操作：

```csharp
await using var file = await temporary.GenerateForWriteAsync(
    UaVariant.FromInt32(17), cancellationToken);
await file.WriteAsync(block, cancellationToken);
await file.CommitAsync(cancellationToken);
```

明确失败的提交保留句柄、正文和原游标，可继续写入或显式重试；便利 `UploadAsync` 失败时尝试 Close 放弃。提交回调必须保证失败允许同一正文重试，不得释放借用流。成功提交后，即使物理流关闭失败，也不会再次发布业务内容；后继 Close 或 Commit 只重试资源释放。服务成功后客户端将句柄标为已终结，完成状态机观察失败或输出损坏不能重放提交。网络故障导致响应未知时，调用方不能据此推断业务回滚。

服务端生成和提交均同步完成后返回，CompletionStateMachine 输出为空 NodeId。客户端也支持远端的非空完成状态机：解析 CurrentState/Id，以 ReadTransfer 或 Idle 为相应目标，Error 准确失败；同时限制总期限和读取次数，不创建永久轮询。当前服务端没有异步完成状态机实例。

## 所有权、预算及超时

句柄在同一传输对象生命周期内全局唯一，绑定原逻辑 Session 与精确文件对象，不因关闭后复用编号。客户端每次 Generate 捕获原会话；会话换代后旧文件拒绝操作，不会把 Close 或 Commit 转发给新会话。物理断线后原 Session 可恢复，已有标准 FileType 句柄继续归该 Session；文件本身不支持再次 Open。

生成前预留全局和每会话容量，生成、I/O、提交及释放在途均占用真实配额。慢服务器操作不消耗客户端空闲期限，最后一个方法完成后按单调时钟重新起算；恰好达到 ClientProcessingTimeout 时到期。默认最多256个文件、每会话32个、单块65536字节、单文件256MiB及一分钟客户端处理期限，均可在创建时收紧。流真正退出后才释放配额和动态模型；释放失败保留资源，CloseFailureCount 可观察，停止会重试排空。

客户端便利上传下载要求显式总字节预算，另外限制读／写调用次数。短的非空 Read 不视为 EOF，达到字节预算后仍用一个字节探测；超额数据不写入目标或发送到服务器。清理使用独立有界期限；业务与清理同时失败时保留两项错误。自定义 provider 必须保证 I/O 最终退出，协议层不能强制结束忽略取消的外部 Stream。

根、方法和临时文件继承固定的角色／安全配置。自删除的 Close 成功响应允许原节点已移除，同时仍复查当前角色授权，撤权不会因节点删除绕过。模型删除发生冲突时 ModelCleanupFailureCount 可观察，所属清单保留到停止重试。

## 可执行例子

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- files-roundtrip opc.tcp://127.0.0.1:48496/files ./sample-output
```

目标框架为 net10.0。产物父目录必须已经存在。[SampleTemporaryFileProvider.cs](../samples/TGateway.OpcUa.QuickStart/SampleTemporaryFileProvider.cs) 使用真实磁盘暂存及 DeleteOnClose，[SampleFileSystem.cs](../samples/TGateway.OpcUa.QuickStart/SampleFileSystem.cs) 经真实 TCP 核对分块上传、精确下载、普通 Close 放弃、仅一次提交以及所有句柄／磁盘条目退出。第三条成功输出为 `PASS: temporary disk staging committed the exact chunked payload, discarded the abandoned write and released every handle.`

`eng/verify_file_model.py` 从冻结官方数据独立核验三个对象的13个方法和8项属性，另有缺方法、宽度、顺序、参数名和归属五组错误声明拒绝记录。
