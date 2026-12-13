using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 标准FileType与FileDirectoryType客户端，不拥有传输；恢复逻辑会话后可用原NodeId和句柄继续操作。
/// </summary>
public sealed class UaFileSystemClient
{
    /// <summary>调用现有源生成Call/Browse服务，全部线类型由静态codec处理。</summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>用于便利上传/下载的默认分块，原始Read/Write仍由实际服务器能力判断。</summary>
    public int BlockSize { get; }

    /// <summary>绑定已建立逻辑会话的传输，不创建、关闭或接管调用者的会话。</summary>
    public UaFileSystemClient(IUaServiceTransport transport, int blockSize = 65536)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(blockSize, 16 * 1024 * 1024);
        _transport = transport;
        BlockSize = blockSize;
    }

    /// <summary>打开已有文件，返回仅由当前逻辑会话和指定对象共同授权的服务器句柄。</summary>
    public async ValueTask<uint> OpenFileAsync(UaNodeId fileId, UaFileOpenMode mode, CancellationToken cancellationToken = default)
    {
        UaFileOpenModes.Validate(mode);
        var result = await CallAsync(fileId, UaNodeIds.FileTypeOpen, 1, cancellationToken, UaVariant.FromByte((byte)mode)).ConfigureAwait(false);
        return Output<uint>(result, 0, UaBuiltInType.UInt32);
    }

    /// <summary>关闭并等待服务器释放真实流；调用者负责关闭所有取得的句柄。</summary>
    public async ValueTask CloseFileAsync(UaNodeId fileId, uint handle, CancellationToken cancellationToken = default)
        => _ = await CallAsync(fileId, UaNodeIds.FileTypeClose, 0, cancellationToken, UaVariant.FromUInt32(handle)).ConfigureAwait(false);

    /// <summary>业务操作已经失败时用独立的五秒预算归还句柄，保留原操作异常。</summary>
    internal async ValueTask CloseBestEffortAsync(UaNodeId fileId, uint handle)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await CloseFileAsync(fileId, handle, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is UaException or IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>读取指定最大字节数，EOF是空数组；长度超过服务器配额时保留其精确状态码。</summary>
    public async ValueTask<byte[]> ReadFileAsync(UaNodeId fileId, uint handle, int length, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var result = await CallAsync(fileId, UaNodeIds.FileTypeRead, 1, cancellationToken, UaVariant.FromUInt32(handle), UaVariant.FromInt32(length)).ConfigureAwait(false);
        var output = result.OutputArguments![0];
        if (output.Type != UaBuiltInType.ByteString || output.IsArray || output.Dimensions != null || output.Value is not (null or byte[]))
            throw InvalidResponse();
        var data = (byte[]?)output.Value ?? Array.Empty<byte>();
        if (data.Length > length) throw InvalidResponse();
        return data;
    }

    /// <summary>请求完成前调用者不得修改输入数组，避免编码正在借用的文件内容发生变化。</summary>
    public async ValueTask WriteFileAsync(UaNodeId fileId, uint handle, byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        _ = await CallAsync(fileId, UaNodeIds.FileTypeWrite, 0, cancellationToken, UaVariant.FromUInt32(handle), new UaVariant(UaBuiltInType.ByteString, data)).ConfigureAwait(false);
    }

    /// <summary>完整保留UInt64游标，不经过Double或有损JSON数值转换。</summary>
    public async ValueTask<ulong> GetPositionAsync(UaNodeId fileId, uint handle, CancellationToken cancellationToken = default)
    {
        var result = await CallAsync(fileId, UaNodeIds.FileTypeGetPosition, 1, cancellationToken, UaVariant.FromUInt32(handle)).ConfigureAwait(false);
        return Output<ulong>(result, 0, UaBuiltInType.UInt64);
    }

    /// <summary>按标准语义由服务器把超出EOF的位置夹到末尾，客户端保留完整UInt64输入。</summary>
    public async ValueTask SetPositionAsync(UaNodeId fileId, uint handle, ulong position, CancellationToken cancellationToken = default)
        => _ = await CallAsync(fileId, UaNodeIds.FileTypeSetPosition, 0, cancellationToken, UaVariant.FromUInt32(handle), UaVariant.FromUInt64(position)).ConfigureAwait(false);

    /// <summary>只创建直接子目录，名称不能包含路径段、绝对地址或系统分隔符。</summary>
    public async ValueTask<UaNodeId> CreateDirectoryAsync(UaNodeId directoryId, string name, CancellationToken cancellationToken = default)
    {
        _ = UaFilePath.Child(string.Empty, name);
        var result = await CallAsync(directoryId, UaNodeIds.FileDirectoryTypeCreateDirectory, 1, cancellationToken, new UaVariant(UaBuiltInType.String, name)).ConfigureAwait(false);
        return Output<UaNodeId>(result, 0, UaBuiltInType.NodeId);
    }

    /// <summary>可选择创建后以Write和EraseExisting打开；未请求打开时返回的句柄为零。</summary>
    public async ValueTask<UaCreatedFile> CreateFileAsync(UaNodeId directoryId, string name, bool requestOpen = false, CancellationToken cancellationToken = default)
    {
        _ = UaFilePath.Child(string.Empty, name);
        var result = await CallAsync(directoryId, UaNodeIds.FileDirectoryTypeCreateFile, 2, cancellationToken,
            new UaVariant(UaBuiltInType.String, name), UaVariant.FromBoolean(requestOpen)).ConfigureAwait(false);
        return new UaCreatedFile(Output<UaNodeId>(result, 0, UaBuiltInType.NodeId), Output<uint>(result, 1, UaBuiltInType.UInt32));
    }

    /// <summary>删除被调用目录直接组织的文件或目录，打开的文件和含打开文件的子树由服务器拒绝。</summary>
    public async ValueTask DeleteAsync(UaNodeId directoryId, UaNodeId objectId, CancellationToken cancellationToken = default)
        => _ = await CallAsync(directoryId, UaNodeIds.FileDirectoryTypeDeleteFileSystemObject, 0, cancellationToken, new UaVariant(UaBuiltInType.NodeId, objectId)).ConfigureAwait(false);

    /// <summary>在同一挂载内移动或复制直接子对象，空名称表示保留源名称，不能覆盖目标。</summary>
    public async ValueTask<UaNodeId> MoveOrCopyAsync(UaNodeId directoryId, UaNodeId sourceId, UaNodeId destinationDirectoryId,
        bool copy, string? newName = null, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(newName)) _ = UaFilePath.Child(string.Empty, newName);
        var result = await CallAsync(directoryId, UaNodeIds.FileDirectoryTypeMoveOrCopy, 1, cancellationToken,
            new UaVariant(UaBuiltInType.NodeId, sourceId), new UaVariant(UaBuiltInType.NodeId, destinationDirectoryId),
            UaVariant.FromBoolean(copy), new UaVariant(UaBuiltInType.String, newName)).ConfigureAwait(false);
        return Output<UaNodeId>(result, 0, UaBuiltInType.NodeId);
    }

    /// <summary>分页查找直接子条目，失败或取消时尝试释放已取得的续点，不物化整个文件目录。</summary>
    public async ValueTask<UaNodeId> FindChildAsync(UaNodeId directoryId, string name, CancellationToken cancellationToken = default)
    {
        _ = UaFilePath.Child(string.Empty, name);
        byte[]? continuation = null;
        UaNodeId found = default;
        var failed = false;
        try
        {
            var response = await _transport.BrowseAsync(new BrowseRequest
            {
                NodesToBrowse = new[] { new BrowseDescription
            {
                NodeId = directoryId, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HierarchicalReferences,
                IncludeSubtypes = true, NodeClassMask = (uint)NodeClass.Object, ResultMask = UaBrowseResultMasks.BrowseName
            } }
            }, cancellationToken).ConfigureAwait(false);
            var results = response.Results;
            var pages = 0;
            while (true)
            {
                if (results is not { Length: 1 } || ++pages > 10000) throw InvalidResponse();
                var result = results[0];
                continuation = result.ContinuationPoint;
                RequireGood(result.StatusCode);
                foreach (var reference in result.References ?? Array.Empty<ReferenceDescription>())
                {
                    if (reference.BrowseName.Name != name) continue;
                    if (!found.IsNull || reference.NodeId.ServerIndex != 0 || reference.NodeId.NamespaceUri != null || reference.NodeId.NodeId.IsNull)
                        throw InvalidResponse();
                    found = reference.NodeId.NodeId;
                }
                if (continuation is not { Length: > 0 }) break;
                var next = await _transport.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation } }, cancellationToken).ConfigureAwait(false);
                continuation = null;
                results = next.Results;
            }
            if (found.IsNull) throw new UaException(UaStatusCodes.BadNotFound, "The requested child was not found in the directory.");
            return found;
        }
        catch { failed = true; throw; }
        finally
        {
            if (continuation is { Length: > 0 })
                try { await _transport.BrowseNextAsync(new BrowseNextRequest { ReleaseContinuationPoints = true, ContinuationPoints = new[] { continuation } }, CancellationToken.None).ConfigureAwait(false); }
                catch when (failed) { }
        }
    }

    /// <summary>分块下载到调用者拥有的可写流，内存与单个块有关，失败也尝试关闭已取得的服务器句柄。</summary>
    public async ValueTask DownloadAsync(UaNodeId fileId, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("The destination stream must be writable.", nameof(destination));
        var handle = await OpenFileAsync(fileId, UaFileOpenMode.Read, cancellationToken).ConfigureAwait(false);
        var failed = false;
        try
        {
            while (true)
            {
                var data = await ReadFileAsync(fileId, handle, BlockSize, cancellationToken).ConfigureAwait(false);
                if (data.Length == 0) break;
                await destination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            }
        }
        catch { failed = true; throw; }
        finally
        {
            try { await CloseFileAsync(fileId, handle, CancellationToken.None).ConfigureAwait(false); }
            catch when (failed) { }
        }
    }

    /// <summary>使用一个可复用块上传已有文件，默认清空，源流始终归调用者拥有。</summary>
    public async ValueTask UploadAsync(UaNodeId fileId, Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("The source stream must be readable.", nameof(source));
        var handle = await OpenFileAsync(fileId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, cancellationToken).ConfigureAwait(false);
        var failed = false;
        try
        {
            var buffer = new byte[BlockSize];
            while (true)
            {
                var read = await source.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                await WriteFileAsync(fileId, handle, read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch { failed = true; throw; }
        finally
        {
            try { await CloseFileAsync(fileId, handle, CancellationToken.None).ConfigureAwait(false); }
            catch when (failed) { }
        }
    }

    /// <summary>精确验证单项Call结果及输出数量，服务级成功不能掩盖文件方法失败或残缺输出。</summary>
    private async ValueTask<CallMethodResult> CallAsync(UaNodeId objectId, UaNodeId methodId, int outputCount, CancellationToken cancellationToken, params UaVariant[] arguments)
    {
        if (objectId.IsNull) throw new ArgumentException("A file-system object identity is required.", nameof(objectId));
        var response = await _transport.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = objectId, MethodId = methodId, InputArguments = arguments
        } }
        }, cancellationToken).ConfigureAwait(false);
        if (response.Results is not { Length: 1 }) throw InvalidResponse();
        var result = response.Results[0];
        if (result == null) throw InvalidResponse();
        RequireGood(result.StatusCode);
        if ((result.OutputArguments?.Length ?? 0) != outputCount) throw InvalidResponse();
        if (!result.MatchesInputCount(arguments.Length))
            throw InvalidResponse();
        if (result.InputArgumentResults != null)
            foreach (var status in result.InputArgumentResults) RequireGood(status);
        return result;
    }

    /// <summary>值类型和协议标量标签必须同时匹配，避免伪造的成功响应触发静默数值转换。</summary>
    private static T Output<T>(CallMethodResult result, int index, UaBuiltInType type)
    {
        var value = result.OutputArguments![index];
        if (value.Type != type || value.IsArray || value.Dimensions != null || value.Value is not T typed
            || typed is UaNodeId nodeId && nodeId.IsNull) throw InvalidResponse();
        return typed;
    }

    /// <summary>保留服务器准确状态，错误诊断不包含实际provider物理路径。</summary>
    private static void RequireGood(uint status)
    {
        if ((status & UaStatusCodeMasks.BadSeverity) != 0) throw new UaException(status, "The standard file-system operation failed.");
    }

    /// <summary>线上输出违反标准签名时明确失败，不能以默认零值冒充成功结果。</summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The file-system response does not match its standard signature.");
}

/// <summary>
/// CreateFile返回的对象身份及可选已打开句柄，所有权属于调用该方法的逻辑会话。
/// </summary>
public readonly record struct UaCreatedFile(UaNodeId FileNodeId, uint FileHandle);
