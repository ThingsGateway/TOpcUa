using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 一个逻辑会话拥有的文件流与串行游标；取消先关闭准入，流退出后才释放写者和容量。
/// </summary>
internal sealed class UaOpenFile
{
    /// <summary>挂载拥有句柄目录与最终释放，provider和会话均不单独释放流。</summary>
    private readonly IUaOpenFileOwner _owner;

    /// <summary>打开、读写、定位和最终释放使用相同异步门，不能同时操作Stream.Position。</summary>
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    /// <summary>生命周期取消独立于原始Open请求，关闭或会话退役可取消后继I/O。</summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>已释放取消源的迟到操作仍可安全取得同一关闭令牌。</summary>
    private readonly CancellationToken _lifetimeToken;

    /// <summary>保护单一关闭任务；并发关闭者共享同一物理资源退出屏障。</summary>
    private readonly object _closeGate = new();

    /// <summary>仅在I/O门内访问；流直到DisposeAsync完成仍占用句柄配额。</summary>
    private Stream? _stream;

    /// <summary>空表示仍接纳操作，非空表示准入已经永久关闭。</summary>
    private Task? _closing;

    /// <summary>关闭失败仍保留物理资源及配额，显式再次Close或停机可重试释放。</summary>
    private uint _closeStatus;

    /// <summary>取消回调失败但物理资源已退出时，迟到关闭者不能再次取消已释放的源。</summary>
    private bool _released;

    /// <summary>提交成功先于关闭发布，即使随后Dispose失败也不能重复执行业务提交。</summary>
    private bool _committed;

    /// <summary>关闭任务本身不遗留未观察异常，调用方通过精确状态报告provider释放失败。</summary>
    internal uint CloseStatus => Volatile.Read(ref _closeStatus);

    /// <summary>不可复用的挂载内句柄标识，绑定文件对象及原始逻辑会话。</summary>
    internal uint Handle { get; }

    /// <summary>被打开的稳定模型实例，不能将删除后同标识的新节点接到旧句柄。</summary>
    internal UaFileObject File { get; }

    /// <summary>会话引用只保存生命周期所有权，不保存密码或私钥。</summary>
    internal UaServerSession Session { get; }

    /// <summary>已验证的打开能力，写者在真正释放前与所有其它打开互斥。</summary>
    internal UaFileOpenMode Mode { get; }

    /// <summary>先登记资源所有权再开始provider打开，慢打开同样受会话关闭和服务器停止管理。</summary>
    internal UaOpenFile(IUaOpenFileOwner owner, uint handle, UaFileObject file, UaServerSession session, UaFileOpenMode mode)
    {
        _owner = owner;
        _lifetimeToken = _lifetime.Token;
        Handle = handle;
        File = file;
        Session = session;
        Mode = mode;
    }

    /// <summary>在已保留的句柄内打开并验证流；不支持定位或模式的provider不能交付成功句柄。</summary>
    internal async ValueTask OpenAsync(long maximumSize, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        await _ioGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            RequireActive();
            _stream = await _owner.OpenStreamAsync(this, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (_stream == null || !_stream.CanSeek || (Mode & UaFileOpenMode.Read) != 0 && !_stream.CanRead
                || (Mode & UaFileOpenMode.Write) != 0 && !_stream.CanWrite)
                throw new UaException(UaStatusCodes.BadNotSupported, "The file provider did not return a seekable stream with the requested access.");
            if (_stream.Length < 0 || _stream.Length > maximumSize)
                throw new UaException(UaStatusCodes.BadOutOfRange, "The file exceeds the configured size limit.");
            RequireActive();
            File.PublishLength(_stream.Length);
        }
        finally { _ioGate.Release(); }
    }

    /// <summary>普通文件与临时文件共用五种已打开句柄操作，块预算先于真实I/O检查。</summary>
    internal async ValueTask<CallMethodResult> InvokeAsync(UaNodeId method, ReadOnlyMemory<UaVariant> arguments,
        int maximumBlockSize, long maximumSize, CancellationToken cancellationToken)
    {
        if (method == UaNodeIds.FileTypeClose)
        {
            await Retire().ConfigureAwait(false);
            if (CloseStatus != UaStatusCodes.Good)
                throw new UaException(CloseStatus, "The provider could not release the file stream.");
            return new CallMethodResult();
        }
        if (method == UaNodeIds.FileTypeRead)
        {
            var length = arguments.Span[1].GetInt32();
            if (length < 0) throw new UaException(UaStatusCodes.BadInvalidArgument, "The requested read length is negative.");
            if (length > maximumBlockSize) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The requested read length exceeds the transfer limit.");
            return new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, await ReadAsync(length, cancellationToken).ConfigureAwait(false)) } };
        }
        if (method == UaNodeIds.FileTypeWrite)
        {
            var data = (byte[]?)arguments.Span[1].Value ?? Array.Empty<byte>();
            if (data.Length > maximumBlockSize) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The write exceeds the transfer limit.");
            await WriteAsync(data, maximumSize, cancellationToken).ConfigureAwait(false);
            return new CallMethodResult();
        }
        if (method == UaNodeIds.FileTypeGetPosition)
            return new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt64(await GetPositionAsync(cancellationToken).ConfigureAwait(false)) } };
        if (method == UaNodeIds.FileTypeSetPosition)
        {
            await SetPositionAsync(arguments.Span[1].GetUInt64(), cancellationToken).ConfigureAwait(false);
            return new CallMethodResult();
        }
        throw new UaException(UaStatusCodes.BadMethodInvalid, "The method is not an open-file operation.");
    }

    /// <summary>
    /// 只有写句柄可提交；回调借用流且不能释放，失败恢复游标并保留重试，成功后普通I/O永久关闭。
    /// </summary>
    internal async ValueTask CommitAsync(Func<Stream, CancellationToken, ValueTask> commit, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _committed))
        {
            await Retire().ConfigureAwait(false);
            if (CloseStatus != UaStatusCodes.Good)
                throw new UaException(CloseStatus, "The committed temporary stream could not be released.");
            return;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        await _ioGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!_committed)
            {
                var stream = RequireStream(UaFileOpenMode.Write);
                var position = stream.Position;
                stream.Position = 0;
                try { await commit(stream, linked.Token).ConfigureAwait(false); }
                catch
                {
                    stream.Position = Math.Min(position, stream.Length);
                    throw;
                }
                Volatile.Write(ref _committed, true);
            }
        }
        finally { _ioGate.Release(); }
        await Retire().ConfigureAwait(false);
        if (CloseStatus != UaStatusCodes.Good)
            throw new UaException(CloseStatus, "The committed temporary stream could not be released.");
    }

    /// <summary>按请求长度有界读取，EOF返回空字节串，短读取不暴露未初始化的尾部存储。</summary>
    internal async ValueTask<byte[]> ReadAsync(int length, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        await _ioGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var stream = RequireStream(UaFileOpenMode.Read);
            var count = (int)Math.Min(length, Math.Max(0, stream.Length - stream.Position));
            if (count == 0) return Array.Empty<byte>();
            var result = new byte[count];
            var read = 0;
            while (read < count)
            {
                var received = await stream.ReadAsync(result.AsMemory(read), linked.Token).ConfigureAwait(false);
                if (received == 0) break;
                read += received;
            }
            linked.Token.ThrowIfCancellationRequested();
            RequireActive();
            return read == count ? result : result.AsSpan(0, read).ToArray();
        }
        finally { _ioGate.Release(); }
    }

    /// <summary>大小配额在第一次写入前检查，完成后发布真实长度，流位置始终由本句柄串行拥有。</summary>
    internal async ValueTask WriteAsync(ReadOnlyMemory<byte> data, long maximumSize, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        await _ioGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var stream = RequireStream(UaFileOpenMode.Write);
            if (stream.Position < 0 || stream.Position > maximumSize - data.Length)
                throw new UaException(UaStatusCodes.BadOutOfRange, "The write would exceed the configured file size limit.");
            try { await stream.WriteAsync(data, linked.Token).ConfigureAwait(false); }
            finally { File.PublishLength(stream.Length); }
            linked.Token.ThrowIfCancellationRequested();
            RequireActive();
        }
        finally { _ioGate.Release(); }
    }

    /// <summary>读取游标与读写使用同一门，不能观察一次写入的中间位置。</summary>
    internal async ValueTask<ulong> GetPositionAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        await _ioGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try { return checked((ulong)RequireStream(default).Position); }
        finally { _ioGate.Release(); }
    }

    /// <summary>Part 20超出EOF的位置夹到当前文件末尾，UInt64输入不会转成负的Int64游标。</summary>
    internal async ValueTask SetPositionAsync(ulong position, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        await _ioGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var stream = RequireStream(default);
            stream.Position = (long)Math.Min(position, checked((ulong)stream.Length));
        }
        finally { _ioGate.Release(); }
    }

    /// <summary>关闭任务先发布准入状态，再异步取消及排空；允许在会话短锁内请求退役。</summary>
    internal Task Retire()
    {
        lock (_closeGate)
        {
            if (_closing == null || _closing.IsCompleted && !Volatile.Read(ref _released) && CloseStatus != UaStatusCodes.Good)
                _closing = CloseCoreAsync();
            return _closing;
        }
    }

    /// <summary>取消回调和外部流释放均在锁外执行，直到最后退出才从所有者目录移除。</summary>
    private async Task CloseCoreAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var released = false;
        var status = UaStatusCodes.Good;
        try
        {
            try { await _lifetime.CancelAsync().ConfigureAwait(false); }
            catch { status = UaStatusCodes.BadResourceUnavailable; }
            await _ioGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_stream != null) await _stream.DisposeAsync().ConfigureAwait(false);
                _stream = null;
                released = true;
            }
            finally { _ioGate.Release(); }
        }
        catch { status = UaStatusCodes.BadResourceUnavailable; }
        finally
        {
            Volatile.Write(ref _closeStatus, status);
            if (status != UaStatusCodes.Good) _owner.RecordCloseFailure();
            if (released)
            {
                _owner.Release(this);
                _lifetime.Dispose();
                Volatile.Write(ref _released, true);
            }
        }
    }

    /// <summary>关闭状态不随取消回调调度延迟重新开放，已排队操作也必须复查。</summary>
    private void RequireActive()
    {
        if (Volatile.Read(ref _closing) != null)
            throw new UaException(UaStatusCodes.BadInvalidState, "The file handle is closed.");
    }

    /// <summary>访问能力在真实Stream操作前验证，不能用写句柄读数据或用读句柄写数据。</summary>
    private Stream RequireStream(UaFileOpenMode required)
    {
        RequireActive();
        if (_committed || (Mode & required) != required || _stream == null)
            throw new UaException(UaStatusCodes.BadInvalidState, "The file handle does not allow this operation.");
        return _stream;
    }
}
