using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 同目录临时文件完整落盘后原子替换的订阅存储，独占租约禁止两个写者覆盖同一服务器检查点。
/// </summary>
public sealed class UaFileDurableSubscriptionStore : IUaDurableSubscriptionStore, IAsyncDisposable
{
    /// <summary>
    /// 本地文件格式身份，与线上标准服务编号分开。
    /// </summary>
    private static ReadOnlySpan<byte> Magic => "TGUASUB1"u8;

    /// <summary>
    /// 文件头由魔数、Int32正文长度及SHA256组成，读取前校验完整文件长度。
    /// </summary>
    private static int HeaderLength => Magic.Length + sizeof(int) + SHA256.HashSizeInBytes;

    /// <summary>
    /// 顺序文件读写使用固定的小缓冲，正文大小不影响每个流的辅助容量。
    /// </summary>
    private const int FileBufferSize = 4096;

    /// <summary>
    /// 已规范化的目标路径，临时文件始终创建在同一目录。
    /// </summary>
    private readonly string _path;

    /// <summary>
    /// 先检查长度再分配，损坏文件不能使恢复分配超过宿主预算。
    /// </summary>
    private readonly int _maximumBytes;

    /// <summary>
    /// 活动存储持有独占租约，释放后后继进程才可接管同一路径。
    /// </summary>
    private readonly FileStream _lease;

    /// <summary>
    /// 保存、恢复及释放共用单一许可，不在写入中途释放租约或读取半成品。
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// 在许可内撤销存储，已排队的调用不能在释放后重新打开文件。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 绑定显式存储路径并取得单写者租约，不自动读取或覆盖已有检查点。
    /// </summary>
    public UaFileDurableSubscriptionStore(string path, int maximumSnapshotBytes = 64 * 1024 * 1024)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSnapshotBytes, UaEncodingLimits.MinimumMessageLength);
        _path = Path.GetFullPath(path);
        _maximumBytes = maximumSnapshotBytes;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _lease = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>
    /// 验证文件身份、精确长度和校验和后返回独占正文；损坏档案明确失败，不当成空服务器。
    /// </summary>
    public async ValueTask<ReadOnlyMemory<byte>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            FileStream opened;
            try
            {
                opened = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: FileBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (FileNotFoundException) { return ReadOnlyMemory<byte>.Empty; }
            await using var stream = opened;
            if (stream.Length < HeaderLength || stream.Length - HeaderLength > _maximumBytes)
                throw new InvalidDataException("The durable checkpoint file length exceeds its storage contract.");
            var header = new byte[HeaderLength];
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(Magic.Length));
            if (!header.AsSpan(0, Magic.Length).SequenceEqual(Magic) || length <= 0 || length > _maximumBytes
                || length != stream.Length - HeaderLength)
                throw new InvalidDataException("The durable checkpoint header or exact body length is invalid.");
            var checkpoint = new byte[length];
            await stream.ReadExactlyAsync(checkpoint, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(checkpoint), header.AsSpan(Magic.Length + sizeof(int))))
                throw new InvalidDataException("The durable checkpoint checksum is invalid.");
            cancellationToken.ThrowIfCancellationRequested();
            return checkpoint;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 输入只借用至完成；取消和写入失败删除本次临时文件，原子替换成功后不再伪报取消。
    /// </summary>
    public async ValueTask SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (checkpoint.IsEmpty || checkpoint.Length > _maximumBytes)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The durable checkpoint exceeds the file store capacity.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            var header = new byte[HeaderLength];
            Magic.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(Magic.Length), checkpoint.Length);
            SHA256.HashData(checkpoint.Span, header.AsSpan(Magic.Length + sizeof(int)));
            temporary = _path + ".pending-" + Guid.NewGuid().ToString("N");
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: FileBufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(checkpoint, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
            temporary = null;
        }
        finally
        {
            if (temporary != null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            _gate.Release();
        }
    }

    /// <summary>
    /// 等待本实例在途读写完成后释放租约；宿主应先停止服务器保存，再释放存储。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await _lease.DisposeAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
