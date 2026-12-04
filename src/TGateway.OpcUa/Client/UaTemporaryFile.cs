using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 一个生成的临时文件及原逻辑会话；客户端串行处理游标和终结，Dispose执行有界放弃并可在失败后重试。
/// </summary>
public sealed class UaTemporaryFile : IAsyncDisposable
{
    /// <summary>固定原会话，清理和提交不会转发给后继认证标识。</summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>与本文件共用的标准FileType操作，传输生命周期仍归外部客户端。</summary>
    private readonly UaFileSystemClient _files;

    /// <summary>生成它的传输根，CloseAndCommit只带本传输内唯一句柄。</summary>
    private readonly UaNodeId _transferId;

    /// <summary>固定块和清理期限，不从后继请求修改预算。</summary>
    private readonly UaTemporaryFileClientOptions _options;

    /// <summary>保护远端游标及唯一终结，不能在一个Write仍在途时提前Close。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>仅成功Close或成功接受Commit后永久关闭；失败提交仍保留清理和重试能力。</summary>
    private bool _completed;

    /// <summary>服务器返回的独立FileType身份，不是本地路径。</summary>
    public UaNodeId FileNodeId { get; }

    /// <summary>仅原逻辑会话可使用的UInt32句柄，零值也保留协议原值。</summary>
    public uint FileHandle { get; }

    /// <summary>生成写入文件时为真；只读生成文件不能提交或写入。</summary>
    public bool CanWrite { get; }

    /// <summary>只读生成返回的完成状态机；空身份表示同步生成已完成。</summary>
    public UaNodeId CompletionStateMachine { get; }

    /// <summary>已取得有效文件和句柄后立即固定所有权，后继输出验证失败仍可执行清理。</summary>
    internal UaTemporaryFile(IUaServiceTransport transport, UaNodeId transferId, UaNodeId fileId, uint handle,
        bool writing, UaNodeId completion, UaTemporaryFileClientOptions options)
    {
        _transport = transport;
        _transferId = transferId;
        _options = options;
        _files = new UaFileSystemClient(transport, options.BlockSize);
        FileNodeId = fileId;
        FileHandle = handle;
        CanWrite = writing;
        CompletionStateMachine = completion;
    }

    /// <summary>只读临时文件按单块预算拉取，短的非空结果仍需后续Read确认EOF。</summary>
    public async ValueTask<byte[]> ReadAsync(int length, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, _options.BlockSize);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireActive();
            if (CanWrite) throw new UaException(UaStatusCodes.BadInvalidState, "The temporary file was opened for writing.");
            return await _files.ReadFileAsync(FileNodeId, FileHandle, length, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>正文在响应前由编码器借用，调用方不得并发修改；仅生成写入文件可用。</summary>
    public async ValueTask WriteAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(data.Length, _options.BlockSize);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireActive();
            if (!CanWrite) throw new UaException(UaStatusCodes.BadInvalidState, "The temporary file was opened for reading.");
            await _files.WriteFileAsync(FileNodeId, FileHandle, data, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>保留完整UInt64远端游标，与读写和关闭共用同一客户端串行门。</summary>
    public async ValueTask<ulong> GetPositionAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { RequireActive(); return await _files.GetPositionAsync(FileNodeId, FileHandle, cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>远端按FileType合同把超出EOF的游标夹到末尾。</summary>
    public async ValueTask SetPositionAsync(ulong position, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { RequireActive(); await _files.SetPositionAsync(FileNodeId, FileHandle, position, cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>只发送一次显式提交；服务成功后句柄已终结，异步状态失败或输出损坏也不能重放提交。</summary>
    public async ValueTask<UaNodeId> CommitAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireActive();
            if (!CanWrite) throw new UaException(UaStatusCodes.BadInvalidState, "A read-only temporary file cannot be committed.");
            var result = await UaTemporaryFileTransferClient.CallAsync(_transport, _transferId,
                UaNodeIds.TemporaryFileTransferTypeCloseAndCommit, cancellationToken, UaVariant.FromUInt32(FileHandle)).ConfigureAwait(false);
            _completed = true;
            UaTemporaryFileTransferClient.ValidateInputs(result, 1);
            if (result.OutputArguments is not { Length: 1 }) throw UaTemporaryFileTransferClient.InvalidResponse();
            var completion = UaTemporaryFileTransferClient.NodeIdOutput(result.OutputArguments[0], true);
            await UaTemporaryFileTransferClient.WaitForCompletionAsync(_transport, completion, false, _options, cancellationToken).ConfigureAwait(false);
            return completion;
        }
        finally { _gate.Release(); }
    }

    /// <summary>显式Close放弃尚未提交的内容；失败保留原句柄，后继Close可重试。</summary>
    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_completed) return;
            await _files.CloseFileAsync(FileNodeId, FileHandle, cancellationToken).ConfigureAwait(false);
            _completed = true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>清理期限独立于原业务取消令牌，既不无限等待，也不关闭调用者的会话或流。</summary>
    public async ValueTask DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(_options.CleanupTimeout);
        await CloseAsync(cleanup.Token).ConfigureAwait(false);
    }

    /// <summary>客户端成功终结后不能再发送读写、定位或第二次提交。</summary>
    private void RequireActive()
    {
        if (_completed) throw new UaException(UaStatusCodes.BadInvalidState, "The temporary file has already completed.");
    }
}
