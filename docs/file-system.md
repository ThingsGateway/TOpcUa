# 文件与目录标准对象

独立服务器通过 `MountFileSystemAsync` 将 `IUaFileSystemProvider` 安装到标准 `Server.FileSystem` 下。每个文件实例具有 FileType 的七项属性和六个方法，每个目录具有 FileDirectoryType 的四个方法。标准方法和 Argument 元数据由 `schema/FileMethods.xml` 增量源生成，标准编号来自具名目录，运行时无需反射或 XML 声明解析。

[临时文件传输](temporary-files.md)复用相同句柄引擎；普通 Close 放弃暂存，CloseAndCommit 发布业务内容。

```csharp
var provider = new UaPhysicalFileSystemProvider(existingRoot, writable: true);
await using var mount = await server.MountFileSystemAsync(provider,
    new UaFileSystemOptions { Name = "Files", MaximumByteStringLength = 65536 }, cancellationToken);

var files = new UaFileSystemClient(client);
var directory = await files.CreateDirectoryAsync(mount.RootId, "incoming", cancellationToken);
var file = await files.CreateFileAsync(directory, "payload.bin", cancellationToken: cancellationToken);
await files.UploadAsync(file.FileNodeId, sourceStream, cancellationToken);
await files.DownloadAsync(file.FileNodeId, destinationStream, cancellationToken);
```

物理根必须已存在，写入由宿主显式开启，默认只读。Provider 归宿主所有；挂载和服务器拥有打开的流及其清理。源流、目标流和客户端传输仍归调用者。文件内容分块传输，不在协议层缓存完整文件。便利上传默认清空原内容；业务已失败时 Close 失败保留原始错误，只有 Close 失败时准确返回释放错误。

## 模式与句柄

`UaFileOpenMode` 使用标准 Read、Write、EraseExisting、Append 位。至少指定 Read 或 Write；EraseExisting 要求 Write。Append 将初始位置移至末尾，随后仍可定位。读者共享，写者与任何其它打开互斥。CreateFile 的 `requestOpen: true` 返回 Write | EraseExisting 句柄，不具有读能力。SetPosition 的 UInt64 输入超过 EOF 时夹至文件长度，Read 到 EOF 返回空数组。

句柄绑定原逻辑 Session 和精确文件对象，整个挂载生命周期不重用。跨 Session、跨文件、关闭后旧句柄不能访问数据。物理断线保留句柄、游标和独占写者；显式恢复同一个 Session 后可用新 `UaFileSystemClient` 继续操作原 NodeId 和句柄。显式 CloseSession、精确闲置到期、卸载和服务器停机取消并排空对应流。

慢 Open、Read、Write 或 Dispose 真正退出前，句柄继续占用配额和写者。物理释放失败时返回 BadResourceUnavailable，保留资源与许可，原 Session 可再次 Close 重试；`CloseFailureCount` 记录失败。取消回调失败但流已退出时仅记录一次，不重复取消已释放的令牌源。永不结束且忽略取消的自定义 Provider 会阻止完整排空，宿主须保证自己的 I/O 最终退出；当前没有强制终止外部 Stream 的机制。

## 目录与一致性

支持 CreateDirectory、CreateFile、标准浏览名 `Delete` 及 MoveOrCopy。变更只能作用于被调用目录的直接子项；不能覆盖已有目标、移动根、将目录放入自身。删除和移动拒绝含打开文件的子树，复制允许共享读者而拒绝在途写者。普通 Open 只在预留许可期间持全挂载门，等待后端打开时其它文件可继续工作。

初始扫描和 `RefreshAsync` 验证整树后原子发布。刷新保留未变化节点及句柄，不能移除或替换打开文件。宿主修改目录后需显式 Refresh；当前不监听外部文件系统事件。创建或复制后模型建立失败回滚本次新目标，移动后尝试移回。后端报告失败但已部分改变磁盘时重新同步真实目录；同步也失败则隔离相关源子树，避免继续公布虚假对象。

路径使用规范相对正斜杠形式；拒绝绝对路径、点段、空段、反斜杠、设备名、备用数据流、危险字符与尾点空格。物理实现逐级拒绝重解析链接，在递归操作的第一次破坏前检查整个子树的名称、链接、数量和深度。宿主须独占管理目录树，不能在检查与实际操作间从外部替换链接；本实现不提供抵御外部文件系统竞态的原子沙箱。

默认挂载预算：10000 条目（包含根）、64 层、256 个打开/打开中/关闭中句柄、每 Session 32 个、每次 ByteString 65536 字节。服务器默认最多 16 个挂载，配置和配额先于副作用校验。`NodeOptions` 的角色及安全声明在首次扫描前固定副本，后继新建节点不受宿主原 DTO 改动影响。UserWritable 当前反映条目/Provider 写能力，逐方法仍执行节点角色及安全授权。

## 可执行例子

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- files-roundtrip opc.tcp://127.0.0.1:48496/files ./sample-output
```

最后一个参数是已经存在的显式产物父目录。[SampleFileSystem.cs](../samples/TGateway.OpcUa.QuickStart/SampleFileSystem.cs) 只在其中创建唯一子目录，通过真实 TCP 创建、跨多块及尾块上传下载、核对正文、定位、断线恢复原 Token/句柄/游标、复制、移动及删除。成功后只删除已经为空的自有子目录；失败时保留未清空目录便于检查。目标框架为 net10.0，当前例子不接入 Gateway。

预期输出：`PASS: file TCP roundtrip preserved chunked bytes, the original session, handle and cursor; move, copy and delete left no entries.`

单文件内存内容及异步提交见[内容绑定](file-content.md)。
