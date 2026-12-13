using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 将文件或目录挂载到服务器地址空间。模型变更原子发布，打开的文件句柄归所属逻辑会话管理。
/// </summary>
public sealed class UaFileSystem : IAsyncDisposable, IUaOpenFileOwner
{
    /// <summary>服务器负责最终停机，外部provider始终由宿主拥有。</summary>
    private readonly UaServer _server;

    /// <summary>提供真实元数据与异步文件流，不由挂载Dispose。</summary>
    private readonly IUaFileSystemProvider _provider;

    /// <summary>安装时固定配置；只有实际流读写使用自己的句柄门。</summary>
    private readonly UaFileSystemOptions _options;

    /// <summary>扫描、打开准入和目录变更串行，普通Open只在保留许可时持有，慢流打开不阻塞其它文件。</summary>
    private readonly SemaphoreSlim _operations = new(1, 1);

    /// <summary>保护对象/句柄索引及容量，锁顺序固定为会话Gate再此门。</summary>
    private readonly object _gate = new();

    /// <summary>挂载终止取消所有provider操作，缓存Token允许迟到调用安全观察关闭状态。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>令牌在源释放后仍能安全传递给迟到调用，不再访问已释放的Token属性。</summary>
    private readonly CancellationToken _shutdownToken;

    /// <summary>规范身份索引统一大小写等provider别名，外部路径不能绕过写者互斥。</summary>
    private Dictionary<string, UaFileObject> _objects = new(StringComparer.Ordinal);

    /// <summary>方法使用直接对象身份查找，避免逐次遍历目录树。</summary>
    private Dictionary<UaNodeId, UaFileObject> _nodes = new();

    /// <summary>所有尚未物理退出的句柄，包含打开及关闭在途。</summary>
    private readonly Dictionary<uint, UaOpenFile> _handles = new();

    /// <summary>句柄在挂载整个生命周期内不复用，耗尽UInt32后明确拒绝。</summary>
    private uint _lastHandle;

    /// <summary>provider关闭或取消回调失败的累计次数，失败句柄物理释放前仍占用容量与写者。</summary>
    private long _closeFailures;

    /// <summary>停止先关闭准入，异步清理任务由并发Dispose调用共享。</summary>
    private bool _stopping;

    /// <summary>相同挂载只执行一次完整排空及模型卸载。</summary>
    private Task? _closing;

    /// <summary>本挂载节点使用的已注册命名空间索引。</summary>
    private readonly ushort _namespaceIndex;

    /// <summary>按挂载名分隔本地字符串身份，不使用散落的业务数字NodeId。</summary>
    private readonly string _prefix;

    /// <summary>宿主父Object下可浏览的独立根文件或目录身份。</summary>
    public UaNodeId RootId { get; }

    /// <summary>实际占用的句柄数，关闭发起后直到Stream退出仍包含在内。</summary>
    public int OpenCount { get { lock (_gate) return _handles.Count; } }

    /// <summary>可观察的关闭失败计数；不能把已经返回失败的释放算作资源已回收。</summary>
    public long CloseFailureCount => Interlocked.Read(ref _closeFailures);

    /// <summary>服务器登记所有权后再异步初始化，停止可取消尚未完成的首次目录扫描。</summary>
    internal UaFileSystem(UaServer server, IUaFileSystemProvider provider, UaFileSystemOptions options)
    {
        _server = server;
        _provider = provider;
        options.Validate();
        _options = options with { NodeOptions = UaFileModel.CopyOptions(options.NodeOptions) };
        _shutdownToken = _shutdown.Token;
        _namespaceIndex = server.AddressSpace.RegisterNamespace(options.NamespaceUri);
        _prefix = "FileSystem/" + options.Name + "/";
        RootId = Id("o/", string.Empty);
    }

    /// <summary>重名在构造新挂载的取消源前拒绝，包含尚在首次扫描中的挂载。</summary>
    internal bool HasIdentity(UaFileSystemOptions options) => _options.NamespaceUri == options.NamespaceUri && _options.Name == options.Name;

    /// <summary>首次扫描与后继显式刷新共用完整验证，不发布不完整或超预算的目录树。</summary>
    internal ValueTask InitializeAsync(CancellationToken cancellationToken) => RefreshAsync(cancellationToken);

    /// <summary>
    /// 外部宿主更改目录后显式刷新，保持未变化实例和句柄；打开文件的删除或类型变化拒绝整批提交。
    /// </summary>
    public async ValueTask RefreshAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        await _operations.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            RequireActive();
            await RefreshCoreAsync(linked.Token).ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }

    /// <summary>显式刷新与provider部分失败后的目录同步共用真实树校验，调用者已经持有变更门。</summary>
    private async ValueTask RefreshCoreAsync(CancellationToken cancellationToken)
    {
        var entries = await ReadTreeAsync(string.Empty, _options.MaximumEntries, cancellationToken).ConfigureAwait(false);
        var next = new Dictionary<string, UaFileObject>(entries.Count, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var identity = _provider.GetIdentity(entry.Path);
            if (_objects.TryGetValue(identity, out var existing) && existing.Entry.IsDirectory == entry.IsDirectory)
                next.Add(identity, existing);
            else next.Add(identity, BuildObject(entry));
        }
        lock (_gate)
            foreach (var old in _objects.Values)
                if (old.OpenCount != 0 && (!next.TryGetValue(old.Identity, out var kept) || !ReferenceEquals(old, kept)))
                    throw new UaException(UaStatusCodes.BadInvalidState, "An open file cannot be removed or replaced during refresh.");
        Commit(next);
        foreach (var entry in entries)
        {
            var item = next[_provider.GetIdentity(entry.Path)];
            lock (_gate)
                if (!item.HasWriter) item.Publish(entry);
        }
    }

    /// <summary>标准类型只在首次挂载时安装，方法签名完全来自源生成声明表。</summary>
    internal static void InstallStandardModel(UaAddressSpace space)
    {
        if (space.TryGetNode(UaNodeIds.FileSystem, out _)) return;
        space.ApplyUpdate(PrepareStandardModel(space));
    }

    /// <summary>标准模型可与更大管理模型合入同一事务，安装碰撞不先发布半份文件类型。</summary>
    internal static UaAddressSpaceUpdate PrepareStandardModel(UaAddressSpace space)
    {
        var nodes = new List<UaNode>
        {
            new(UaNodeIds.FileType, NodeClass.ObjectType, new UaQualifiedName(0, "FileType"), new UaLocalizedText("FileType")),
            new(UaNodeIds.AddressSpaceFileType, NodeClass.ObjectType, new(0, "AddressSpaceFileType"), new("AddressSpaceFileType")),
            new(UaNodeIds.AddressSpaceFileTypeExportNamespace, NodeClass.Method, new(0, "ExportNamespace"), new("ExportNamespace"),
                method: UaNamespaceMetadataLayout.BindExport(static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }), false)),
            new(UaNodeIds.FileDirectoryType, NodeClass.ObjectType, new UaQualifiedName(0, "FileDirectoryType"), new UaLocalizedText("FileDirectoryType")),
            new(UaNodeIds.TemporaryFileTransferType, NodeClass.ObjectType, new UaQualifiedName(0, "TemporaryFileTransferType"), new UaLocalizedText("TemporaryFileTransferType")),
            new(UaNodeIds.FileSystem, NodeClass.Object, new UaQualifiedName(0, "FileSystem"), new UaLocalizedText("FileSystem"), typeDefinition: UaNodeIds.FileDirectoryType)
        };
        var references = new List<UaModelReference>
        {
            new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.FileType),
            new(UaNodeIds.FileType, UaNodeIds.HasSubtype, UaNodeIds.AddressSpaceFileType),
            new(UaNodeIds.AddressSpaceFileType, UaNodeIds.HasComponent, UaNodeIds.AddressSpaceFileTypeExportNamespace),
            new(UaNodeIds.AddressSpaceFileTypeExportNamespace, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional),
            new(UaNodeIds.FolderType, UaNodeIds.HasSubtype, UaNodeIds.FileDirectoryType),
            new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.TemporaryFileTransferType),
            new(UaNodeIds.Server, UaNodeIds.HasComponent, UaNodeIds.FileSystem)
        };
        foreach (var descriptor in UaFileMethods.All)
        {
            var method = new UaMethod(descriptor.Inputs, descriptor.Outputs,
                static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
            { Executable = false };
            UaFileModel.AppendMethod(nodes, references, descriptor.TypeId, descriptor.Id, descriptor.InputId, descriptor.OutputId, descriptor.Name, method, null);
        }
        foreach (var property in UaFileModel.Properties())
        {
            nodes.Add(new UaNode(property.Id, NodeClass.Variable, new UaQualifiedName(0, property.Name), new UaLocalizedText(property.Name),
                property.Type, new UaDataValue(property.Value), typeDefinition: UaNodeIds.PropertyType));
            references.Add(new(UaNodeIds.FileType, UaNodeIds.HasProperty, property.Id));
        }
        if (space.TryGetNode(UaNodeIds.NamespaceMetadataType, out _))
            foreach (var owner in new[] { (UaNodeIds.NamespaceMetadataType, UaNodeIds.NamespaceMetadataTypeNamespaceFile),
                (UaNodeIds.NamespacesTypeNamespaceIdentifierPlaceholder, UaNodeIds.NamespacesTypeNamespaceIdentifierPlaceholderNamespaceFile) })
            {
                nodes.Add(new(owner.Item2, NodeClass.Object, new(0, "NamespaceFile"), new("NamespaceFile"), typeDefinition: UaNodeIds.AddressSpaceFileType));
                references.Add(new(owner.Item1, UaNodeIds.HasComponent, owner.Item2));
                references.Add(new(owner.Item2, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
            }
        nodes.Add(new UaNode(UaNodeIds.TemporaryFileTransferTypeClientProcessingTimeout, NodeClass.Variable,
            new UaQualifiedName(0, "ClientProcessingTimeout"), new UaLocalizedText("ClientProcessingTimeout"), UaNodeIds.Duration,
            new UaDataValue(UaVariant.FromDouble(0)), typeDefinition: UaNodeIds.PropertyType));
        references.Add(new(UaNodeIds.TemporaryFileTransferType, UaNodeIds.HasProperty, UaNodeIds.TemporaryFileTransferTypeClientProcessingTimeout));
        return new UaAddressSpaceUpdate(nodes, addedReferences: references);
    }

    /// <summary>直接相对路径只由本挂载建立身份，不能将路径解释为URL或绝对文件系统位置。</summary>
    private UaNodeId Id(string kind, string path) => new(_prefix + kind + path, _namespaceIndex);

    /// <summary>在发布前构造整个条目，方法闭包只保留稳定条目和挂载，不捕获请求或用户凭据。</summary>
    private UaFileObject BuildObject(UaFileSystemEntry entry)
    {
        var root = entry.Path.Length == 0;
        if (root && _options.ExportNamespace != null && entry.IsDirectory)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "A namespace export must be mounted as a file.");
        var file = UaFileModel.Create(entry, _provider.GetIdentity(entry.Path), root ? _options.Name : UaFilePath.Name(entry.Path), _prefix, _namespaceIndex,
            _options.MaximumByteStringLength, _options.NodeOptions, InvokeAsync, rootType: root ? _options.RootTypeDefinition : default,
            rootName: root ? _options.RootBrowseName : null);
        if (root && _options.ExportNamespace != null)
        {
            var method = UaNamespaceMetadataLayout.BindExport((context, token) => InvokeAsync(file, UaNodeIds.AddressSpaceFileTypeExportNamespace, context, token));
            var id = Id("m/", "/ExportNamespace");
            file.Nodes.Add(new(id, NodeClass.Method, new(0, "ExportNamespace"), new("ExportNamespace"), method: method,
                options: UaFileModel.ReadOnlyOptions(_options.NodeOptions)));
            file.References.Add(new(file.Id, UaNodeIds.HasComponent, id));
        }
        return file;
    }

    /// <summary>仅为新实例生成引用，保留节点不重复添加边，移除节点自动清理全部双向关系。</summary>
    private void AppendObjectReferences(UaFileObject file, Dictionary<string, UaFileObject> next, List<UaModelReference> references)
    {
        var entry = file.Entry;
        var parent = entry.Path.Length == 0 ? _options.ParentNodeId : next[_provider.GetIdentity(UaFilePath.Parent(entry.Path))].Id;
        references.Add(new(parent, entry.Path.Length == 0 ? _options.RootReferenceType : UaNodeIds.Organizes, file.Id));
        references.AddRange(file.References);
    }

    /// <summary>整批节点和引用成功后才切换内部目录，失败保留原模型，不能对客户端暴露半个目录树。</summary>
    private void Commit(Dictionary<string, UaFileObject> next)
    {
        var added = new List<UaNode>();
        var removed = new List<UaNodeId>();
        var references = new List<UaModelReference>();
        foreach (var old in _objects.Values)
            if (!next.TryGetValue(old.Identity, out var kept) || !ReferenceEquals(old, kept))
                foreach (var node in old.Nodes) removed.Add(node.NodeId);
        var index = new Dictionary<UaNodeId, UaFileObject>(next.Count);
        foreach (var file in next.Values)
        {
            index.Add(file.Id, file);
            if (_objects.TryGetValue(file.Identity, out var kept) && ReferenceEquals(file, kept)) continue;
            added.AddRange(file.Nodes);
            AppendObjectReferences(file, next, references);
        }
        lock (_gate)
        {
            _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(added, removed, references));
            _objects = next;
            _nodes = index;
        }
    }

    /// <summary>逐目录拉取真实条目，直接父关系、身份冲突、类型、深度和容量全部先于模型发布校验。</summary>
    private async ValueTask<List<UaFileSystemEntry>> ReadTreeAsync(string path, int budget, CancellationToken cancellationToken)
    {
        var root = await _provider.GetEntryAsync(path, cancellationToken).ConfigureAwait(false);
        if (root.Path != path)
            throw new UaException(UaStatusCodes.BadInvalidState, "The provider returned an invalid root entry.");
        var result = new List<UaFileSystemEntry>();
        var pending = new Stack<(UaFileSystemEntry Entry, int Depth)>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        pending.Push((root, Depth(path)));
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = current.Entry;
            if (UaFilePath.Normalize(entry.Path) != entry.Path || result.Count + pending.Count >= budget
                || current.Depth > _options.MaximumDepth || entry.Size > (ulong)_options.MaximumFileSize
                || !identities.Add(_provider.GetIdentity(entry.Path)))
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The provider tree contains invalid entries or exceeds its limits.");
            result.Add(entry with { Writable = _provider.Writable && entry.Writable });
            if (!entry.IsDirectory) continue;
            await foreach (var child in _provider.EnumerateAsync(entry.Path, cancellationToken).ConfigureAwait(false))
            {
                if (UaFilePath.Parent(UaFilePath.Normalize(child.Path)) != entry.Path || child.Path.Length == 0
                    || result.Count + pending.Count >= budget)
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The provider enumeration is not a bounded direct-child listing.");
                pending.Push((child, current.Depth + 1));
            }
        }
        return result;
    }

    /// <summary>根深度为零，每个规范路径段增加一层，调用方已经排除了空段和点段。</summary>
    private static int Depth(string path)
    {
        if (path.Length == 0) return 0;
        var depth = 1;
        foreach (var character in path) if (character == '/') depth++;
        return depth;
    }

    /// <summary>方法调用以真实认证会话为所有者，宿主本地无会话调用不能制造共享匿名句柄。</summary>
    private UaServerSession Session(UaMethodContext context)
    {
        if (context.User is not { } user || user.SessionToken.IsNull)
            throw new UaException(UaStatusCodes.BadSessionIdInvalid, "File methods require an authenticated logical session.");
        var session = _server.FindSession(user.SessionToken);
        lock (session.Gate) RequireSession(session);
        return session;
    }

    /// <summary>会话锁内校验退役和精确超时，慢provider完成后仍不能交付失效会话的新句柄。</summary>
    private void RequireSession(UaServerSession session)
    {
        if (session.Retired || !session.Activated || session.IsExpired(_server.TimeProvider))
            throw new UaException(UaStatusCodes.BadSessionClosed, "The file owner session has expired or closed.");
    }

    /// <summary>所有文件方法共用异常映射，不向远端泄露系统路径，单项失败保留同批次的其它调用。</summary>
    private async ValueTask<CallMethodResult> InvokeAsync(UaFileObject file, UaNodeId method, UaMethodContext context, CancellationToken cancellationToken)
    {
        try
        {
            RequireActive();
            var session = Session(context);
            lock (_gate)
                if (context.ObjectId != file.Id || !_nodes.TryGetValue(file.Id, out var current) || !ReferenceEquals(current, file))
                    throw new UaException(UaStatusCodes.BadNotFound, "The file-system object is no longer mounted.");
            if (file.Entry.IsDirectory)
                return await DirectoryMethodAsync(file, method, context, session, cancellationToken).ConfigureAwait(false);
            if (method == UaNodeIds.AddressSpaceFileTypeExportNamespace && _options.ExportNamespace != null)
            {
                using var export = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
                await _operations.WaitAsync(export.Token).ConfigureAwait(false);
                try
                {
                    RequireCurrent(file);
                    var bytes = await _options.ExportNamespace(export.Token).ConfigureAwait(false);
                    export.Token.ThrowIfCancellationRequested();
                    if (bytes.Length > _options.MaximumFileSize)
                        throw new UaException(UaStatusCodes.BadOutOfRange, "The namespace export exceeds the file size limit.");
                    lock (session.Gate)
                    {
                        RequireSession(session); RequireCurrent(file); RequireActive();
                        if (context.Authorization is { } authorization)
                        {
                            var status = authorization.Check(context.MethodId, PermissionType.Call);
                            if (status != UaStatusCodes.Good) throw new UaException(status, "The namespace export permission changed before commit.");
                        }
                        if (!_server.AddressSpace.TryGetNode(file.Id, out var root) || !ReferenceEquals(root, file.Nodes[0]))
                            throw new UaException(UaStatusCodes.BadNotFound, "The namespace file was removed or replaced before commit.");
                        _options.CommitNamespace!(bytes, export.Token);
                    }
                    var entry = await _provider.GetEntryAsync(string.Empty, export.Token).ConfigureAwait(false);
                    if (entry.IsDirectory || entry.Size > (ulong)_options.MaximumFileSize)
                        throw new UaException(UaStatusCodes.BadOutOfRange, "The namespace export exceeds the file size limit.");
                    file.Publish(entry);
                    return Success();
                }
                finally { _operations.Release(); }
            }
            var args = context.InputArguments;
            if (method == UaNodeIds.FileTypeOpen)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
                await _operations.WaitAsync(linked.Token).ConfigureAwait(false);
                UaOpenFile opened;
                try
                {
                    RequireCurrent(file);
                    opened = ReserveOpen(file, session, (UaFileOpenMode)args.Span[0].GetByte());
                }
                finally { _operations.Release(); }
                await CompleteOpenAsync(opened, linked.Token).ConfigureAwait(false);
                return Success(UaVariant.FromUInt32(opened.Handle));
            }
            var handle = GetHandle(file, session, args.Span[0].GetUInt32());
            return await handle.InvokeAsync(method, args, _options.MaximumByteStringLength, _options.MaximumFileSize, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CallMethodResult { StatusCode = UaStatusCodes.BadInvalidState };
        }
        catch (ObjectDisposedException) { return new CallMethodResult { StatusCode = UaStatusCodes.BadInvalidState }; }
        catch (UnauthorizedAccessException) { return new CallMethodResult { StatusCode = UaStatusCodes.BadUserAccessDenied }; }
        catch (FileNotFoundException) { return new CallMethodResult { StatusCode = UaStatusCodes.BadNotFound }; }
        catch (DirectoryNotFoundException) { return new CallMethodResult { StatusCode = UaStatusCodes.BadNotFound }; }
        catch (IOException) { return new CallMethodResult { StatusCode = UaStatusCodes.BadResourceUnavailable }; }
        catch (NotSupportedException) { return new CallMethodResult { StatusCode = UaStatusCodes.BadNotSupported }; }
        catch (ArgumentException) { return new CallMethodResult { StatusCode = UaStatusCodes.BadInvalidArgument }; }
    }

    /// <summary>成功输出只承载标准签名声明的值，空方法不产生多余Variant数组。</summary>
    private static CallMethodResult Success(params UaVariant[] values) => new() { OutputArguments = values };

    /// <summary>预检真实全局/会话容量，只有真正退出的句柄才从预算移除。</summary>
    private void CheckCapacity(UaServerSession session)
    {
        RequireActive();
        if (_handles.Count >= _options.MaximumOpenFiles || _lastHandle == uint.MaxValue
            || _handles.Values.Count(item => ReferenceEquals(item.Session, session)) >= _options.MaximumOpenFilesPerSession)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The file handle capacity has been reached.");
    }

    /// <summary>在provider打开前原子占用读写许可，任何失败均等待流真实释放再归还资源。</summary>
    private UaOpenFile ReserveOpen(UaFileObject file, UaServerSession session, UaFileOpenMode mode)
    {
        UaFileOpenModes.Validate(mode);
        var writes = (mode & UaFileOpenMode.Write) != 0;
        if (file.Entry.IsDirectory) throw new UaException(UaStatusCodes.BadInvalidArgument, "A directory cannot be opened as a file.");
        if (writes && (!file.Entry.Writable || !_provider.Writable))
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "The file is read-only.");
        UaOpenFile opened;
        lock (session.Gate)
        {
            RequireSession(session);
            lock (_gate)
            {
                CheckCapacity(session);
                if (file.HasWriter || writes && file.OpenCount != 0)
                    throw new UaException(UaStatusCodes.BadInvalidState, "The file is already opened with conflicting access.");
                opened = new UaOpenFile(this, ++_lastHandle, file, session, mode);
                _handles.Add(opened.Handle, opened);
                (session.OpenFiles ??= new()).Add(opened);
                file.HasWriter = writes;
                file.OpenCount++;
                file.PublishOpenCount();
            }
        }
        return opened;
    }

    /// <summary>普通打开在目录准入门外等待provider，保留的OpenCount已经阻止文件或祖先被移动删除。</summary>
    private async ValueTask CompleteOpenAsync(UaOpenFile opened, CancellationToken cancellationToken)
    {
        try
        {
            await opened.OpenAsync(_options.MaximumFileSize, cancellationToken).ConfigureAwait(false);
            lock (opened.Session.Gate) RequireSession(opened.Session);
            RequireActive();
            if ((opened.Mode & UaFileOpenMode.EraseExisting) != 0) opened.File.PublishLength(0);
        }
        catch
        {
            await opened.Retire().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>文件、句柄及会话三者必须精确匹配，未知或别的所有者统一返回BadInvalidState。</summary>
    private UaOpenFile GetHandle(UaFileObject file, UaServerSession session, uint handle)
    {
        lock (session.Gate)
        {
            RequireSession(session);
            lock (_gate)
            {
                if (!_handles.TryGetValue(handle, out var opened) || !ReferenceEquals(opened.Session, session) || !ReferenceEquals(opened.File, file))
                    throw new UaException(UaStatusCodes.BadInvalidState, "The file handle is not owned by this session and object.");
                return opened;
            }
        }
    }

    /// <summary>流关闭完成后才调用，锁顺序与打开一致，保留逻辑会话断线期间的独占写者。</summary>
    internal void Release(UaOpenFile opened)
    {
        lock (opened.Session.Gate)
        {
            opened.Session.OpenFiles?.Remove(opened);
            lock (_gate)
            {
                if (!_handles.Remove(opened.Handle)) return;
                opened.File.OpenCount--;
                if ((opened.Mode & UaFileOpenMode.Write) != 0) opened.File.HasWriter = false;
                opened.File.PublishOpenCount();
            }
        }
    }

    /// <summary>关闭任务已吸收异常并保留所有权，计数让宿主观察失败而不会产生未观察的后台异常。</summary>
    internal void RecordCloseFailure() => Interlocked.Increment(ref _closeFailures);

    /// <summary>普通挂载通过provider解析规范路径，句柄引擎不需要知道目录实现。</summary>
    ValueTask<Stream> IUaOpenFileOwner.OpenStreamAsync(UaOpenFile file, CancellationToken cancellationToken)
        => _provider.OpenAsync(file.File.Entry.Path, file.Mode, cancellationToken);

    /// <summary>真实资源退出回调沿用现有会话及挂载目录释放。</summary>
    void IUaOpenFileOwner.Release(UaOpenFile file) => Release(file);

    /// <summary>共享句柄引擎的失败仍计入本挂载。</summary>
    void IUaOpenFileOwner.RecordCloseFailure() => RecordCloseFailure();

    /// <summary>目录方法串行拥有provider变更和模型发布，打开许可不可能插入删除或移动中间。</summary>
    private async ValueTask<CallMethodResult> DirectoryMethodAsync(UaFileObject directory, UaNodeId method, UaMethodContext context,
        UaServerSession session, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
        await _operations.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            RequireActive();
            RequireCurrent(directory);
            var args = context.InputArguments;
            if (!_provider.Writable || !directory.Entry.Writable)
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "The directory is read-only.");
            lock (session.Gate) RequireSession(session);
            if (method == UaNodeIds.FileDirectoryTypeCreateDirectory || method == UaNodeIds.FileDirectoryTypeCreateFile)
            {
                var name = (string?)args.Span[0].Value ?? throw new ArgumentException("A file name is required.");
                var path = UaFilePath.Child(directory.Entry.Path, name);
                if (_objects.Count >= _options.MaximumEntries || Depth(path) > _options.MaximumDepth)
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The directory entry limit was reached.");
                if (_objects.ContainsKey(_provider.GetIdentity(path)))
                    throw new UaException(UaStatusCodes.BadNodeIdExists, "The file-system target already exists.");
                var isDirectory = method == UaNodeIds.FileDirectoryTypeCreateDirectory;
                var requestOpen = !isDirectory && args.Span[1].GetBoolean();
                if (requestOpen) lock (_gate) CheckCapacity(session);
                return await CreateAsync(path, isDirectory, requestOpen, session, linked.Token).ConfigureAwait(false);
            }
            var source = Object((UaNodeId)args.Span[0].Value!);
            if (source.Entry.Path.Length == 0 || _provider.GetIdentity(UaFilePath.Parent(source.Entry.Path)) != directory.Identity)
                throw new UaException(UaStatusCodes.BadNotFound, "The object is not organized by the called directory.");
            if (method == UaNodeIds.FileDirectoryTypeDeleteFileSystemObject)
            {
                RequireClosedTree(source, false);
                try { await _provider.DeleteAsync(source.Entry.Path, true, linked.Token).ConfigureAwait(false); }
                catch
                {
                    await SynchronizeFailureAsync(source).ConfigureAwait(false);
                    throw;
                }
                Commit(WithoutTree(source));
                return Success();
            }
            if (method == UaNodeIds.FileDirectoryTypeMoveOrCopy)
            {
                var destination = Object((UaNodeId)args.Span[1].Value!);
                if (!destination.Entry.IsDirectory || !destination.Entry.Writable)
                    throw new UaException(UaStatusCodes.BadInvalidArgument, "The target must be a writable directory in this mount.");
                var copy = args.Span[2].GetBoolean();
                var name = (string?)args.Span[3].Value;
                var path = UaFilePath.Child(destination.Entry.Path, string.IsNullOrEmpty(name) ? UaFilePath.Name(source.Entry.Path) : name);
                var identity = _provider.GetIdentity(path);
                if (_objects.ContainsKey(identity) || Within(identity, source.Identity))
                    throw new UaException(UaStatusCodes.BadInvalidArgument, "The destination already exists or is within the source tree.");
                var subtree = _objects.Values.Where(item => Within(item.Identity, source.Identity)).ToArray();
                if (copy && _objects.Count > _options.MaximumEntries - subtree.Length
                    || subtree.Any(item => Depth(path) + Depth(item.Entry.Path) - Depth(source.Entry.Path) > _options.MaximumDepth))
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The resulting file tree would exceed its limits.");
                RequireClosedTree(source, copy);
                try { await _provider.MoveOrCopyAsync(source.Entry.Path, path, copy, linked.Token).ConfigureAwait(false); }
                catch
                {
                    await SynchronizeFailureAsync(source).ConfigureAwait(false);
                    throw;
                }
                try
                {
                    var next = copy ? new Dictionary<string, UaFileObject>(_objects, StringComparer.Ordinal) : WithoutTree(source);
                    var entries = await ReadTreeAsync(path, _options.MaximumEntries - next.Count, CancellationToken.None).ConfigureAwait(false);
                    foreach (var entry in entries) next.Add(_provider.GetIdentity(entry.Path), BuildObject(entry));
                    Commit(next);
                    return Success(new UaVariant(UaBuiltInType.NodeId, next[identity].Id));
                }
                catch
                {
                    if (copy) await _provider.DeleteAsync(path, true, CancellationToken.None).ConfigureAwait(false);
                    else await _provider.MoveOrCopyAsync(path, source.Entry.Path, false, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
            }
            throw new UaException(UaStatusCodes.BadMethodInvalid, "The method is not a directory operation.");
        }
        finally { _operations.Release(); }
    }

    /// <summary>创建新目标失败只回收本次拥有的目标；容量检查在第一次provider副作用之前完成。</summary>
    private async ValueTask<CallMethodResult> CreateAsync(string path, bool directory, bool requestOpen, UaServerSession session, CancellationToken cancellationToken)
    {
        var created = false;
        UaOpenFile? opened = null;
        try
        {
            if (directory) await _provider.CreateDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
            else await _provider.CreateFileAsync(path, cancellationToken).ConfigureAwait(false);
            created = true;
            cancellationToken.ThrowIfCancellationRequested();
            var entry = await _provider.GetEntryAsync(path, cancellationToken).ConfigureAwait(false);
            if (entry.Path != path || entry.IsDirectory != directory || entry.Size > (ulong)_options.MaximumFileSize)
                throw new UaException(UaStatusCodes.BadInvalidState, "The created provider entry has an invalid identity or kind.");
            var file = BuildObject(entry with { Writable = _provider.Writable && entry.Writable });
            if (requestOpen)
            {
                opened = ReserveOpen(file, session, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting);
                await CompleteOpenAsync(opened, cancellationToken).ConfigureAwait(false);
            }
            var next = new Dictionary<string, UaFileObject>(_objects, StringComparer.Ordinal) { [file.Identity] = file };
            Commit(next);
            return directory ? Success(new UaVariant(UaBuiltInType.NodeId, file.Id))
                : Success(new UaVariant(UaBuiltInType.NodeId, file.Id), UaVariant.FromUInt32(opened?.Handle ?? 0));
        }
        catch
        {
            if (opened != null) await opened.Retire().ConfigureAwait(false);
            if (created) await _provider.DeleteAsync(path, true, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>只允许本挂载实际登记的对象身份，不能以其它挂载或自造NodeId访问provider路径。</summary>
    private UaFileObject Object(UaNodeId id)
        => _nodes.TryGetValue(id, out var value) ? value : throw new UaException(UaStatusCodes.BadInvalidArgument, "The object does not belong to this file-system mount.");

    /// <summary>进入目录变更门后再次校验实例，排队请求不能操作已被前一请求替换的目录。</summary>
    private void RequireCurrent(UaFileObject file)
    {
        if (!_nodes.TryGetValue(file.Id, out var current) || !ReferenceEquals(current, file))
            throw new UaException(UaStatusCodes.BadNotFound, "The file-system object is no longer mounted.");
    }

    /// <summary>目录删除/移动拒绝任何子树句柄，复制允许读者但仍拒绝尚未退出的写者。</summary>
    private void RequireClosedTree(UaFileObject root, bool copy)
    {
        lock (_gate)
            foreach (var file in _objects.Values)
                if (Within(file.Identity, root.Identity) && (copy ? file.HasWriter : file.OpenCount != 0))
                    throw new UaException(UaStatusCodes.BadInvalidState, "The source tree has conflicting open files.");
    }

    /// <summary>规范身份按完整路径段判断子树，避免相似名称前缀误删其它文件。</summary>
    private static bool Within(string path, string root) => path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    /// <summary>删除或移动的待提交目录副本只过滤目标子树，不重新扫描整个provider。</summary>
    private Dictionary<string, UaFileObject> WithoutTree(UaFileObject root)
    {
        var next = new Dictionary<string, UaFileObject>(_objects.Count, StringComparer.Ordinal);
        foreach (var pair in _objects) if (!Within(pair.Key, root.Identity)) next.Add(pair.Key, pair.Value);
        return next;
    }

    /// <summary>provider部分变更后仍返回失败时同步真实目录；扫描也失败则隔离源子树，禁止继续使用已知陈旧节点。</summary>
    private async ValueTask SynchronizeFailureAsync(UaFileObject source)
    {
        try { await RefreshCoreAsync(CancellationToken.None).ConfigureAwait(false); }
        catch { Commit(WithoutTree(source)); }
    }

    /// <summary>关闭标记跨线程可见，迟到方法不能通过新请求重新引入文件资源。</summary>
    private void RequireActive()
    {
        if (Volatile.Read(ref _stopping)) throw new ObjectDisposedException(nameof(UaFileSystem));
    }

    /// <summary>显式卸载与服务器停止共享一次排空，provider始终保持宿主所有权。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            return new ValueTask(_closing ??= DisposeCoreAsync());
        }
    }

    /// <summary>先取消所有流与provider，等待真实退出后卸载全部节点，避免遗留可调用的孤儿方法。</summary>
    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        try
        {
            try { await _shutdown.CancelAsync().ConfigureAwait(false); }
            catch { RecordCloseFailure(); }
            UaOpenFile[] handles;
            lock (_gate) handles = _handles.Values.ToArray();
            await Task.WhenAll(handles.Select(static item => item.Retire())).ConfigureAwait(false);
        }
        finally
        {
            await _operations.WaitAsync().ConfigureAwait(false);
            try
            {
                var removed = _objects.Values.SelectMany(static item => item.Nodes).ToArray();
                if (removed.Length != 0) _server.AddressSpace.RemoveOwnedNodes(removed);
                lock (_gate)
                {
                    _objects.Clear();
                    _nodes.Clear();
                }
            }
            finally
            {
                _operations.Release();
                _shutdown.Dispose();
                _server.RemoveFileSystem(this);
            }
        }
        if (OpenCount != 0)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The provider retained file streams after the mount was stopped.");
    }
}
