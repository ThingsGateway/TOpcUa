using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 显式根目录下的真实文件后端，逐级拒绝重解析链接，流式传输不将整个文件载入内存。
/// </summary>
public sealed class UaPhysicalFileSystemProvider : IUaFileSystemProvider
{
    /// <summary>
    /// 根目录在构造时固定为完整路径，宿主不得在操作期间用链接替换此受管目录树。
    /// </summary>
    private readonly string _root;

    /// <summary>同一provider的直接变更调用也串行，不能在不存在检查与目录创建之间竞争同一目标。</summary>
    private readonly SemaphoreSlim _mutations = new(1, 1);

    /// <summary>
    /// 默认提供只读后端，写入必须由独立宿主显式启用。
    /// </summary>
    public bool Writable { get; }

    /// <summary>
    /// 直接调用provider的整树操作仍受条目预算保护，不借协议层配额限制递归成本。
    /// </summary>
    public int MaximumEntries { get; }

    /// <summary>
    /// 递归复制与删除前检查深度，避免宿主目录导致调用栈溢出。
    /// </summary>
    public int MaximumDepth { get; }

    /// <summary>
    /// 根必须已存在且不为链接，创建provider不自动创建或更改任意宿主目录。
    /// </summary>
    public UaPhysicalFileSystemProvider(string root, bool writable = false, int maximumEntries = 100000, int maximumDepth = 64)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumDepth, 256);
        _root = Path.GetFullPath(root);
        Writable = writable;
        MaximumEntries = maximumEntries;
        MaximumDepth = maximumDepth;
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException("The configured file provider root does not exist.");
        for (var ancestor = new DirectoryInfo(_root); ancestor != null; ancestor = ancestor.Parent) ValidateEntry(ancestor.FullName, true);
    }

    /// <summary>
    /// Windows使用同一大小写身份，防止两个UA路径独立取得同一物理文件的写者许可。
    /// </summary>
    public string GetIdentity(string path)
    {
        var normalized = UaFilePath.Normalize(path);
        return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
    }

    /// <summary>
    /// 只读取目标元数据，普通文件与目录类型根据实际属性判断，不跟随重解析链接。
    /// </summary>
    public ValueTask<UaFileSystemEntry> GetEntryAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = UaFilePath.Normalize(path);
        var full = Resolve(path);
        var attributes = File.GetAttributes(full);
        var directory = (attributes & FileAttributes.Directory) != 0;
        var size = directory ? 0UL : checked((ulong)new FileInfo(full).Length);
        return ValueTask.FromResult(new UaFileSystemEntry(path, directory, size,
            Writable && (attributes & FileAttributes.ReadOnly) == 0, File.GetLastWriteTimeUtc(full)));
    }

    /// <summary>
    /// 有界消费者逐项拉取直接子项，枚举过程中每项响应取消并重新检查条目不是链接。
    /// </summary>
    public async IAsyncEnumerable<UaFileSystemEntry> EnumerateAsync(string directory,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        directory = UaFilePath.Normalize(directory);
        var full = Resolve(directory);
        ValidateEntry(full, true);
        foreach (var entry in Directory.EnumerateFileSystemEntries(full))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = UaFilePath.Child(directory, Path.GetFileName(entry));
            yield return await GetEntryAsync(path, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 使用可定位FileStream及异步I/O，Append只设置初始位置，后续写入仍允许显式重新定位。
    /// </summary>
    public ValueTask<Stream> OpenAsync(string path, UaFileOpenMode mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        UaFileOpenModes.Validate(mode);
        var full = Resolve(UaFilePath.Normalize(path));
        ValidateEntry(full, false);
        var writes = (mode & UaFileOpenMode.Write) != 0;
        if (writes) RequireWritable();
        var access = writes ? (mode & UaFileOpenMode.Read) != 0 ? FileAccess.ReadWrite : FileAccess.Write : FileAccess.Read;
        var stream = new FileStream(full, FileMode.Open, access, writes ? FileShare.None : FileShare.Read,
            4096, FileOptions.Asynchronous);
        try
        {
            if ((mode & UaFileOpenMode.EraseExisting) != 0) stream.SetLength(0);
            if ((mode & UaFileOpenMode.Append) != 0) stream.Position = stream.Length;
            return ValueTask.FromResult<Stream>(stream);
        }
        catch { stream.Dispose(); throw; }
    }

    /// <summary>
    /// 只创建单层不存在目录，先验证父目录和目标未占用，失败不递归创建未知祖先。
    /// </summary>
    public async ValueTask CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireWritable();
        await _mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { Directory.CreateDirectory(NewTarget(path)); }
        finally { _mutations.Release(); }
    }

    /// <summary>
    /// CreateNew保证不覆盖已有文件，空文件创建后立即关闭句柄。
    /// </summary>
    public async ValueTask CreateFileAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireWritable();
        await _mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { using var file = new FileStream(NewTarget(path), FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        finally { _mutations.Release(); }
    }

    /// <summary>
    /// 删除前逐级验证受管目标；目录递归逐项拒绝链接，不交给系统递归接口跨越未检查子树。
    /// </summary>
    public async ValueTask DeleteAsync(string path, bool recursive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireWritable();
        path = UaFilePath.Normalize(path);
        if (path.Length == 0) throw new UnauthorizedAccessException("The provider root cannot be deleted.");
        await _mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var full = Resolve(path);
            if (recursive) ValidateTree(full, cancellationToken);
            DeleteValidated(full, recursive, cancellationToken);
        }
        finally { _mutations.Release(); }
    }

    /// <summary>
    /// 移动不覆盖目标；复制流式处理目录树，失败回收本次已创建目标，保留原数据。
    /// </summary>
    public async ValueTask MoveOrCopyAsync(string source, string target, bool copy, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireWritable();
        source = UaFilePath.Normalize(source);
        target = UaFilePath.Normalize(target);
        if (source.Length == 0 || target.Length == 0) throw new UnauthorizedAccessException("The provider root cannot be moved or replaced.");
        var identity = GetIdentity(source);
        var targetIdentity = GetIdentity(target);
        if (identity == targetIdentity || targetIdentity.StartsWith(identity + "/", StringComparison.Ordinal))
            throw new IOException("A directory cannot be moved or copied into itself.");
        await _mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var fullSource = Resolve(source);
            var fullTarget = NewTarget(target);
            ValidateTree(fullSource, cancellationToken);
            if (!copy)
            {
                if ((File.GetAttributes(fullSource) & FileAttributes.Directory) != 0) Directory.Move(fullSource, fullTarget);
                else File.Move(fullSource, fullTarget);
                return;
            }
            var created = false;
            try { await CopyValidatedAsync(fullSource, fullTarget, cancellationToken, () => created = true).ConfigureAwait(false); }
            catch
            {
                if (created) DeleteValidated(fullTarget, true, CancellationToken.None);
                throw;
            }
        }
        finally { _mutations.Release(); }
    }

    /// <summary>
    /// 相对路径从已验证根逐段合并，每个存在的条目都拒绝ReparsePoint；字符串前缀不替代目录检查。
    /// </summary>
    private string Resolve(string path)
    {
        ValidateEntry(_root, true);
        var current = _root;
        if (path.Length == 0) return current;
        var parts = path.Split('/');
        for (var index = 0; index < parts.Length; index++)
        {
            current = Path.Combine(current, parts[index]);
            ValidateEntry(current, index < parts.Length - 1 ? true : null);
        }
        return current;
    }

    /// <summary>
    /// 新目标必须是已有直接父目录的子项，已存在文件、目录或断开的链接均不能被覆盖。
    /// </summary>
    private string NewTarget(string path)
    {
        path = UaFilePath.Normalize(path);
        if (path.Length == 0) throw new IOException("The provider root already exists.");
        var parent = Resolve(UaFilePath.Parent(path));
        ValidateEntry(parent, true);
        var full = Path.Combine(parent, UaFilePath.Name(path));
        try { _ = File.GetAttributes(full); }
        catch (FileNotFoundException) { return full; }
        catch (DirectoryNotFoundException) { return full; }
        throw new IOException("The target file-system entry already exists.");
    }

    /// <summary>
    /// 链接和类型冲突使用明确文件系统失败，不继续尝试读取链接指向的内容。
    /// </summary>
    private static void ValidateEntry(string full, bool? directory)
    {
        var attributes = File.GetAttributes(full);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("File-system links are not permitted by this provider.");
        if (directory.HasValue && ((attributes & FileAttributes.Directory) != 0) != directory.Value)
            throw new IOException("The file-system entry has the wrong kind.");
    }

    /// <summary>
    /// 写能力先于任何变更检查，不能用失败回滚代替只读后端的无副作用合同。
    /// </summary>
    private void RequireWritable()
    {
        if (!Writable) throw new UnauthorizedAccessException("The file provider is read-only.");
    }

    /// <summary>
    /// 在第一个破坏性操作前扫描名称、链接、数量和深度，拒绝已知非法子树时不留下部分删除。
    /// </summary>
    private void ValidateTree(string full, CancellationToken cancellationToken)
    {
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((full, 0));
        var count = 0;
        while (pending.TryPop(out var entry))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > MaximumEntries || entry.Depth > MaximumDepth)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The provider tree limit was exceeded.");
            ValidateEntry(entry.Path, null);
            if ((File.GetAttributes(entry.Path) & FileAttributes.Directory) == 0) continue;
            foreach (var child in Directory.EnumerateFileSystemEntries(entry.Path))
            {
                _ = UaFilePath.Child(string.Empty, Path.GetFileName(child));
                if (pending.Count >= MaximumEntries - count)
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The provider tree limit was exceeded.");
                pending.Push((child, entry.Depth + 1));
            }
        }
    }

    /// <summary>
    /// 递归删除逐项检查、响应取消，不调用可能跟随未验证链接的整树快捷删除。
    /// </summary>
    private static void DeleteValidated(string full, bool recursive, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateEntry(full, null);
        if ((File.GetAttributes(full) & FileAttributes.Directory) == 0) { File.Delete(full); return; }
        if (recursive)
            foreach (var child in Directory.EnumerateFileSystemEntries(full)) DeleteValidated(child, true, cancellationToken);
        Directory.Delete(full, false);
    }

    /// <summary>
    /// 复制最多只持有一个文件对的流，文件大小不改变临时内存规模；取消后由外层回收新目标。
    /// </summary>
    private static async Task CopyValidatedAsync(string source, string target, CancellationToken cancellationToken, Action? rootCreated = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateEntry(source, null);
        if ((File.GetAttributes(source) & FileAttributes.Directory) != 0)
        {
            Directory.CreateDirectory(target);
            rootCreated?.Invoke();
            foreach (var child in Directory.EnumerateFileSystemEntries(source))
                await CopyValidatedAsync(child, Path.Combine(target, Path.GetFileName(child)), cancellationToken).ConfigureAwait(false);
            return;
        }
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        rootCreated?.Invoke();
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }
}
