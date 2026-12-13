using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方负载通过独立原生服务完成真实物理文件及目录操作。</summary>
internal sealed partial class ReferenceClient
{
    /// <summary>挂载和独占文件均通过浏览发现，不能依赖服务器私有节点命名。</summary>
    private NodeId _fileRoot, _file;

    /// <summary>从标准文件系统根发现本次挂载及客户端专用文件。</summary>
    private async ValueTask PrepareFileSystemAsync(CancellationToken cancellationToken)
    {
        _fileRoot = await FindFileChildAsync(ObjectIds.FileSystem, FileSystemContract.MountName, cancellationToken);
        _file = await FindFileChildAsync(_fileRoot, FileSystemContract.FileName(_clientIndex), cancellationToken);
    }

    /// <summary>消费完整分页，拒绝重复、远程及缺失身份，异常时归还剩余续点。</summary>
    private async ValueTask<NodeId> FindFileChildAsync(NodeId directory, string name, CancellationToken cancellationToken)
    {
        var response = (BrowseResponse)await _discovery!.TransportChannel.SendRequestAsync(new BrowseRequest
        {
            RequestHeader = Header(),
            NodesToBrowse = new[] { new BrowseDescription { NodeId = directory,
                BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true, NodeClassMask = (uint)NodeClass.Object, ResultMask = (uint)BrowseResultMask.BrowseName } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        var results = response.Results; var found = NodeId.Null; ByteString continuation = default;
        try
        {
            for (var page = 0; ; page++)
            {
                if (results.Count != 1 || page >= 10000) throw new InvalidOperationException("The file directory browse is incomplete.");
                var result = results[0]; Good(result.StatusCode); continuation = result.ContinuationPoint;
                foreach (var reference in result.References)
                {
                    if (reference.BrowseName.Name != name) continue;
                    if (!found.IsNull || reference.NodeId.ServerIndex != 0 || !string.IsNullOrEmpty(reference.NodeId.NamespaceUri))
                        throw new InvalidOperationException("The file directory contains an ambiguous child identity.");
                    found = ExpandedNodeId.ToNodeId(reference.NodeId, _discovery.TransportChannel.MessageContext.NamespaceUris);
                }
                if (continuation.IsEmpty) break;
                var next = (BrowseNextResponse)await _discovery.TransportChannel.SendRequestAsync(new BrowseNextRequest
                { RequestHeader = Header(), ContinuationPoints = new[] { continuation } }, cancellationToken);
                Good(next.ResponseHeader.ServiceResult); continuation = default; results = next.Results;
            }
        }
        finally
        {
            if (!continuation.IsEmpty)
                await _discovery.TransportChannel.SendRequestAsync(new BrowseNextRequest
                {
                    RequestHeader = Header(),
                    ReleaseContinuationPoints = true,
                    ContinuationPoints = new[] { continuation }
                }, cancellationToken);
        }
        if (found.IsNull) throw new InvalidOperationException("The requested file directory child was not found.");
        return found;
    }

    /// <summary>一次操作计入打开、全部块写入、游标、定位、完整读回、EOF和关闭。</summary>
    private async ValueTask FileStreamAsync(int iteration, CancellationToken cancellationToken)
    {
        var opened = await FileCallAsync(_file, MethodIds.FileType_Open, 1, cancellationToken, Variant.From((byte)7));
        var handle = opened[0].GetUInt32();
        try
        {
            await InjectFaultAsync(cancellationToken);
            var length = FileSystemContract.Length(_workload, _batchSize);
            for (var offset = 0; offset < length; offset += FileSystemContract.BlockSize)
                await FileCallAsync(_file, MethodIds.FileType_Write, 0, cancellationToken, Variant.From(handle),
                    Variant.From(ByteString.Create(FileSystemContract.Block(iteration, offset, Math.Min(FileSystemContract.BlockSize, length - offset)))));
            var position = await FileCallAsync(_file, MethodIds.FileType_GetPosition, 1, cancellationToken, Variant.From(handle));
            if (position[0].TypeInfo.BuiltInType != BuiltInType.UInt64 || position[0].TypeInfo.ValueRank != ValueRanks.Scalar
                || position[0].GetUInt64() != (ulong)length) throw new InvalidOperationException("The file write position is incorrect.");
            await FileCallAsync(_file, MethodIds.FileType_SetPosition, 0, cancellationToken, Variant.From(handle), Variant.From(0UL));
            for (var offset = 0; offset < length; offset += FileSystemContract.BlockSize)
            {
                var count = Math.Min(FileSystemContract.BlockSize, length - offset);
                var read = await FileCallAsync(_file, MethodIds.FileType_Read, 1, cancellationToken, Variant.From(handle), Variant.From(count));
                if (read[0].TypeInfo.BuiltInType != BuiltInType.ByteString || read[0].TypeInfo.ValueRank != ValueRanks.Scalar
                    || !read[0].GetByteString().Memory.Span.SequenceEqual(FileSystemContract.Block(iteration, offset, count)))
                    throw new InvalidOperationException("The physical file contents do not match the completed writes.");
            }
            var eof = await FileCallAsync(_file, MethodIds.FileType_Read, 1, cancellationToken, Variant.From(handle), Variant.From(1));
            if (eof[0].TypeInfo.BuiltInType != BuiltInType.ByteString || eof[0].TypeInfo.ValueRank != ValueRanks.Scalar || !eof[0].GetByteString().IsEmpty)
                throw new InvalidOperationException("The file did not report EOF.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await FileCallAsync(_file, MethodIds.FileType_Close, 0, cleanup.Token, Variant.From(handle));
        }
    }

    /// <summary>真实目录事务包含文件创建、写入、复制、移动、浏览验证和全部删除。</summary>
    private async ValueTask FileDirectoryAsync(int iteration, CancellationToken cancellationToken)
    {
        var createdDirectory = await FileCallAsync(_fileRoot, MethodIds.FileDirectoryType_CreateDirectory, 1, cancellationToken, Variant.From("Directory." + _clientIndex));
        var directory = createdDirectory[0].GetNodeId();
        try
        {
            var created = await FileCallAsync(directory, MethodIds.FileDirectoryType_CreateFile, 2, cancellationToken, Variant.From("Source.bin"), Variant.From(true));
            var source = created[0].GetNodeId(); var writer = created[1].GetUInt32();
            try
            {
                await InjectFaultAsync(cancellationToken);
                await FileCallAsync(source, MethodIds.FileType_Write, 0, cancellationToken,
                    Variant.From(writer), Variant.From(ByteString.Create(FileSystemContract.Block(iteration, 0, 4096))));
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await FileCallAsync(source, MethodIds.FileType_Close, 0, cleanup.Token, Variant.From(writer));
            }
            var copied = await FileCallAsync(directory, MethodIds.FileDirectoryType_MoveOrCopy, 1, cancellationToken,
                Variant.From(source), Variant.From(directory), Variant.From(true), Variant.From("Copy.bin"));
            var copy = copied[0].GetNodeId();
            if (await FindFileChildAsync(directory, "Copy.bin", cancellationToken) != copy)
                throw new InvalidOperationException("The copied file was not published in the directory model.");
            var opened = await FileCallAsync(copy, MethodIds.FileType_Open, 1, cancellationToken, Variant.From((byte)1));
            var handle = opened[0].GetUInt32();
            try
            {
                var read = await FileCallAsync(copy, MethodIds.FileType_Read, 1, cancellationToken, Variant.From(handle), Variant.From(4096));
                if (!read[0].GetByteString().Memory.Span.SequenceEqual(FileSystemContract.Block(iteration, 0, 4096)))
                    throw new InvalidOperationException("The copied physical file contents are incorrect.");
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await FileCallAsync(copy, MethodIds.FileType_Close, 0, cleanup.Token, Variant.From(handle));
            }
            var moved = await FileCallAsync(directory, MethodIds.FileDirectoryType_MoveOrCopy, 1, cancellationToken,
                Variant.From(copy), Variant.From(directory), Variant.From(false), Variant.From("Moved.bin"));
            if (await FindFileChildAsync(directory, "Moved.bin", cancellationToken) != moved[0].GetNodeId())
                throw new InvalidOperationException("The moved file was not published in the directory model.");
            await FileCallAsync(directory, MethodIds.FileDirectoryType_DeleteFileSystemObject, 0, cancellationToken, Variant.From(source));
            await FileCallAsync(directory, MethodIds.FileDirectoryType_DeleteFileSystemObject, 0, cancellationToken, moved[0]);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await FileCallAsync(_fileRoot, MethodIds.FileDirectoryType_DeleteFileSystemObject, 0, cleanup.Token, Variant.From(directory));
        }
    }

    /// <summary>所有输出保留官方Variant类型，完整检查服务、方法和输入参数状态。</summary>
    private async ValueTask<ArrayOf<Variant>> FileCallAsync(NodeId target, NodeId method, int outputCount, CancellationToken cancellationToken, params Variant[] arguments)
    {
        var response = (CallResponse)await _discovery!.TransportChannel.SendRequestAsync(new CallRequest
        {
            RequestHeader = Header(),
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = target, MethodId = method, InputArguments = arguments } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("The file method result is incomplete.");
        var result = response.Results[0]; Good(result.StatusCode);
        foreach (var status in result.InputArgumentResults) Good(status);
        if (result.OutputArguments.Count != outputCount) throw new InvalidOperationException("The file method output shape is incorrect.");
        return result.OutputArguments;
    }
}
