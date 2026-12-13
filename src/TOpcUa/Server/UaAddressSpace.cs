using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 管理服务器的节点、引用和类型索引，并在模型事务提交后发布变更。
/// </summary>
public sealed class UaAddressSpace
{
    /// <summary>服务器安装的实时命名空间默认值，独立地址空间可不提供；暂存模型不拥有该目录。</summary>
    internal UaNamespaceMetadataManager? NamespaceMetadata { get; set; }

    /// <summary>所属服务器的当前角色目录，独立模型暂存空间不拥有认证状态。</summary>
    internal UaRoleManager? RoleManager { get; set; }

    /// <summary>
    /// 标准可选结构使用单个UInt32存在掩码，不允许字段数溢出该协议宽度。
    /// </summary>
    private const int MaximumOptionalFields = sizeof(uint) * 8;
    /// <summary>
    /// 结构字段必须有确定的Binary线形状，多维字段与运行时复杂类型计划共同限制为32维。
    /// </summary>
    private const int MaximumStructureFieldRank = 32;

    /// <summary>
    /// 版本属性用标准限定浏览名识别，应用命名空间中的同名业务字段不能参与模型计数。
    /// </summary>
    private static readonly UaQualifiedName NodeVersionName = new(0, "NodeVersion");

    /// <summary>
    /// 单项管理只保留可发送的有界明细，超额改发基础事件，避免删除高扇出节点建立无界通知副本。
    /// </summary>
    private const int MaximumSingleChangeDetails = 4096;

    /// <summary>单项操作结束后仅保留常见规模的空通知容器，高扇出变更的峰值容量随批次释放。</summary>
    private const int MaximumRetainedSingleChangeCapacity = 256;

    /// <summary>事件路由缓存限制来源数和全部目标数，避免稀疏的大模型长期保留所有可达关系。</summary>
    private const int MaximumCachedEventSources = 128, MaximumCachedEventNotifiers = 4096;

    /// <summary>少量方法元数据直接比较身份，较大可选参数表使用哈希去重以保持线性规模。</summary>
    private const int LinearMethodIdentityLimit = 8;

    /// <summary>同一模型内复用只读传播集合；结构变更清空目录，已交付集合继续保持原快照。</summary>
    private Dictionary<UaNodeId, FrozenSet<UaNodeId>>? _eventNotifiers;

    /// <summary>缓存集合的目标总数与目录一起失效，限制保留的集合元素数量。</summary>
    private int _cachedEventNotifierCount;

    /// <summary>
    /// 只有标准单项管理入口开启，低层初始化和暂存图不会产生中间通知。
    /// </summary>
    private bool _singleChangeActive, _singleChangeCompleted, _singleChangeOverflow;

    /// <summary>
    /// 在任何图操作前保留下一代，溢出不能发生在节点已提交之后。
    /// </summary>
    private long _singleChangeVersion;

    /// <summary>
    /// 按实际受影响身份合并动词，成功但没有图变化时不创建容器。
    /// </summary>
    private Dictionary<UaNodeId, UaModelChange>? _singleChanges;

    /// <summary>
    /// 可选版本所有者独立去重，事件明细降级后仍必须推进全部现有版本属性。
    /// </summary>
    private HashSet<UaNodeId>? _singleVersionOwners;
    /// <summary>
    /// 按协议节点身份索引当前节点，事务共享未变化的哈希分区，点查只与单节点目录写入同步。
    /// </summary>
    private UaCompactDictionary<UaNodeId, UaNode> _nodes;

    /// <summary>只保护节点目录的原地增删与点查，持锁期间不进入节点状态锁，避免等待整个模型事务。</summary>
    private readonly object _nodeLookupGate = new();

    /// <summary>
    /// 当前索引中的 View 数量；单节点变更在模型锁内维护，暂存图仅在成功提交后发布自己的数量。
    /// </summary>
    private uint _viewCount;

    /// <summary>
    /// 保护双向引用及命名空间表的原子更新。
    /// </summary>
    private readonly object _modelGate = new();

    /// <summary>宽节点分页共享不可变字段；只在首次出现可缓存结果时分配目录。</summary>
    private UaBrowseSnapshotCache? _browseSnapshots;

    /// <summary>
    /// 每个节点的正向与反向引用，模型锁内按需复制事务实际修改的分区。
    /// </summary>
    private UaCompactDictionary<UaNodeId, UaReferenceCollection> _references;

    /// <summary>仅登记单向删除后仍存活的入边，普通双向关系直接用对边定位；修复或删除关系时同步退场。</summary>
    private ImmutableDictionary<UaNodeId, ImmutableHashSet<UaReference>> _unpairedReferences
        = ImmutableDictionary<UaNodeId, ImmutableHashSet<UaReference>>.Empty;

    /// <summary>事务借用原引用目录，首次写入分离对应邻接表；模型锁保护原图直到提交或回滚结束。</summary>
    private readonly UaCompactDictionary<UaNodeId, UaReferenceCollection>? _sharedReferences;

    /// <summary>
    /// 数据类型和对象类型的直接父类，安装引用时检查同类、单亲及无环约束。
    /// </summary>
    private Dictionary<UaNodeId, UaNodeId> _typeParents;

    /// <summary>事务借用原类型父链，只有实际改变继承关系时才取得独占索引。</summary>
    private readonly Dictionary<UaNodeId, UaNodeId>? _sharedTypeParents;

    /// <summary>
    /// 自定义 HasEncoding 反向索引，扩展对象的编码节点不能充当数据类型身份。
    /// </summary>
    private Dictionary<UaNodeId, UaNodeId> _encodingTypes;

    /// <summary>事务借用原编码映射，普通对象和诊断节点的变更不复制整张类型表。</summary>
    private readonly Dictionary<UaNodeId, UaNodeId>? _sharedEncodingTypes;

    /// <summary>
    /// 标准引用的直接父类与自定义 HasSubtype 关系，沿单一父链查询时不分配临时集合。
    /// </summary>
    private Dictionary<UaNodeId, UaNodeId> _referenceParents;

    /// <summary>事务借用标准与自定义引用父链，发生引用类型增删时再分离。</summary>
    private readonly Dictionary<UaNodeId, UaNodeId>? _sharedReferenceParents;

    /// <summary>
    /// URI 稳定身份表，索引零固定为标准命名空间。
    /// </summary>
    private List<string> _namespaces;

    /// <summary>
    /// 服务器 URI 数组中零索引固定为自身，远程引用通过稳定索引公布所属服务器。
    /// </summary>
    private List<string> _serverUris;

    /// <summary>
    /// 文本编码借用不可变 URI 快照，命名空间或远程服务器目录变化时才重新建立索引。
    /// </summary>
    private UaTextEncodingContext? _textEncodingContext;

    /// <summary>
    /// 显式安装的 XML 模型由地址空间持有独占列表，替换后统一失效 URI 与字段分派快照。
    /// </summary>
    private IUaXmlModelCodec[]? _xmlModelCodecs;

    /// <summary>
    /// 只有首次添加外部引用才分配额外目录，普通本地图不增加每条引用的存储宽度。
    /// </summary>
    private Dictionary<UaNodeId, List<UaRemoteReference>>? _remoteReferences;

    /// <summary>事务借用的远程引用列表与本地引用采用相同的首次写入复制规则。</summary>
    private readonly Dictionary<UaNodeId, List<UaRemoteReference>>? _sharedRemoteReferences;

    /// <summary>
    /// 事务在模型锁外按提交顺序发送通知，不让事件订阅锁与地址空间锁形成反向等待。
    /// </summary>
    private readonly object _updateGate = new();

    /// <summary>
    /// 只在暂存图中记录类型定义变化，校验失败时不能更改共享节点实例。
    /// </summary>
    private readonly Dictionary<UaNode, UaNodeId>? _stagedTypeDefinitions;

    /// <summary>
    /// 暂存图借用原节点快照核对实例身份，退役列表由最终变更集决定，失败事务不修改原节点。
    /// </summary>
    private readonly UaCompactDictionary<UaNodeId, UaNode>? _originalNodes;

    /// <summary>事务记录发生过的结构动词；单向追加或删除无需重扫稳定引用，混合编辑仍比较最终图以抵消增删。</summary>
    private readonly Dictionary<UaNodeId, ModelChangeStructureVerbMask>? _stagedAffected;

    /// <summary>
    /// 成功的非空模型事务、单项节点管理和声明更新的版本，普通值写入不推进模型代次。
    /// </summary>
    private long _modelVersion;

    /// <summary>低层节点、引用和URI目录的实际写入戳，准备器不能利用未发布批次版本绕过模型变更检查。</summary>
    private long _modelMutationStamp;

    /// <summary>最近一次成功计算的独占模型摘要，读取时复制，最多保留一个摘要。</summary>
    private byte[]? _durableSignature;

    /// <summary>摘要对应的已提交模型代次，声明写入后旧摘要不再命中。</summary>
    private long _durableSignatureVersion;

    /// <summary>摘要对应的底层结构写入戳，覆盖未推进批次代次的单节点和引用变更。</summary>
    private long _durableSignatureMutationStamp;

    /// <summary>摘要编码时使用的不可变限额，按四项实际值区分缓存，避免绕过更严格的编码校验。</summary>
    private UaEncodingLimits? _durableSignatureLimits;

    /// <summary>
    /// 只有运行时装载命名模型后才分配所有权目录，普通手工节点不承担模型清单成本。
    /// </summary>
    private UaNodeSetCatalog? _nodeSetCatalog;

    /// <summary>
    /// 暂存目录变化参与事务版本和 URI 快照提交，失败不会更新原 NamespaceArray。
    /// </summary>
    private bool _directoryChanged;

    /// <summary>
    /// 仅服务端内部消费提交后的完整变更，不在模型锁内调用事件报告器。
    /// </summary>
    internal event Action<UaModelChangeSet>? ModelChanged;

    /// <summary>
    /// 当前已提交的批次版本，可用于检测模型安装后的并发更新。
    /// </summary>
    public long ModelVersion => Volatile.Read(ref _modelVersion);

    /// <summary>内部事务核对实际结构写入，普通值更新不推进此戳，也不改变公开批次版本语义。</summary>
    internal long ModelMutationStamp => Volatile.Read(ref _modelMutationStamp);

    /// <summary>条件目录与模型提交共用写入协调锁，提交回调不能形成模型事务与条件状态的反向锁序；普通节点读取不进入此锁。</summary>
    internal object ModelUpdateGate => _updateGate;

    /// <summary>
    /// 暂存图共享节点和引用的数据块，更新只复制修改的分区与块，节点值和监控项继续使用原实例。
    /// </summary>
    private UaAddressSpace(UaAddressSpace source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _nodes = source._nodes.Clone();
        _viewCount = source._viewCount;
        _typeParents = _sharedTypeParents = source._typeParents;
        _encodingTypes = _sharedEncodingTypes = source._encodingTypes;
        _referenceParents = _sharedReferenceParents = source._referenceParents;
        _namespaces = new(source._namespaces);
        _serverUris = new(source._serverUris);
        _textEncodingContext = source._textEncodingContext;
        _xmlModelCodecs = source._xmlModelCodecs;
        _modelVersion = source._modelVersion;
        _nodeSetCatalog = source._nodeSetCatalog == null ? null : new(source._nodeSetCatalog);
        _stagedTypeDefinitions = new();
        _originalNodes = source._nodes;
        _stagedAffected = new();
        cancellationToken.ThrowIfCancellationRequested();
        _references = source._references.Clone();
        _unpairedReferences = source._unpairedReferences;
        _sharedReferences = source._references;
        if (source._remoteReferences != null)
        {
            _remoteReferences = new(source._remoteReferences);
            _sharedRemoteReferences = source._remoteReferences;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>首次修改分离引用集合，暂存图独立维护有序关系及其身份索引。</summary>
    private UaReferenceCollection WritableReferences(UaNodeId id)
    {
        var references = _references[id];
        if (_sharedReferences != null && _sharedReferences.TryGetValue(id, out var shared) && ReferenceEquals(references, shared))
        {
            references = references.Clone();
            _references[id] = references;
        }
        return references;
    }

    /// <summary>以目标为键保存遗留边的源身份和原方向，失去对边的节点删除仍能找到实际入边。</summary>
    private void AddUnpairedReference(UaNodeId target, UaReference incoming)
    {
        _unpairedReferences.TryGetValue(target, out var references);
        _unpairedReferences = _unpairedReferences.SetItem(target, (references ?? ImmutableHashSet<UaReference>.Empty).Add(incoming));
    }

    /// <summary>移除失效的单向关系定位，空目标立即退场，事务只改变自己的不可变根。</summary>
    private void RemoveUnpairedReference(UaNodeId target, UaReference incoming)
    {
        if (!_unpairedReferences.TryGetValue(target, out var references)) return;
        references = references.Remove(incoming);
        _unpairedReferences = references.IsEmpty ? _unpairedReferences.Remove(target) : _unpairedReferences.SetItem(target, references);
    }

    /// <summary>远程列表在已完成引用合法性检查后取得独占副本，失败事务不能修改原图。</summary>
    private List<UaRemoteReference> WritableRemoteReferences(UaNodeId id)
    {
        var references = _remoteReferences![id];
        if (_sharedRemoteReferences != null && _sharedRemoteReferences.TryGetValue(id, out var shared) && ReferenceEquals(references, shared))
            _remoteReferences[id] = references = new(references);
        return references;
    }

    /// <summary>按远程边的真实身份查找，节点类别不参与查重；在模型锁内借用列表，避免逐项操作创建捕获委托。</summary>
    private static int IndexOfRemoteReference(List<UaRemoteReference> references, UaNodeId type, bool isForward, UaExpandedNodeId target)
    {
        var items = CollectionsMarshal.AsSpan(references);
        for (var index = 0; index < items.Length; index++)
        {
            ref readonly var item = ref items[index];
            if (item.TargetId == target && item.ReferenceTypeId == type && item.IsForward == isForward)
                return index;
        }
        return -1;
    }

    /// <summary>类型索引首次真实写入前复制；同一事务后续写入继续使用自己的字典。</summary>
    private static Dictionary<UaNodeId, UaNodeId> WritableTypeIndex(ref Dictionary<UaNodeId, UaNodeId> index,
        Dictionary<UaNodeId, UaNodeId>? shared)
    {
        if (ReferenceEquals(index, shared)) index = new(index);
        return index;
    }

    /// <summary>删除不存在的类型身份不构造副本，实际删除保持事务与原图的索引隔离。</summary>
    private static void RemoveTypeIndex(ref Dictionary<UaNodeId, UaNodeId> index,
        Dictionary<UaNodeId, UaNodeId>? shared, UaNodeId id)
    {
        if (!ReferenceEquals(index, shared)) index.Remove(id);
        else if (index.ContainsKey(id)) WritableTypeIndex(ref index, shared).Remove(id);
    }

    /// <summary>
    /// 在独立图上验证完整更新，再一次提交索引、退役实例及模型版本；取消和逐项错误均不发布部分结果。
    /// </summary>
    public UaModelChangeSet ApplyUpdate(UaAddressSpaceUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        return ApplyUpdateCore(update, null, cancellationToken);
    }

    /// <summary>诊断直接读取已提交的 View 数量，不随全部节点规模重复遍历，也不取得模型更新锁。</summary>
    internal uint ViewCount => Volatile.Read(ref _viewCount);

    /// <summary>资源目录退场只移除仍属于它的原节点，外部先删或同编号重建均不能误删替代实例。</summary>
    internal UaModelChangeSet RemoveOwnedNodes(IReadOnlyList<UaNode> nodes)
        => ApplyUpdateCore(null, staged =>
        {
            var ids = new List<UaNodeId>(nodes.Count);
            foreach (var node in nodes)
                if (staged.TryGetNode(node.NodeId, out var current) && ReferenceEquals(current, node)) ids.Add(node.NodeId);
            return new UaAddressSpaceUpdate(removedNodes: ids);
        }, default, prepareReadOnly: true);

    /// <summary>类型化目录的引用更新在模型事务锁内再次核对原节点所有权，不能把旧句柄的关系加到同编号替代实例。</summary>
    internal UaModelChangeSet ApplyOwnedReferences(UaNode source, UaNode target, UaAddressSpaceUpdate update)
        => ApplyUpdateCore(null, staged =>
        {
            if (!staged.TryGetNode(source.NodeId, out var currentSource) || !ReferenceEquals(source, currentSource)
                || !staged.TryGetNode(target.NodeId, out var currentTarget) || !ReferenceEquals(target, currentTarget))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "A reference endpoint has been removed or replaced.");
            return update;
        }, default, prepareReadOnly: true);

    /// <summary>
    /// 资源目录的增量事务在模型锁内复查全部原实例，检查后到提交之间宿主不能替换同编号节点。
    /// </summary>
    internal UaModelChangeSet ApplyOwnedUpdate(UaAddressSpaceUpdate update, IReadOnlyList<UaNode> expected)
        => ApplyUpdateCore(null, staged =>
        {
            foreach (var node in expected)
                if (!staged.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(node, current))
                    throw new UaException(UaStatusCodes.BadNodeIdUnknown, "An owned model node has been removed or replaced.");
            return update;
        }, default, validateImportedNodes: false, prepareReadOnly: true);

    /// <summary>
    /// 内部目录在模型事务内准备更新，并在图发布后、任何外部通知之前提交自己的不可变快照。
    /// 提交动作只能发布已经准备好的内部状态，不执行宿主回调、I/O或可失败的验证。
    /// </summary>
    internal UaModelChangeSet ApplyManagedUpdate(Func<UaAddressSpace, UaAddressSpaceUpdate> prepare, Action committed,
        CancellationToken cancellationToken = default)
        => ApplyUpdateCore(null, prepare, cancellationToken, validateImportedNodes: false, committed, prepareReadOnly: true);

    /// <summary>
    /// 在同一模型锁内准备绑定目录并执行批次，提交后的通知始终在模型锁外发送。
    /// </summary>
    private UaModelChangeSet ApplyUpdateCore(UaAddressSpaceUpdate? update, Func<UaAddressSpace, UaAddressSpaceUpdate>? prepare,
        CancellationToken cancellationToken, bool validateImportedNodes = true, Action? committed = null, bool prepareReadOnly = false)
    {
        lock (_updateGate)
        {
            UaModelChangeSet result;
            lock (_modelGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (prepareReadOnly)
                {
                    update = prepare!(this);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (update.AddedNodes.Count + update.RemovedNodes.Count + update.AddedReferences.Count + update.RemovedReferences.Count == 0)
                    {
                        committed?.Invoke();
                        return new(_modelVersion, Array.Empty<UaModelChange>());
                    }
                }
                if (prepare == null && update!.AddedNodes.Count + update.RemovedNodes.Count + update.AddedReferences.Count + update.RemovedReferences.Count == 0)
                {
                    return new(_modelVersion, Array.Empty<UaModelChange>());
                }
                var staged = new UaAddressSpace(this, cancellationToken);
                if (prepare != null && !prepareReadOnly) update = prepare(staged);
                DeleteReferencesItem? removal = null;
                foreach (var reference in update!.RemovedReferences)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    removal ??= new DeleteReferencesItem();
                    removal.SourceNodeId = reference.Source;
                    removal.ReferenceTypeId = reference.ReferenceType;
                    removal.IsForward = !reference.IsInverse;
                    removal.TargetNodeId = reference.ExpandedTarget;
                    removal.DeleteBidirectional = reference.TargetServerIndex == 0 && reference.TargetNamespaceUri == null;
                    var status = staged.DeleteReference(removal);
                    if (status != UaStatusCodes.Good)
                    {
                        throw new UaException(status, "An address space reference removal failed.");
                    }
                }
                staged.RemoveNodes(update.RemovedNodes, cancellationToken);
                staged.AddNodes(update.AddedNodes, cancellationToken);
                AddReferencesItem? addition = null;
                foreach (var reference in update.AddedReferences)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    addition ??= new AddReferencesItem();
                    addition.SourceNodeId = reference.Source;
                    addition.ReferenceTypeId = reference.ReferenceType;
                    addition.IsForward = !reference.IsInverse;
                    addition.TargetNodeId = reference.ExpandedTarget;
                    addition.TargetServerUri = reference.TargetServerUri;
                    addition.TargetNodeClass = reference.TargetNodeClass;
                    var status = reference.AllowUnresolvedAliasTarget ? staged.AddAliasReference(addition) : staged.AddReference(addition);
                    if (status != UaStatusCodes.Good)
                    {
                        throw new UaException(status, $"An address space reference addition failed: {reference.Source}, {reference.ReferenceType}, {reference.ExpandedTarget}.");
                    }
                }
                staged.ValidateBoundMethods(update.AddedNodes);
                var changes = ChangesBetween(staged, cancellationToken);
                if (prepare != null && validateImportedNodes) staged.ValidateImportedNodes(update.AddedNodes);
                result = new(changes.Count == 0 && !staged._directoryChanged ? _modelVersion : checked(_modelVersion + 1), changes.AsReadOnly());
                var namespaceValue = staged._directoryChanged
                    ? new UaDataValue(new UaVariant(UaBuiltInType.String, staged._namespaces.ToArray(), true)) : default;
                var serverValue = staged._directoryChanged
                    ? new UaDataValue(new UaVariant(UaBuiltInType.String, staged._serverUris.ToArray(), true)) : default;
                cancellationToken.ThrowIfCancellationRequested();
                if (changes.Count == 0 && !staged._directoryChanged)
                {
                    committed?.Invoke();
                    return result;
                }
                foreach (var definition in staged._stagedTypeDefinitions!)
                {
                    definition.Key.SetTypeDefinition(definition.Value);
                }
                var retiredNodes = false;
                foreach (var change in changes)
                {
                    if (_browseSnapshots != null)
                    {
                        var referenceType = staged._nodes.TryGetValue(change.Affected, out var next) && next.NodeClass == NodeClass.ReferenceType
                            || _nodes.TryGetValue(change.Affected, out var previous) && previous.NodeClass == NodeClass.ReferenceType;
                        _browseSnapshots.Invalidate(change.Affected, referenceType);
                    }
                    if ((change.Verb & ModelChangeStructureVerbMask.NodeDeleted) == 0) continue;
                    _nodes[change.Affected].MarkDeleted();
                    retiredNodes = true;
                }
                _references = staged._references;
                _unpairedReferences = staged._unpairedReferences;
                _eventNotifiers?.Clear();
                _cachedEventNotifierCount = 0;
                _typeParents = staged._typeParents;
                _encodingTypes = staged._encodingTypes;
                _referenceParents = staged._referenceParents;
                _remoteReferences = staged._remoteReferences;
                _nodeSetCatalog = staged._nodeSetCatalog;
                _namespaces = staged._namespaces;
                _serverUris = staged._serverUris;
                _textEncodingContext = staged._textEncodingContext;
                if (staged._directoryChanged && staged._nodes.TryGetValue(UaNodeIds.NamespaceArray, out var namespaceArray))
                    namespaceArray.UpdateValue(namespaceValue);
                if (staged._directoryChanged && staged._nodes.TryGetValue(UaNodeIds.ServerArray, out var serverArray))
                    serverArray.UpdateValue(serverValue);
                Volatile.Write(ref _nodes, staged._nodes);
                Volatile.Write(ref _viewCount, staged._viewCount);
                Volatile.Write(ref _modelVersion, result.Version);
                if (retiredNodes) NamespaceMetadata?.InvalidateImportedDirectory();
                var timestamp = DateTime.UtcNow;
                foreach (var change in changes)
                    if ((change.Verb & ModelChangeStructureVerbMask.NodeDeleted) == 0)
                        AdvanceNodeVersion(change.Affected, timestamp);
                committed?.Invoke();
            }
            ModelChanged?.Invoke(result);
            return result;
        }
    }

    /// <summary>
    /// 全部文档的 URI、版本目录、节点和关系作为一个事务安装或替换，调用方集合在进入事务前取得独占快照。
    /// </summary>
    public UaModelChangeSet InstallNodeSets(IEnumerable<UaNodeSet> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var inputs = new List<UaNodeSet>();
        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(document);
            if (inputs.Count >= UaNodeSetCatalog.MaximumModels)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The NodeSet document count limit was exceeded.");
            inputs.Add(document);
        }
        if (inputs.Count == 0) return ApplyUpdate(new UaAddressSpaceUpdate(), cancellationToken);
        return ApplyUpdateCore(null, staged =>
        {
            staged._nodeSetCatalog ??= new();
            var update = staged._nodeSetCatalog.PrepareInstall(inputs, staged, staged._namespaces, cancellationToken);
            staged._directoryChanged = true;
            return update;
        }, cancellationToken);
    }

    /// <summary>
    /// 按稳定模型 URI 原子卸载所有权节点，仍被其它已安装模型依赖时拒绝，命名空间索引保持稳定且不回收。
    /// </summary>
    public UaModelChangeSet RemoveNodeSets(IEnumerable<string> modelUris, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelUris);
        var inputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uri in modelUris)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(uri);
            if (inputs.Count >= UaNodeSetCatalog.MaximumModels || !inputs.Add(uri))
                throw new ArgumentException("The model removal list is duplicated or exceeds its limit.", nameof(modelUris));
        }
        if (inputs.Count == 0) return ApplyUpdate(new UaAddressSpaceUpdate(), cancellationToken);
        return ApplyUpdateCore(null, staged =>
        {
            if (staged._nodeSetCatalog == null) throw new ArgumentException("The address space has no installed NodeSet model.", nameof(modelUris));
            var update = staged._nodeSetCatalog.PrepareRemoval(inputs, staged);
            staged._directoryChanged = true;
            return update;
        }, cancellationToken);
    }

    /// <summary>
    /// 返回当前已安装模型的独占清单，旧清单的元数据和所有权不随未来装卸改变。
    /// </summary>
    public IReadOnlyList<UaAddressSpaceModel> GetNodeSetModels()
    {
        lock (_modelGate) return _nodeSetCatalog?.GetModels() ?? Array.Empty<UaAddressSpaceModel>();
    }

    /// <summary>
    /// 持久订阅绑定完整节点声明和本地图，排除实时值与角色配置；相同NodeId的不同布局不得接管旧正文。
    /// </summary>
    /// <remarks>只复用同一模型代次、结构写入戳和编码限额的摘要；返回值始终由调用方独占。</remarks>
    internal byte[] DurableModelSignature(UaEncodingLimits limits)
    {
        lock (_modelGate)
        {
            if (_durableSignature is { } cached && _durableSignatureVersion == _modelVersion
                && _durableSignatureMutationStamp == _modelMutationStamp && _durableSignatureLimits is { } previousLimits
                && (ReferenceEquals(previousLimits, limits) || previousLimits.MaxMessageLength == limits.MaxMessageLength
                    && previousLimits.MaxByteStringLength == limits.MaxByteStringLength
                    && previousLimits.MaxArrayLength == limits.MaxArrayLength && previousLimits.MaxDepth == limits.MaxDepth))
                return cached.AsSpan().ToArray();
            var nodes = new List<(string Key, UaNode Node)>(_nodes.Count);
            foreach (var node in _nodes.Values)
                if (!node.VolatileDiagnostics) nodes.Add((node.NodeId.ToString(), node));
            nodes.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new ArrayBufferWriter<byte>();
            foreach (var entry in nodes)
            {
                buffer.Clear();
                var writer = new UaBinaryWriter(buffer, limits);
                var node = entry.Node;
                writer.WriteNodeId(node.NodeId);
                writer.WriteUInt32((uint)node.NodeClass);
                writer.WriteQualifiedName(node.BrowseName);
                writer.WriteNodeId(node.DataType);
                writer.WriteInt32(node.ValueRank);
                writer.WriteNodeId(TypeDefinitionOf(node));
                writer.WriteBoolean(node.IsAbstract);
                writer.WriteByte((byte)node.EventNotifier);
                writer.WriteDataValue(node.Read(UaAttributeIds.ArrayDimensions));
                writer.WriteDataValue(node.Read(UaAttributeIds.DataTypeDefinition));
                var references = new List<(string Key, UaReference Reference)>();
                if (_references.TryGetValue(node.NodeId, out var links))
                    foreach (var link in links)
                        if (!_nodes.TryGetValue(link.TargetId, out var target) || !target.VolatileDiagnostics)
                            references.Add((link.ReferenceTypeId + "/" + link.IsForward + "/" + link.TargetId, link));
                references.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
                writer.WriteInt32(references.Count);
                foreach (var reference in references)
                {
                    writer.WriteNodeId(reference.Reference.ReferenceTypeId);
                    writer.WriteBoolean(reference.Reference.IsForward);
                    writer.WriteNodeId(reference.Reference.TargetId);
                }
                hash.AppendData(buffer.WrittenSpan);
            }
            var signature = hash.GetHashAndReset();
            _durableSignature = signature;
            _durableSignatureVersion = _modelVersion;
            _durableSignatureMutationStamp = _modelMutationStamp;
            _durableSignatureLimits = limits;
            return signature.AsSpan().ToArray();
        }
    }

    /// <summary>
    /// 启动配置只收集实际声明历史访问或归档状态的变量，普通属性和事件源不被误绑定为数据历史。
    /// </summary>
    internal UaNode[] GetHistoryVariables()
    {
        lock (_modelGate)
        {
            var result = new List<UaNode>();
            foreach (var node in _nodes.Values)
                if (node.NodeClass == NodeClass.Variable
                    && node.BrowseName != new UaQualifiedName(0, "Annotations")
                    && ((node.Read(UaAttributeIds.AccessLevel).Value!.Value.GetByte() & (byte)(AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite)) != 0
                        || node.Read(UaAttributeIds.Historizing).Value!.Value.GetBoolean())) result.Add(node);
            return result.ToArray();
        }
    }

    /// <summary>
    /// NodeSet 的源服务器表不包含本地零项，绑定时从实际宿主取得本地 URI。
    /// </summary>
    internal string LocalServerUri => _serverUris[0];

    /// <summary>
    /// 按稳定 URI 登记远程服务器；暂存事务只更新目录副本，提交时统一发布 ServerArray。
    /// </summary>
    internal uint RegisterServerUri(string uri)
    {
        var index = _serverUris.IndexOf(uri);
        if (index >= 0) return checked((uint)index);
        if (_serverUris.Count >= UaEncodingLimits.Default.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadOutOfMemory, "The server URI table limit was exceeded.");
        index = _serverUris.Count;
        _serverUris.Add(uri);
        Interlocked.Increment(ref _modelMutationStamp);
        _textEncodingContext = null;
        if (_stagedTypeDefinitions != null) _directoryChanged = true;
        else _nodes[UaNodeIds.ServerArray].UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.String, _serverUris.ToArray(), true)));
        return checked((uint)index);
    }

    /// <summary>
    /// 导入完成全部类型和关系后再验证变量值与字段依赖，避免源文件顺序影响声明校验。
    /// </summary>
    private void ValidateImportedNodes(IReadOnlyList<UaNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.NodeClass == NodeClass.DataType && node.Read(UaAttributeIds.DataTypeDefinition).Value is { } definitionValue
                && definitionValue.Value is UaExtensionObject definitionBody
                && UaMessageEncoding.DecodeExtension(definitionBody) is StructureDefinition definition)
            {
                if (!node.IsAbstract && definition.DefaultEncodingId.IsNull)
                    throw new UaException(UaStatusCodes.BadDataTypeIdUnknown, "A concrete NodeSet structure requires a default Binary encoding.");
                foreach (var field in definition.Fields ?? Array.Empty<StructureField>())
                    if (!_nodes.TryGetValue(field.DataType, out var fieldType) || fieldType.NodeClass != NodeClass.DataType
                        || field.ValueRank != UaValueRanks.Scalar && (field.ValueRank < UaValueRanks.OneDimension || field.ValueRank > MaximumStructureFieldRank))
                        throw new UaException(UaStatusCodes.BadDataTypeIdUnknown, "A NodeSet structure field data type or rank is invalid.");
            }
            if (node.NodeClass is NodeClass.Variable or NodeClass.VariableType)
            {
                if (!_nodes.TryGetValue(node.DataType, out var type) || type.NodeClass != NodeClass.DataType)
                    throw new UaException(UaStatusCodes.BadDataTypeIdUnknown, "A NodeSet variable data type is missing.");
                var value = node.Read(UaAttributeIds.Value).Value;
                if (value != null && value.Value.Type != UaBuiltInType.Null
                    && !MatchesValue(value.Value, node.DataType, node.ValueRank, node.DimensionLimits, 0))
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "The NodeSet variable value does not match its declaration.");
            }
        }
    }

    /// <summary>
    /// 模型装卸时检查保留节点的声明、父类型、编码及字段依赖，同批退役的消费者不阻止合法的整体替换。
    /// </summary>
    internal bool HasNodeSetConsumers(IReadOnlySet<UaNodeId> removed, IReadOnlySet<UaNodeId>? retiring = null)
    {
        if (removed.Count == 0) return false;
        foreach (var node in _nodes.Values)
        {
            if (removed.Contains(node.NodeId) || retiring?.Contains(node.NodeId) == true) continue;
            if (removed.Contains(node.DataType) || removed.Contains(TypeDefinitionOf(node))
                || _typeParents.TryGetValue(node.NodeId, out var parent) && removed.Contains(parent)) return true;
            if (node.NodeClass == NodeClass.DataType && node.Read(UaAttributeIds.DataTypeDefinition).Value is { } definitionValue
                && definitionValue.Value is UaExtensionObject body
                && UaMessageEncoding.DecodeExtension(body) is StructureDefinition definition)
            {
                if (removed.Contains(definition.BaseDataType) || removed.Contains(definition.DefaultEncodingId)) return true;
                foreach (var field in definition.Fields ?? Array.Empty<StructureField>())
                    if (removed.Contains(field.DataType)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 只比较事务中写过结构的节点，身份替换分别报告退役和新建；双向及远程引用仍按最终差异合并动词。
    /// </summary>
    private List<UaModelChange> ChangesBetween(UaAddressSpace staged, CancellationToken cancellationToken)
    {
        var changes = new List<UaModelChange>(staged._stagedAffected!.Count);
        foreach (var (id, recorded) in staged._stagedAffected!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_nodes.TryGetValue(id, out var previous)) continue;
            var exists = staged._nodes.TryGetValue(id, out var next);
            if (!exists || !ReferenceEquals(previous, next))
            {
                changes.Add(new(id, previous.TypeDefinition, ModelChangeStructureVerbMask.NodeDeleted));
            }
            else
            {
                var referenceVerbs = ModelChangeStructureVerbMask.ReferenceAdded | ModelChangeStructureVerbMask.ReferenceDeleted;
                var verb = recorded & referenceVerbs;
                if (verb == referenceVerbs)
                {
                    var before = _references[id];
                    var after = staged._references[id];
                    verb = default;
                    if (HasNewReferences(before, after)) verb |= ModelChangeStructureVerbMask.ReferenceDeleted;
                    if (HasNewReferences(after, before)) verb |= ModelChangeStructureVerbMask.ReferenceAdded;
                    var oldRemote = _remoteReferences != null && _remoteReferences.TryGetValue(id, out var previousRemote)
                        ? previousRemote : null;
                    var newRemote = staged._remoteReferences != null && staged._remoteReferences.TryGetValue(id, out var nextRemote)
                        ? nextRemote : null;
                    if (HasNewRemoteReferences(oldRemote, newRemote)) verb |= ModelChangeStructureVerbMask.ReferenceDeleted;
                    if (HasNewRemoteReferences(newRemote, oldRemote)) verb |= ModelChangeStructureVerbMask.ReferenceAdded;
                }
                if (verb != default) changes.Add(new(id, staged.TypeDefinitionOf(next!), verb));
            }
        }
        foreach (var id in staged._stagedAffected!.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (staged._nodes.TryGetValue(id, out var next)
                && (!_nodes.TryGetValue(id, out var previous) || !ReferenceEquals(next, previous)))
            {
                changes.Add(new(id, staged.TypeDefinitionOf(next), ModelChangeStructureVerbMask.NodeAdded));
            }
        }
        return changes;
    }

    /// <summary>
    /// 远程边以完整方向、服务器和命名空间身份比较，大扇出节点只建立一次集合避免平方扫描。
    /// </summary>
    private static bool HasNewRemoteReferences(List<UaRemoteReference>? candidates, List<UaRemoteReference>? previous)
    {
        if (ReferenceEquals(candidates, previous) || candidates == null || candidates.Count == 0) return false;
        if (previous == null || previous.Count == 0) return true;
        var known = new HashSet<UaRemoteReference>(previous);
        foreach (var reference in candidates)
            if (!known.Contains(reference)) return true;
        return false;
    }

    /// <summary>
    /// 小节点避免临时集合，大节点将关系差异控制为线性工作量；返回是否存在仅在左侧的关系。
    /// </summary>
    private static bool HasNewReferences(UaReferenceCollection left, UaReferenceCollection right)
    {
        if (ReferenceEquals(left, right) || left.Count == 0) return false;
        using var candidates = left.GetEnumerator();
        using var previous = right.GetEnumerator();
        while (candidates.MoveNext())
        {
            if (!previous.MoveNext()) return true;
            if (candidates.Current == previous.Current) continue;
            do
            {
                if (!right.Contains(candidates.Current)) return true;
            }
            while (candidates.MoveNext());
            return false;
        }
        return false;
    }

    /// <summary>
    /// 暂存类型关系参与后继校验，但直到提交前不改变仍被运行时消费者使用的节点。
    /// </summary>
    private UaNodeId TypeDefinitionOf(UaNode node) => _stagedTypeDefinitions != null
        && _stagedTypeDefinitions.TryGetValue(node, out var value) ? value : node.TypeDefinition;

    /// <summary>
    /// 正常单项操作直接更新节点，事务副本只记账，从而保证失败删除和引用校验没有外部副作用。
    /// </summary>
    private void SetTypeDefinition(UaNode node, UaNodeId value)
    {
        if (_stagedTypeDefinitions == null) node.SetTypeDefinition(value);
        else _stagedTypeDefinitions[node] = value;
    }

    /// <summary>
    /// 构造标准根目录及基础服务器变量；扩展模型由独立 API 装载。
    /// </summary>
    public UaAddressSpace(string applicationUri)
    {
        _nodes = new();
        _references = new();
        _typeParents = new();
        _encodingTypes = new();
        _namespaces = new() { "http://opcfoundation.org/UA/" };
        _serverUris = new();
        _referenceParents = new()
        {
            [UaNodeIds.NonHierarchicalReferences] = UaNodeIds.References,
            [UaNodeIds.HierarchicalReferences] = UaNodeIds.References,
            [UaNodeIds.HasChild] = UaNodeIds.HierarchicalReferences,
            [UaNodeIds.Organizes] = UaNodeIds.HierarchicalReferences,
            [UaNodeIds.HasEventSource] = UaNodeIds.HierarchicalReferences,
            [UaNodeIds.HasModellingRule] = UaNodeIds.NonHierarchicalReferences,
            [UaNodeIds.HasEncoding] = UaNodeIds.NonHierarchicalReferences,
            [UaNodeIds.HasDescription] = UaNodeIds.NonHierarchicalReferences,
            [UaNodeIds.HasTypeDefinition] = UaNodeIds.NonHierarchicalReferences,
            [UaNodeIds.GeneratesEvent] = UaNodeIds.NonHierarchicalReferences,
            [UaNodeIds.Aggregates] = UaNodeIds.HasChild,
            [UaNodeIds.HasSubtype] = UaNodeIds.HasChild,
            [UaNodeIds.HasProperty] = UaNodeIds.Aggregates,
            [UaNodeIds.HasComponent] = UaNodeIds.Aggregates,
            [UaNodeIds.HasNotifier] = UaNodeIds.HasEventSource,
            [UaNodeIds.HasOrderedComponent] = UaNodeIds.HasComponent,
            [UaNodeIds.HasArgumentDescription] = UaNodeIds.HasComponent,
            [UaNodeIds.HasOptionalInputArgumentDescription] = UaNodeIds.HasArgumentDescription,
            [UaNodeIds.HasHistoricalConfiguration] = UaNodeIds.Aggregates
        };
        RegisterNamespace(applicationUri);
        _serverUris.Add(applicationUri);
        AddCoreDeclarations();
        AddNode(new UaNode(UaNodeIds.RootFolder, NodeClass.Object, new UaQualifiedName(0, "Root"), new UaLocalizedText("Root"), typeDefinition: UaNodeIds.FolderType));
        AddNode(new UaNode(UaNodeIds.ObjectsFolder, NodeClass.Object, new UaQualifiedName(0, "Objects"), new UaLocalizedText("Objects"), typeDefinition: UaNodeIds.FolderType));
        AddNode(new UaNode(UaNodeIds.TypesFolder, NodeClass.Object, new UaQualifiedName(0, "Types"), new UaLocalizedText("Types"), typeDefinition: UaNodeIds.FolderType));
        AddNode(new UaNode(UaNodeIds.ViewsFolder, NodeClass.Object, new UaQualifiedName(0, "Views"), new UaLocalizedText("Views"), typeDefinition: UaNodeIds.FolderType));
        AddNode(new UaNode(UaNodeIds.Server, NodeClass.Object, new UaQualifiedName(0, "Server"), new UaLocalizedText("Server"),
            typeDefinition: UaNodeIds.ServerType, eventNotifier: EventNotifierType.SubscribeToEvents));
        AddEventDeclarations();
        _typeParents.EnsureCapacity(_typeParents.Count + UaStandardDataTypes.ParentCount);
        _encodingTypes.EnsureCapacity(_encodingTypes.Count + UaStandardDataTypes.EncodingCount);
        UaStandardDataTypes.Install(this);
        AddNode(new UaNode(UaNodeIds.ServerArray, NodeClass.Variable, new UaQualifiedName(0, "ServerArray"), new UaLocalizedText("ServerArray"),
            UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, new[] { applicationUri }, true)), valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType));
        AddNode(new UaNode(UaNodeIds.NamespaceArray, NodeClass.Variable, new UaQualifiedName(0, "NamespaceArray"), new UaLocalizedText("NamespaceArray"),
            UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, _namespaces.ToArray(), true)), valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType));
        AddReference(UaNodeIds.RootFolder, UaNodeIds.Organizes, UaNodeIds.ObjectsFolder);
        AddReference(UaNodeIds.RootFolder, UaNodeIds.Organizes, UaNodeIds.TypesFolder);
        AddNode(new UaNode(UaNodeIds.DataTypesFolder, NodeClass.Object, new(0, "DataTypes"), new("DataTypes"),
            typeDefinition: UaNodeIds.FolderType));
        AddReference(UaNodeIds.TypesFolder, UaNodeIds.Organizes, UaNodeIds.DataTypesFolder);
        AddNode(new UaNode(UaNodeIds.XmlSchemaTypeSystem, NodeClass.Object, new(0, "XML Schema"), new("XML Schema"),
            typeDefinition: UaNodeIds.DataTypeSystemType));
        AddNode(new UaNode(UaNodeIds.OPCBinarySchemaTypeSystem, NodeClass.Object, new(0, "OPC Binary"), new("OPC Binary"),
            typeDefinition: UaNodeIds.DataTypeSystemType));
        AddReference(UaNodeIds.DataTypesFolder, UaNodeIds.Organizes, UaNodeIds.XmlSchemaTypeSystem);
        AddReference(UaNodeIds.DataTypesFolder, UaNodeIds.Organizes, UaNodeIds.OPCBinarySchemaTypeSystem);
        AddReference(UaNodeIds.RootFolder, UaNodeIds.Organizes, UaNodeIds.ViewsFolder);
        AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, UaNodeIds.Server);
        AddReference(UaNodeIds.Server, UaNodeIds.HasProperty, UaNodeIds.ServerArray);
        AddReference(UaNodeIds.Server, UaNodeIds.HasProperty, UaNodeIds.NamespaceArray);
    }

    /// <summary>
    /// 安装事件基类及选择子句所需的标准声明，事件值本身不作为瞬态地址空间节点发布。
    /// </summary>
    private void AddEventDeclarations()
    {
        AddNode(new UaNode(UaNodeIds.BaseEventType, NodeClass.ObjectType, new UaQualifiedName(0, "BaseEventType"), new UaLocalizedText("BaseEventType")));
        AddNode(new UaNode(UaNodeIds.EventQueueOverflowEventType, NodeClass.ObjectType,
            new UaQualifiedName(0, "EventQueueOverflowEventType"), new UaLocalizedText("EventQueueOverflowEventType")));
        AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.BaseEventType);
        AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, UaNodeIds.EventQueueOverflowEventType);
        AddNode(new UaNode(UaNodeIds.BaseModelChangeEventType, NodeClass.ObjectType,
            new UaQualifiedName(0, "BaseModelChangeEventType"), new UaLocalizedText("BaseModelChangeEventType"),
            options: new UaNodeOptions { IsAbstract = true }));
        AddNode(new UaNode(UaNodeIds.GeneralModelChangeEventType, NodeClass.ObjectType,
            new UaQualifiedName(0, "GeneralModelChangeEventType"), new UaLocalizedText("GeneralModelChangeEventType")));
        AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, UaNodeIds.BaseModelChangeEventType);
        AddReference(UaNodeIds.BaseModelChangeEventType, UaNodeIds.HasSubtype, UaNodeIds.GeneralModelChangeEventType);
        AddNode(new UaNode(UaNodeIds.ModelChangeStructureDataType, NodeClass.DataType,
            new UaQualifiedName(0, "ModelChangeStructureDataType"), new UaLocalizedText("ModelChangeStructureDataType"),
            dataTypeDefinition: new StructureDefinition
            {
                BaseDataType = UaNodeIds.Structure,
                DefaultEncodingId = UaNodeIds.ModelChangeStructureDataTypeEncodingDefaultBinary,
                Fields = new[] { new StructureField { Name = "Affected", DataType = UaNodeIds.NodeId, ValueRank = UaValueRanks.Scalar },
                    new StructureField { Name = "AffectedType", DataType = UaNodeIds.NodeId, ValueRank = UaValueRanks.Scalar },
                    new StructureField { Name = "Verb", DataType = UaNodeIds.Byte, ValueRank = UaValueRanks.Scalar } }
            }));
        AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, UaNodeIds.ModelChangeStructureDataType);
        AddNode(new UaNode(UaNodeIds.ModelChangeStructureDataTypeEncodingDefaultBinary, NodeClass.Object,
            new UaQualifiedName(0, UaXmlNames.DefaultBinary), new UaLocalizedText(UaXmlNames.DefaultBinary), typeDefinition: UaNodeIds.DataTypeEncodingType));
        AddNode(new UaNode(UaNodeIds.ModelChangeStructureDataTypeEncodingDefaultXml, NodeClass.Object,
            new UaQualifiedName(0, UaXmlNames.DefaultXml), new UaLocalizedText(UaXmlNames.DefaultXml), typeDefinition: UaNodeIds.DataTypeEncodingType));
        AddReference(UaNodeIds.ModelChangeStructureDataType, UaNodeIds.HasEncoding, UaNodeIds.ModelChangeStructureDataTypeEncodingDefaultBinary);
        AddReference(UaNodeIds.ModelChangeStructureDataType, UaNodeIds.HasEncoding, UaNodeIds.ModelChangeStructureDataTypeEncodingDefaultXml);
        AddNode(new UaNode(UaNodeIds.GeneralModelChangeEventTypeChanges, NodeClass.Variable,
            new UaQualifiedName(0, "Changes"), new UaLocalizedText("Changes"), UaNodeIds.ModelChangeStructureDataType,
            valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType));
        AddReference(UaNodeIds.GeneralModelChangeEventType, UaNodeIds.HasProperty, UaNodeIds.GeneralModelChangeEventTypeChanges);
        var fields = new (UaNodeId Id, string Name, UaNodeId Type)[]
        {
            (UaNodeIds.BaseEventTypeEventId, "EventId", UaNodeIds.ByteString),
            (UaNodeIds.BaseEventTypeEventType, "EventType", UaNodeIds.NodeId),
            (UaNodeIds.BaseEventTypeSourceNode, "SourceNode", UaNodeIds.NodeId),
            (UaNodeIds.BaseEventTypeSourceName, "SourceName", UaNodeIds.String),
            (UaNodeIds.BaseEventTypeTime, "Time", UaNodeIds.DateTime),
            (UaNodeIds.BaseEventTypeReceiveTime, "ReceiveTime", UaNodeIds.DateTime),
            (UaNodeIds.BaseEventTypeMessage, "Message", UaNodeIds.LocalizedText),
            (UaNodeIds.BaseEventTypeSeverity, "Severity", UaNodeIds.UInt16)
        };
        foreach (var field in fields)
        {
            AddNode(new UaNode(field.Id, NodeClass.Variable, new UaQualifiedName(0, field.Name), new UaLocalizedText(field.Name),
                field.Type, typeDefinition: UaNodeIds.PropertyType));
            AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasProperty, field.Id);
        }
    }

    /// <summary>
    /// 安装节点管理和属性校验依赖的标准类型与引用声明，编号继续使用生成的具名常量。
    /// </summary>
    private void AddCoreDeclarations()
    {
        var references = new (UaNodeId Id, string Name, bool Abstract)[]
        {
            (UaNodeIds.References, "References", true),
            (UaNodeIds.NonHierarchicalReferences, "NonHierarchicalReferences", true),
            (UaNodeIds.HierarchicalReferences, "HierarchicalReferences", true),
            (UaNodeIds.HasChild, "HasChild", true),
            (UaNodeIds.Organizes, "Organizes", false),
            (UaNodeIds.HasEventSource, "HasEventSource", false),
            (UaNodeIds.HasModellingRule, "HasModellingRule", false),
            (UaNodeIds.HasEncoding, "HasEncoding", false),
            (UaNodeIds.HasDescription, "HasDescription", false),
            (UaNodeIds.HasTypeDefinition, "HasTypeDefinition", false),
            (UaNodeIds.GeneratesEvent, "GeneratesEvent", false),
            (UaNodeIds.Aggregates, "Aggregates", true),
            (UaNodeIds.HasSubtype, "HasSubtype", false),
            (UaNodeIds.HasProperty, "HasProperty", false),
            (UaNodeIds.HasComponent, "HasComponent", false),
            (UaNodeIds.HasNotifier, "HasNotifier", false),
            (UaNodeIds.HasOrderedComponent, "HasOrderedComponent", false),
            (UaNodeIds.HasArgumentDescription, "HasArgumentDescription", false),
            (UaNodeIds.HasOptionalInputArgumentDescription, "HasOptionalInputArgumentDescription", false),
            (UaNodeIds.HasHistoricalConfiguration, "HasHistoricalConfiguration", false)
        };
        foreach (var reference in references)
            AddNode(new UaNode(reference.Id, NodeClass.ReferenceType, new UaQualifiedName(0, reference.Name),
                new UaLocalizedText(reference.Name), options: new UaNodeOptions
                {
                    IsAbstract = reference.Abstract,
                    InverseName = reference.Id == UaNodeIds.HasHistoricalConfiguration ? new UaLocalizedText("HistoricalConfigurationOf") : default
                }));
        foreach (var parent in _referenceParents)
        {
            _references[parent.Value].Add(new UaReference(UaNodeIds.HasSubtype, true, parent.Key));
            _references[parent.Key].Add(new UaReference(UaNodeIds.HasSubtype, false, parent.Value));
        }
        var types = new (UaNodeId Id, string Name, UaNodeId Parent, bool Abstract)[]
        {
            (UaNodeIds.BaseDataType, "BaseDataType", default, true),
            (UaNodeIds.Number, "Number", UaNodeIds.BaseDataType, true),
            (UaNodeIds.Integer, "Integer", UaNodeIds.Number, true),
            (UaNodeIds.UInteger, "UInteger", UaNodeIds.Number, true),
            (UaNodeIds.Boolean, "Boolean", UaNodeIds.BaseDataType, false),
            (UaNodeIds.SByte, "SByte", UaNodeIds.Integer, false),
            (UaNodeIds.Byte, "Byte", UaNodeIds.UInteger, false),
            (UaNodeIds.Int16, "Int16", UaNodeIds.Integer, false),
            (UaNodeIds.UInt16, "UInt16", UaNodeIds.UInteger, false),
            (UaNodeIds.Int32, "Int32", UaNodeIds.Integer, false),
            (UaNodeIds.UInt32, "UInt32", UaNodeIds.UInteger, false),
            (UaNodeIds.Int64, "Int64", UaNodeIds.Integer, false),
            (UaNodeIds.UInt64, "UInt64", UaNodeIds.UInteger, false),
            (UaNodeIds.Float, "Float", UaNodeIds.Number, false),
            (UaNodeIds.Double, "Double", UaNodeIds.Number, false),
            (UaNodeIds.String, "String", UaNodeIds.BaseDataType, false),
            (UaNodeIds.DateTime, "DateTime", UaNodeIds.BaseDataType, false),
            (UaNodeIds.Guid, "Guid", UaNodeIds.BaseDataType, false),
            (UaNodeIds.ByteString, "ByteString", UaNodeIds.BaseDataType, false),
            (UaNodeIds.XmlElement, "XmlElement", UaNodeIds.BaseDataType, false),
            (UaNodeIds.NodeId, "NodeId", UaNodeIds.BaseDataType, false),
            (UaNodeIds.ExpandedNodeId, "ExpandedNodeId", UaNodeIds.BaseDataType, false),
            (UaNodeIds.StatusCode, "StatusCode", UaNodeIds.BaseDataType, false),
            (UaNodeIds.QualifiedName, "QualifiedName", UaNodeIds.BaseDataType, false),
            (UaNodeIds.LocalizedText, "LocalizedText", UaNodeIds.BaseDataType, false),
            (UaNodeIds.Structure, "Structure", UaNodeIds.BaseDataType, true),
            (UaNodeIds.Union, "Union", UaNodeIds.Structure, true),
            (UaNodeIds.OptionSet, "OptionSet", UaNodeIds.Structure, true),
            (UaNodeIds.DataValue, "DataValue", UaNodeIds.BaseDataType, false),
            (UaNodeIds.DiagnosticInfo, "DiagnosticInfo", UaNodeIds.BaseDataType, false),
            (UaNodeIds.Enumeration, "Enumeration", UaNodeIds.BaseDataType, true)
        };
        foreach (var type in types)
        {
            AddNode(new UaNode(type.Id, NodeClass.DataType, new UaQualifiedName(0, type.Name), new UaLocalizedText(type.Name),
                dataTypeDefinition: type.Id == UaNodeIds.OptionSet ? new EnumDefinition { Fields = Array.Empty<EnumField>() } : null,
                options: type.Abstract ? new UaNodeOptions { IsAbstract = true } : null));
            if (!type.Parent.IsNull)
                AddReference(type.Parent, UaNodeIds.HasSubtype, type.Id);
        }
        AddNode(new UaNode(UaNodeIds.BaseObjectType, NodeClass.ObjectType, new UaQualifiedName(0, "BaseObjectType"), new UaLocalizedText("BaseObjectType")));
        AddNode(new UaNode(UaNodeIds.DataTypeEncodingType, NodeClass.ObjectType, new(0, "DataTypeEncodingType"), new("DataTypeEncodingType")));
        AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.DataTypeEncodingType);
        AddNode(new UaNode(UaNodeIds.OptionSetEncodingDefaultBinary, NodeClass.Object, new(0, UaXmlNames.DefaultBinary), new(UaXmlNames.DefaultBinary),
            typeDefinition: UaNodeIds.DataTypeEncodingType));
        AddReference(UaNodeIds.OptionSet, UaNodeIds.HasEncoding, UaNodeIds.OptionSetEncodingDefaultBinary);
        AddNode(new UaNode(UaNodeIds.FolderType, NodeClass.ObjectType, new UaQualifiedName(0, "FolderType"), new UaLocalizedText("FolderType")));
        AddNode(new UaNode(UaNodeIds.ServerType, NodeClass.ObjectType, new UaQualifiedName(0, "ServerType"), new UaLocalizedText("ServerType")));
        AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.FolderType);
        AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.ServerType);
        AddNode(new UaNode(UaNodeIds.BaseVariableType, NodeClass.VariableType, new UaQualifiedName(0, "BaseVariableType"), new UaLocalizedText("BaseVariableType"),
            UaNodeIds.BaseDataType, valueRank: UaValueRanks.Any, options: new UaNodeOptions { IsAbstract = true }));
        AddNode(new UaNode(UaNodeIds.BaseDataVariableType, NodeClass.VariableType, new UaQualifiedName(0, "BaseDataVariableType"), new UaLocalizedText("BaseDataVariableType"),
            UaNodeIds.BaseDataType, valueRank: UaValueRanks.Any));
        AddNode(new UaNode(UaNodeIds.PropertyType, NodeClass.VariableType, new UaQualifiedName(0, "PropertyType"), new UaLocalizedText("PropertyType"),
            UaNodeIds.BaseDataType, valueRank: UaValueRanks.Any));
        AddReference(UaNodeIds.BaseVariableType, UaNodeIds.HasSubtype, UaNodeIds.BaseDataVariableType);
        AddReference(UaNodeIds.BaseVariableType, UaNodeIds.HasSubtype, UaNodeIds.PropertyType);
        AddNode(new UaNode(UaNodeIds.DataTypeDescriptionType, NodeClass.VariableType,
            new(0, "DataTypeDescriptionType"), new("DataTypeDescriptionType"), UaNodeIds.String));
        AddNode(new UaNode(UaNodeIds.DataTypeDictionaryType, NodeClass.VariableType,
            new(0, "DataTypeDictionaryType"), new("DataTypeDictionaryType"), UaNodeIds.ByteString));
        AddReference(UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype, UaNodeIds.DataTypeDescriptionType);
        AddReference(UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype, UaNodeIds.DataTypeDictionaryType);
        AddNode(new UaNode(UaNodeIds.DataTypeSystemType, NodeClass.ObjectType,
            new(0, "DataTypeSystemType"), new("DataTypeSystemType")));
        AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.DataTypeSystemType);
        AddNode(new UaNode(UaNodeIds.ModellingRuleType, NodeClass.ObjectType, new(0, "ModellingRuleType"), new("ModellingRuleType")));
        AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaNodeIds.ModellingRuleType);
        foreach (var rule in new[] { (UaNodeIds.ModellingRuleMandatory, "Mandatory"), (UaNodeIds.ModellingRuleOptional, "Optional"),
                     (UaNodeIds.ModellingRuleOptionalPlaceholder, "OptionalPlaceholder") })
            AddNode(new UaNode(rule.Item1, NodeClass.Object, new(0, rule.Item2), new(rule.Item2), typeDefinition: UaNodeIds.ModellingRuleType));
    }

    /// <summary>
    /// 对象事件和数据类型共用受锁保护的父链，不在每次过滤时浏览整个模型。
    /// </summary>
    internal bool IsSubtypeOf(UaNodeId actual, UaNodeId expected)
    {
        lock (_modelGate)
            return IsTypeOf(actual, expected);
    }

    /// <summary>
    /// 过滤目标使用与变量校验相同的标准及自定义父链，抽象数值类型解析为对应可转换存储类型。
    /// </summary>
    internal UaBuiltInType FilterStorageType(UaNodeId dataType)
    {
        lock (_modelGate)
        {
            var storage = StorageType(dataType);
            return storage switch
            {
                UaNodeIdValues.Number => UaBuiltInType.Double,
                UaNodeIdValues.Integer => UaBuiltInType.Int64,
                UaNodeIdValues.UInteger => UaBuiltInType.UInt64,
                UaNodeIdValues.Enumeration => UaBuiltInType.Int32,
                >= UaNodeIdValues.Boolean and <= UaNodeIdValues.DiagnosticInfo => (UaBuiltInType)storage,
                _ => UaBuiltInType.Null
            };
        }
    }

    /// <summary>
    /// 事件视图、关系和相对属性路径共用有预算的单跳遍历，不物化 Browse 服务响应或借出可变引用表。
    /// </summary>
    internal void CollectFilterTargets(UaNodeId source, UaNodeId referenceType, bool inverse, bool includeSubtypes,
        UaQualifiedName? name, List<UaNodeId> targets, ref int budget)
    {
        lock (_modelGate)
        {
            if (!_references.TryGetValue(source, out var references))
                return;
            foreach (var reference in references)
            {
                if (--budget < 0)
                    throw new UaException(UaStatusCodes.BadQueryTooComplex, "The event filter graph work limit was exceeded.");
                if (reference.IsForward == inverse || !MatchesReference(reference.ReferenceTypeId, referenceType, includeSubtypes)
                    || !_nodes.TryGetValue(reference.TargetId, out var target) || name.HasValue && target.BrowseName != name.Value)
                    continue;
                targets.Add(reference.TargetId);
            }
        }
    }

    /// <summary>
    /// 按实际模型解析继承的实例声明；完整限定名必须匹配，不按显示名或字符串路径猜测。
    /// </summary>
    internal UaNode? ResolveEventDeclaration(UaNodeId type, ReadOnlySpan<UaQualifiedName> path, ReadOnlySpan<UaFilterPathStep> steps = default)
    {
        lock (_modelGate)
        {
            var current = type;
            for (var index = 0; index < path.Length; index++)
            {
                var name = path[index];
                var referenceType = steps.IsEmpty ? UaNodeIds.HierarchicalReferences : steps[index].ReferenceType;
                var subtypes = steps.IsEmpty || steps[index].IncludeSubtypes;
                UaNode? found = null;
                var scope = current;
                for (var depth = 0; depth < 1000; depth++)
                {
                    if (_references.TryGetValue(scope, out var references))
                        foreach (var reference in references)
                            if (reference.IsForward && MatchesReference(reference.ReferenceTypeId, referenceType, subtypes)
                                && _nodes.TryGetValue(reference.TargetId, out var candidate) && candidate.BrowseName == name)
                            {
                                found = candidate;
                                break;
                            }
                    if (found != null || !TryGetTypeParent(scope, out scope))
                        break;
                }
                if (found == null)
                    return null;
                current = found.NodeId;
            }
            return _nodes.GetValueOrDefault(current);
        }
    }

    /// <summary>
    /// 来源沿反向事件引用传播，环和菱形只访问一次；Server 接收本实例全部事件。
    /// </summary>
    internal FrozenSet<UaNodeId> EventNotifiers(UaNodeId source)
    {
        lock (_modelGate)
        {
            if (!_nodes.ContainsKey(source))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The event source does not exist.");
            if (_eventNotifiers != null && _eventNotifiers.TryGetValue(source, out var cached))
                return cached;
            var visited = new HashSet<UaNodeId> { source, UaNodeIds.Server };
            var pending = new Queue<UaNodeId>();
            pending.Enqueue(source);
            while (pending.TryDequeue(out var current))
                if (_references.TryGetValue(current, out var references))
                    foreach (var reference in references)
                        if (!reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasEventSource, true)
                            && visited.Add(reference.TargetId))
                            pending.Enqueue(reference.TargetId);
            var result = visited.ToFrozenSet();
            if (visited.Count <= MaximumCachedEventNotifiers)
            {
                _eventNotifiers ??= new();
                if (_eventNotifiers.Count >= MaximumCachedEventSources
                    || visited.Count > MaximumCachedEventNotifiers - _cachedEventNotifierCount)
                {
                    _eventNotifiers.Clear();
                    _cachedEventNotifierCount = 0;
                }
                _eventNotifiers.Add(source, result);
                _cachedEventNotifierCount += visited.Count;
            }
            return result;
        }
    }

    /// <summary>通知对象沿正向事件引用一次收集全部来源，方向与EventNotifiers相反，环和菱形只处理一次。</summary>
    internal HashSet<UaNodeId> EventSources(UaNodeId parent)
    {
        lock (_modelGate)
        {
            var sources = new HashSet<UaNodeId> { parent };
            var pending = new Queue<UaNodeId>();
            pending.Enqueue(parent);
            while (pending.TryDequeue(out var current))
                if (_references.TryGetValue(current, out var references))
                    foreach (var reference in references)
                        if (reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasEventSource, true)
                            && sources.Add(reference.TargetId)) pending.Enqueue(reference.TargetId);
            return sources;
        }
    }

    /// <summary>汇总沿父来源的正向层级收集Object和Variable，环和多路径只纳入一次，不将类型声明或远端引用当作本机告警来源。</summary>
    internal HashSet<UaNodeId> AlarmSummarySources(UaNodeId parent)
    {
        lock (_modelGate)
        {
            var sources = new HashSet<UaNodeId> { parent };
            var pending = new Queue<UaNodeId>();
            pending.Enqueue(parent);
            while (pending.TryDequeue(out var current))
                if (_references.TryGetValue(current, out var references))
                    foreach (var reference in references)
                        if (reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HierarchicalReferences, true)
                            && _nodes.TryGetValue(reference.TargetId, out var target) && target.NodeClass is NodeClass.Object or NodeClass.Variable
                            && sources.Add(reference.TargetId)) pending.Enqueue(reference.TargetId);
            return sources;
        }
    }

    /// <summary>
    /// 按地址空间目录转换读取结果；只在需要改码时获取快照，历史会话的委托仅持有模型。
    /// </summary>
    internal UaDataValue ApplyDataEncoding(UaDataValue value, uint attributeId, UaQualifiedName encoding)
    {
        if (string.IsNullOrEmpty(encoding.Name) || (value.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
        {
            return value;
        }
        if (attributeId != UaAttributeIds.Value)
        {
            return new UaDataValue(null, UaStatusCodes.BadDataEncodingInvalid);
        }
        if (value.Value is not { } variant || variant.Type == UaBuiltInType.Null)
        {
            return value;
        }
        if (encoding.NamespaceIndex != 0)
        {
            return new UaDataValue(null, UaStatusCodes.BadDataEncodingUnsupported);
        }
        if (encoding.Name is not (UaXmlNames.DefaultBinary or UaXmlNames.DefaultXml))
        {
            return new UaDataValue(null, UaStatusCodes.BadDataEncodingInvalid);
        }
        if (variant.Type != UaBuiltInType.ExtensionObject)
        {
            return new UaDataValue(null, UaStatusCodes.BadDataEncodingUnsupported);
        }
        var requested = encoding.Name == UaXmlNames.DefaultBinary ? (byte)UaExtensionObjectEncodings.Binary : (byte)UaExtensionObjectEncodings.Xml;
        try
        {
            if (!variant.IsArray)
            {
                var element = (UaExtensionObject)variant.Value!;
                if (element.Encoding == UaExtensionObjectEncodings.None || element.Encoding == requested) return value;
                var context = TextEncodingContext;
                return value with { Value = new UaVariant(UaBuiltInType.ExtensionObject, UaXmlEncoding.ConvertExtension(element, requested, context)) };
            }
            var source = (UaExtensionObject[]?)variant.Value;
            if (source == null) return value;
            UaExtensionObject[]? converted = null;
            UaTextEncodingContext? snapshot = null;
            for (var index = 0; index < source.Length; index++)
            {
                var element = source[index];
                if (element.Encoding == UaExtensionObjectEncodings.None || element.Encoding == requested) continue;
                snapshot ??= TextEncodingContext;
                var result = UaXmlEncoding.ConvertExtension(element, requested, snapshot);
                converted ??= (UaExtensionObject[])source.Clone();
                converted[index] = result;
            }
            return converted == null ? value : value with { Value = variant with { Value = converted } };
        }
        catch (UaException exception)
        {
            return new UaDataValue(null, exception.StatusCode == UaStatusCodes.BadDataEncodingUnsupported
                ? exception.StatusCode : UaStatusCodes.BadTypeMismatch);
        }
    }

    /// <summary>
    /// 按当前地址空间原子捕获文本身份目录，后续新增 URI 不会改变已交付的编码上下文。
    /// </summary>
    public UaTextEncodingContext TextEncodingContext
    {
        get
        {
            lock (_modelGate)
                return _textEncodingContext ??= new UaTextEncodingContext(_namespaces, _serverUris, xmlModelCodecs: _xmlModelCodecs);
        }
    }

    /// <summary>
    /// 完整替换业务 XML codec 并先验证当前 URI、冲突和代次，失败保留先前可用的全部目录。
    /// </summary>
    public void SetXmlModelCodecs(IReadOnlyList<IUaXmlModelCodec> codecs)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        if (codecs.Count > UaEncodingLimits.Default.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML model codec count exceeds its limit.");
        var copy = new IUaXmlModelCodec[codecs.Count];
        for (var index = 0; index < copy.Length; index++) copy[index] = codecs[index];
        lock (_modelGate)
        {
            var context = new UaTextEncodingContext(_namespaces, _serverUris, xmlModelCodecs: copy);
            _xmlModelCodecs = copy;
            _textEncodingContext = context;
        }
    }

    /// <summary>
    /// 复用已有 URI 索引，新增索引发布到 NamespaceArray。
    /// </summary>
    public ushort RegisterNamespace(string namespaceUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceUri);
        lock (_modelGate)
        {
            var existing = _namespaces.IndexOf(namespaceUri);
            if (existing >= 0)
                return (ushort)existing;
            if (_namespaces.Count > ushort.MaxValue)
                throw new UaException(UaStatusCodes.BadOutOfMemory, "UA namespace table is full.");
            _namespaces.Add(namespaceUri);
            Interlocked.Increment(ref _modelMutationStamp);
            _textEncodingContext = null;
            if (_originalNodes != null) _directoryChanged = true;
            else if (_nodes.TryGetValue(UaNodeIds.NamespaceArray, out var node))
                node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.String, _namespaces.ToArray(), true)));
            return (ushort)(_namespaces.Count - 1);
        }
    }

    /// <summary>
    /// 安装单个节点，重复标识明确失败，不覆盖已有节点状态。
    /// </summary>
    public void AddNode(UaNode node) => AddNodeCore(node, false);

    /// <summary>
    /// 单节点入口不接纳有签名的方法，事务入口允许在整批引用就绪后统一核对参数属性。
    /// </summary>
    private void AddNodeCore(UaNode node, bool allowBoundMethod)
    {
        lock (_modelGate)
        {
            ValidateNodeAddition(node, allowBoundMethod, _nodes);
            lock (_nodeLookupGate) _nodes.Add(node.NodeId, node);
            if (node.NodeClass == NodeClass.View) Volatile.Write(ref _viewCount, _viewCount + 1);
            _references.Add(node.NodeId, new());
            if (!node.TypeDefinition.IsNull && _nodes.ContainsKey(node.TypeDefinition))
                AddReference(node.NodeId, UaNodeIds.HasTypeDefinition, node.TypeDefinition);
            RecordSingleModelChange(node, ModelChangeStructureVerbMask.NodeAdded);
        }
    }

    /// <summary>标准初始化和暂存事务批量发布节点索引，全部节点可见后再安装其类型定义引用。</summary>
    internal void AddNodes(IReadOnlyList<UaNode> added, CancellationToken cancellationToken = default)
    {
        if (added.Count == 0) return;
        lock (_modelGate)
        {
            var nodes = _originalNodes == null ? _nodes.Clone() : _nodes;
            foreach (var node in added)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateNodeAddition(node!, true, nodes);
                if (_originalNodes != null && _originalNodes.TryGetValue(node!.NodeId, out var original) && ReferenceEquals(node, original))
                    throw new ArgumentException("A replacement requires a new node instance.", nameof(added));
                nodes.Add(node!.NodeId, node);
                if (node.NodeClass == NodeClass.View) _viewCount++;
                _references.Add(node.NodeId, new());
                RecordSingleModelChange(node, ModelChangeStructureVerbMask.NodeAdded);
            }
            Volatile.Write(ref _nodes, nodes);
            foreach (var node in added)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!node.TypeDefinition.IsNull)
                    AddReference(node.NodeId, UaNodeIds.HasTypeDefinition, node.TypeDefinition);
            }
        }
    }

    /// <summary>单项与批量添加共用身份、命名空间和类型校验；待安装节点只查询本次已接纳的前序节点。</summary>
    private void ValidateNodeAddition(UaNode node, bool allowBoundMethod, IReadOnlyDictionary<UaNodeId, UaNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.IsDeleted)
        {
            throw new ArgumentException("A retired node instance cannot be installed again.", nameof(node));
        }
        if (node.Method != null && !allowBoundMethod)
        {
            throw new ArgumentException("Install bound UA methods with AddMethod and their argument metadata.", nameof(node));
        }

        if (node.NodeId.NamespaceIndex >= _namespaces.Count)
            throw new ArgumentException("Node namespace is not registered.", nameof(node));
        if (!node.TypeDefinition.IsNull && nodes.TryGetValue(node.TypeDefinition, out var definition)
            && (!AllowsReference(UaNodeIds.HasTypeDefinition, node.NodeClass, definition.NodeClass) || definition.IsAbstract))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The type definition cannot be instantiated by this node.");
        if (nodes.ContainsKey(node.NodeId))
            throw new UaException(UaStatusCodes.BadNodeIdExists, "UA node identifier already exists.");
    }

    /// <summary>
    /// 有绑定的方法必须连同精确签名和对象组件关系一起提交，验证失败不会发布任何暂存节点。
    /// </summary>
    private void ValidateBoundMethods(IReadOnlyList<UaNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Method is not { } method) continue;
            var owner = false;
            var input = false;
            var output = false;
            Dictionary<string, (UaNodeId DataType, int Rank)>? optional = null;
            if (method.OptionalInputCount != 0)
            {
                optional = new(method.OptionalInputCount, StringComparer.Ordinal);
                for (var index = 0; index < method.OptionalInputCount; index++)
                {
                    var argument = method.OptionalInput(index);
                    optional.Add(argument.Name, (argument.DataType, argument.ValueRank));
                }
            }
            foreach (var reference in _references[node.NodeId])
            {
                if (!reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasComponent, true)
                    && _nodes.TryGetValue(reference.TargetId, out var source) && source.NodeClass is NodeClass.Object or NodeClass.ObjectType)
                    owner = true;
                if (reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasOptionalInputArgumentDescription, true))
                {
                    if (!_nodes.TryGetValue(reference.TargetId, out var description) || description.NodeClass != NodeClass.Variable
                        || description.BrowseName.NamespaceIndex != 0 || optional == null
                        || !optional.Remove(description.BrowseName.Name!, out var expectedDescription)
                        || description.DataType != expectedDescription.DataType || description.ValueRank != expectedDescription.Rank)
                        throw new ArgumentException("Optional argument descriptions must uniquely match the method signature.", nameof(nodes));
                }
                if (!reference.IsForward || reference.ReferenceTypeId != UaNodeIds.HasProperty
                    || !_nodes.TryGetValue(reference.TargetId, out var metadata)) continue;
                var isInput = metadata.BrowseName == new UaQualifiedName(0, "InputArguments");
                var isOutput = metadata.BrowseName == new UaQualifiedName(0, "OutputArguments");
                if (!isInput && !isOutput) continue;
                if (isInput && input || isOutput && output || metadata.DataType != UaNodeIds.Argument
                    || metadata.ValueRank != UaValueRanks.OneDimension
                    || metadata.Read(UaAttributeIds.Value).Value?.Value is not UaExtensionObject[] actual)
                    throw new ArgumentException("A bound method requires unique, exact Argument metadata.", nameof(nodes));
                var expected = (UaExtensionObject[])method.CreateArgumentsNode(metadata.NodeId, isInput).Read(UaAttributeIds.Value).Value!.Value.Value!;
                if (actual.Length != expected.Length)
                    throw new ArgumentException("The bound method signature does not match its Argument metadata.", nameof(nodes));
                for (var index = 0; index < actual.Length; index++)
                    if (actual[index].EncodingId != expected[index].EncodingId || actual[index].Encoding != expected[index].Encoding
                        || !actual[index].Body.AsSpan().SequenceEqual(expected[index].Body))
                        throw new ArgumentException("The bound method signature does not match its Argument metadata.", nameof(nodes));
                input |= isInput;
                output |= isOutput;
            }
            if (!owner || method.InputCount != 0 && !input || method.OutputCount != 0 && !output || optional is { Count: > 0 })
                throw new ArgumentException("A bound method transaction requires its owner and complete argument signature.", nameof(nodes));
        }
    }

    /// <summary>
    /// 从标准节点管理属性创建本地节点，验证与父引用提交共用模型锁，失败不发布半个节点。
    /// </summary>
    public AddNodesResult CreateNode(AddNodesItem request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var change = BeginSingleModelChange();
        try
        {
            var attributes = UaMessageEncoding.DecodeExtension(request.NodeAttributes) as NodeAttributes
                ?? throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "The node attributes body is not a standard node attribute structure.");
            lock (_modelGate)
            {
                if (string.IsNullOrEmpty(request.BrowseName.Name) || request.BrowseName.NamespaceIndex >= _namespaces.Count)
                    throw new UaException(UaStatusCodes.BadBrowseNameInvalid, "The node requires a valid qualified browse name.");
                var parent = LocalId(request.ParentNodeId, UaStatusCodes.BadParentNodeIdInvalid);
                if (!_nodes.TryGetValue(parent, out var owner))
                    throw new UaException(UaStatusCodes.BadParentNodeIdInvalid, "The parent node does not exist.");
                ValidateReferenceType(request.ReferenceTypeId);
                if (!MatchesReference(request.ReferenceTypeId, UaNodeIds.HierarchicalReferences, true)
                    || !AllowsReference(request.ReferenceTypeId, owner.NodeClass, request.NodeClass))
                    throw new UaException(UaStatusCodes.BadReferenceNotAllowed, "The parent reference is not valid for the requested node classes.");
                var id = LocalId(request.RequestedNewNodeId, UaStatusCodes.BadNodeIdRejected, true);
                if (id.IsNull)
                {
                    if (request.BrowseName.NamespaceIndex == 0)
                        throw new UaException(UaStatusCodes.BadNodeIdRejected, "Automatic node identifiers require a writable application namespace.");
                    do
                        id = new UaNodeId(Guid.NewGuid(), request.BrowseName.NamespaceIndex);
                    while (_nodes.ContainsKey(id));
                }
                if (id.NamespaceIndex == 0)
                    throw new UaException(UaStatusCodes.BadNodeIdRejected, "The standard namespace does not accept managed node identities.");
                if (_nodes.ContainsKey(id))
                    throw new UaException(UaStatusCodes.BadNodeIdExists, "The requested node identifier already exists.");
                var type = LocalId(request.TypeDefinition, UaStatusCodes.BadTypeDefinitionInvalid, true);
                if (request.NodeClass is NodeClass.Object or NodeClass.Variable)
                {
                    if (type.IsNull)
                        type = request.NodeClass == NodeClass.Object ? UaNodeIds.BaseObjectType : UaNodeIds.BaseDataVariableType;
                    if (!_nodes.TryGetValue(type, out var definition) || definition.IsAbstract
                        || definition.NodeClass != (request.NodeClass == NodeClass.Object ? NodeClass.ObjectType : NodeClass.VariableType))
                        throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The type definition must be a concrete type of the corresponding node class.");
                }
                else if (!type.IsNull)
                    throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "Only objects and variables have a type definition.");
                var node = BuildManagedNode(id, request, attributes, type);
                AddNode(node);
                try
                {
                    AddReference(parent, request.ReferenceTypeId, id);
                }
                catch
                {
                    RemoveNode(id, true);
                    throw;
                }
                change.Complete();
                return new AddNodesResult { AddedNodeId = id };
            }
        }
        catch (UaException exception)
        {
            return new AddNodesResult { StatusCode = exception.StatusCode };
        }
        catch (ArgumentException)
        {
            return new AddNodesResult { StatusCode = UaStatusCodes.BadNodeAttributesInvalid };
        }
    }

    /// <summary>
    /// 展开 URI 标识只映射已登记的本地命名空间，不隐式接受远程服务器的节点身份。
    /// </summary>
    private UaNodeId LocalId(UaExpandedNodeId value, uint failure, bool allowNull = false)
    {
        if (value.ServerIndex != 0)
            throw new UaException(failure, "The operation requires a local expanded node identifier.");
        var id = value.NodeId;
        if (!string.IsNullOrEmpty(value.NamespaceUri))
        {
            var index = _namespaces.IndexOf(value.NamespaceUri);
            if (index < 0)
                throw new UaException(failure, "The expanded node namespace URI is not registered.");
            id = id.Kind switch
            {
                0 => new UaNodeId(id.NumericIdentifier, (ushort)index),
                1 => new UaNodeId(id.StringIdentifier!, (ushort)index),
                2 => new UaNodeId(id.GuidIdentifier, (ushort)index),
                _ => new UaNodeId(id.OpaqueIdentifier.Span, (ushort)index)
            };
        }
        if (id.NamespaceIndex >= _namespaces.Count || !allowNull && id.IsNull)
            throw new UaException(failure, "The node identifier or namespace is invalid for this operation.");
        return id;
    }

    /// <summary>
    /// 标准属性按显式掩码取值，数据值与维度在安装时取得独占所有权。
    /// </summary>
    private UaNode BuildManagedNode(UaNodeId id, AddNodesItem request, NodeAttributes attributes, UaNodeId type)
    {
        var mask = request.NodeClass switch
        {
            NodeClass.Object when attributes is ObjectAttributes => NodeAttributesMask.Object,
            NodeClass.Variable when attributes is VariableAttributes => NodeAttributesMask.Variable | NodeAttributesMask.Value | NodeAttributesMask.ValueRank,
            NodeClass.Method when attributes is MethodAttributes => NodeAttributesMask.Method,
            NodeClass.ObjectType when attributes is ObjectTypeAttributes => NodeAttributesMask.ObjectType,
            NodeClass.VariableType when attributes is VariableTypeAttributes => NodeAttributesMask.VariableType | NodeAttributesMask.ValueRank,
            NodeClass.ReferenceType when attributes is ReferenceTypeAttributes => NodeAttributesMask.ReferenceType,
            NodeClass.DataType when attributes is DataTypeAttributes => NodeAttributesMask.BaseNode | NodeAttributesMask.IsAbstract,
            NodeClass.View when attributes is ViewAttributes => NodeAttributesMask.View,
            _ => throw new UaException(request.NodeClass is NodeClass.Object or NodeClass.Variable or NodeClass.Method or NodeClass.ObjectType
                or NodeClass.VariableType or NodeClass.ReferenceType or NodeClass.DataType or NodeClass.View
                ? UaStatusCodes.BadNodeAttributesInvalid : UaStatusCodes.BadNodeClassInvalid, "The node class and standard attribute structure do not match.")
        };
        if ((attributes.SpecifiedAttributes & ~(uint)mask) != 0)
            throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "The attribute mask contains fields that do not apply to the node class.");
        var dataType = default(UaNodeId);
        var rank = UaValueRanks.Scalar;
        var value = default(UaDataValue);
        var eventNotifier = default(EventNotifierType);
        var inherited = request.NodeClass == NodeClass.Variable ? _nodes[type]
            : request.NodeClass == NodeClass.VariableType && request.ReferenceTypeId == UaNodeIds.HasSubtype
                ? _nodes[LocalId(request.ParentNodeId, UaStatusCodes.BadParentNodeIdInvalid)] : null;
        switch (attributes)
        {
            case ObjectAttributes item:
                eventNotifier = Specified(item, NodeAttributesMask.EventNotifier) ? (EventNotifierType)item.EventNotifier : default;
                break;
            case VariableAttributes item:
                dataType = Specified(item, NodeAttributesMask.DataType) ? item.DataType : inherited?.DataType ?? UaNodeIds.BaseDataType;
                rank = Specified(item, NodeAttributesMask.ValueRank) ? item.ValueRank : inherited?.ValueRank ?? UaValueRanks.Any;
                value = Specified(item, NodeAttributesMask.Value) ? new UaDataValue(UaValueOperations.Clone(item.Value))
                    : inherited == null ? default : UaValueOperations.Clone(inherited.Read(UaAttributeIds.Value));
                break;
            case VariableTypeAttributes item:
                dataType = Specified(item, NodeAttributesMask.DataType) ? item.DataType : inherited?.DataType ?? UaNodeIds.BaseDataType;
                rank = Specified(item, NodeAttributesMask.ValueRank) ? item.ValueRank : inherited?.ValueRank ?? UaValueRanks.Any;
                value = Specified(item, NodeAttributesMask.Value) ? new UaDataValue(UaValueOperations.Clone(item.Value))
                    : inherited == null ? default : UaValueOperations.Clone(inherited.Read(UaAttributeIds.Value));
                break;
            case ViewAttributes item:
                eventNotifier = Specified(item, NodeAttributesMask.EventNotifier) ? (EventNotifierType)item.EventNotifier : default;
                break;
        }
        AccessLevelType? access = attributes is VariableAttributes variable
            ? Specified(variable, NodeAttributesMask.AccessLevel) ? (AccessLevelType)variable.AccessLevel : AccessLevelType.CurrentRead
            : null;
        var metadata = new UaNodeOptions
        {
            Description = Specified(attributes, NodeAttributesMask.Description) ? attributes.Description : default(UaLocalizedText),
            WriteMask = Specified(attributes, NodeAttributesMask.WriteMask) ? attributes.WriteMask : 0,
            UserWriteMask = Specified(attributes, NodeAttributesMask.UserWriteMask) ? attributes.UserWriteMask : 0,
            ArrayDimensions = attributes switch
            {
                VariableAttributes item => Specified(item, NodeAttributesMask.ArrayDimensions) ? item.ArrayDimensions : inherited?.DimensionLimits,
                VariableTypeAttributes item => Specified(item, NodeAttributesMask.ArrayDimensions) ? item.ArrayDimensions : inherited?.DimensionLimits,
                _ => null
            },
            AccessLevel = access,
            UserAccessLevel = attributes is VariableAttributes userVariable && Specified(userVariable, NodeAttributesMask.UserAccessLevel)
                ? (AccessLevelType)userVariable.UserAccessLevel : access,
            MinimumSamplingInterval = attributes is VariableAttributes sampling && Specified(sampling, NodeAttributesMask.MinimumSamplingInterval)
                ? sampling.MinimumSamplingInterval : 0,
            Historizing = attributes is VariableAttributes history && Specified(history, NodeAttributesMask.Historizing) && history.Historizing,
            IsAbstract = Specified(attributes, NodeAttributesMask.IsAbstract) && attributes switch
            {
                VariableTypeAttributes item => item.IsAbstract,
                ObjectTypeAttributes item => item.IsAbstract,
                DataTypeAttributes item => item.IsAbstract,
                ReferenceTypeAttributes item => item.IsAbstract,
                _ => false
            },
            Symmetric = attributes is ReferenceTypeAttributes symmetric && Specified(symmetric, NodeAttributesMask.Symmetric) && symmetric.Symmetric,
            InverseName = attributes is ReferenceTypeAttributes inverse && Specified(inverse, NodeAttributesMask.InverseName) ? inverse.InverseName : default,
            Executable = attributes is MethodAttributes method && Specified(method, NodeAttributesMask.Executable) && method.Executable,
            UserExecutable = attributes is MethodAttributes userMethod && Specified(userMethod, NodeAttributesMask.UserExecutable) && userMethod.UserExecutable,
            ContainsNoLoops = attributes is ViewAttributes view && Specified(view, NodeAttributesMask.ContainsNoLoops) && view.ContainsNoLoops
        };
        if ((eventNotifier & ~(EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite)) != 0
            || !double.IsFinite(metadata.MinimumSamplingInterval) || metadata.MinimumSamplingInterval < -1)
            throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "The event notifier or minimum sampling interval is invalid.");
        if (request.NodeClass is NodeClass.Variable or NodeClass.VariableType)
        {
            if (!_nodes.TryGetValue(dataType, out var dataNode) || dataNode.NodeClass != NodeClass.DataType
                || rank < UaValueRanks.ScalarOrOneDimension || rank > UaEncodingLimits.Default.MaxDepth)
                throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "The data type, value rank and array dimensions must form a valid variable declaration.");
            if (inherited != null && !DeclarationNarrows(dataType, rank, metadata.ArrayDimensions,
                inherited.DataType, inherited.ValueRank, inherited.DimensionLimits))
                throw new UaException(UaStatusCodes.BadTypeMismatch, "A variable declaration cannot broaden its type definition's data type, rank or dimension limits.");
            if (metadata.ArrayDimensions is { Length: > 0 } dimensions && (rank < 1 || dimensions.Length != rank))
                throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "Array dimensions must match the declared value rank.");
            if (value.Value is { } initial && !MatchesValue(initial, dataType, rank, metadata.ArrayDimensions, 0))
                throw new UaException(UaStatusCodes.BadTypeMismatch, "The initial value does not match the variable declaration.");
        }
        return new UaNode(id, request.NodeClass, request.BrowseName,
            Specified(attributes, NodeAttributesMask.DisplayName) ? attributes.DisplayName : new UaLocalizedText(request.BrowseName.Name),
            dataType, value, (metadata.AccessLevel.GetValueOrDefault() & AccessLevelType.CurrentWrite) != 0, rank, type,
            eventNotifier: eventNotifier, options: metadata);
    }

    /// <summary>
    /// 标准属性正文中的未指定字段不能覆盖服务器的缺省声明。
    /// </summary>
    private static bool Specified(NodeAttributes attributes, NodeAttributesMask field) => (attributes.SpecifiedAttributes & (uint)field) != 0;

    /// <summary>
    /// 服务端只允许存在且非抽象的引用类型参与具体引用操作。
    /// </summary>
    private void ValidateReferenceType(UaNodeId id)
    {
        if (!_nodes.TryGetValue(id, out var node) || node.NodeClass != NodeClass.ReferenceType || node.IsAbstract)
            throw new UaException(UaStatusCodes.BadReferenceTypeIdInvalid, "The reference type must exist and be concrete.");
    }

    /// <summary>
    /// 按实际正向关系校验标准引用的节点类别，自定义子类继承对应约束。
    /// </summary>
    private bool AllowsReference(UaNodeId reference, NodeClass source, NodeClass target)
    {
        if (MatchesReference(reference, UaNodeIds.HasSubtype, true))
            return source == target && source is NodeClass.DataType or NodeClass.ObjectType or NodeClass.VariableType or NodeClass.ReferenceType;
        if (MatchesReference(reference, UaNodeIds.HasProperty, true))
            return target == NodeClass.Variable;
        if (MatchesReference(reference, UaNodeIds.HasArgumentDescription, true))
            return source == NodeClass.Method && target == NodeClass.Variable;
        if (MatchesReference(reference, UaNodeIds.HasComponent, true))
            return source is NodeClass.Object or NodeClass.ObjectType or NodeClass.Variable or NodeClass.VariableType
                && target is NodeClass.Object or NodeClass.Variable or NodeClass.Method;
        if (MatchesReference(reference, UaNodeIds.Organizes, true))
            return source is NodeClass.Object or NodeClass.ObjectType or NodeClass.View;
        if (reference == UaNodeIds.HasTypeDefinition)
            return source == NodeClass.Object && target == NodeClass.ObjectType || source == NodeClass.Variable && target == NodeClass.VariableType;
        if (reference == UaNodeIds.HasEncoding)
            return source == NodeClass.DataType && target == NodeClass.Object;
        return true;
    }

    /// <summary>
    /// 本地引用管理按调用方给出的方向校验，反向添加与正向添加更新相同的索引和类型身份。
    /// </summary>
    public uint AddReference(AddReferencesItem request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var change = BeginSingleModelChange();
        try
        {
            lock (_modelGate)
            {
                if (!_nodes.TryGetValue(request.SourceNodeId, out var source))
                    return UaStatusCodes.BadSourceNodeIdInvalid;
                ValidateReferenceType(request.ReferenceTypeId);
                if (request.TargetNodeId.ServerIndex != 0
                    || !string.IsNullOrEmpty(request.TargetServerUri) && request.TargetServerUri != _serverUris[0])
                {
                    var status = AddRemoteReference(request);
                    if (status == UaStatusCodes.Good) change.Complete();
                    return status;
                }
                var targetId = LocalId(request.TargetNodeId, UaStatusCodes.BadTargetNodeIdInvalid);
                if (!_nodes.TryGetValue(targetId, out var target))
                    return UaStatusCodes.BadTargetNodeIdInvalid;
                if (request.TargetNodeClass != NodeClass.Unspecified && request.TargetNodeClass != target.NodeClass)
                    return UaStatusCodes.BadNodeClassInvalid;
                var origin = request.IsForward ? source : target;
                var destination = request.IsForward ? target : source;
                if (!AllowsReference(request.ReferenceTypeId, origin.NodeClass, destination.NodeClass))
                    return UaStatusCodes.BadReferenceNotAllowed;
                if (_references[source.NodeId].Contains(new UaReference(request.ReferenceTypeId, request.IsForward, targetId)))
                    return UaStatusCodes.BadDuplicateReferenceNotAllowed;
                AddReference(origin.NodeId, request.ReferenceTypeId, destination.NodeId);
                change.Complete();
                return UaStatusCodes.Good;
            }
        }
        catch (UaException exception)
        {
            return exception.StatusCode;
        }
    }

    /// <summary>
    /// 删除一个方向或一对引用，类型父链和编码身份仅在实际关系已不再存在时失效。
    /// </summary>
    public uint DeleteReference(DeleteReferencesItem request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var change = BeginSingleModelChange();
        try
        {
            lock (_modelGate)
            {
                if (!_references.TryGetValue(request.SourceNodeId, out var references))
                    return UaStatusCodes.BadSourceNodeIdInvalid;
                ValidateReferenceType(request.ReferenceTypeId);
                if (request.TargetNodeId.ServerIndex != 0)
                {
                    if (request.TargetNodeId.ServerIndex >= _serverUris.Count)
                        return UaStatusCodes.BadTargetNodeIdInvalid;
                    if (_remoteReferences == null || !_remoteReferences.TryGetValue(request.SourceNodeId, out var remote))
                        return UaStatusCodes.UncertainReferenceNotDeleted;
                    var index = IndexOfRemoteReference(remote, request.ReferenceTypeId, request.IsForward, request.TargetNodeId);
                    if (index < 0)
                        return UaStatusCodes.UncertainReferenceNotDeleted;
                    remote = WritableRemoteReferences(request.SourceNodeId);
                    remote.RemoveAt(index);
                    if (remote.Count == 0)
                        _remoteReferences.Remove(request.SourceNodeId);
                    AdvanceNodeVersion(request.SourceNodeId);
                    RecordSingleModelChange(_nodes[request.SourceNodeId], ModelChangeStructureVerbMask.ReferenceDeleted);
                    change.Complete();
                    return UaStatusCodes.Good;
                }
                var target = LocalId(request.TargetNodeId, UaStatusCodes.BadTargetNodeIdInvalid);
                var reference = new UaReference(request.ReferenceTypeId, request.IsForward, target);
                if (!references.Contains(reference))
                    return UaStatusCodes.UncertainReferenceNotDeleted;
                WritableReferences(request.SourceNodeId).Remove(reference);
                RemoveUnpairedReference(target, new UaReference(reference.ReferenceTypeId, reference.IsForward, request.SourceNodeId));
                var oppositeReference = new UaReference(request.ReferenceTypeId, !request.IsForward, request.SourceNodeId);
                var hasOpposite = _references.TryGetValue(target, out var opposite)
                    && opposite.Contains(oppositeReference);
                var removedOpposite = request.DeleteBidirectional && hasOpposite;
                if (removedOpposite)
                {
                    WritableReferences(target).Remove(oppositeReference);
                    RemoveUnpairedReference(request.SourceNodeId, new UaReference(reference.ReferenceTypeId, !reference.IsForward, target));
                }
                else if (hasOpposite)
                    AddUnpairedReference(request.SourceNodeId, new UaReference(reference.ReferenceTypeId, !reference.IsForward, target));
                var origin = request.IsForward ? request.SourceNodeId : target;
                var destination = request.IsForward ? target : request.SourceNodeId;
                RetireReferenceIndex(origin, request.ReferenceTypeId, destination);
                AdvanceNodeVersion(request.SourceNodeId);
                if (removedOpposite && target != request.SourceNodeId) AdvanceNodeVersion(target);
                RecordSingleModelChange(_nodes[request.SourceNodeId], ModelChangeStructureVerbMask.ReferenceDeleted);
                if (removedOpposite && target != request.SourceNodeId && _nodes.TryGetValue(target, out var other))
                    RecordSingleModelChange(other, ModelChangeStructureVerbMask.ReferenceDeleted);
                change.Complete();
                return UaStatusCodes.Good;
            }
        }
        catch (UaException exception)
        {
            return exception.StatusCode;
        }
    }

    /// <summary>
    /// 移除节点及指定的目标引用；仍持有旧对象的监控项只读到已删除状态。
    /// </summary>
    public uint DeleteNode(DeleteNodesItem request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var change = BeginSingleModelChange();
        lock (_modelGate)
        {
            if (!_nodes.ContainsKey(request.NodeId))
                return UaStatusCodes.BadNodeIdUnknown;
            if (request.NodeId.NamespaceIndex == 0)
                return UaStatusCodes.BadNoDeleteRights;
            RemoveNode(request.NodeId, request.DeleteTargetReferences);
            change.Complete();
            return UaStatusCodes.Good;
        }
    }

    /// <summary>
    /// 模型锁内移除节点与其拥有的关系，再处理指向它的双向或遗留单向引用。
    /// </summary>
    private void RemoveNode(UaNodeId id, bool targets)
    {
        var nodeClass = _nodes[id].NodeClass;
        var outgoing = _references[id];
        _unpairedReferences.TryGetValue(id, out var incoming);
        if (!RemoveNodeCore(id)) return;
        foreach (var reference in outgoing)
        {
            var opposite = new UaReference(reference.ReferenceTypeId, !reference.IsForward, id);
            if (!_references.TryGetValue(reference.TargetId, out var references)
                || !references.Contains(opposite)) continue;
            if (targets) RemoveIncomingReference(reference.TargetId, opposite);
            else AddUnpairedReference(id, new UaReference(opposite.ReferenceTypeId, opposite.IsForward, reference.TargetId));
        }
        if (targets && incoming != null)
            foreach (var reference in incoming)
                RemoveIncomingReference(reference.TargetId, new UaReference(reference.ReferenceTypeId, reference.IsForward, id));
        if (targets) _unpairedReferences = _unpairedReferences.Remove(id);
        RemoveDerivedReferencesTo(id, null, targets, nodeClass);
    }

    /// <summary>已知入边直接删除对应关系，版本与模型事件仍按原单节点操作合并。</summary>
    private void RemoveIncomingReference(UaNodeId source, UaReference reference)
    {
        if (!_references.TryGetValue(source, out var references) || !references.Contains(reference)) return;
        WritableReferences(source).Remove(reference);
        RemoveUnpairedReference(reference.TargetId, new UaReference(reference.ReferenceTypeId, reference.IsForward, source));
        AdvanceNodeVersion(source);
        RecordSingleModelChange(_nodes[source], ModelChangeStructureVerbMask.ReferenceDeleted);
    }

    /// <summary>先验证批次全部身份，再沿已有对边和单向入边索引退役，普通实例删除不扫描稳定模型。</summary>
    private void RemoveNodes(IReadOnlyList<UaNodeId> nodes, CancellationToken cancellationToken)
    {
        if (nodes.Count == 0) return;
        if (nodes.Count == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = DeleteNode(new DeleteNodesItem { NodeId = nodes[0], DeleteTargetReferences = true });
            if (status != UaStatusCodes.Good)
                throw new UaException(status, "An address space node removal failed.");
            return;
        }
        var removed = new HashSet<UaNodeId>(nodes.Count);
        foreach (var id in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_nodes.ContainsKey(id) || !removed.Add(id))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "An address space node removal failed.");
            if (id.NamespaceIndex == 0)
                throw new UaException(UaStatusCodes.BadNoDeleteRights, "An address space node removal failed.");
        }
        foreach (var id in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RemoveNode(id, true);
        }
    }

    /// <summary>移除节点自身拥有的结构与实例，指向退役节点的关系由本次单项或整批清理统一处理。</summary>
    private bool RemoveNodeCore(UaNodeId id, UaCompactDictionary<UaNodeId, UaNode>? index = null)
    {
        if (!_nodes.TryGetValue(id, out var removed))
            return false;
        if (index == null)
        {
            lock (_nodeLookupGate) _nodes.Remove(id);
        }
        else index.Remove(id);
        if (removed.NodeClass == NodeClass.View) Volatile.Write(ref _viewCount, _viewCount - 1);
        RecordSingleModelChange(removed, ModelChangeStructureVerbMask.NodeDeleted);
        if (_originalNodes == null)
        {
            removed.MarkDeleted();
            NamespaceMetadata?.InvalidateImportedDirectory();
        }
        _nodeSetCatalog?.ReleaseInstance(removed);
        foreach (var reference in _references[id])
            RemoveUnpairedReference(reference.TargetId, new UaReference(reference.ReferenceTypeId, reference.IsForward, id));
        _references.Remove(id);
        _remoteReferences?.Remove(id);
        return true;
    }

    /// <summary>普通实例删除只退役自身索引，类型节点或整批删除才扫描可能指向类型的派生关系。</summary>
    private void RemoveDerivedReferencesTo(UaNodeId id, HashSet<UaNodeId>? removed, bool targets, NodeClass? nodeClass = null)
    {
        if (removed == null)
        {
            RemoveTypeIndex(ref _typeParents, _sharedTypeParents, id);
            RemoveTypeIndex(ref _referenceParents, _sharedReferenceParents, id);
            RemoveTypeIndex(ref _encodingTypes, _sharedEncodingTypes, id);
        }
        else
            foreach (var removedId in removed)
            {
                RemoveTypeIndex(ref _typeParents, _sharedTypeParents, removedId);
                RemoveTypeIndex(ref _referenceParents, _sharedReferenceParents, removedId);
                RemoveTypeIndex(ref _encodingTypes, _sharedEncodingTypes, removedId);
            }
        if (nodeClass is null or NodeClass.DataType or NodeClass.ObjectType or NodeClass.VariableType)
            foreach (var child in _typeParents)
                if (removed == null ? child.Value == id : removed.Contains(child.Value))
                    RemoveTypeIndex(ref _typeParents, _sharedTypeParents, child.Key);
        if (nodeClass is null or NodeClass.ReferenceType)
            foreach (var child in _referenceParents)
                if (removed == null ? child.Value == id : removed.Contains(child.Value))
                    RemoveTypeIndex(ref _referenceParents, _sharedReferenceParents, child.Key);
        if (nodeClass is null or NodeClass.DataType)
            foreach (var encoding in _encodingTypes)
                if (removed == null ? encoding.Value == id : removed.Contains(encoding.Value))
                    RemoveTypeIndex(ref _encodingTypes, _sharedEncodingTypes, encoding.Key);
        if (targets && nodeClass is null or NodeClass.ObjectType or NodeClass.VariableType)
            foreach (var pair in _nodes)
                if (removed == null ? TypeDefinitionOf(pair.Value) == id : removed.Contains(TypeDefinitionOf(pair.Value)))
                    SetTypeDefinition(pair.Value, default);
    }

    /// <summary>
    /// 单向删除仍存在对边时保留索引，不能让浏览图与类型/编码缓存产生相反结论。
    /// </summary>
    private void RetireReferenceIndex(UaNodeId source, UaNodeId reference, UaNodeId target)
    {
        if (reference != UaNodeIds.HasSubtype && reference != UaNodeIds.HasEncoding && reference != UaNodeIds.HasTypeDefinition)
            return;
        if (_references.TryGetValue(source, out var forward) && forward.Contains(new UaReference(reference, true, target))
            || _references.TryGetValue(target, out var inverse) && inverse.Contains(new UaReference(reference, false, source)))
            return;
        if (reference == UaNodeIds.HasSubtype)
        {
            if (_typeParents.TryGetValue(target, out var parent) && parent == source)
                RemoveTypeIndex(ref _typeParents, _sharedTypeParents, target);
            if (_referenceParents.TryGetValue(target, out parent) && parent == source)
                RemoveTypeIndex(ref _referenceParents, _sharedReferenceParents, target);
        }
        if (reference == UaNodeIds.HasEncoding && _encodingTypes.TryGetValue(target, out var type) && type == source)
            RemoveTypeIndex(ref _encodingTypes, _sharedEncodingTypes, target);
        if (reference == UaNodeIds.HasTypeDefinition && _nodes.TryGetValue(source, out var node) && TypeDefinitionOf(node) == target)
            SetTypeDefinition(node, default);
    }

    /// <summary>
    /// 别名指向的目标可以暂时离线或尚未加载；已解析本地目标仍生成正常双向边，未解析目标仅保留正向展开身份。
    /// </summary>
    private uint AddAliasReference(AddReferencesItem request)
    {
        if (!_nodes.TryGetValue(request.SourceNodeId, out var source) || source.NodeClass != NodeClass.Object
            || !IsTypeOf(TypeDefinitionOf(source), UaNodeIds.AliasNameType) || !request.IsForward)
            return UaStatusCodes.BadSourceNodeIdInvalid;
        ValidateReferenceType(request.ReferenceTypeId);
        if (!MatchesReference(request.ReferenceTypeId, UaNodeIds.NonHierarchicalReferences, true)
            || request.ReferenceTypeId == UaNodeIds.HasTypeDefinition || request.ReferenceTypeId == UaNodeIds.HasEncoding
            || request.ReferenceTypeId == UaNodeIds.HasModellingRule)
            return UaStatusCodes.BadReferenceTypeIdInvalid;
        if (request.TargetNodeId.ServerIndex != 0
            || !string.IsNullOrEmpty(request.TargetServerUri) && request.TargetServerUri != _serverUris[0])
            return AddRemoteReference(request);
        UaNodeId local = default;
        try { local = LocalId(request.TargetNodeId, UaStatusCodes.BadTargetNodeIdInvalid); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadTargetNodeIdInvalid) { }
        if (!local.IsNull && _nodes.ContainsKey(local)) return AddReference(request);
        var target = request.TargetNodeId;
        if (target.NodeId.IsNull && string.IsNullOrEmpty(target.NamespaceUri)) return UaStatusCodes.BadTargetNodeIdInvalid;
        _remoteReferences ??= new();
        if (!_remoteReferences.TryGetValue(request.SourceNodeId, out var references))
        {
            references = new(); _remoteReferences.Add(request.SourceNodeId, references);
        }
        if (IndexOfRemoteReference(references, request.ReferenceTypeId, true, target) >= 0)
            return UaStatusCodes.BadDuplicateReferenceNotAllowed;
        references = WritableRemoteReferences(request.SourceNodeId);
        references.Add(new(request.ReferenceTypeId, true, target, NodeClass.Unspecified));
        RecordSingleModelChange(source, ModelChangeStructureVerbMask.ReferenceAdded);
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 本地拥有的外部边保留完整展开身份，仅本地类型关系禁止跨服务器，不尝试修改远端地址空间。
    /// </summary>
    private uint AddRemoteReference(AddReferencesItem request)
    {
        if (request.TargetNodeClass is not (NodeClass.Unspecified or NodeClass.Object or NodeClass.Variable or NodeClass.Method
            or NodeClass.ObjectType or NodeClass.VariableType or NodeClass.ReferenceType or NodeClass.DataType or NodeClass.View))
            return UaStatusCodes.BadNodeClassInvalid;
        if (request.ReferenceTypeId == UaNodeIds.HasTypeDefinition || request.ReferenceTypeId == UaNodeIds.HasEncoding
            || request.ReferenceTypeId == UaNodeIds.HasModellingRule || MatchesReference(request.ReferenceTypeId, UaNodeIds.HasSubtype, true))
            return UaStatusCodes.BadReferenceLocalOnly;
        if (request.TargetNodeClass != NodeClass.Unspecified && !AllowsReference(request.ReferenceTypeId,
            request.IsForward ? _nodes[request.SourceNodeId].NodeClass : request.TargetNodeClass,
            request.IsForward ? request.TargetNodeClass : _nodes[request.SourceNodeId].NodeClass))
            return UaStatusCodes.BadReferenceNotAllowed;
        var target = request.TargetNodeId;
        if (target.NodeId.IsNull && string.IsNullOrEmpty(target.NamespaceUri))
            return UaStatusCodes.BadTargetNodeIdInvalid;
        var index = target.ServerIndex;
        if (!string.IsNullOrEmpty(request.TargetServerUri))
        {
            var known = _serverUris.IndexOf(request.TargetServerUri);
            if (index != 0 && (index >= _serverUris.Count || _serverUris[(int)index] != request.TargetServerUri))
                return UaStatusCodes.BadTargetNodeIdInvalid;
            if (known < 0)
            {
                known = checked((int)RegisterServerUri(request.TargetServerUri));
            }
            index = (uint)known;
        }
        else if (index == 0 || index >= _serverUris.Count)
            return UaStatusCodes.BadTargetNodeIdInvalid;
        target = target with { ServerIndex = index };
        _remoteReferences ??= new Dictionary<UaNodeId, List<UaRemoteReference>>();
        if (!_remoteReferences.TryGetValue(request.SourceNodeId, out var references))
        {
            references = new List<UaRemoteReference>();
            _remoteReferences.Add(request.SourceNodeId, references);
        }
        if (IndexOfRemoteReference(references, request.ReferenceTypeId, request.IsForward, target) >= 0)
            return UaStatusCodes.BadDuplicateReferenceNotAllowed;
        references = WritableRemoteReferences(request.SourceNodeId);
        references.Add(new UaRemoteReference(request.ReferenceTypeId, request.IsForward, target, request.TargetNodeClass));
        AdvanceNodeVersion(request.SourceNodeId);
        RecordSingleModelChange(_nodes[request.SourceNodeId], ModelChangeStructureVerbMask.ReferenceAdded);
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 一次安装方法、参数属性和可选描述，所有身份检查完成后才发布模型及双向引用。
    /// </summary>
    public void AddMethod(UaNodeId objectId, UaNode methodNode, UaNodeId inputArgumentsId = default,
        UaNodeId outputArgumentsId = default, UaNodeId[]? optionalInputDescriptionIds = null)
    {
        ArgumentNullException.ThrowIfNull(methodNode);
        if (methodNode.NodeClass != NodeClass.Method || methodNode.Method is not { } method)
        {
            throw new ArgumentException("A bound UA Method node is required.", nameof(methodNode));
        }

        if (method.InputCount != 0 && inputArgumentsId.IsNull || method.OutputCount != 0 && outputArgumentsId.IsNull
            || (optionalInputDescriptionIds?.Length ?? 0) != method.OptionalInputCount)
        {
            throw new ArgumentException("UA method argument metadata requires distinct node identifiers.");
        }

        var nodes = new List<UaNode>(3 + method.OptionalInputCount) { methodNode };
        if (!inputArgumentsId.IsNull)
        {
            nodes.Add(method.CreateArgumentsNode(inputArgumentsId, true));
        }

        if (!outputArgumentsId.IsNull)
        {
            nodes.Add(method.CreateArgumentsNode(outputArgumentsId, false));
        }

        var optionalIds = optionalInputDescriptionIds?.AsSpan().ToArray() ?? Array.Empty<UaNodeId>();
        for (var index = 0; index < optionalIds.Length; index++)
        {
            nodes.Add(method.CreateOptionalInputNode(optionalIds[index], index));
        }

        lock (_modelGate)
        {
            if (!_nodes.TryGetValue(objectId, out var owner) || owner.NodeClass is not (NodeClass.Object or NodeClass.ObjectType))
            {
                throw new UaException(UaStatusCodes.BadNodeIdInvalid, "UA method owner must be an existing Object or ObjectType.");
            }

            HashSet<UaNodeId>? identities = nodes.Count > LinearMethodIdentityLimit ? new(nodes.Count) : null;
            for (var index = 0; index < nodes.Count; index++)
            {
                var node = nodes[index];
                if (node.NodeId.NamespaceIndex >= _namespaces.Count)
                {
                    throw new ArgumentException("Method metadata namespace is not registered.");
                }

                if (_nodes.ContainsKey(node.NodeId) || identities != null && !identities.Add(node.NodeId))
                {
                    throw new UaException(UaStatusCodes.BadNodeIdExists, "UA method or metadata identifier already exists.");
                }
                for (var previous = 0; identities == null && previous < index; previous++)
                    if (nodes[previous].NodeId == node.NodeId)
                        throw new UaException(UaStatusCodes.BadNodeIdExists, "UA method or metadata identifier already exists.");
            }

            var indexBuilder = _nodes.Clone();
            foreach (var node in nodes)
            {
                indexBuilder.Add(node.NodeId, node);
                _references.Add(node.NodeId, new());
            }
            Volatile.Write(ref _nodes, indexBuilder);

            AddReference(objectId, UaNodeIds.HasComponent, methodNode.NodeId);
            if (!inputArgumentsId.IsNull)
            {
                AddReference(methodNode.NodeId, UaNodeIds.HasProperty, inputArgumentsId);
            }

            if (!outputArgumentsId.IsNull)
            {
                AddReference(methodNode.NodeId, UaNodeIds.HasProperty, outputArgumentsId);
            }

            foreach (var nodeId in optionalIds)
            {
                AddReference(methodNode.NodeId, UaNodeIds.HasOptionalInputArgumentDescription, nodeId);
            }
        }
    }

    /// <summary>
    /// 按对象上的组件关系或类型继承解析方法，释放模型锁后才执行业务回调。
    /// </summary>
    public ValueTask<CallMethodResult> CallAsync(CallMethodRequest request, CancellationToken cancellationToken = default)
        => CallAuthorizedAsync(request, null, cancellationToken);

    /// <summary>
    /// 对象关系与实际方法节点在同一模型锁中解析并授权，释放模型锁后才向业务交付认证主体。
    /// </summary>
    internal ValueTask<CallMethodResult> CallAuthorizedAsync(CallMethodRequest request, UaAuthorizationContext? authorization, CancellationToken cancellationToken,
        UaNodeId sessionId = default, string? clientName = null, string? auditEntryId = null, UaDeferredResponse? deferredResponse = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        UaMethod? method = null;
        UaNode? target = null;
        lock (_modelGate)
        {
            if (!_nodes.TryGetValue(request.ObjectId, out var owner))
            {
                return ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNodeIdUnknown });
            }

            if (owner.NodeClass is not (NodeClass.Object or NodeClass.ObjectType))
            {
                return ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNodeIdInvalid });
            }

            if (_nodes.TryGetValue(request.MethodId, out var node) && node.NodeClass == NodeClass.Method
                && HasMethod(owner, node.NodeId))
            {
                target = ResolveMethodTarget(owner, node);
                if (target == null) return ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadMethodInvalid });
                var status = authorization?.Check(target, PermissionType.Call) ?? UaStatusCodes.Good;
                if (status != UaStatusCodes.Good) return ValueTask.FromResult(new CallMethodResult { StatusCode = status });
                method = target.Method;
                if (method == null)
                {
                    return ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable });
                }
            }
        }

        if (method == null)
        {
            return ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadMethodInvalid });
        }

        var pending = method.InvokeAsync(this, new UaMethodContext
        {
            ObjectId = request.ObjectId,
            MethodId = target!.NodeId,
            User = authorization?.User,
            Authorization = authorization,
            SessionId = sessionId,
            ClientName = clientName,
            AuditEntryId = auditEntryId,
            DeferredResponse = deferredResponse,
            InputArguments = request.InputArguments ?? Array.Empty<UaVariant>()
        }, cancellationToken);
        return authorization == null ? pending : CompleteAuthorizedCallAsync(pending, target, authorization);
    }

    /// <summary>
    /// 已持有模型锁时优先采用对象直接引用的目标，否则按限定名称解析实例覆盖；歧义不允许回退到较宽权限的声明。
    /// </summary>
    private UaNode? ResolveMethodTarget(UaNode owner, UaNode declaration)
    {
        if (owner.NodeClass != NodeClass.Object || !_references.TryGetValue(owner.NodeId, out var references)) return declaration;
        foreach (var reference in references)
            if (reference.IsForward && reference.TargetId == declaration.NodeId
                && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasComponent, true)) return declaration;
        UaNode? target = null;
        foreach (var reference in references)
            if (reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasComponent, true)
                && _nodes.TryGetValue(reference.TargetId, out var candidate) && candidate.NodeClass == NodeClass.Method
                && candidate.BrowseName == declaration.BrowseName)
            {
                if (target != null && !ReferenceEquals(target, candidate)) return null;
                target = candidate;
            }
        return target ?? declaration;
    }

    /// <summary>
    /// 业务等待结束后复查实际执行节点与原认证上下文，不能通过类型声明的权限返回实例方法的迟到正文。
    /// </summary>
    private static async ValueTask<CallMethodResult> CompleteAuthorizedCallAsync(ValueTask<CallMethodResult> pending,
        UaNode target, UaAuthorizationContext authorization)
    {
        var result = await pending.ConfigureAwait(false);
        var status = authorization.Check(target, PermissionType.Call,
            result.StatusCode == UaStatusCodes.Good && target.Method?.RemovesOwnNode == true);
        return status == UaStatusCodes.Good ? result : new CallMethodResult { StatusCode = status };
    }

    /// <summary>
    /// 方法只能经 HasComponent 或其子类调用，实例同时继承类型和基类型声明的方法。
    /// </summary>
    private bool HasMethod(UaNode owner, UaNodeId methodId)
    {
        var current = owner.NodeId;
        for (var depth = 0; depth < 1000; depth++)
        {
            if (_references.TryGetValue(current, out var references))
            {
                foreach (var reference in references)
                {
                    if (reference.IsForward && reference.TargetId == methodId
                        && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasComponent, true))
                    {
                        return true;
                    }
                }
            }

            if (current == owner.NodeId && owner.NodeClass == NodeClass.Object && !owner.TypeDefinition.IsNull)
            {
                current = owner.TypeDefinition;
            }
            else if (!_typeParents.TryGetValue(current, out current))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// 查找节点，不构造额外缓存副本。
    /// </summary>
    public bool TryGetNode(UaNodeId nodeId, out UaNode? node)
    {
        lock (_nodeLookupGate) return Volatile.Read(ref _nodes).TryGetValue(nodeId, out node);
    }

    /// <summary>
    /// 原位更新仍属于本地址空间的节点声明和可选当前值；失败保留原状态，成功保留节点及现有监控项。
    /// 元数据不受客户端 WriteMask 限制，数组和当前值取得独占副本，null 当前值参数表示保持原值。
    /// </summary>
    public uint UpdateMetadata(UaNode node, UaNodeMetadataUpdate update, UaDataValue? value = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        cancellationToken.ThrowIfCancellationRequested();
        update = update.ArrayDimensions == null ? update : update with { ArrayDimensions = update.ArrayDimensions.AsSpan().ToArray() };
        if (value is { } replacement)
        {
            if (!HasValidDataValue(replacement, 0)) return UaStatusCodes.BadTypeMismatch;
            value = UaValueOperations.Clone(replacement);
        }
        lock (_updateGate)
        {
            UaModelChangeSet? changes = null;
            lock (_modelGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_nodes.TryGetValue(node.NodeId, out var current) || !ReferenceEquals(node, current))
                    return UaStatusCodes.BadNodeIdUnknown;
                var version = checked(_modelVersion + 1);
                var status = node.UpdateMetadata(update, value, this, cancellationToken, out var changed, out var declarationChanged);
                if (status != UaStatusCodes.Good) return status;
                if (changed)
                {
                    _browseSnapshots?.Invalidate(node.NodeId, node.NodeClass == NodeClass.ReferenceType);
                    changes = new UaModelChangeSet(version, declarationChanged
                        ? Array.AsReadOnly(new[] { new UaModelChange(node.NodeId, TypeDefinitionOf(node), ModelChangeStructureVerbMask.DataTypeChanged) })
                        : Array.Empty<UaModelChange>());
                    if (declarationChanged) AdvanceNodeVersion(node.NodeId);
                    Interlocked.Increment(ref _modelMutationStamp);
                    Volatile.Write(ref _modelVersion, version);
                }
            }
            if (changes != null) ModelChanged?.Invoke(changes);
            return UaStatusCodes.Good;
        }
    }

    /// <summary>
    /// 单项节点管理按统一锁顺序包住完整操作，暂存图仅由外层事务发布，不能再次产生中间批次。
    /// </summary>
    private UaSingleModelMutation BeginSingleModelChange()
    {
        if (_originalNodes != null) return default;
        Monitor.Enter(_updateGate);
        try
        {
            Monitor.Enter(_modelGate);
            try
            {
                var root = !_singleChangeActive;
                if (root)
                {
                    _singleChangeVersion = checked(_modelVersion + 1);
                    _singleChangeActive = true;
                }
                return new UaSingleModelMutation(this, root);
            }
            catch
            {
                Monitor.Exit(_modelGate);
                throw;
            }
        }
        catch
        {
            Monitor.Exit(_updateGate);
            throw;
        }
    }

    /// <summary>
    /// 底层只记录真实成功的变化，新增或删除节点的明细取代其同批引用动词。
    /// </summary>
    private void RecordSingleModelChange(UaNode node, ModelChangeStructureVerbMask verb)
    {
        _browseSnapshots?.Invalidate(node.NodeId, node.NodeClass == NodeClass.ReferenceType);
        _eventNotifiers?.Clear();
        _cachedEventNotifierCount = 0;
        Interlocked.Increment(ref _modelMutationStamp);
        if (_stagedAffected != null)
        {
            _stagedAffected.TryGetValue(node.NodeId, out var recorded);
            _stagedAffected[node.NodeId] = recorded | verb;
        }
        if (!_singleChangeActive || _singleChangeOverflow) return;
        _singleChanges ??= new();
        if (_singleChanges.TryGetValue(node.NodeId, out var previous))
        {
            if ((previous.Verb & (ModelChangeStructureVerbMask.NodeAdded | ModelChangeStructureVerbMask.NodeDeleted)) != 0) return;
            if ((verb & (ModelChangeStructureVerbMask.NodeAdded | ModelChangeStructureVerbMask.NodeDeleted)) == 0) verb |= previous.Verb;
        }
        else if (_singleChanges.Count >= MaximumSingleChangeDetails)
        {
            _singleChangeOverflow = true;
            _singleChanges = null;
            return;
        }
        _singleChanges[node.NodeId] = new UaModelChange(node.NodeId, TypeDefinitionOf(node), verb);
    }

    /// <summary>
    /// 根管理调用确认成功，嵌套操作的完成不能让失败的外层调用发布记录。
    /// </summary>
    internal void CompleteSingleModelChange(bool root)
    {
        if (root) _singleChangeCompleted = true;
    }

    /// <summary>
    /// 成功操作在模型锁内发布代次和可选版本，通知回调只在模型锁外执行，所有异常路径均归还两把锁。
    /// </summary>
    internal void EndSingleModelChange(bool root)
    {
        UaModelChangeSet? committed = null;
        try
        {
            try
            {
                if (root && _singleChangeCompleted && (_singleChangeOverflow || _singleChanges is { Count: > 0 }))
                {
                    IReadOnlyList<UaModelChange> details = Array.Empty<UaModelChange>();
                    if (!_singleChangeOverflow)
                    {
                        var values = new UaModelChange[_singleChanges!.Count];
                        var index = 0;
                        foreach (var change in _singleChanges.Values)
                        {
                            var type = (change.Verb & ModelChangeStructureVerbMask.NodeDeleted) == 0
                                && _nodes.TryGetValue(change.Affected, out var node) ? TypeDefinitionOf(node) : change.AffectedType;
                            values[index++] = change with { AffectedType = type };
                        }
                        details = Array.AsReadOnly(values);
                    }
                    committed = new UaModelChangeSet(_singleChangeVersion, details);
                    if (_singleVersionOwners is { Count: > 0 })
                    {
                        var timestamp = DateTime.UtcNow;
                        foreach (var owner in _singleVersionOwners) FindNodeVersion(owner)?.AdvanceNodeVersion(timestamp);
                    }
                    Volatile.Write(ref _modelVersion, _singleChangeVersion);
                }
            }
            finally
            {
                if (root)
                {
                    _singleChangeActive = _singleChangeCompleted = _singleChangeOverflow = false;
                    if (_singleChanges?.Count > MaximumRetainedSingleChangeCapacity) _singleChanges = null;
                    else _singleChanges?.Clear();
                    if (_singleVersionOwners?.Count > MaximumRetainedSingleChangeCapacity) _singleVersionOwners = null;
                    else _singleVersionOwners?.Clear();
                }
                Monitor.Exit(_modelGate);
            }
            if (committed != null) ModelChanged?.Invoke(committed);
        }
        finally
        {
            Monitor.Exit(_updateGate);
        }
    }

    /// <summary>
    /// 模型属性及事件通知能力与路径、类型和引用解析共用模型锁；普通数值写保留节点级并发与现有类型查询路径。
    /// </summary>
    internal uint WriteAttribute(WriteValue request, DateTime timestamp, UaAuthorizationContext? authorization)
    {
        if (request.AttributeId == UaAttributeIds.DisplayName)
        {
            lock (_modelGate)
            {
                if (!_nodes.TryGetValue(request.NodeId, out var node)) return UaStatusCodes.BadNodeIdUnknown;
                var status = node.WriteAttribute(request, timestamp, this, authorization);
                if (status == UaStatusCodes.Good) _browseSnapshots?.Invalidate(node.NodeId, false);
                return status;
            }
        }
        if (request.AttributeId is UaAttributeIds.BrowseName or UaAttributeIds.IsAbstract or UaAttributeIds.EventNotifier
            or UaAttributeIds.DataType or UaAttributeIds.ValueRank or UaAttributeIds.ArrayDimensions or UaAttributeIds.DataTypeDefinition)
        {
            lock (_updateGate)
            {
                UaModelChangeSet changes;
                lock (_modelGate)
                {
                    if (!_nodes.TryGetValue(request.NodeId, out var node)) return UaStatusCodes.BadNodeIdUnknown;
                    var versionProperty = request.AttributeId is UaAttributeIds.DataType or UaAttributeIds.ValueRank
                        or UaAttributeIds.ArrayDimensions or UaAttributeIds.DataTypeDefinition ? FindNodeVersion(node.NodeId) : null;
                    var previous = versionProperty == null ? default : node.Read(request.AttributeId).Value;
                    var status = node.WriteAttribute(request, timestamp, this, authorization);
                    if (status != UaStatusCodes.Good) return status;
                    _browseSnapshots?.Invalidate(node.NodeId, node.NodeClass == NodeClass.ReferenceType);
                    var version = checked(_modelVersion + 1);
                    var verb = request.AttributeId is UaAttributeIds.DataType or UaAttributeIds.ValueRank
                        or UaAttributeIds.ArrayDimensions or UaAttributeIds.DataTypeDefinition
                        ? ModelChangeStructureVerbMask.DataTypeChanged : default;
                    changes = new UaModelChangeSet(version, verb == default ? Array.Empty<UaModelChange>()
                        : Array.AsReadOnly(new[] { new UaModelChange(node.NodeId, TypeDefinitionOf(node), verb) }));
                    if (versionProperty != null && previous is { } before && node.Read(request.AttributeId).Value is { } after
                        && !UaValueOperations.ContentEquals(before, after)) versionProperty.AdvanceNodeVersion(timestamp);
                    Volatile.Write(ref _modelVersion, version);
                }
                ModelChanged?.Invoke(changes);
                return UaStatusCodes.Good;
            }
        }
        if (!TryGetNode(request.NodeId, out var target)) return UaStatusCodes.BadNodeIdUnknown;
        return request.AttributeId == UaAttributeIds.Value && target!.BrowseName == NodeVersionName
            ? WriteNodeVersion(request, timestamp, authorization) : target!.WriteAttribute(request, timestamp, this, authorization);
    }

    /// <summary>异步变量仅在本次请求命中委托时挂起，普通值与模型属性保留原同步写入和模型事件路径。</summary>
    internal ValueTask<uint> WriteAttributeAsync(WriteValue request, DateTime timestamp, UaAuthorizationContext? authorization,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.AttributeId != UaAttributeIds.Value)
            return ValueTask.FromResult(WriteAttribute(request, timestamp, authorization));
        if (!TryGetNode(request.NodeId, out var target)) return ValueTask.FromResult(UaStatusCodes.BadNodeIdUnknown);
        if (target!.HasAsyncValueWriter) return target.WriteValueAsync(request, timestamp, this, authorization, cancellationToken);
        return ValueTask.FromResult(target.BrowseName == NodeVersionName ? WriteNodeVersion(request, timestamp, authorization)
            : target.WriteAttribute(request, timestamp, this, authorization));
    }

    /// <summary>业务启动和返回后共用原节点身份、声明及动态授权检查，模型锁只覆盖本地验证。</summary>
    internal uint CheckValueWriteTarget(UaNode target, IUaNodeState? metadata, UaDataValue value, UaNumericRange? range,
        UaAuthorizationContext? authorization, CancellationToken cancellationToken)
    {
        lock (_modelGate)
            return ValidateValueWriteTarget(target, metadata, value, range, authorization, cancellationToken);
    }

    /// <summary>已成功完成的业务值在同一模型锁中重新验证并提交，删除或同编号替换不能接收迟到写入。</summary>
    internal uint CommitValueWrite(UaNode target, IUaNodeState? metadata, UaDataValue value, DateTime timestamp, UaNumericRange? range,
        UaAuthorizationContext? authorization, CancellationToken cancellationToken)
    {
        lock (_updateGate)
        {
            UaModelChangeSet? changes = null;
            uint status;
            lock (_modelGate)
            {
                status = ValidateValueWriteTarget(target, metadata, value, range, authorization, cancellationToken);
                if (status != UaStatusCodes.Good) return status;
                var ownedVersion = IsNodeVersionProperty(target) && _references.TryGetValue(target.NodeId, out var references)
                    && references.Exists(reference => !reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasProperty, true)
                        && _nodes.ContainsKey(reference.TargetId));
                var version = ownedVersion ? checked(_modelVersion + 1) : _modelVersion;
                status = target.TryCommitValue(value, timestamp, range, metadata, false, cancellationToken) ?? UaStatusCodes.BadInvalidState;
                if (status == UaStatusCodes.Good && ownedVersion)
                {
                    Volatile.Write(ref _modelVersion, version);
                    changes = new UaModelChangeSet(version, Array.Empty<UaModelChange>());
                }
            }
            if (changes != null) ModelChanged?.Invoke(changes);
            return status;
        }
    }

    /// <summary>持有模型锁时检查固定对象与当前类型规则，回调返回后的提交不会借用新节点或旧授权。</summary>
    private uint ValidateValueWriteTarget(UaNode target, IUaNodeState? metadata, UaDataValue value, UaNumericRange? range,
        UaAuthorizationContext? authorization, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_nodes.TryGetValue(target.NodeId, out var current) || !ReferenceEquals(current, target) || target.IsDeleted)
            return UaStatusCodes.BadNodeIdUnknown;
        if (!target.HasValueWriteSnapshot(metadata)) return UaStatusCodes.BadInvalidState;
        var status = authorization?.Check(target, PermissionType.Write) ?? UaStatusCodes.Good;
        return status == UaStatusCodes.Good ? target.ValidateValueWrite(value, metadata, range, this) : status;
    }

    /// <summary>
    /// 按当前有序正向边寻找标准标量String属性，不缓存节点实例，移除、改名或声明变化立即生效。
    /// </summary>
    private UaNode? FindNodeVersion(UaNodeId owner)
    {
        if (!_references.TryGetValue(owner, out var references)) return null;
        if (references.ForwardIndex is { } forward)
        {
            UaNode? first = null;
            var firstOrder = long.MaxValue;
            foreach (var group in forward)
            {
                if (!MatchesReference(group.Key, UaNodeIds.HasProperty, true)) continue;
                for (var index = 0; index < group.Value.Count; index++)
                {
                    var order = group.Value[index];
                    if (order >= firstOrder) break;
                    if (!_nodes.TryGetValue(references.At(order).TargetId, out var property) || !IsNodeVersionProperty(property)) continue;
                    first = property;
                    firstOrder = order;
                    break;
                }
            }
            return first;
        }
        foreach (var reference in references)
            if (reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasProperty, true)
                && _nodes.TryGetValue(reference.TargetId, out var property) && IsNodeVersionProperty(property)) return property;
        return null;
    }

    /// <summary>
    /// 标准身份、节点类别、声明秩和属性类型共同决定版本语义，错误形状不改写为标量版本。
    /// </summary>
    private bool IsNodeVersionProperty(UaNode node) => node.BrowseName == NodeVersionName && node.NodeClass == NodeClass.Variable
        && node.ValueRank == UaValueRanks.Scalar && IsTypeOf(node.DataType, UaNodeIds.String)
        && IsTypeOf(TypeDefinitionOf(node), UaNodeIds.PropertyType);

    /// <summary>
    /// 暂存图只计算结构差异，必须等完整提交后才允许更新共享属性；普通无版本节点不建立额外目录。
    /// </summary>
    private void AdvanceNodeVersion(UaNodeId owner, DateTime? timestamp = null)
    {
        if (_originalNodes == null && FindNodeVersion(owner) is { } property)
        {
            if (_singleChangeActive) (_singleVersionOwners ??= new()).Add(owner);
            else property.AdvanceNodeVersion(timestamp ?? DateTime.UtcNow);
        }
    }

    /// <summary>
    /// 外部写版本保留实际输入并报告一次基础刷新；权限或类型失败不推进代次，也不排队模型事件。
    /// </summary>
    private uint WriteNodeVersion(WriteValue request, DateTime timestamp, UaAuthorizationContext? authorization)
    {
        lock (_updateGate)
        {
            UaModelChangeSet? changes = null;
            lock (_modelGate)
            {
                if (!_nodes.TryGetValue(request.NodeId, out var node)) return UaStatusCodes.BadNodeIdUnknown;
                var owned = IsNodeVersionProperty(node) && _references.TryGetValue(node.NodeId, out var references)
                    && references.Exists(reference => !reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HasProperty, true)
                        && _nodes.ContainsKey(reference.TargetId));
                var version = owned ? checked(_modelVersion + 1) : _modelVersion;
                var status = node.WriteAttribute(request, timestamp, this, authorization);
                if (status != UaStatusCodes.Good) return status;
                if (owned)
                {
                    Volatile.Write(ref _modelVersion, version);
                    changes = new UaModelChangeSet(version, Array.Empty<UaModelChange>());
                }
            }
            if (changes != null) ModelChanged?.Invoke(changes);
            return UaStatusCodes.Good;
        }
    }

    /// <summary>
    /// 限定名称仅使用已登记命名空间，空名称不能成为不可解析的浏览路径。
    /// </summary>
    internal bool IsValidBrowseName(UaQualifiedName name)
    {
        lock (_modelGate)
            return !string.IsNullOrEmpty(name.Name) && name.NamespaceIndex < _namespaces.Count;
    }

    /// <summary>
    /// 模型锁内校验变量当前值、父声明及全部保留消费者，节点锁只保护本次被改节点的值快照。
    /// </summary>
    internal uint ValidateVariableDeclaration(UaNode node, UaNodeId dataType, int rank, uint[]? dimensions, UaVariant? current)
    {
        if (!_nodes.TryGetValue(dataType, out var type) || type.NodeClass != NodeClass.DataType) return UaStatusCodes.BadTypeMismatch;
        if (rank < UaValueRanks.ScalarOrOneDimension || rank > UaEncodingLimits.Default.MaxDepth) return UaStatusCodes.BadOutOfRange;
        if (dimensions is { Length: > 0 } && (rank < 1 || dimensions.Length != rank)) return UaStatusCodes.BadTypeMismatch;
        var inheritedId = node.NodeClass == NodeClass.Variable ? TypeDefinitionOf(node)
            : _typeParents.TryGetValue(node.NodeId, out var parent) ? parent : default;
        if (_nodes.TryGetValue(inheritedId, out var inherited)
            && !DeclarationNarrows(dataType, rank, dimensions, inherited.DataType, inherited.ValueRank, inherited.DimensionLimits))
            return UaStatusCodes.BadTypeMismatch;
        if (current is { } value && !MatchesValue(value, dataType, rank, dimensions, 0)) return UaStatusCodes.BadTypeMismatch;
        if (node.NodeClass == NodeClass.VariableType)
            foreach (var candidate in _nodes.Values)
            {
                if (ReferenceEquals(candidate, node) || candidate.NodeClass is not (NodeClass.Variable or NodeClass.VariableType)) continue;
                var depends = candidate.NodeClass == NodeClass.Variable ? IsTypeOf(TypeDefinitionOf(candidate), node.NodeId)
                    : IsTypeOf(candidate.NodeId, node.NodeId);
                if (depends && !DeclarationNarrows(candidate.DataType, candidate.ValueRank, candidate.DimensionLimits, dataType, rank, dimensions))
                    return UaStatusCodes.BadTypeMismatch;
            }
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 子声明只可收紧类型、秩和每维上限；未指定的维度不能越过固定父上限。
    /// </summary>
    internal bool DeclarationNarrows(UaNodeId dataType, int rank, uint[]? dimensions, UaNodeId parentType, int parentRank, uint[]? parentDimensions)
    {
        if (!IsTypeOf(dataType, parentType)) return false;
        var validRank = parentRank switch
        {
            UaValueRanks.Any => true,
            UaValueRanks.ScalarOrOneDimension => rank is UaValueRanks.ScalarOrOneDimension or UaValueRanks.Scalar or UaValueRanks.OneDimension,
            UaValueRanks.OneOrMoreDimensions => rank >= UaValueRanks.OneOrMoreDimensions,
            _ => rank == parentRank
        };
        if (!validRank) return false;
        if (parentDimensions is { Length: > 0 })
            for (var index = 0; index < parentDimensions.Length; index++)
                if (parentDimensions[index] != 0 && (dimensions == null || index >= dimensions.Length
                    || dimensions[index] == 0 || dimensions[index] > parentDimensions[index])) return false;
        return true;
    }

    /// <summary>
    /// 类型定义保持父链、标准种类和真实编码身份一致，非法正文或清除具体结构的必需定义均不提交。
    /// </summary>
    internal uint ValidateDataTypeDefinition(UaNode node, IUaEncodable? definition, bool? isAbstract = null)
    {
        var abstractType = isAbstract ?? node.IsAbstract;
        var optionSet = IsTypeOf(node.NodeId, new UaNodeId(UaDataTypeIds.OptionSet));
        var enumerationType = IsTypeOf(node.NodeId, UaNodeIds.Enumeration);
        var requiresEnum = enumerationType || optionSet;
        var requiresStructure = !requiresEnum && IsTypeOf(node.NodeId, UaNodeIds.Structure);
        var integerOptionWidth = StorageType(node.NodeId) switch
        {
            UaNodeIdValues.Byte => sizeof(byte) * 8,
            UaNodeIdValues.UInt16 => sizeof(ushort) * 8,
            UaNodeIdValues.UInt32 => sizeof(uint) * 8,
            UaNodeIdValues.UInt64 => sizeof(ulong) * 8,
            _ => 0
        };
        if (definition == null)
        {
            if (!abstractType && (requiresEnum || requiresStructure)) return UaStatusCodes.BadTypeMismatch;
            foreach (var pair in _typeParents)
                if (pair.Value == node.NodeId && _nodes.TryGetValue(pair.Key, out var child) && ReadDefinition(child) != null)
                    return UaStatusCodes.BadTypeMismatch;
            return UaStatusCodes.Good;
        }
        if (requiresEnum && definition is not EnumDefinition || requiresStructure && definition is not StructureDefinition)
            return UaStatusCodes.BadTypeMismatch;
        if (definition is StructureDefinition && !requiresStructure
            || definition is EnumDefinition && !requiresEnum && integerOptionWidth == 0) return UaStatusCodes.BadTypeMismatch;
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (definition is StructureDefinition structure)
        {
            if ((uint)structure.StructureType > (uint)StructureType.UnionWithSubtypedValues
                || TryGetTypeParent(node.NodeId, out var parent) && structure.BaseDataType != parent)
                return UaStatusCodes.BadTypeMismatch;
            if (!abstractType && structure.DefaultEncodingId.IsNull
                || !structure.DefaultEncodingId.IsNull && (!TryGetEncodingType(structure.DefaultEncodingId, out var owner) || owner != node.NodeId))
                return UaStatusCodes.BadTypeMismatch;
            var optional = 0;
            foreach (var field in structure.Fields ?? Array.Empty<StructureField>())
            {
                if (field == null || string.IsNullOrEmpty(field.Name) || !names.Add(field.Name)
                    || !_nodes.TryGetValue(field.DataType, out var fieldType) || fieldType.NodeClass != NodeClass.DataType
                    || field.ValueRank != UaValueRanks.Scalar && (field.ValueRank < UaValueRanks.OneDimension || field.ValueRank > MaximumStructureFieldRank)
                    || field.ArrayDimensions is { Length: > 0 } && (field.ValueRank < 1 || field.ArrayDimensions.Length != field.ValueRank))
                    return UaStatusCodes.BadTypeMismatch;
                if (field.IsOptional && structure.StructureType is not (StructureType.StructureWithSubtypedValues or StructureType.UnionWithSubtypedValues)
                    && (structure.StructureType != StructureType.StructureWithOptionalFields || ++optional > MaximumOptionalFields))
                    return UaStatusCodes.BadTypeMismatch;
            }
            if (TryGetTypeParent(node.NodeId, out var baseId) && _nodes.TryGetValue(baseId, out var baseNode))
            {
                var inherited = ReadDefinition(baseNode);
                if (inherited is StructureDefinition parentStructure && !StructureExtends(structure, parentStructure)
                    || baseId.NamespaceIndex != 0 && inherited is not StructureDefinition)
                    return UaStatusCodes.BadTypeMismatch;
            }
            foreach (var pair in _typeParents)
                if (pair.Value == node.NodeId && _nodes.TryGetValue(pair.Key, out var child)
                    && ReadDefinition(child) is StructureDefinition derived && !StructureExtends(derived, structure))
                    return UaStatusCodes.BadTypeMismatch;
        }
        else if (definition is EnumDefinition enumeration)
        {
            var bits = optionSet || integerOptionWidth != 0 ? new HashSet<long>() : null;
            var width = optionSet ? (long)int.MaxValue + 1 : integerOptionWidth;
            foreach (var field in enumeration.Fields ?? Array.Empty<EnumField>())
                if (field == null || string.IsNullOrEmpty(field.Name) || !names.Add(field.Name)
                    || enumerationType && (field.Value < int.MinValue || field.Value > int.MaxValue)
                    || bits != null && (field.Value < 0 || field.Value >= width || !bits.Add(field.Value)))
                    return UaStatusCodes.BadTypeMismatch;
        }
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 定义仅在模型改写冷路径解码，节点返回独占正文，不把调用方可变模型对象缓存为服务器状态。
    /// </summary>
    private static IUaEncodable? ReadDefinition(UaNode node)
        => node.Read(UaAttributeIds.DataTypeDefinition).Value?.Value is UaExtensionObject body ? UaMessageEncoding.DecodeExtension(body) : null;

    /// <summary>
    /// 继承前缀的类型、形状和线格式语义必须相同；描述文字不参与布局，空维度与未声明维度等价。
    /// </summary>
    private static bool StructureExtends(StructureDefinition child, StructureDefinition parent)
    {
        var inherited = parent.Fields ?? Array.Empty<StructureField>();
        var fields = child.Fields ?? Array.Empty<StructureField>();
        if (fields.Length < inherited.Length) return false;
        var parentSubtyped = parent.StructureType is StructureType.StructureWithSubtypedValues or StructureType.UnionWithSubtypedValues;
        var childSubtyped = child.StructureType is StructureType.StructureWithSubtypedValues or StructureType.UnionWithSubtypedValues;
        for (var index = 0; index < inherited.Length; index++)
        {
            var expected = inherited[index];
            var actual = fields[index];
            if (expected == null || actual == null || expected.Name != actual.Name || expected.DataType != actual.DataType
                || expected.ValueRank != actual.ValueRank || expected.MaxStringLength != actual.MaxStringLength
                || (parentSubtyped && expected.IsOptional) != (childSubtyped && actual.IsOptional)
                || (parent.StructureType == StructureType.StructureWithOptionalFields && expected.IsOptional)
                    != (child.StructureType == StructureType.StructureWithOptionalFields && actual.IsOptional)
                || !(expected.ArrayDimensions ?? Array.Empty<uint>()).AsSpan().SequenceEqual(actual.ArrayDimensions ?? Array.Empty<uint>()))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 原子添加正反向引用与引用类型父链；重复引用不产生重复浏览结果。
    /// </summary>
    public void AddReference(UaNodeId source, UaNodeId referenceType, UaNodeId target)
    {
        lock (_modelGate)
        {
            if (!_references.TryGetValue(source, out var forward) || !_references.TryGetValue(target, out var reverse))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "UA reference endpoint does not exist.");
            var reference = new UaReference(referenceType, true, target);
            var opposite = new UaReference(referenceType, false, source);
            var addForward = !forward.Contains(reference);
            var addReverse = !reverse.Contains(opposite);
            if (!addForward && !addReverse)
                return;
            if (MatchesReference(referenceType, UaNodeIds.HasEffectDisable, true) || MatchesReference(referenceType, UaNodeIds.HasEffectEnable, true)
                || MatchesReference(referenceType, UaNodeIds.HasEffectSuppressed, true) || MatchesReference(referenceType, UaNodeIds.HasEffectUnsuppressed, true))
            {
                var origin = _nodes[source];
                var destination = _nodes[target];
                if (origin.NodeClass != NodeClass.Object || !IsTypeOf(TypeDefinitionOf(origin), UaNodeIds.TransitionType)
                    || MatchesReference(referenceType, UaNodeIds.HasEffectDisable, true) && destination.NodeClass != NodeClass.Object
                        && (destination.NodeClass != NodeClass.ObjectType || !IsTypeOf(destination.NodeId, UaNodeIds.AlarmConditionType)))
                    throw new UaException(UaStatusCodes.BadReferenceNotAllowed, "Alarm effects require a TransitionType source and a valid alarm target.");
            }
            if (referenceType == UaNodeIds.HasTypeDefinition)
            {
                var origin = _nodes[source];
                var definition = _nodes[target];
                if (!AllowsReference(referenceType, origin.NodeClass, definition.NodeClass) || definition.IsAbstract
                    || !TypeDefinitionOf(origin).IsNull && TypeDefinitionOf(origin) != target)
                    throw new UaException(UaStatusCodes.BadReferenceNotAllowed, "A node can have one concrete type definition of its corresponding node class.");
                SetTypeDefinition(origin, target);
            }
            if (referenceType == UaNodeIds.HasSubtype && _nodes[source].NodeClass == NodeClass.ReferenceType)
            {
                if (_nodes[target].NodeClass != NodeClass.ReferenceType || source == target
                    || MatchesReference(source, target, true)
                    || _referenceParents.TryGetValue(target, out var parent) && parent != source)
                    throw new UaException(UaStatusCodes.BadReferenceNotAllowed, "Invalid reference type inheritance.");
                WritableTypeIndex(ref _referenceParents, _sharedReferenceParents)[target] = source;
            }

            if (referenceType == UaNodeIds.HasSubtype
                && _nodes[source].NodeClass is NodeClass.DataType or NodeClass.ObjectType or NodeClass.VariableType)
            {
                if (_nodes[target].NodeClass != _nodes[source].NodeClass || IsTypeOf(source, target)
                    || _typeParents.TryGetValue(target, out var parent) && parent != source)
                {
                    throw new UaException(UaStatusCodes.BadReferenceNotAllowed, "Invalid UA type inheritance.");
                }

                WritableTypeIndex(ref _typeParents, _sharedTypeParents)[target] = source;
            }

            if (referenceType == UaNodeIds.HasEncoding && _nodes[source].NodeClass == NodeClass.DataType)
            {
                if (_nodes[target].NodeClass != NodeClass.Object
                    || TryGetEncodingType(target, out var dataType) && dataType != source)
                {
                    throw new UaException(UaStatusCodes.BadReferenceNotAllowed, "UA encoding belongs to another data type.");
                }

                WritableTypeIndex(ref _encodingTypes, _sharedEncodingTypes)[target] = source;
            }

            if (addForward || source == target && addReverse) forward = WritableReferences(source);
            if (addReverse) reverse = source == target ? forward : WritableReferences(target);
            if (addForward)
            {
                forward.Add(reference);
            }
            if (addReverse)
            {
                reverse.Add(opposite);
            }
            RemoveUnpairedReference(target, new UaReference(referenceType, true, source));
            RemoveUnpairedReference(source, new UaReference(referenceType, false, target));
            if (addForward || source == target && addReverse) AdvanceNodeVersion(source);
            if (addReverse && source != target) AdvanceNodeVersion(target);
            if (addForward || source == target && addReverse)
                RecordSingleModelChange(_nodes[source], ModelChangeStructureVerbMask.ReferenceAdded);
            if (addReverse && source != target)
                RecordSingleModelChange(_nodes[target], ModelChangeStructureVerbMask.ReferenceAdded);
        }
    }

    /// <summary>
    /// 参数的数组维度表示每维上限；零表示未知，实际秩与底层行优先形状仍需一致。
    /// </summary>
    internal bool MatchesArgument(UaVariant value, Argument argument, int encodingDepth)
    {
        return MatchesValue(value, argument.DataType, argument.ValueRank, argument.ArrayDimensions, encodingDepth);
    }

    /// <summary>
    /// 方法参数、节点初值与协议写入复用同一类型和形状合同，不在写入热路径创建参数 DTO。
    /// </summary>
    internal bool MatchesValue(UaVariant value, UaNodeId dataType, int valueRank, uint[]? dimensions, int encodingDepth)
    {
        if (!HasValidShape(value, encodingDepth))
        {
            return false;
        }

        lock (_modelGate)
        {
            var storage = StorageType(dataType);
            if (value.Type == UaBuiltInType.Null)
            {
                return storage != 0 && (valueRank != UaValueRanks.Scalar
                    || storage is UaNodeIdValues.String or UaNodeIdValues.ByteString or UaNodeIdValues.XmlElement
                        or UaNodeIdValues.NodeId or UaNodeIdValues.ExpandedNodeId or UaNodeIdValues.QualifiedName
                        or UaNodeIdValues.LocalizedText or UaNodeIdValues.Structure or UaNodeIdValues.DataValue
                        or UaNodeIdValues.BaseDataType);
            }

            if (!value.IsArray && value.Type == UaBuiltInType.ByteString && storage == UaNodeIdValues.Byte
                && valueRank is UaValueRanks.OneOrMoreDimensions or UaValueRanks.OneDimension)
            {
                value = new UaVariant(UaBuiltInType.Byte, value.Value, true);
            }

            var rank = value.GetValueRank();
            var validRank = valueRank switch
            {
                UaValueRanks.ScalarOrOneDimension => rank is UaValueRanks.Scalar or UaValueRanks.OneDimension,
                UaValueRanks.Any => true,
                UaValueRanks.Scalar => rank == UaValueRanks.Scalar,
                UaValueRanks.OneOrMoreDimensions => rank > 0,
                _ => rank == valueRank
            };
            if (!validRank)
            {
                return false;
            }

            if (dimensions is { Length: > 0 } limits && value.Value != null)
            {
                if (rank < 1 || limits.Length != rank) return false;
                for (var index = 0; index < limits.Length; index++)
                {
                    var length = value.Dimensions == null ? ((Array)value.Value).Length : value.Dimensions[index];
                    if (limits[index] != 0 && (uint)length > limits[index])
                    {
                        return false;
                    }
                }
            }

            return MatchesDataType(value, dataType, storage);
        }
    }

    /// <summary>
    /// 校验静态存储、矩阵乘积及嵌套正文，业务回调不能把不可编码值带入整个服务响应。
    /// </summary>
    private static bool HasValidShape(UaVariant value, int depth)
    {
        if (depth >= UaEncodingLimits.Default.MaxDepth || !UaVariantCodec.HasValidStorage(value)
            || !UaVariantCodec.HasValidFields(value, UaEncodingLimits.Default))
        {
            return false;
        }

        if (value.Dimensions != null)
        {
            if (value.Dimensions.Length > UaEncodingLimits.Default.MaxDepth)
            {
                return false;
            }

            try
            {
                UaBinaryWriter.ValidateDimensions(value);
            }
            catch (UaException)
            {
                return false;
            }
        }

        if (value.Type == UaBuiltInType.Variant)
        {
            if (value.IsArray)
            {
                foreach (var element in (UaVariant[]?)value.Value ?? Array.Empty<UaVariant>())
                {
                    if (!HasValidShape(element, depth + 1))
                    {
                        return false;
                    }
                }
            }
            else if (!HasValidShape((UaVariant)value.Value!, depth + 1))
            {
                return false;
            }
        }

        if (value.Type == UaBuiltInType.DataValue)
        {
            if (value.IsArray)
            {
                foreach (var element in (UaDataValue[]?)value.Value ?? Array.Empty<UaDataValue>())
                {
                    if (!HasValidDataValue(element, depth + 1))
                    {
                        return false;
                    }
                }
            }
            else if (!HasValidDataValue((UaDataValue)value.Value!, depth + 1))
            {
                return false;
            }
        }

        if (value.Type == UaBuiltInType.ExtensionObject)
        {
            if (value.IsArray)
            {
                foreach (var element in (UaExtensionObject[]?)value.Value ?? Array.Empty<UaExtensionObject>())
                {
                    if (!HasValidExtension(element))
                    {
                        return false;
                    }
                }
            }
            else if (!HasValidExtension((UaExtensionObject)value.Value!))
            {
                return false;
            }
        }

        if (value.Type == UaBuiltInType.DiagnosticInfo)
        {
            if (value.IsArray)
            {
                foreach (var element in (UaDiagnosticInfo?[]?)value.Value ?? Array.Empty<UaDiagnosticInfo?>())
                {
                    if (!HasValidDiagnosticInfo(element, depth + 1))
                    {
                        return false;
                    }
                }
            }
            else if (!HasValidDiagnosticInfo((UaDiagnosticInfo?)value.Value, depth + 1))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 数据值的皮秒依附相应时标，内部 Variant 继续使用同一递归预算。
    /// </summary>
    private static bool HasValidDataValue(UaDataValue value, int depth)
    {
        return value.SourcePicoseconds <= UaDataValue.MaximumPicoseconds && value.ServerPicoseconds <= UaDataValue.MaximumPicoseconds
            && (value.SourcePicoseconds == 0 || value.SourceTimestamp != null)
            && (value.ServerPicoseconds == 0 || value.ServerTimestamp != null)
            && (value.Value == null || HasValidShape(value.Value.Value, depth));
    }

    /// <summary>
    /// 扩展正文的编码标签与存在状态必须一致；未知编码身份仍可原样保留。
    /// </summary>
    private static bool HasValidExtension(UaExtensionObject value)
    {
        return value.Encoding <= 2 && (value.Encoding != 0 || value.Body == null)
            && (!value.EncodingId.IsNull || value.Body == null);
    }

    /// <summary>
    /// 迭代验证诊断链的编码深度，供 Variant 和逐输入诊断共用，避免递归栈溢出。
    /// </summary>
    internal static bool HasValidDiagnosticInfo(UaDiagnosticInfo? value, int depth = 0)
    {
        while (value != null)
        {
            if (depth++ >= UaEncodingLimits.Default.MaxDepth
                || !UaBinaryFieldValidation.IsValid(value.AdditionalInfo, UaEncodingLimits.Default))
            {
                return false;
            }

            value = value.InnerDiagnosticInfo;
        }

        return true;
    }

    /// <summary>
    /// 数值抽象类型按协议标签判断；结构值使用 HasEncoding 与生成注册恢复真实数据类型。
    /// </summary>
    private bool MatchesDataType(UaVariant value, UaNodeId expected, uint storage)
    {
        if (storage == UaNodeIdValues.BaseDataType)
        {
            return true;
        }

        if (value.Type == UaBuiltInType.Variant && value.IsArray)
        {
            foreach (var element in (UaVariant[]?)value.Value ?? Array.Empty<UaVariant>())
            {
                if (element.IsArray || !MatchesDataType(element, expected, storage))
                {
                    return false;
                }
            }

            return true;
        }

        if (storage is UaNodeIdValues.Structure or UaDataTypeIds.Decimal && value.Type == UaBuiltInType.ExtensionObject)
        {
            if (value.IsArray)
            {
                foreach (var element in (UaExtensionObject[]?)value.Value ?? Array.Empty<UaExtensionObject>())
                {
                    if (!MatchesExtension(element, expected))
                    {
                        return false;
                    }
                }

                return true;
            }

            return MatchesExtension((UaExtensionObject)value.Value!, expected);
        }

        return storage switch
        {
            UaNodeIdValues.Number => value.Type is >= UaBuiltInType.SByte and <= UaBuiltInType.Double
                || value.Type == UaBuiltInType.ExtensionObject && MatchesDataType(value, new UaNodeId(UaDataTypeIds.Decimal), UaDataTypeIds.Decimal),
            UaNodeIdValues.Integer => value.Type is UaBuiltInType.SByte or UaBuiltInType.Int16 or UaBuiltInType.Int32 or UaBuiltInType.Int64,
            UaNodeIdValues.UInteger => value.Type is UaBuiltInType.Byte or UaBuiltInType.UInt16 or UaBuiltInType.UInt32 or UaBuiltInType.UInt64,
            UaNodeIdValues.Enumeration => value.Type == UaBuiltInType.Int32,
            _ => storage != 0 && (uint)value.Type == storage
        };
    }

    /// <summary>
    /// 空扩展对象保留空值语义，未知编码只能满足通用 Structure，不能冒充具体结构。
    /// </summary>
    private bool MatchesExtension(UaExtensionObject value, UaNodeId expected)
    {
        if (value.Encoding > UaExtensionObjectEncodings.Xml || value.Encoding == UaExtensionObjectEncodings.None && value.Body != null)
        {
            return false;
        }

        if (value.EncodingId.IsNull)
        {
            return value.Body == null;
        }

        if (value.EncodingId == new UaNodeId(UaDataTypeIds.Decimal))
        {
            if (value.Encoding == UaExtensionObjectEncodings.Binary
                && value.Body is { } body && body.Length - sizeof(short) > UaEncodingLimits.Default.MaxByteStringLength)
            {
                return false;
            }
            try
            {
                UaDecimal.ValidateExtension(value);
            }
            catch (UaException)
            {
                return false;
            }
        }

        return expected == UaNodeIds.Structure
            || TryGetEncodingType(value.EncodingId, out var actual) && IsTypeOf(actual, expected);
    }

    /// <summary>
    /// 优先使用显式自定义编码映射，标准 Binary/XML 编码分别由生成器直接查表。
    /// </summary>
    private bool TryGetEncodingType(UaNodeId encodingId, out UaNodeId dataType)
    {
        if (_encodingTypes.TryGetValue(encodingId, out dataType))
        {
            return true;
        }

        if (encodingId.NamespaceIndex == 0 && encodingId.Kind == 0)
        {
            var standard = UaProtocolCodec.DataTypeForEncoding(encodingId.NumericIdentifier);
            if (standard == 0)
                standard = UaXmlProtocolCodec.DataTypeForXmlEncoding(encodingId.NumericIdentifier);
            if (standard != 0)
            {
                dataType = new UaNodeId(standard);
                return true;
            }
        }

        dataType = default;
        return false;
    }

    /// <summary>
    /// 沿固定父链取得线存储类型，抽象数值和枚举保留各自的匹配规则。
    /// </summary>
    private uint StorageType(UaNodeId dataType)
    {
        for (var depth = 0; depth < 1000; depth++)
        {
            if (dataType.NamespaceIndex == 0 && dataType.Kind == 0
                && (dataType.NumericIdentifier is >= UaNodeIdValues.Boolean and <= UaNodeIdValues.Enumeration
                    || dataType.NumericIdentifier == UaDataTypeIds.Decimal))
            {
                return dataType.NumericIdentifier;
            }

            if (!TryGetTypeParent(dataType, out dataType))
            {
                return 0;
            }
        }

        return 0;
    }

    /// <summary>
    /// 单亲关系在安装时排除环，遍历额外保留深度上限以限制恶意模型成本。
    /// </summary>
    private bool IsTypeOf(UaNodeId actual, UaNodeId expected)
    {
        for (var depth = 0; depth < 1000; depth++)
        {
            if (actual == expected)
            {
                return true;
            }

            if (!TryGetTypeParent(actual, out actual))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// 自定义父链与生成的标准结构父链共用同一查询，内置抽象数值关系由标准编号表达。
    /// </summary>
    private bool TryGetTypeParent(UaNodeId typeId, out UaNodeId parent)
    {
        if (_typeParents.TryGetValue(typeId, out parent))
        {
            return true;
        }

        if (typeId.NamespaceIndex == 0 && typeId.Kind == 0)
        {
            var id = typeId.NumericIdentifier;
            var standard = id switch
            {
                UaNodeIdValues.SByte or UaNodeIdValues.Int16 or UaNodeIdValues.Int32 or UaNodeIdValues.Int64 => UaNodeIdValues.Integer,
                UaNodeIdValues.Byte or UaNodeIdValues.UInt16 or UaNodeIdValues.UInt32 or UaNodeIdValues.UInt64 => UaNodeIdValues.UInteger,
                UaNodeIdValues.Float or UaNodeIdValues.Double or UaNodeIdValues.Integer or UaNodeIdValues.UInteger => UaNodeIdValues.Number,
                UaNodeIdValues.BaseDataType => 0u,
                >= UaNodeIdValues.Boolean and <= UaNodeIdValues.Enumeration => UaNodeIdValues.BaseDataType,
                _ => UaProtocolCodec.ParentDataType(id)
            };
            if (standard != 0)
            {
                parent = new UaNodeId(standard);
                return true;
            }
        }

        parent = default;
        return false;
    }

    /// <summary>
    /// 按方向、引用层级及节点种类过滤，返回只含 ResultMask 指定字段的稳定结果。
    /// </summary>
    public ReferenceDescription[] Browse(BrowseDescription description)
    {
        return Browse(description, (UaViewSnapshot?)null);
    }

    /// <summary>
    /// 按当前视图的层级闭包浏览，未指定视图时仍访问整个地址空间；只支持模型的当前版本。
    /// </summary>
    public ReferenceDescription[] Browse(BrowseDescription description, ViewDescription view)
    {
        return Browse(description, CreateViewSnapshot(view));
    }

    /// <summary>
    /// 每个 Browse 批次只构造一次视图闭包，环和菱形按稳定身份去重，普通浏览不分配闭包。
    /// </summary>
    internal UaViewSnapshot? CreateViewSnapshot(ViewDescription? view)
    {
        if (view == null)
        {
            return null;
        }
        var hasTime = view.Timestamp != DateTime.MinValue;
        if (hasTime && view.ViewVersion != 0)
        {
            throw new UaException(UaStatusCodes.BadViewParameterMismatch, "A view timestamp and version cannot both be specified.");
        }
        if (view.ViewId.IsNull)
        {
            if (hasTime)
            {
                throw new UaException(UaStatusCodes.BadViewTimestampInvalid, "The full address space has no historical view version.");
            }
            if (view.ViewVersion != 0)
            {
                throw new UaException(UaStatusCodes.BadViewVersionInvalid, "The full address space has no numbered view version.");
            }
            return null;
        }
        lock (_modelGate)
        {
            if (!_nodes.TryGetValue(view.ViewId, out var node) || node.NodeClass != NodeClass.View)
            {
                throw new UaException(UaStatusCodes.BadViewIdUnknown, "The requested view does not exist.");
            }
            if (hasTime)
            {
                throw new UaException(UaStatusCodes.BadViewTimestampInvalid, "A historical view snapshot is not available.");
            }
            if (view.ViewVersion != 0)
            {
                throw new UaException(UaStatusCodes.BadViewVersionInvalid, "A numbered view snapshot is not available.");
            }
            var members = new HashSet<UaNodeId> { view.ViewId };
            HashSet<UaExpandedNodeId>? remote = null;
            var pending = new Queue<UaNodeId>();
            pending.Enqueue(view.ViewId);
            while (pending.TryDequeue(out var current))
            {
                if (_references.TryGetValue(current, out var references))
                {
                    foreach (var reference in references)
                    {
                        if (reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HierarchicalReferences, true)
                            && _nodes.ContainsKey(reference.TargetId) && members.Add(reference.TargetId))
                        {
                            pending.Enqueue(reference.TargetId);
                        }
                    }
                }
                if (_remoteReferences != null && _remoteReferences.TryGetValue(current, out var external))
                {
                    foreach (var reference in external)
                    {
                        if (reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HierarchicalReferences, true))
                        {
                            (remote ??= new HashSet<UaExpandedNodeId>()).Add(reference.TargetId);
                        }
                    }
                }
            }
            return new UaViewSnapshot(members, remote);
        }
    }

    /// <summary>
    /// 视图约束与通用筛选共用一次引用遍历，所有返回的本地和远程目标都必须属于同一视图快照。
    /// </summary>
    internal ReferenceDescription[] Browse(BrowseDescription description, UaViewSnapshot? view)
    {
        ArgumentNullException.ThrowIfNull(description);
        if ((uint)description.BrowseDirection > 2)
            throw new UaException(UaStatusCodes.BadBrowseDirectionInvalid, "Invalid UA browse direction.");
        lock (_modelGate)
        {
            if (!_references.TryGetValue(description.NodeId, out var references))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "UA browse node does not exist.");
            if (view != null && !view.Local.Contains(description.NodeId))
            {
                throw new UaException(UaStatusCodes.BadNodeNotInView, "The browse node is not in the selected view.");
            }
            if (!description.ReferenceTypeId.IsNull && (!_nodes.TryGetValue(description.ReferenceTypeId, out var referenceType)
                || referenceType.NodeClass != NodeClass.ReferenceType))
            {
                throw new UaException(UaStatusCodes.BadReferenceTypeIdInvalid, "The browse reference type does not exist.");
            }
            var result = new List<ReferenceDescription>();
            foreach (var reference in references)
            {
                if (!MatchesBrowse(description, view, reference, out var node))
                    continue;
                result.Add(new ReferenceDescription
                {
                    ReferenceTypeId = (description.ResultMask & UaBrowseResultMasks.ReferenceTypeId) != 0 ? reference.ReferenceTypeId : default,
                    IsForward = (description.ResultMask & UaBrowseResultMasks.IsForward) != 0 && reference.IsForward,
                    NodeId = new UaExpandedNodeId(reference.TargetId),
                    NodeClass = (description.ResultMask & UaBrowseResultMasks.NodeClass) != 0 ? node?.NodeClass ?? default : default,
                    BrowseName = (description.ResultMask & UaBrowseResultMasks.BrowseName) != 0 ? node?.BrowseName ?? default : default,
                    DisplayName = (description.ResultMask & UaBrowseResultMasks.DisplayName) != 0 ? node?.DisplayName ?? default : default,
                    TypeDefinition = (description.ResultMask & UaBrowseResultMasks.TypeDefinition) != 0 ? new UaExpandedNodeId(node?.TypeDefinition ?? default) : default
                });
            }
            if (_remoteReferences != null && _remoteReferences.TryGetValue(description.NodeId, out var external))
                foreach (var reference in external)
                {
                    if (!MatchesBrowse(description, view, reference))
                        continue;
                    result.Add(new ReferenceDescription
                    {
                        NodeId = reference.TargetId,
                        ReferenceTypeId = (description.ResultMask & UaBrowseResultMasks.ReferenceTypeId) != 0 ? reference.ReferenceTypeId : default,
                        IsForward = (description.ResultMask & UaBrowseResultMasks.IsForward) != 0 && reference.IsForward,
                        NodeClass = (description.ResultMask & UaBrowseResultMasks.NodeClass) != 0 ? reference.NodeClass : default
                    });
                }
            return result.ToArray();
        }
    }

    /// <summary>分页在同一模型锁内计数并捕获精确容量快照，完整单页仍返回原协议数组。</summary>
    internal UaBrowseSnapshot CaptureBrowse(BrowseDescription description, UaViewSnapshot? view, uint maximum)
    {
        if (maximum == 0) return new UaBrowseSnapshot(Browse(description, view));
        ArgumentNullException.ThrowIfNull(description);
        if ((uint)description.BrowseDirection > 2)
            throw new UaException(UaStatusCodes.BadBrowseDirectionInvalid, "Invalid UA browse direction.");
        lock (_modelGate)
        {
            if (!_references.TryGetValue(description.NodeId, out var references))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "UA browse node does not exist.");
            if (view != null && !view.Local.Contains(description.NodeId))
                throw new UaException(UaStatusCodes.BadNodeNotInView, "The browse node is not in the selected view.");
            if (!description.ReferenceTypeId.IsNull && (!_nodes.TryGetValue(description.ReferenceTypeId, out var referenceType)
                || referenceType.NodeClass != NodeClass.ReferenceType))
                throw new UaException(UaStatusCodes.BadReferenceTypeIdInvalid, "The browse reference type does not exist.");
            if (view == null && _browseSnapshots != null && _browseSnapshots.TryGet(description, maximum, out var cached))
                return cached;
            var localCount = 0;
            foreach (var reference in references)
                if (MatchesBrowse(description, view, reference, out _, requireNode: false)) localCount++;
            List<UaRemoteReference>? external = null;
            var remoteCount = 0;
            if (_remoteReferences != null && _remoteReferences.TryGetValue(description.NodeId, out external))
                foreach (var reference in external)
                    if (MatchesBrowse(description, view, reference)) remoteCount++;
            if ((long)localCount + remoteCount <= maximum)
                return new UaBrowseSnapshot(Browse(description, view));
            var local = new UaBrowseReference[(localCount + UaBrowseSnapshot.ReferencesPerBlock - 1) / UaBrowseSnapshot.ReferencesPerBlock][];
            for (var block = 0; block < local.Length; block++)
                local[block] = new UaBrowseReference[Math.Min(UaBrowseSnapshot.ReferencesPerBlock, localCount - block * UaBrowseSnapshot.ReferencesPerBlock)];
            var position = 0;
            foreach (var reference in references)
            {
                if (!MatchesBrowse(description, view, reference, out var node)) continue;
                local[position / UaBrowseSnapshot.ReferencesPerBlock][position % UaBrowseSnapshot.ReferencesPerBlock] = new UaBrowseReference(reference.TargetId,
                    (description.ResultMask & UaBrowseResultMasks.ReferenceTypeId) != 0 ? reference.ReferenceTypeId : default,
                    (description.ResultMask & UaBrowseResultMasks.TypeDefinition) != 0 ? node?.TypeDefinition ?? default : default,
                    (description.ResultMask & UaBrowseResultMasks.BrowseName) != 0 ? node?.BrowseName ?? default : default,
                    (description.ResultMask & UaBrowseResultMasks.DisplayName) != 0 ? node?.DisplayName ?? default : default,
                    (description.ResultMask & UaBrowseResultMasks.NodeClass) != 0 ? node?.NodeClass ?? default : default,
                    (description.ResultMask & UaBrowseResultMasks.IsForward) != 0 && reference.IsForward);
                position++;
            }
            UaRemoteReference[][]? remote = remoteCount == 0 ? null
                : new UaRemoteReference[(remoteCount + UaBrowseSnapshot.ReferencesPerBlock - 1) / UaBrowseSnapshot.ReferencesPerBlock][];
            if (remote != null)
                for (var block = 0; block < remote.Length; block++)
                    remote[block] = new UaRemoteReference[Math.Min(UaBrowseSnapshot.ReferencesPerBlock, remoteCount - block * UaBrowseSnapshot.ReferencesPerBlock)];
            position = 0;
            if (external != null)
                foreach (var reference in external)
                {
                    if (!MatchesBrowse(description, view, reference)) continue;
                    remote![position / UaBrowseSnapshot.ReferencesPerBlock][position % UaBrowseSnapshot.ReferencesPerBlock] = new UaRemoteReference(
                        (description.ResultMask & UaBrowseResultMasks.ReferenceTypeId) != 0 ? reference.ReferenceTypeId : default,
                        (description.ResultMask & UaBrowseResultMasks.IsForward) != 0 && reference.IsForward, reference.TargetId,
                        (description.ResultMask & UaBrowseResultMasks.NodeClass) != 0 ? reference.NodeClass : default);
                    position++;
                }
            var snapshot = new UaBrowseSnapshot(local, localCount, remote, remoteCount);
            if (view == null && snapshot.Length >= UaBrowseSnapshot.ReferencesPerBlock)
                (_browseSnapshots ??= new()).Remember(description, snapshot);
            return snapshot;
        }
    }

    /// <summary>完整结果与分页快照共用本地引用筛选，锁内查询不会产生中途变化的目标类别。</summary>
    private bool MatchesBrowse(BrowseDescription description, UaViewSnapshot? view, UaReference reference, out UaNode? node,
        bool requireNode = true)
    {
        node = null;
        if (view != null && !view.Local.Contains(reference.TargetId)
            || description.BrowseDirection == BrowseDirection.Forward && !reference.IsForward
            || description.BrowseDirection == BrowseDirection.Inverse && reference.IsForward
            || !MatchesReference(reference.ReferenceTypeId, description.ReferenceTypeId, description.IncludeSubtypes))
            return false;
        if (requireNode || description.NodeClassMask != 0) _nodes.TryGetValue(reference.TargetId, out node);
        return description.NodeClassMask == 0 || node != null && ((uint)node.NodeClass & description.NodeClassMask) != 0;
    }

    /// <summary>远程条目保持独立视图成员与已声明类别检查，不将远程身份当成本地节点读取。</summary>
    private bool MatchesBrowse(BrowseDescription description, UaViewSnapshot? view, UaRemoteReference reference)
        => !(description.BrowseDirection == BrowseDirection.Forward && !reference.IsForward
            || description.BrowseDirection == BrowseDirection.Inverse && reference.IsForward
            || !MatchesReference(reference.ReferenceTypeId, description.ReferenceTypeId, description.IncludeSubtypes)
            || description.NodeClassMask != 0 && ((uint)reference.NodeClass & description.NodeClassMask) == 0
            || view != null && (view.Remote == null || !view.Remote.Contains(reference.TargetId)));

    /// <summary>
    /// 从固定起点逐段解析限定名称，保留同名多目标并限制分支数量与路径深度。
    /// </summary>
    public BrowsePathResult Translate(BrowsePath path) => Translate(path, null);

    /// <summary>
    /// 类型节点及其声明子节点保持标准Browse/Read可见，沿真实父引用遍历并对环去重。
    /// </summary>
    internal bool IsTypeHierarchyNode(UaNodeId id)
    {
        lock (_modelGate)
        {
            var pending = new Queue<UaNodeId>();
            var visited = new HashSet<UaNodeId>();
            pending.Enqueue(id);
            while (pending.TryDequeue(out var current) && visited.Count <= _nodes.Count)
            {
                if (!visited.Add(current) || !_nodes.TryGetValue(current, out var node)) continue;
                if (node.NodeClass is NodeClass.ObjectType or NodeClass.VariableType or NodeClass.ReferenceType or NodeClass.DataType) return true;
                if (!_references.TryGetValue(current, out var references)) continue;
                foreach (var reference in references)
                    if (!reference.IsForward && MatchesReference(reference.ReferenceTypeId, UaNodeIds.HierarchicalReferences, true))
                        pending.Enqueue(reference.TargetId);
            }
            return false;
        }
    }

    /// <summary>
    /// 线上路径每一段都按当前身份过滤目标，不能穿过不可浏览的中间节点泄漏更深身份。
    /// </summary>
    internal BrowsePathResult Translate(BrowsePath path, UaAuthorizationContext? authorization)
    {
        ArgumentNullException.ThrowIfNull(path);
        var elements = path.RelativePath?.Elements;
        if (elements == null || elements.Length == 0)
            return new BrowsePathResult { StatusCode = UaStatusCodes.BadNothingToDo };
        if (elements.Length > 100)
            return new BrowsePathResult { StatusCode = UaStatusCodes.BadQueryTooComplex };
        foreach (var element in elements)
        {
            if (element == null || string.IsNullOrEmpty(element.TargetName.Name))
                return new BrowsePathResult { StatusCode = UaStatusCodes.BadBrowseNameInvalid };
        }
        lock (_modelGate)
        {
            if (!_nodes.ContainsKey(path.StartingNode))
                return new BrowsePathResult { StatusCode = UaStatusCodes.BadNodeIdUnknown };
            if (authorization != null && authorization.Check(_nodes[path.StartingNode], PermissionType.Browse) is var status && status != UaStatusCodes.Good)
                return new BrowsePathResult { StatusCode = status };
            var current = new HashSet<UaNodeId> { path.StartingNode };
            var next = new HashSet<UaNodeId>();
            foreach (var element in elements)
            {
                foreach (var source in current)
                {
                    foreach (var reference in _references[source])
                    {
                        if (reference.IsForward == element.IsInverse
                            || !MatchesReference(reference.ReferenceTypeId, element.ReferenceTypeId, element.IncludeSubtypes)
                            || !_nodes.TryGetValue(reference.TargetId, out var target) || target.BrowseName != element.TargetName
                            || authorization != null && authorization.Check(target, PermissionType.Browse) != UaStatusCodes.Good)
                            continue;
                        next.Add(reference.TargetId);
                        if (next.Count > 10000)
                            return new BrowsePathResult { StatusCode = UaStatusCodes.BadTooManyMatches };
                    }
                }
                if (next.Count == 0)
                    return new BrowsePathResult { StatusCode = UaStatusCodes.BadNoMatch };
                (current, next) = (next, current);
                next.Clear();
            }
            var targets = new BrowsePathTarget[current.Count];
            var index = 0;
            foreach (var target in current)
            {
                targets[index++] = new BrowsePathTarget
                {
                    TargetId = new UaExpandedNodeId(target),
                    RemainingPathIndex = uint.MaxValue
                };
            }
            return new BrowsePathResult { Targets = targets };
        }
    }

    /// <summary>
    /// 标准与自定义引用共用已验证的无环父链，空筛选标识匹配任意引用类型。
    /// </summary>
    private bool MatchesReference(UaNodeId actual, UaNodeId requested, bool includeSubtypes)
    {
        if (requested.IsNull)
            return true;
        while (true)
        {
            if (actual == requested)
                return true;
            if (!includeSubtypes || !_referenceParents.TryGetValue(actual, out actual))
                return false;
        }
    }

    /// <summary>效果解析在模型读取锁内核对引用继承，避免与子引用类型的安装或删除并发访问父链字典。</summary>
    internal bool IsReferenceSubtype(UaNodeId actual, UaNodeId expected)
    {
        lock (_modelGate) return MatchesReference(actual, expected, true);
    }
}

/// <summary>
/// 节点引用中的方向与目标，不保存临时浏览 DTO。
/// </summary>
internal readonly record struct UaReference(UaNodeId ReferenceTypeId, bool IsForward, UaNodeId TargetId);

/// <summary>
/// 外部目标的名称与类型定义无法在本地推断，只保留调用方明确给出的类别和完整展开身份。
/// </summary>
internal readonly record struct UaRemoteReference(UaNodeId ReferenceTypeId, bool IsForward, UaExpandedNodeId TargetId, NodeClass NodeClass);
