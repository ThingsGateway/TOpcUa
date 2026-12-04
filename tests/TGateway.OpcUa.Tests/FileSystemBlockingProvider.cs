using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 包装真实物理provider的可控业务屏障，故意延后取消退出以验证容量和流所有权。
/// </summary>
internal sealed class FileSystemBlockingProvider : IUaFileSystemProvider, IAsyncDisposable
{
    /// <summary>真实文件I/O仍由原provider执行，屏障不模拟文件正文。</summary>
    private readonly IUaFileSystemProvider _inner;

    /// <summary>只阻塞明确指定的open、read或dispose业务阶段，不靠日志或私有成员定位。</summary>
    internal string Stage { get; }

    /// <summary>模拟provider在观察到取消后回调抛错，物理流仍由关闭流程完整回收。</summary>
    private readonly bool _failCancellation;

    /// <summary>证明原始请求已经进入实际provider阶段，不能用网络到达冒充取得许可。</summary>
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>证明协议生命周期的取消已交付给provider，而非请求从未执行。</summary>
    internal TaskCompletionSource CancellationSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>测试在核对关闭屏障及容量后才允许物理I/O真正退出。</summary>
    internal TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>实际返回的流累计数量，包含最后因取消被协议层回收的迟到流。</summary>
    private int _opened;

    /// <summary>实际退出的流累计数量，必须与打开计数相等才能证明资源释放。</summary>
    private int _closed;

    /// <summary>provider归宿主所有，服务器不应调用此计数对应的Dispose。</summary>
    private int _disposed;

    /// <summary>跨线程读取真实打开次数。</summary>
    internal int Opened => Volatile.Read(ref _opened);

    /// <summary>跨线程读取真实流释放次数。</summary>
    internal int Closed => Volatile.Read(ref _closed);

    /// <summary>跨线程读取宿主provider释放次数。</summary>
    internal int Disposed => Volatile.Read(ref _disposed);

    /// <summary>仅包装当前用例拥有的物理后端，所有屏障均属于本例。</summary>
    internal FileSystemBlockingProvider(IUaFileSystemProvider inner, string stage, bool failCancellation = false)
    {
        _inner = inner;
        Stage = stage;
        _failCancellation = failCancellation;
    }

    /// <summary>整体写能力来自真实后端。</summary>
    public bool Writable => _inner.Writable;

    /// <summary>路径别名保留真实provider的身份规则。</summary>
    public string GetIdentity(string path) => _inner.GetIdentity(path);

    /// <summary>元数据不被屏障替换，测试读取真实物理大小和种类。</summary>
    public ValueTask<UaFileSystemEntry> GetEntryAsync(string path, CancellationToken cancellationToken = default) => _inner.GetEntryAsync(path, cancellationToken);

    /// <summary>目录枚举保持真实直接子项和原始取消合同。</summary>
    public IAsyncEnumerable<UaFileSystemEntry> EnumerateAsync(string directory, CancellationToken cancellationToken = default) => _inner.EnumerateAsync(directory, cancellationToken);

    /// <summary>打开阶段可故意忽略已到达的取消，协议层必须回收迟到返回的真实Stream。</summary>
    public async ValueTask<Stream> OpenAsync(string path, UaFileOpenMode mode, CancellationToken cancellationToken = default)
    {
        if (Stage == "open") await PauseAsync(cancellationToken);
        var stream = await _inner.OpenAsync(path, mode, Stage == "open" ? CancellationToken.None : cancellationToken);
        Interlocked.Increment(ref _opened);
        return new FileSystemBlockingStream(stream, this);
    }

    /// <summary>创建目录继续走真实provider，屏障不改变目录变更语义。</summary>
    public ValueTask CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => _inner.CreateDirectoryAsync(path, cancellationToken);

    /// <summary>创建文件继续走真实provider的CreateNew。</summary>
    public ValueTask CreateFileAsync(string path, CancellationToken cancellationToken = default) => _inner.CreateFileAsync(path, cancellationToken);

    /// <summary>删除继续走真实provider的路径和递归检查。</summary>
    public ValueTask DeleteAsync(string path, bool recursive, CancellationToken cancellationToken = default) => _inner.DeleteAsync(path, recursive, cancellationToken);

    /// <summary>移动复制继续走真实provider，不用伪造节点冒充磁盘变更。</summary>
    public ValueTask MoveOrCopyAsync(string source, string target, bool copy, CancellationToken cancellationToken = default) => _inner.MoveOrCopyAsync(source, target, copy, cancellationToken);

    /// <summary>先发布进入证据，再记录取消；取消不自行解除屏障，必须等待测试允许真实退场。</summary>
    internal async ValueTask PauseAsync(CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(() =>
        {
            CancellationSeen.TrySetResult();
            if (_failCancellation) throw new IOException("The provider cancellation callback failed.");
        });
        Entered.TrySetResult();
        await Proceed.Task;
    }

    /// <summary>包装流完成真实Dispose后才记录释放。</summary>
    internal void RecordClose() => Interlocked.Increment(ref _closed);

    /// <summary>服务器不拥有provider，测试显式记录是否发生越权释放。</summary>
    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposed);
        return ValueTask.CompletedTask;
    }
}
