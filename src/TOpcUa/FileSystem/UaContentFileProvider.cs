using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa;

/// <summary>
/// 单文件内容后端，读者持有不可变快照，写者有界缓冲并在异步提交成功后一次发布正文。
/// </summary>
public sealed class UaContentFileProvider : IUaFileSystemProvider
{
    /// <summary>内容、读者/写者及更新准入共用短锁，不在宿主提交回调期间持锁。</summary>
    private readonly object _gate = new();

    /// <summary>当前已提交的独占字节数组，不直接借用构造或UpdateContent的外部存储。</summary>
    private byte[] _content;

    /// <summary>已提交正文的修改时刻，旧读者仍保留自己的内容快照。</summary>
    private DateTime _modified = DateTime.UtcNow;

    /// <summary>可选宿主提交，缺省仅允许读取；成功前不切换后端正文。</summary>
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? _commit;

    /// <summary>打开的真实读快照数量，直接provider调用也不能绕过独占写者。</summary>
    private int _readers;

    /// <summary>从打开到提交/释放完整成功期间保留，失败Close不能让后继写者进入。</summary>
    private bool _writer;

    /// <summary>单份文件正文与每个写者缓冲的最大字节数。</summary>
    public int MaximumBytes { get; }

    /// <summary>可选MIME作为FileType元数据，不从内容反复猜测。</summary>
    public string? MimeType { get; }

    /// <summary>只有提供异步提交者才启用写入，不能把无处提交的写入伪装为成功。</summary>
    public bool Writable => _commit != null;

    /// <summary>复制初始输入，宿主提交回调不得修改借用的正文，失败时允许后续Close重试。</summary>
    public UaContentFileProvider(ReadOnlyMemory<byte> content,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? commit = null, int maximumBytes = 16 * 1024 * 1024, string? mimeType = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 1);
        if (content.Length > maximumBytes) throw new ArgumentOutOfRangeException(nameof(content), "The initial content exceeds its byte limit.");
        MaximumBytes = maximumBytes;
        MimeType = mimeType;
        _content = content.ToArray();
        _commit = commit;
    }

    /// <summary>此provider只提供空路径对应的根文件，不能把任意子路径映射到同一正文。</summary>
    public string GetIdentity(string path) => RequireRoot(path);

    /// <summary>元数据只反映已提交快照，活动写入的流长由协议文件对象独立公布。</summary>
    public ValueTask<UaFileSystemEntry> GetEntryAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = RequireRoot(path);
        lock (_gate) return ValueTask.FromResult(new UaFileSystemEntry(string.Empty, false, checked((ulong)_content.Length), Writable, _modified, MimeType));
    }

    /// <summary>文件不能当作目录枚举，调用失败不会创建无意义的异步枚举器。</summary>
    public IAsyncEnumerable<UaFileSystemEntry> EnumerateAsync(string directory, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = RequireRoot(directory);
        throw new NotSupportedException("A content file is not a directory.");
    }

    /// <summary>准入和流构造在同一短锁内完成，读者不复制正文，写者取得自己的有界可变缓冲。</summary>
    public ValueTask<Stream> OpenAsync(string path, UaFileOpenMode mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = RequireRoot(path);
        UaFileOpenModes.Validate(mode);
        var writing = (mode & UaFileOpenMode.Write) != 0;
        if (writing && !Writable) throw new UaException(UaStatusCodes.BadUserAccessDenied, "The content file is read-only.");
        lock (_gate)
        {
            if (_writer || writing && _readers != 0)
                throw new UaException(UaStatusCodes.BadInvalidState, "The content file has an incompatible active stream.");
            var stream = new UaContentFileStream(this, _content, mode);
            if (writing) _writer = true;
            else _readers++;
            return ValueTask.FromResult<Stream>(stream);
        }
    }

    /// <summary>更新后继打开看到的内容，原读者快照不变，活动写者存在时明确拒绝外部更新。</summary>
    public ValueTask UpdateContentAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        UpdateContent(content, cancellationToken);
        return ValueTask.CompletedTask;
    }

    /// <summary>在当前调用内发布内容快照，允许挂载方持有登记锁校验并更新同一挂载。</summary>
    internal void UpdateContent(ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.Length > MaximumBytes) throw new UaException(UaStatusCodes.BadOutOfRange, "The content exceeds its byte limit.");
        lock (_gate)
        {
            if (_writer) throw new UaException(UaStatusCodes.BadInvalidState, "The content file has an active writer.");
            _content = content.ToArray();
            _modified = DateTime.UtcNow;
        }
    }

    /// <summary>提交回调成功才发布该写者独占的完整正文；失败保留原正文及写者许可。</summary>
    internal async ValueTask CommitAsync(byte[] content)
    {
        await _commit!(content, CancellationToken.None).ConfigureAwait(false);
        lock (_gate) { _content = content; _modified = DateTime.UtcNow; }
    }

    /// <summary>流退出后才归还provider许可，提交失败不调用此入口。</summary>
    internal void Release(UaFileOpenMode mode)
    {
        lock (_gate)
        {
            if ((mode & UaFileOpenMode.Write) != 0) _writer = false;
            else _readers--;
        }
    }

    /// <summary>单文件后端不能创建目录，目录操作必须由具备真实目录能力的provider承担。</summary>
    public ValueTask CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => UnsupportedMutation(cancellationToken);

    /// <summary>内容绑定的根文件始终存在，不能经目录创建隐式替换。</summary>
    public ValueTask CreateFileAsync(string path, CancellationToken cancellationToken = default) => UnsupportedMutation(cancellationToken);

    /// <summary>根文件由挂载的生命周期管理，不允许provider目录删除移除它。</summary>
    public ValueTask DeleteAsync(string path, bool recursive, CancellationToken cancellationToken = default) => UnsupportedMutation(cancellationToken);

    /// <summary>单文件没有可移动的子项或目录目标。</summary>
    public ValueTask MoveOrCopyAsync(string source, string target, bool copy, CancellationToken cancellationToken = default) => UnsupportedMutation(cancellationToken);

    /// <summary>取消优先于不支持操作，明确失败不执行任何内容变更。</summary>
    private static ValueTask UnsupportedMutation(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("A content file does not support directory mutations.");
    }

    /// <summary>根的两种标准路径写法归一，其他规范子路径仍然不存在。</summary>
    private static string RequireRoot(string path)
    {
        if (UaFilePath.Normalize(path).Length != 0) throw new FileNotFoundException("The content provider has no child entries.");
        return string.Empty;
    }
}
