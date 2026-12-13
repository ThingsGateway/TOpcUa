using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TUtility;

namespace TOpcUa;

/// <summary>
/// 独立TemporaryFileTransferType对象；生成的文件归原逻辑会话，Close放弃，CloseAndCommit才提交。
/// </summary>
public sealed class UaTemporaryFileTransfer : IAsyncDisposable, IUaOpenFileOwner
{
    /// <summary>服务器拥有最终停机与会话目录，传输对象拥有其发布的动态节点。</summary>
    private readonly UaServer _server;

    /// <summary>生成回调及提交策略属于宿主，provider本身不转移所有权。</summary>
    private readonly IUaTemporaryFileProvider _provider;

    /// <summary>安装时固定身份、预算及可变授权数组。</summary>
    private readonly UaTemporaryFileTransferOptions _options;

    /// <summary>保护句柄、计时及模型目录；同时需要会话时始终先取得会话Gate。</summary>
    private readonly object _gate = new();

    /// <summary>生成及关闭在途均占用容量，同一个传输对象内的句柄绝不复用。</summary>
    private readonly Dictionary<uint, UaTemporaryTransferEntry> _files = new();

    /// <summary>包含根、参数和仍待清理的文件节点，停止时只删除本对象实际拥有的节点。</summary>
    private readonly HashSet<UaNodeId> _ownedNodes = new();

    /// <summary>模型身份使用宿主命名空间和具名传输前缀，业务代码不散落标准数字。</summary>
    private readonly ushort _namespaceIndex;

    /// <summary>同一命名空间中的传输对象拥有独立的动态文件及元数据身份空间。</summary>
    private readonly string _prefix;

    /// <summary>最后分配的句柄，UInt32耗尽后拒绝新生成而不绕回旧身份。</summary>
    private uint _lastHandle;

    /// <summary>首个文件生成时才启动的非重入维护调度，停止不再接纳新文件。</summary>
    private TimerX? _timer;

    /// <summary>关闭准入在任何异步排空之前发布。</summary>
    private bool _stopping;

    /// <summary>并发Dispose共享真实资源退出任务，释放失败后允许宿主重试。</summary>
    private Task? _closing;

    /// <summary>物理释放失败累计数，不将失败资源计作已经回收。</summary>
    private long _closeFailures;

    /// <summary>外部模型变更导致清理失败的累计数；剩余所属节点在停止时再次清理。</summary>
    private long _modelCleanupFailures;

    /// <summary>客户端可浏览并调用三种标准传输方法的根Object。</summary>
    public UaNodeId RootId { get; }

    /// <summary>包括生成、提交及关闭在途的实际句柄数。</summary>
    public int OpenCount { get { lock (_gate) return _files.Count; } }

    /// <summary>流释放或取消回调失败的可观察累计次数。</summary>
    public long CloseFailureCount => Interlocked.Read(ref _closeFailures);

    /// <summary>节点清理失败不掩盖物理流已退出，但宿主可通过此值发现模型管理冲突。</summary>
    public long ModelCleanupFailureCount => Interlocked.Read(ref _modelCleanupFailures);

    /// <summary>服务器在生命周期锁内完成登记和模型安装，构造失败不启动后台调度。</summary>
    internal UaTemporaryFileTransfer(UaServer server, IUaTemporaryFileProvider provider, UaTemporaryFileTransferOptions options)
    {
        _server = server;
        _provider = provider;
        _options = options with { NodeOptions = UaFileModel.CopyOptions(options.NodeOptions) };
        _namespaceIndex = server.AddressSpace.RegisterNamespace(options.NamespaceUri);
        _prefix = "TemporaryFileTransfer/" + options.Name + "/";
        RootId = new UaNodeId(_prefix + "Root", _namespaceIndex);
        Install();
    }

    /// <summary>重名先于创建资源拒绝，父对象不同也不能复用同一节点身份前缀。</summary>
    internal bool HasIdentity(UaTemporaryFileTransferOptions options) => _options.NamespaceUri == options.NamespaceUri && _options.Name == options.Name;

    /// <summary>根、处理期限、三个方法及其完整参数在一个模型事务中发布。</summary>
    private void Install()
    {
        var nodes = new List<UaNode>
        {
            new(RootId, NodeClass.Object, new UaQualifiedName(_namespaceIndex, _options.Name), new UaLocalizedText(_options.Name),
                typeDefinition: UaNodeIds.TemporaryFileTransferType, options: _options.NodeOptions)
        };
        var references = new List<UaModelReference> { new(_options.ParentNodeId, UaNodeIds.HasComponent, RootId) };
        var metadataOptions = UaFileModel.ReadOnlyOptions(_options.NodeOptions);
        var timeoutId = new UaNodeId(_prefix + "ClientProcessingTimeout", _namespaceIndex);
        nodes.Add(new UaNode(timeoutId, NodeClass.Variable, new UaQualifiedName(0, "ClientProcessingTimeout"),
            new UaLocalizedText("ClientProcessingTimeout"), UaNodeIds.Duration,
            new UaDataValue(UaVariant.FromDouble(_options.ClientProcessingTimeout.TotalMilliseconds)),
            typeDefinition: UaNodeIds.PropertyType, options: metadataOptions));
        references.Add(new(RootId, UaNodeIds.HasProperty, timeoutId));
        foreach (var descriptor in UaFileMethods.All)
            if (descriptor.TypeId == UaNodeIds.TemporaryFileTransferType)
            {
                var methodId = descriptor.Id;
                var method = new UaMethod(descriptor.Inputs, descriptor.Outputs,
                    (context, cancellation) => InvokeTransferAsync(methodId, context, cancellation));
                UaFileModel.AppendMethod(nodes, references, RootId, new UaNodeId(_prefix + descriptor.Name, _namespaceIndex),
                    new UaNodeId(_prefix + descriptor.Name + "/Input", _namespaceIndex),
                    new UaNodeId(_prefix + descriptor.Name + "/Output", _namespaceIndex), descriptor.Name, method, metadataOptions);
            }
        _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        foreach (var node in nodes) _ownedNodes.Add(node.NodeId);
    }

    /// <summary>无真实认证会话的本地调用不能创建共享句柄，退役和精确超时在会话锁内核对。</summary>
    private UaServerSession Session(UaMethodContext context)
    {
        if (context.User is not { } user || user.SessionToken.IsNull)
            throw new UaException(UaStatusCodes.BadSessionIdInvalid, "Temporary files require an authenticated logical session.");
        var session = _server.FindSession(user.SessionToken);
        lock (session.Gate) RequireSession(session);
        return session;
    }

    /// <summary>生成完成也必须复查会话，迟到流不能交付给已退役的原所有者。</summary>
    private void RequireSession(UaServerSession session)
    {
        if (session.Retired || !session.Activated || session.IsExpired(_server.TimeProvider))
            throw new UaException(UaStatusCodes.BadSessionClosed, "The temporary file owner session has expired or closed.");
    }

    /// <summary>安装后的传输只有本根Object可调用，标准类型声明本身不执行生成回调。</summary>
    private async ValueTask<CallMethodResult> InvokeTransferAsync(UaNodeId method, UaMethodContext context, CancellationToken cancellationToken)
    {
        try
        {
            var session = Session(context);
            if (context.ObjectId != RootId) throw new UaException(UaStatusCodes.BadMethodInvalid, "The temporary transfer object does not match.");
            if (method == UaNodeIds.TemporaryFileTransferTypeGenerateFileForRead || method == UaNodeIds.TemporaryFileTransferTypeGenerateFileForWrite)
                return await GenerateAsync(session, context.InputArguments.Span[0], method == UaNodeIds.TemporaryFileTransferTypeGenerateFileForWrite, cancellationToken).ConfigureAwait(false);
            var entry = Begin(session, context.InputArguments.Span[0].GetUInt32());
            try
            {
                await entry.File.CommitAsync((stream, token) => _provider.CommitAsync(stream, entry.Options, token), cancellationToken).ConfigureAwait(false);
                return new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)) } };
            }
            finally { End(entry); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Failure(UaStatusCodes.BadInvalidState); }
        catch (ObjectDisposedException) { return Failure(UaStatusCodes.BadInvalidState); }
        catch (UnauthorizedAccessException) { return Failure(UaStatusCodes.BadUserAccessDenied); }
        catch (IOException) { return Failure(UaStatusCodes.BadResourceUnavailable); }
        catch (NotSupportedException) { return Failure(UaStatusCodes.BadNotSupported); }
        catch (ArgumentException) { return Failure(UaStatusCodes.BadInvalidArgument); }
    }

    /// <summary>真实流打开前登记所有权与配额，全部验证通过才原子发布可浏览的FileType实例。</summary>
    private async ValueTask<CallMethodResult> GenerateAsync(UaServerSession session, UaVariant options, bool writing, CancellationToken cancellationToken)
    {
        var entry = Reserve(session, options, writing);
        try
        {
            await entry.File.OpenAsync(_options.MaximumFileSize, cancellationToken).ConfigureAwait(false);
            await entry.File.SetPositionAsync(0, cancellationToken).ConfigureAwait(false);
            lock (session.Gate)
            {
                RequireSession(session);
                lock (_gate)
                {
                    RequireActive();
                    cancellationToken.ThrowIfCancellationRequested();
                    var file = entry.File.File;
                    var references = new List<UaModelReference>(file.References) { new(RootId, UaNodeIds.HasComponent, file.Id) };
                    _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(file.Nodes, addedReferences: references));
                    foreach (var node in file.Nodes) _ownedNodes.Add(node.NodeId);
                    entry.Published = true;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new CallMethodResult
            {
                OutputArguments = writing
                ? new[] { new UaVariant(UaBuiltInType.NodeId, entry.File.File.Id), UaVariant.FromUInt32(entry.File.Handle) }
                : new[] { new UaVariant(UaBuiltInType.NodeId, entry.File.File.Id), UaVariant.FromUInt32(entry.File.Handle),
                    new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)) }
            };
        }
        catch
        {
            await entry.File.Retire().ConfigureAwait(false);
            throw;
        }
        finally { End(entry); }
    }

    /// <summary>同一传输对象全局唯一句柄，使仅带UInt32的CloseAndCommit也能精确定位原文件。</summary>
    private UaTemporaryTransferEntry Reserve(UaServerSession session, UaVariant options, bool writing)
    {
        lock (session.Gate)
        {
            RequireSession(session);
            lock (_gate)
            {
                RequireActive();
                if (_files.Count >= _options.MaximumOpenFiles || _lastHandle == uint.MaxValue
                    || _files.Values.Count(item => ReferenceEquals(item.File.Session, session)) >= _options.MaximumOpenFilesPerSession)
                    throw new UaException(UaStatusCodes.BadResourceUnavailable, "The temporary file capacity has been reached.");
                var handle = ++_lastHandle;
                var path = handle.ToString(CultureInfo.InvariantCulture);
                var metadata = new UaFileSystemEntry(path, false, 0, writing, _server.TimeProvider.GetUtcNow().UtcDateTime);
                var file = UaFileModel.Create(metadata, path, path, _prefix, _namespaceIndex,
                    _options.MaximumByteStringLength, _options.NodeOptions, InvokeFileAsync, closeRemovesFile: true);
                file.OpenCount = 1;
                file.HasWriter = writing;
                file.PublishOpenCount();
                var opened = new UaOpenFile(this, handle, file, session, writing ? UaFileOpenMode.Write : UaFileOpenMode.Read);
                var entry = new UaTemporaryTransferEntry { File = opened, Options = options, LastActivity = _server.TimeProvider.GetTimestamp() };
                _files.Add(handle, entry);
                (session.OpenFiles ??= new()).Add(opened);
                var period = (int)Math.Clamp(_options.ClientProcessingTimeout.TotalMilliseconds / 4, 10, 1000);
                _timer ??= new TimerX(ExpireAsync, null, period, period);
                return entry;
            }
        }
    }

    /// <summary>生成选项只来自已登记条目，慢provider调用不持有会话或传输锁。</summary>
    ValueTask<Stream> IUaOpenFileOwner.OpenStreamAsync(UaOpenFile file, CancellationToken cancellationToken)
    {
        UaVariant options;
        lock (_gate) options = _files[file.Handle].Options;
        return (file.Mode & UaFileOpenMode.Write) != 0 ? _provider.GenerateForWriteAsync(options, cancellationToken)
            : _provider.GenerateForReadAsync(options, cancellationToken);
    }

    /// <summary>临时文件不能再次Open；其余标准FileType方法沿用共享句柄引擎，Close只释放暂存流。</summary>
    private async ValueTask<CallMethodResult> InvokeFileAsync(UaFileObject file, UaNodeId method, UaMethodContext context, CancellationToken cancellationToken)
    {
        try
        {
            var session = Session(context);
            if (context.ObjectId != file.Id) throw new UaException(UaStatusCodes.BadMethodInvalid, "The temporary file object does not match.");
            if (method == UaNodeIds.FileTypeOpen) return Failure(UaStatusCodes.BadNotSupported);
            var entry = Begin(session, context.InputArguments.Span[0].GetUInt32(), file);
            try { return await entry.File.InvokeAsync(method, context.InputArguments, _options.MaximumByteStringLength, _options.MaximumFileSize, cancellationToken).ConfigureAwait(false); }
            finally { End(entry); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Failure(UaStatusCodes.BadInvalidState); }
        catch (ObjectDisposedException) { return Failure(UaStatusCodes.BadInvalidState); }
        catch (UnauthorizedAccessException) { return Failure(UaStatusCodes.BadUserAccessDenied); }
        catch (IOException) { return Failure(UaStatusCodes.BadResourceUnavailable); }
        catch (NotSupportedException) { return Failure(UaStatusCodes.BadNotSupported); }
        catch (ArgumentException) { return Failure(UaStatusCodes.BadInvalidArgument); }
    }

    /// <summary>活动请求持有计时许可；其它会话、错文件和精确到期句柄在任何I/O前拒绝。</summary>
    private UaTemporaryTransferEntry Begin(UaServerSession session, uint handle, UaFileObject? file = null)
    {
        lock (session.Gate)
        {
            RequireSession(session);
            lock (_gate)
            {
                RequireActive();
                if (!_files.TryGetValue(handle, out var entry) || !entry.Published || !ReferenceEquals(entry.File.Session, session)
                    || file != null && !ReferenceEquals(entry.File.File, file))
                    throw new UaException(UaStatusCodes.BadInvalidState, "The temporary file handle is not owned by this session and object.");
                if (Expired(entry))
                {
                    _ = entry.File.Retire();
                    throw new UaException(UaStatusCodes.BadInvalidState, "The temporary file processing timeout expired.");
                }
                entry.ActiveOperations++;
                return entry;
            }
        }
    }

    /// <summary>完成时重新起算客户端处理期限，服务器自身慢操作不消耗下一次客户端请求的预算。</summary>
    private void End(UaTemporaryTransferEntry entry)
    {
        lock (_gate)
        {
            entry.ActiveOperations--;
            entry.LastActivity = _server.TimeProvider.GetTimestamp();
        }
    }

    /// <summary>只计算无在途请求的单调空闲时间，包含恰好等于期限的到期边界。</summary>
    private bool Expired(UaTemporaryTransferEntry entry) => entry.ActiveOperations == 0
        && _server.TimeProvider.GetElapsedTime(entry.LastActivity) >= _options.ClientProcessingTimeout;

    /// <summary>关闭已超过空闲期限的文件句柄，在目录锁外等待这些句柄退场。</summary>
    private async Task ExpireAsync(object? state)
    {
        Task[] tasks;
        lock (_gate)
        {
            if (_stopping) return;
            tasks = _files.Values.Where(Expired).Select(static item => item.File.Retire()).ToArray();
        }
        if (tasks.Length != 0) await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>流真正退出后才释放配额和会话登记；节点事务失败保留所属清单供停止重试。</summary>
    void IUaOpenFileOwner.Release(UaOpenFile file)
    {
        lock (file.Session.Gate)
        {
            file.Session.OpenFiles?.Remove(file);
            lock (_gate)
            {
                if (!_files.Remove(file.Handle, out var entry)) return;
                if (!entry.Published) return;
                try { RemoveNodes(file.File.Nodes.Select(static node => node.NodeId)); }
                catch { Interlocked.Increment(ref _modelCleanupFailures); }
            }
        }
    }

    /// <summary>只从所属清单移除已成功删除或已经不存在的节点，外部节点不纳入清理。</summary>
    private void RemoveNodes(IEnumerable<UaNodeId> nodes)
    {
        var all = nodes.ToArray();
        var existing = all.Where(id => _server.AddressSpace.TryGetNode(id, out _)).ToArray();
        if (existing.Length != 0) _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: existing));
        foreach (var id in all) _ownedNodes.Remove(id);
    }

    /// <summary>共享引擎释放失败仍保持文件配额，宿主可以显式关闭或停止时重试。</summary>
    void IUaOpenFileOwner.RecordCloseFailure() => Interlocked.Increment(ref _closeFailures);

    /// <summary>所有方法在真实副作用前检查停止状态。</summary>
    private void RequireActive() => ObjectDisposedException.ThrowIf(_stopping, this);

    /// <summary>provider异常映射仅返回协议状态，不泄露宿主流或物理路径。</summary>
    private static CallMethodResult Failure(uint status) => new() { StatusCode = status };

    /// <summary>停止生成及调度，再排空所有真实流；并发调用共享相同资源退出屏障。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            _timer?.Dispose();
            _timer = null;
            if (_closing == null || _closing.IsCompleted && !_closing.IsCompletedSuccessfully) _closing = CloseCoreAsync();
            return new ValueTask(_closing);
        }
    }

    /// <summary>外部Dispose和取消回调不在目录锁内运行，失败的物理资源仍由本传输对象拥有。</summary>
    private async Task CloseCoreAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Task[] tasks;
        lock (_gate) tasks = _files.Values.Select(static entry => entry.File.Retire()).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        lock (_gate)
        {
            if (_files.Count != 0) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The provider retained temporary streams after shutdown.");
            RemoveNodes(_ownedNodes);
        }
        _server.RemoveTemporaryFileTransfer(this);
    }
}
