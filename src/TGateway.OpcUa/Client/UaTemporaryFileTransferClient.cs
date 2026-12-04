using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 标准临时文件客户端；每次Generate捕获原会话，不重放生成，下载和上传具有独立字节与调用预算。
/// </summary>
public sealed class UaTemporaryFileTransferClient
{
    /// <summary>基础传输可供多次生成，单个生成文件随后持有自己的原会话绑定。</summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>实际安装的TemporaryFileTransferType对象，不是类型声明节点。</summary>
    private readonly UaNodeId _transferId;

    /// <summary>不可变预算在构造时验证，所有生成文件共用同一配置。</summary>
    private readonly UaTemporaryFileClientOptions _options;

    /// <summary>借用已建立的服务传输及传输根，不创建、关闭或接管会话。</summary>
    public UaTemporaryFileTransferClient(IUaServiceTransport transport, UaNodeId transferId, UaTemporaryFileClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (transferId.IsNull) throw new ArgumentException("A temporary transfer object identity is required.", nameof(transferId));
        _transport = transport;
        _transferId = transferId;
        _options = options ?? new UaTemporaryFileClientOptions();
        _options.Validate();
    }

    /// <summary>生成一次只读文件，非空完成状态机达到ReadTransfer后才交付；失败关闭已取得的原句柄。</summary>
    public ValueTask<UaTemporaryFile> GenerateForReadAsync(UaVariant options = default, CancellationToken cancellationToken = default)
        => GenerateAsync(options, false, cancellationToken);

    /// <summary>生成一次独立写入暂存文件，调用者必须显式Commit或Close放弃。</summary>
    public ValueTask<UaTemporaryFile> GenerateForWriteAsync(UaVariant options = default, CancellationToken cancellationToken = default)
        => GenerateAsync(options, true, cancellationToken);

    /// <summary>先取得并固定有效文件/句柄，再检查其余输出，防止错误完成状态机让已生成资源失去所有者。</summary>
    private async ValueTask<UaTemporaryFile> GenerateAsync(UaVariant options, bool writing, CancellationToken cancellationToken)
    {
        var transport = UaSessionTransport.Capture(_transport);
        UaTemporaryFile? file = null;
        try
        {
            var result = await CallAsync(transport, _transferId, writing ? UaNodeIds.TemporaryFileTransferTypeGenerateFileForWrite
                : UaNodeIds.TemporaryFileTransferTypeGenerateFileForRead, cancellationToken, options).ConfigureAwait(false);
            var values = result.OutputArguments;
            if (values is not { Length: >= 2 }) throw InvalidResponse();
            var fileId = NodeIdOutput(values[0], false);
            if (values[1].Type != UaBuiltInType.UInt32 || values[1].IsArray || values[1].Dimensions != null || values[1].Value is not uint handle)
                throw InvalidResponse();
            var completion = !writing && values.Length >= 3 && values[2].Type == UaBuiltInType.NodeId && !values[2].IsArray
                && values[2].Dimensions == null && values[2].Value is UaNodeId id ? id : default;
            file = new UaTemporaryFile(transport, _transferId, fileId, handle, writing, completion, _options);
            ValidateInputs(result, 1);
            if (values.Length != (writing ? 2 : 3)) throw InvalidResponse();
            if (!writing)
            {
                _ = NodeIdOutput(values[2], true);
                await WaitForCompletionAsync(transport, completion, true, _options, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return file;
        }
        catch (Exception failure)
        {
            if (file != null)
                try { await file.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("Temporary file generation and cleanup both failed.", failure, cleanup); }
            throw;
        }
    }

    /// <summary>
    /// 分块下载到调用者流；空文件允许零预算，最后用多一字节探测，超额数据不会写入目标。
    /// </summary>
    public async ValueTask DownloadAsync(Stream destination, long maximumBytes, UaVariant options = default, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        if (!destination.CanWrite) throw new ArgumentException("The destination stream must be writable.", nameof(destination));
        var file = await GenerateForReadAsync(options, cancellationToken).ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            long total = 0;
            for (var call = 0; call < _options.MaximumReadCalls; call++)
            {
                var remaining = maximumBytes - total;
                var length = remaining < _options.BlockSize ? checked((int)remaining + 1) : _options.BlockSize;
                var data = await file.ReadAsync(length, cancellationToken).ConfigureAwait(false);
                if (data.Length == 0) return;
                if (data.Length > remaining) throw new UaException(UaStatusCodes.BadOutOfRange, "The temporary file exceeds the download byte limit.");
                await destination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                total += data.Length;
            }
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The temporary file exceeded the download read-call limit.");
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try { await file.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (failure != null) { throw new AggregateException("Temporary file download and cleanup both failed.", failure, cleanup); }
        }
    }

    /// <summary>有界上传后才显式提交，失败用原会话Close放弃；源流始终由调用者拥有。</summary>
    public async ValueTask UploadAsync(Stream source, long maximumBytes, UaVariant options = default, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        if (!source.CanRead) throw new ArgumentException("The source stream must be readable.", nameof(source));
        var file = await GenerateForWriteAsync(options, cancellationToken).ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            var buffer = new byte[_options.BlockSize];
            long total = 0;
            var writes = 0;
            while (true)
            {
                var remaining = maximumBytes - total;
                var length = remaining < buffer.Length ? checked((int)remaining + 1) : buffer.Length;
                var received = await source.ReadAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                if (received == 0) break;
                if (received > remaining) throw new UaException(UaStatusCodes.BadOutOfRange, "The temporary source exceeds the upload byte limit.");
                if (writes++ >= _options.MaximumWriteCalls) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The temporary upload exceeded the write-call limit.");
                await file.WriteAsync(received == buffer.Length ? buffer : buffer.AsSpan(0, received).ToArray(), cancellationToken).ConfigureAwait(false);
                total += received;
            }
            await file.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try { await file.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (failure != null) { throw new AggregateException("Temporary file upload and cleanup both failed.", failure, cleanup); }
        }
    }

    /// <summary>只执行一次Call并校验服务和方法状态；生成成功的资源所有权先于其余诊断验证固定。</summary>
    internal static async ValueTask<CallMethodResult> CallAsync(IUaServiceTransport transport, UaNodeId owner, UaNodeId method,
        CancellationToken cancellationToken, params UaVariant[] inputs)
    {
        var response = await transport.CallAsync(new CallRequest { MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = owner, MethodId = method, InputArguments = inputs
        } } }, cancellationToken).ConfigureAwait(false);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0] is not { } result) throw InvalidResponse();
        RequireGood(result.StatusCode);
        return result;
    }

    /// <summary>成功方法的输入状态或诊断也须精确匹配签名；已有文件/句柄不能因此失去清理所有者。</summary>
    internal static void ValidateInputs(CallMethodResult result, int count)
    {
        if (result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != count
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != count) throw InvalidResponse();
        if (result.InputArgumentResults != null)
            foreach (var status in result.InputArgumentResults) RequireGood(status);
    }

    /// <summary>NodeId输出必须是精确标量标签，完成状态机可空，文件身份不可空。</summary>
    internal static UaNodeId NodeIdOutput(UaVariant value, bool allowNull)
    {
        if (value.Type != UaBuiltInType.NodeId || value.IsArray || value.Dimensions != null || value.Value is not UaNodeId id || !allowNull && id.IsNull)
            throw InvalidResponse();
        return id;
    }

    /// <summary>一次解析CurrentState/Id，再有界读取终态；空完成身份代表同步操作成功。</summary>
    internal static async ValueTask WaitForCompletionAsync(IUaServiceTransport transport, UaNodeId completion, bool reading,
        UaTemporaryFileClientOptions options, CancellationToken cancellationToken)
    {
        if (completion.IsNull) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.CompletionTimeout);
        try
        {
            var translated = await transport.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
            {
                BrowsePaths = new[] { new BrowsePath { StartingNode = completion, RelativePath = new RelativePath { Elements = new[]
                {
                    new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, "CurrentState") },
                    new RelativePathElement { ReferenceTypeId = UaNodeIds.HasProperty, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, "Id") }
                } } } }
            }, deadline.Token).ConfigureAwait(false);
            RequireGood(translated.ResponseHeader.ServiceResult);
            if (translated.Results is not { Length: 1 } || translated.Results[0] is not { } path) throw InvalidResponse();
            RequireGood(path.StatusCode);
            if (path.Targets is not { Length: 1 } || path.Targets[0] is not { } target || target.RemainingPathIndex != uint.MaxValue
                || target.TargetId.ServerIndex != 0 || target.TargetId.NamespaceUri != null || target.TargetId.NodeId.IsNull) throw InvalidResponse();
            var request = new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = target.TargetId.NodeId, AttributeId = UaAttributeIds.Value } } };
            for (var poll = 0; poll < options.MaximumCompletionPolls; poll++)
            {
                var read = await transport.ReadAsync(request, deadline.Token).ConfigureAwait(false);
                RequireGood(read.ResponseHeader.ServiceResult);
                if (read.Results is not { Length: 1 }) throw InvalidResponse();
                RequireGood(read.Results[0].StatusCode);
                if (read.Results[0].Value is not { } value) throw InvalidResponse();
                var state = NodeIdOutput(value, false);
                if (state == (reading ? UaNodeIds.FileTransferStateMachineTypeReadTransfer : UaNodeIds.FileTransferStateMachineTypeIdle)) return;
                if (state == UaNodeIds.FileTransferStateMachineTypeError)
                    throw new UaException(UaStatusCodes.BadInvalidState, "The temporary file completion state reports an error.");
                if (poll + 1 < options.MaximumCompletionPolls) await Task.Delay(options.CompletionPollInterval, deadline.Token).ConfigureAwait(false);
            }
            throw new UaException(UaStatusCodes.BadTimeout, "The temporary file completion state did not reach its target within the poll limit.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UaException(UaStatusCodes.BadTimeout, "The temporary file completion deadline expired.");
        }
    }

    /// <summary>保留远端准确协议状态，诊断不包含宿主物理存储信息。</summary>
    private static void RequireGood(uint status)
    {
        if ((status & UaStatusCodeMasks.BadSeverity) != 0) throw new UaException(status, "The temporary file operation failed.");
    }

    /// <summary>残缺输出不得用默认身份或零句柄冒充一次成功生成。</summary>
    internal static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The temporary file response does not match its standard signature.");
}
