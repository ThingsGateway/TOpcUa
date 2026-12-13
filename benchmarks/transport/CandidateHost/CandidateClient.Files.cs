using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>通过真实标准Call及物理存储完成有界文件流与目录事务。</summary>
internal sealed partial class CandidateClient
{
    /// <summary>浏览所得文件和挂载身份只属于当前服务器实例。</summary>
    private UaNodeId _fileRoot, _file;

    /// <summary>从标准Server.FileSystem开始查找，双方不同的内部节点命名不进入合同。</summary>
    private async ValueTask PrepareFileSystemAsync(CancellationToken cancellationToken)
    {
        var files = new UaFileSystemClient(_client);
        _fileRoot = await files.FindChildAsync(UaNodeIds.FileSystem, FileSystemContract.MountName, cancellationToken);
        _file = await files.FindChildAsync(_fileRoot, FileSystemContract.FileName(_clientIndex), cancellationToken);
    }

    /// <summary>完整操作包括打开、分块写入、游标核验、定位、逐块读回、EOF及关闭。</summary>
    private async ValueTask FileStreamAsync(int iteration, CancellationToken cancellationToken)
    {
        var opened = await FileCallAsync(_file, UaNodeIds.FileTypeOpen, 1, cancellationToken, UaVariant.FromByte(7));
        if (opened[0].Type != UaBuiltInType.UInt32 || opened[0].IsArray) throw new InvalidOperationException("Open did not return a UInt32 file handle.");
        var handle = opened[0].GetUInt32();
        try
        {
            await InjectFaultAsync(cancellationToken);
            var length = FileSystemContract.Length(_workload, _batchSize);
            for (var offset = 0; offset < length; offset += FileSystemContract.BlockSize)
            {
                var block = FileSystemContract.Block(iteration, offset, Math.Min(FileSystemContract.BlockSize, length - offset));
                await FileCallAsync(_file, UaNodeIds.FileTypeWrite, 0, cancellationToken,
                    UaVariant.FromUInt32(handle), new UaVariant(UaBuiltInType.ByteString, block));
            }
            var position = await FileCallAsync(_file, UaNodeIds.FileTypeGetPosition, 1, cancellationToken, UaVariant.FromUInt32(handle));
            if (position[0].Type != UaBuiltInType.UInt64 || position[0].IsArray || position[0].GetUInt64() != (ulong)length)
                throw new InvalidOperationException("The file write position is incorrect.");
            await FileCallAsync(_file, UaNodeIds.FileTypeSetPosition, 0, cancellationToken, UaVariant.FromUInt32(handle), UaVariant.FromUInt64(0));
            for (var offset = 0; offset < length; offset += FileSystemContract.BlockSize)
            {
                var count = Math.Min(FileSystemContract.BlockSize, length - offset);
                var read = await FileCallAsync(_file, UaNodeIds.FileTypeRead, 1, cancellationToken, UaVariant.FromUInt32(handle), UaVariant.FromInt32(count));
                if (read[0].Type != UaBuiltInType.ByteString || read[0].IsArray || read[0].Value is not byte[] bytes
                    || !bytes.AsSpan().SequenceEqual(FileSystemContract.Block(iteration, offset, count)))
                    throw new InvalidOperationException("The physical file contents do not match the completed writes.");
            }
            var eof = await FileCallAsync(_file, UaNodeIds.FileTypeRead, 1, cancellationToken, UaVariant.FromUInt32(handle), UaVariant.FromInt32(1));
            if (eof[0].Type != UaBuiltInType.ByteString || eof[0].IsArray || eof[0].Value is byte[] { Length: > 0 })
                throw new InvalidOperationException("The file did not report EOF.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await FileCallAsync(_file, UaNodeIds.FileTypeClose, 0, cleanup.Token, UaVariant.FromUInt32(handle));
        }
    }

    /// <summary>目录和副本由标准方法创建并浏览验证，完成后按真实所有权逐项删除。</summary>
    private async ValueTask FileDirectoryAsync(int iteration, CancellationToken cancellationToken)
    {
        var files = new UaFileSystemClient(_client);
        var directory = await files.CreateDirectoryAsync(_fileRoot, "Directory." + _clientIndex, cancellationToken);
        try
        {
            var created = await files.CreateFileAsync(directory, "Source.bin", true, cancellationToken);
            try
            {
                await InjectFaultAsync(cancellationToken);
                files = new UaFileSystemClient(_client);
                await files.WriteFileAsync(created.FileNodeId, created.FileHandle, FileSystemContract.Block(iteration, 0, 4096), cancellationToken);
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await files.CloseFileAsync(created.FileNodeId, created.FileHandle, cleanup.Token);
            }
            var copy = await files.MoveOrCopyAsync(directory, created.FileNodeId, directory, true, "Copy.bin", cancellationToken);
            var found = await files.FindChildAsync(directory, "Copy.bin", cancellationToken);
            if (found != copy) throw new InvalidOperationException("The copied file was not published in the directory model.");
            var handle = await files.OpenFileAsync(copy, UaFileOpenMode.Read, cancellationToken);
            try
            {
                var bytes = await files.ReadFileAsync(copy, handle, 4096, cancellationToken);
                if (!bytes.AsSpan().SequenceEqual(FileSystemContract.Block(iteration, 0, 4096)))
                    throw new InvalidOperationException("The copied physical file contents are incorrect.");
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await files.CloseFileAsync(copy, handle, cleanup.Token);
            }
            var moved = await files.MoveOrCopyAsync(directory, copy, directory, false, "Moved.bin", cancellationToken);
            if (await files.FindChildAsync(directory, "Moved.bin", cancellationToken) != moved)
                throw new InvalidOperationException("The moved file was not published in the directory model.");
            await files.DeleteAsync(directory, created.FileNodeId, cancellationToken);
            await files.DeleteAsync(directory, moved, cancellationToken);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await files.DeleteAsync(_fileRoot, directory, cleanup.Token);
        }
    }

    /// <summary>每个文件方法独立校验服务、方法、输入状态及完整输出形状。</summary>
    private async ValueTask<UaVariant[]> FileCallAsync(UaNodeId target, UaNodeId method, int outputCount, CancellationToken cancellationToken, params UaVariant[] arguments)
    {
        var response = await _client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
            { ObjectId = target, MethodId = method, InputArguments = arguments } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 }) throw new InvalidOperationException("The file method result is incomplete.");
        var result = response.Results[0]; Good(result.StatusCode);
        foreach (var status in result.InputArgumentResults ?? Array.Empty<uint>()) Good(status);
        var outputs = result.OutputArguments ?? Array.Empty<UaVariant>();
        if (outputs.Length != outputCount) throw new InvalidOperationException("The file method output shape is incorrect.");
        return outputs;
    }
}
