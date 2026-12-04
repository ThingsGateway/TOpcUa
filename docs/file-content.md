# 单文件内容绑定

`UaContentFileProvider` 将一份有界内容作为 FileType 根直接安装到指定 Object 下，复用同一套源生成方法、会话句柄、容量、恢复和关闭引擎。默认挂到标准 FileSystem 下，也可指定 `UaFileSystemOptions.ParentNodeId`。原物理目录用法保持不变。

```csharp
var provider = new UaContentFileProvider(initialContent,
    async (content, cancellationToken) => await SaveAsync(content, cancellationToken),
    maximumBytes: 1024 * 1024, mimeType: "application/octet-stream");
await using var binding = await server.MountFileSystemAsync(provider,
    new UaFileSystemOptions { Name = "Configuration.bin", ParentNodeId = parentObjectId }, cancellationToken);
var files = new UaFileSystemClient(client);
await files.UploadAsync(binding.RootId, source, cancellationToken);
await files.DownloadAsync(binding.RootId, destination, cancellationToken);
```

省略提交回调时只读。构造和 `UpdateContentAsync` 复制外部输入，读者直接持有内部不可变快照，不为每次打开复制完整正文。外部更新允许旧读者继续读取旧内容；后继打开读取新内容，调用挂载 `RefreshAsync` 可同步 Size 等线上元数据。活动写者存在时禁止外部更新。Provider 和宿主提交者均归调用方，挂载不释放它们。

写者独占自己的有界缓冲；Read/Write/Append/Erase 和定位语义与物理文件相同。增长、截断及 Seek 在改变正文、游标或分配前校验 `MaximumBytes`。内部 MemoryStream 的倍增容量也受上限限制。普通 Flush 不提交，Close 在异步提交成功后一次发布最终正文并归还许可。提交回调收到的是借用的只读最终正文，不能修改该存储；如需可变或独立生命周期应自行复制。

提交失败保持原已提交正文、缓冲、写者和协议句柄配额，下一次 Close 重试同一正文。并发 Close 共享一次在途提交；关闭发起后停止普通 I/O。Session 退役及停机仍按普通 Close 执行提交；这不是 TemporaryFileTransfer 的提交/丢弃合同。自定义提交回调必须最终完成，当前 Dispose 阶段使用独立于原写请求的取消边界，不会因原请求取消而丢弃已持有的资源。

所有标准调用仍走真实服务与节点授权。父节点必须存在且为 Object，无效父节点先于 Provider 打开和模型实例安装拒绝。绑定根是文件，没有目录子项，目录创建/删除/移动接口明确不支持；卸载删除协议模型，Provider 内容仍可由宿主复用。

[files-roundtrip](../samples/TGateway.OpcUa.QuickStart/SampleFileSystem.cs) 同时演示物理文件和 Server 下单文件内存绑定，验证异步提交的精确正文及后继下载。可执行命令见[文件系统](file-system.md)。
