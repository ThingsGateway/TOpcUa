using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 独立Part5命名空间目录，图和内部快照在同一事务发布，当前会话每次授权都读取最新默认值。
/// </summary>
public sealed class UaNamespaceMetadataManager
{
    /// <summary>标准namespace0 URI固定为协议身份，大小写和结尾斜线不得归一化。</summary>
    public const string StandardNamespaceUri = "http://opcfoundation.org/UA/";
    /// <summary>所属服务器提供模型和实例预算，不创建额外调度或隐藏订阅。</summary>
    private readonly UaServer _server;
    /// <summary>低频目录变更串行提交，授权不进入此锁。</summary>
    private readonly object _gate = new();
    /// <summary>写时复制的索引发布后不修改，读取仅按UInt16命名空间查找。</summary>
    private Dictionary<ushort, UaNamespaceMetadataRegistration> _registrations = new();
    /// <summary>导入图的索引只在结构代次变化时重建，读取不取得目录写锁或接管节点所有权。</summary>
    private UaImportedNamespaceMetadataDirectory? _imported;
    /// <summary>可选文件复用服务器拥有的挂载，移除元数据之前必须完成真实文件流排空。</summary>
    private readonly Dictionary<ushort, UaFileSystem> _files = new();
    /// <summary>首次异步挂载期间保留身份，不能并发删除父对象或创建第二个同名文件。</summary>
    private readonly HashSet<ushort> _mountingFiles = new();
    /// <summary>停止后拒绝新发布与移除，已安装节点保持可观察的最终快照。</summary>
    private bool _stopped;

    /// <summary>构造阶段安装标准声明与诚实的namespace0子集信息，不读取宿主时间或账户回调。</summary>
    internal UaNamespaceMetadataManager(UaServer server)
    {
        _server = server;
        InstallDeclarations();
        var snapshot = new UaNamespaceMetadataSnapshot(new UaNamespaceMetadata
        {
            NamespaceUri = StandardNamespaceUri,
            NamespaceVersion = "1.05.03",
            IsNamespaceSubset = true,
            StaticNodeIdTypes = new[] { IdType.Numeric },
            StaticNumericNodeIdRange = new[] { "0:4294967295" }
        });
        var registration = new UaNamespaceMetadataRegistration(UaNodeIds.OPCUANamespaceMetadata, 0, snapshot);
        registration.Root = Root(registration.NodeId, "OPCUANamespaceMetadata");
        server.AddressSpace.AddNode(registration.Root);
        server.AddressSpace.AddReference(UaNodeIds.ServerNamespaces, UaNodeIds.HasComponent, registration.NodeId);
        foreach (var field in UaNamespaceMetadataLayout.Fields)
        {
            if (!UaNamespaceMetadataLayout.IsPresent(snapshot.Metadata, field.Name)) continue;
            var node = Field(registration, field, field.StandardId);
            server.AddressSpace.AddNode(node);
            server.AddressSpace.AddReference(registration.NodeId, UaNodeIds.HasProperty, node.NodeId);
            registration.Nodes.Add(field.Name, node);
        }
        _registrations.Add(0, registration);
    }

    /// <summary>
    /// 发布已登记URI的完整配置；可选字段的增删和默认权限同时生效，取消、碰撞或外部替代均整批拒绝。
    /// </summary>
    public UaNamespaceMetadataRegistration Set(UaNamespaceMetadata metadata, UaNodeId nodeId = default, CancellationToken cancellationToken = default)
    {
        var snapshot = new UaNamespaceMetadataSnapshot(metadata);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_stopped) throw new ObjectDisposedException(nameof(UaNamespaceMetadataManager));
            var space = _server.AddressSpace;
            var version = space.ModelVersion; var mutation = space.ModelMutationStamp;
            if (_server.MaximumNamespaceMetadata is < 1 or > 65536)
                throw new ArgumentOutOfRangeException(nameof(_server.MaximumNamespaceMetadata));
            var namespaces = space.TextEncodingContext.NamespaceUris;
            var index = -1;
            for (var position = 0; position < namespaces.Count; position++)
                if (string.Equals(namespaces[position], snapshot.Metadata.NamespaceUri, StringComparison.Ordinal)) { index = position; break; }
            if (index < 0) throw new UaException(UaStatusCodes.BadNodeIdInvalid, "Register the namespace URI before publishing its metadata.");
            var current = Volatile.Read(ref _registrations);
            current.TryGetValue((ushort)index, out var previous);
            if (previous == null && DescribedNamespaces(space, cancellationToken).Contains(snapshot.Metadata.NamespaceUri))
                throw new UaException(UaStatusCodes.BadNodeIdExists, "The namespace already has an externally owned metadata object.");
            if (previous == null && current.Count >= _server.MaximumNamespaceMetadata)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The namespace metadata directory is full.");
            var id = previous?.NodeId ?? (nodeId.IsNull ? new UaNodeId("Namespaces/" + snapshot.Metadata.NamespaceUri, 1) : nodeId);
            if (previous != null && !nodeId.IsNull && id != nodeId)
                throw new UaException(UaStatusCodes.BadNodeIdInvalid, "A namespace metadata update cannot change its object identity.");
            var registration = previous ?? new UaNamespaceMetadataRegistration(id, (ushort)index, snapshot);
            var nodes = new Dictionary<string, UaNode>(StringComparer.Ordinal);
            var added = new List<UaNode>(); var removed = new List<UaNodeId>(); var references = new List<UaModelReference>();
            if (previous == null)
            {
                registration.Root = Root(id, snapshot.Metadata.NamespaceUri);
                added.Add(registration.Root);
                references.Add(new(UaNodeIds.ServerNamespaces, UaNodeIds.HasComponent, id));
            }
            foreach (var field in UaNamespaceMetadataLayout.Fields)
            {
                registration.Nodes.TryGetValue(field.Name, out var existing);
                if (!UaNamespaceMetadataLayout.IsPresent(snapshot.Metadata, field.Name))
                {
                    if (existing != null) removed.Add(existing.NodeId);
                    continue;
                }
                var fieldId = index == 0 ? field.StandardId : new UaNodeId(id + "/" + field.Name, id.NamespaceIndex);
                var node = existing ?? Field(registration, field, fieldId);
                nodes.Add(field.Name, node);
                if (existing != null) continue;
                added.Add(node); references.Add(new(id, UaNodeIds.HasProperty, node.NodeId));
            }
            var next = new Dictionary<ushort, UaNamespaceMetadataRegistration>(current) { [(ushort)index] = registration };
            space.ApplyManagedUpdate(staged =>
            {
                if (staged.ModelVersion != version || staged.ModelMutationStamp != mutation)
                    throw new UaException(UaStatusCodes.BadInvalidState, "The address space changed while namespace metadata was prepared.");
                if (previous != null) RequireOwned(staged, previous);
                return new(added, removed, references);
            }, () =>
            {
                registration.Nodes = nodes;
                registration.Publish(snapshot, false);
                Volatile.Write(ref _registrations, next);
            }, cancellationToken);
            return registration;
        }
    }

    /// <summary>按当前NamespaceArray一次事务补齐目录，自动项跟随NodeSet版本，显式及导入的既有描述保持原值，失败不发布半批。</summary>
    public void PublishRegisteredNamespaces(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_stopped) throw new ObjectDisposedException(nameof(UaNamespaceMetadataManager));
            var space = _server.AddressSpace; var mutation = space.ModelMutationStamp; var version = space.ModelVersion;
            var namespaces = space.TextEncodingContext.NamespaceUris;
            if (_server.MaximumNamespaceMetadata is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(_server.MaximumNamespaceMetadata));
            if (namespaces.Count > _server.MaximumNamespaceMetadata)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The namespace metadata directory cannot describe all registered namespaces.");
            var existing = DescribedNamespaces(space, cancellationToken);
            var models = new Dictionary<string, UaAddressSpaceModel>(StringComparer.Ordinal);
            foreach (var model in space.GetNodeSetModels()) models.Add(model.ModelUri, model);
            var current = Volatile.Read(ref _registrations);
            var next = new Dictionary<ushort, UaNamespaceMetadataRegistration>(current);
            var pending = new List<(UaNamespaceMetadataRegistration Registration, UaNamespaceMetadataSnapshot Snapshot, bool Existing)>();
            var added = new List<UaNode>(); var references = new List<UaModelReference>();
            ArgumentNullException.ThrowIfNull(_server.Information); _server.Information.Validate();
            for (var index = 1; index < namespaces.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested(); var uri = namespaces[index];
                current.TryGetValue((ushort)index, out var registration);
                if (registration != null && !registration.IsAutomatic || registration == null && existing.Contains(uri)) continue;
                models.TryGetValue(uri, out var model);
                var application = string.Equals(uri, _server.ApplicationUri, StringComparison.Ordinal);
                var metadata = new UaNamespaceMetadata
                {
                    NamespaceUri = uri,
                    IsNamespaceSubset = true,
                    NamespaceVersion = model?.Version ?? (application ? _server.Information.SoftwareVersion : string.Empty),
                    NamespacePublicationDate = model?.PublicationDate ?? (application ? _server.Information.BuildDate : DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc))
                };
                var snapshot = new UaNamespaceMetadataSnapshot(metadata); var present = registration != null;
                if (registration == null)
                {
                    var id = new UaNodeId("Namespaces/" + uri, 1);
                    registration = new UaNamespaceMetadataRegistration(id, (ushort)index, snapshot) { Root = Root(id, uri) };
                    added.Add(registration.Root); references.Add(new(UaNodeIds.ServerNamespaces, UaNodeIds.HasComponent, id));
                    foreach (var field in UaNamespaceMetadataLayout.Fields)
                    {
                        if (!UaNamespaceMetadataLayout.IsPresent(snapshot.Metadata, field.Name)) continue;
                        var node = Field(registration, field, new UaNodeId(id + "/" + field.Name, id.NamespaceIndex));
                        registration.Nodes.Add(field.Name, node); added.Add(node); references.Add(new(id, UaNodeIds.HasProperty, node.NodeId));
                    }
                    next.Add((ushort)index, registration);
                }
                pending.Add((registration, snapshot, present));
            }
            space.ApplyManagedUpdate(staged =>
            {
                if (staged.ModelMutationStamp != mutation || staged.ModelVersion != version)
                    throw new UaException(UaStatusCodes.BadInvalidState, "The address space changed while namespace metadata was prepared.");
                foreach (var item in pending) if (item.Existing) RequireOwned(staged, item.Registration);
                return new(added, addedReferences: references);
            }, () =>
            {
                foreach (var item in pending) item.Registration.Publish(item.Snapshot, true);
                Volatile.Write(ref _registrations, next);
                InvalidateImportedDirectory();
            }, cancellationToken);
        }
    }

    /// <summary>既有标准实例按真实NamespaceUri建立一次索引，避免逐URI重复扫描；重复描述在添加新对象之前明确拒绝。</summary>
    private HashSet<string> DescribedNamespaces(UaAddressSpace space, CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var roots = space.Browse(new()
        {
            NodeId = UaNodeIds.ServerNamespaces,
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Forward,
            IncludeSubtypes = true,
            NodeClassMask = (uint)NodeClass.Object,
            ResultMask = UaBrowseResultMasks.All
        });
        if (roots.Length > _server.MaximumNamespaceMetadata)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The namespace metadata directory exceeds its object limit.");
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!space.IsSubtypeOf(root.TypeDefinition.NodeId, UaNodeIds.NamespaceMetadataType)) continue;
            string? uri = null;
            foreach (var field in space.Browse(new()
            {
                NodeId = root.NodeId.NodeId,
                ReferenceTypeId = UaNodeIds.HasProperty,
                BrowseDirection = BrowseDirection.Forward,
                ResultMask = UaBrowseResultMasks.All
            }))
            {
                if (field.BrowseName != new UaQualifiedName(0, "NamespaceUri")) continue;
                if (uri != null) throw new UaException(UaStatusCodes.BadNodeIdExists, "A namespace metadata object has more than one URI field.");
                if (space.TryGetNode(field.NodeId.NodeId, out var node) && node!.Read(UaAttributeIds.Value) is { StatusCode: UaStatusCodes.Good, Value: { Type: UaBuiltInType.String, IsArray: false, Dimensions: null } value }
                    && value.Value is string actual) uri = actual;
                else throw new UaException(UaStatusCodes.BadTypeMismatch, "A namespace metadata URI field is missing or invalid.");
            }
            if (uri != null && !result.Add(uri)) throw new UaException(UaStatusCodes.BadNodeIdExists, "A namespace URI is described more than once.");
        }
        return result;
    }

    /// <summary>按URI取得当前原实例的独占配置；外部已经删除或替换根节点时不返回失效注册。</summary>
    public bool TryGet(string namespaceUri, out UaNamespaceMetadataRegistration? registration)
    {
        ArgumentNullException.ThrowIfNull(namespaceUri);
        foreach (var entry in Volatile.Read(ref _registrations).Values)
            if (string.Equals(entry.Snapshot.Metadata.NamespaceUri, namespaceUri, StringComparison.Ordinal) && IsCurrent(entry))
            { registration = entry; return true; }
        registration = null; return false;
    }

    /// <summary>仅移除仍归此目录所有的原节点，保留命名空间索引、业务节点及外部同编号替代实例。</summary>
    public bool Remove(string namespaceUri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(namespaceUri);
        lock (_gate)
        {
            if (_stopped) throw new ObjectDisposedException(nameof(UaNamespaceMetadataManager));
            cancellationToken.ThrowIfCancellationRequested();
            var current = Volatile.Read(ref _registrations);
            UaNamespaceMetadataRegistration? registration = null;
            foreach (var entry in current.Values)
                if (string.Equals(entry.Snapshot.Metadata.NamespaceUri, namespaceUri, StringComparison.Ordinal)) { registration = entry; break; }
            if (registration == null) return false;
            if (registration.NamespaceIndex == 0) throw new UaException(UaStatusCodes.BadUserAccessDenied, "The standard namespace metadata cannot be removed.");
            if (_files.ContainsKey(registration.NamespaceIndex) || _mountingFiles.Contains(registration.NamespaceIndex))
                throw new UaException(UaStatusCodes.BadInvalidState, "Unmount the namespace file before removing its metadata.");
            var next = new Dictionary<ushort, UaNamespaceMetadataRegistration>(current);
            next.Remove(registration.NamespaceIndex);
            _server.AddressSpace.ApplyManagedUpdate(staged =>
            {
                var removed = new List<UaNodeId>();
                if (staged.TryGetNode(registration.NodeId, out var root) && ReferenceEquals(root, registration.Root)) removed.Add(registration.NodeId);
                foreach (var node in registration.Nodes.Values)
                    if (staged.TryGetNode(node.NodeId, out var present) && ReferenceEquals(node, present)) removed.Add(node.NodeId);
                return new(removedNodes: removed);
            }, () => Volatile.Write(ref _registrations, next), cancellationToken);
            return true;
        }
    }

    /// <summary>节点实际退役或命名空间目录发布后释放导入索引。已开始的读取保留自己的目录引用直到结束。</summary>
    internal void InvalidateImportedDirectory() => Volatile.Write(ref _imported, null);

    /// <summary>单次授权按索引取得稳定快照。发布导入索引后复核地址空间代次，回收与节点删除交错的旧索引。</summary>
    internal UaNamespaceMetadataSnapshot? Defaults(ushort index)
    {
        var registrations = Volatile.Read(ref _registrations);
        if (registrations.TryGetValue(index, out var registration))
        {
            if (!IsCurrent(registration)) return null;
            RequireDefaultField(registration, "DefaultRolePermissions");
            RequireDefaultField(registration, "DefaultUserRolePermissions");
            RequireDefaultField(registration, "DefaultAccessRestrictions");
            return registration.Snapshot;
        }
        for (var attempt = 0; attempt < UaImportedNamespaceMetadataDirectory.MaximumReadAttempts; attempt++)
        {
            var directory = Volatile.Read(ref _imported);
            if (directory == null || !directory.IsCurrent(_server.AddressSpace))
            {
                directory = UaImportedNamespaceMetadataDirectory.Create(_server, registrations);
                Volatile.Write(ref _imported, directory);
                if (!directory.IsCurrent(_server.AddressSpace))
                {
                    Interlocked.CompareExchange(ref _imported, null, directory);
                    continue;
                }
            }
            var result = directory.Read(_server.AddressSpace, index);
            if (directory.IsCurrent(_server.AddressSpace)) return result;
        }
        throw new UaException(UaStatusCodes.BadUserAccessDenied, "The imported namespace metadata changed during authorization.");
    }

    /// <summary>原根仍存在时默认属性被外部替代不能继续沿用旧许可；普通必选元数据字段不增加授权扫描成本。</summary>
    private void RequireDefaultField(UaNamespaceMetadataRegistration registration, string name)
    {
        if (registration.Nodes.TryGetValue(name, out var expected)
            && (!_server.AddressSpace.TryGetNode(expected.NodeId, out var current) || !ReferenceEquals(expected, current)))
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "An owned namespace authorization field was removed or replaced.");
    }

    /// <summary>
    /// 为应用命名空间安装标准NamespaceFile，借用只读内容provider；导出回调产生实际正文，原读者继续持有旧快照。
    /// </summary>
    public async ValueTask<UaFileSystem> MountNamespaceFileAsync(string namespaceUri, UaContentFileProvider content,
        Func<string, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>? export = null, UaFileSystemOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Writable) throw new ArgumentException("A namespace export content provider must be read-only.", nameof(content));
        UaNamespaceMetadataRegistration registration;
        lock (_gate)
        {
            if (_stopped) throw new ObjectDisposedException(nameof(UaNamespaceMetadataManager));
            if (!TryGet(namespaceUri, out var found)) throw new UaException(UaStatusCodes.BadNotFound, "The namespace metadata is not published.");
            registration = found!;
            if (registration.NamespaceIndex == 0)
                throw new UaException(UaStatusCodes.BadNotSupported, "The standard namespace file is not provided by this server.");
            if (_files.ContainsKey(registration.NamespaceIndex) || !_mountingFiles.Add(registration.NamespaceIndex))
                throw new UaException(UaStatusCodes.BadNodeIdExists, "The namespace already owns a file mount.");
        }
        UaFileSystem? mount = null;
        try
        {
            var settings = (options ?? new UaFileSystemOptions()) with
            {
                NamespaceUri = namespaceUri,
                Name = "NamespaceFile",
                ParentNodeId = registration.NodeId,
                RootTypeDefinition = UaNodeIds.AddressSpaceFileType,
                RootBrowseName = new(0, "NamespaceFile"),
                RootReferenceType = UaNodeIds.HasComponent,
                MaximumEntries = 1,
                MaximumFileSize = content.MaximumBytes,
                ExportNamespace = export == null ? null : token => export(namespaceUri, token),
                CommitNamespace = export == null ? null : (bytes, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    lock (_gate)
                    {
                        if (_stopped || !IsCurrent(registration))
                            throw new UaException(UaStatusCodes.BadInvalidState, "The namespace metadata is no longer current.");
                        content.UpdateContentAsync(bytes, token).GetAwaiter().GetResult();
                    }
                }
            };
            mount = await _server.MountFileSystemAsync(content, settings, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_stopped || !IsCurrent(registration)) throw new UaException(UaStatusCodes.BadInvalidState, "The namespace metadata was removed during the file mount.");
                _files.Add(registration.NamespaceIndex, mount);
            }
            return mount;
        }
        catch
        {
            if (mount != null) await mount.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally { lock (_gate) _mountingFiles.Remove(registration.NamespaceIndex); }
    }

    /// <summary>取消并排空导出和真实文件句柄后释放目录关联，失败保留原关联以便后继清理重试。</summary>
    public async ValueTask<bool> UnmountNamespaceFileAsync(string namespaceUri)
    {
        UaFileSystem? mount; ushort index;
        lock (_gate)
        {
            UaNamespaceMetadataRegistration? registration = null;
            foreach (var candidate in Volatile.Read(ref _registrations).Values)
                if (string.Equals(candidate.Snapshot.Metadata.NamespaceUri, namespaceUri, StringComparison.Ordinal)) { registration = candidate; break; }
            if (registration == null) return false;
            index = registration.NamespaceIndex;
            if (_mountingFiles.Contains(index)) throw new UaException(UaStatusCodes.BadInvalidState, "The namespace file mount is still being initialized.");
            if (!_files.TryGetValue(index, out mount)) return false;
        }
        await mount.DisposeAsync().ConfigureAwait(false);
        lock (_gate)
            if (_files.TryGetValue(index, out var current) && ReferenceEquals(mount, current)) _files.Remove(index);
        return true;
    }

    /// <summary>当前原根必须仍在地址图中，目录中遗留句柄不意味着该命名空间默认值仍有效。</summary>
    private bool IsCurrent(UaNamespaceMetadataRegistration registration)
        => _server.AddressSpace.TryGetNode(registration.NodeId, out var current) && ReferenceEquals(current, registration.Root);

    /// <summary>停机只关闭可信宿主变更入口，已有响应和诊断读取仍保持独立快照。</summary>
    internal void Stop() { lock (_gate) _stopped = true; }

    /// <summary>原根及全部字段在模型锁内重新核对，任何外部同编号替代都必须显式先移除旧注册。</summary>
    private static void RequireOwned(UaAddressSpace space, UaNamespaceMetadataRegistration registration)
    {
        if (!space.TryGetNode(registration.NodeId, out var root) || !ReferenceEquals(root, registration.Root))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The namespace metadata root was removed or replaced.");
        foreach (var node in registration.Nodes.Values)
            if (!space.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(node, current))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "A namespace metadata field was removed or replaced.");
    }

    /// <summary>实例名称位于标准命名空间，URI属性是权威身份，客户端不依赖名称猜测目标命名空间。</summary>
    private static UaNode Root(UaNodeId id, string name) => new(id, NodeClass.Object, new(0, name), new(name), typeDefinition: UaNodeIds.NamespaceMetadataType);

    /// <summary>字段闭包只保留注册和静态字段名，实际值在通过当前授权后读取本次不可变快照。</summary>
    private static UaNode Field(UaNamespaceMetadataRegistration registration, UaNamespaceMetadataField field, UaNodeId id)
        => new(id, NodeClass.Variable, new(0, field.Name), new(field.Name), field.DataType, valueRank: field.Rank,
            typeDefinition: UaNodeIds.PropertyType, options: new UaNodeOptions { ValueReader = () => new(UaNamespaceMetadataLayout.Read(registration.Snapshot, field.Name)) });

    /// <summary>标准类型、可选占位和Server实例各自使用准确身份，必选与可选属性保留规范建模规则。</summary>
    private void InstallDeclarations()
    {
        var space = _server.AddressSpace;
        space.AddNode(new(UaNodeIds.NamespaceMetadataType, NodeClass.ObjectType, new(0, "NamespaceMetadataType"), new("NamespaceMetadataType")));
        space.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.NamespaceMetadataType);
        space.AddNode(new(UaNodeIds.NamespacesType, NodeClass.ObjectType, new(0, "NamespacesType"), new("NamespacesType")));
        space.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.NamespacesType);
        space.AddNode(new(UaNodeIds.ServerNamespaces, NodeClass.Object, new(0, "Namespaces"), new("Namespaces"), typeDefinition: UaNodeIds.NamespacesType));
        space.AddReference(UaNodeIds.Server, UaNodeIds.HasComponent, UaNodeIds.ServerNamespaces);
        space.AddNode(Root(UaNodeIds.NamespacesTypeNamespaceIdentifierPlaceholder, "<NamespaceIdentifier>"));
        space.AddReference(UaNodeIds.NamespacesType, UaNodeIds.HasComponent, UaNodeIds.NamespacesTypeNamespaceIdentifierPlaceholder);
        space.AddReference(UaNodeIds.NamespacesTypeNamespaceIdentifierPlaceholder, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptionalPlaceholder);
        foreach (var field in UaNamespaceMetadataLayout.Fields)
        {
            foreach (var owner in new[] { (UaNodeIds.NamespaceMetadataType, field.TypeId), (UaNodeIds.NamespacesTypeNamespaceIdentifierPlaceholder, field.PlaceholderId) })
            {
                space.AddNode(new(owner.Item2, NodeClass.Variable, new(0, field.Name), new(field.Name), field.DataType,
                    valueRank: field.Rank, typeDefinition: UaNodeIds.PropertyType));
                space.AddReference(owner.Item1, UaNodeIds.HasProperty, owner.Item2);
                space.AddReference(owner.Item2, UaNodeIds.HasModellingRule, field.Optional ? UaNodeIds.ModellingRuleOptional : UaNodeIds.ModellingRuleMandatory);
            }
        }
    }
}
