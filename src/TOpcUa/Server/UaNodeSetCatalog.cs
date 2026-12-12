using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace TOpcUa;

/// <summary>
/// 事务专属的 NodeSet 模型所有权目录，负责跨文档类型解析、依赖和装卸，不参与值读取热路径。
/// </summary>
internal sealed class UaNodeSetCatalog
{
    /// <summary>
    /// 模型及单批文档数量使用相同上限，防止空模型目录无限增长。
    /// </summary>
    internal const int MaximumModels = 10_000;

    /// <summary>
    /// 当前模型值均为不可变快照，暂存副本只需复制 URI 索引。
    /// </summary>
    private readonly Dictionary<string, UaAddressSpaceModel> _models;

    /// <summary>
    /// 活跃节点固定实际实例；删除后以空值保留模型编号归属，既释放旧实例又避免误删同编号的手工节点。
    /// </summary>
    private readonly Dictionary<UaNodeId, UaNode?> _instances;

    /// <summary>
    /// 首次装载才创建独占目录。
    /// </summary>
    internal UaNodeSetCatalog()
    {
        _models = new(StringComparer.Ordinal);
        _instances = new();
    }

    /// <summary>
    /// 暂存更新不得更改原目录，模型快照本身保持共享只读。
    /// </summary>
    internal UaNodeSetCatalog(UaNodeSetCatalog source)
    {
        _models = new(source._models, StringComparer.Ordinal);
        _instances = new(source._instances);
    }

    /// <summary>
    /// 外部只能观察独占清单，不能取得内部可变字典。
    /// </summary>
    internal IReadOnlyList<UaAddressSpaceModel> GetModels() => Array.AsReadOnly(_models.Values.ToArray());

    /// <summary>
    /// 只释放当前退役的原实例；替换事务已登记的新实例继续保持所有权，模型编号直到卸载才解除预留。
    /// </summary>
    internal void ReleaseInstance(UaNode node)
    {
        if (_instances.TryGetValue(node.NodeId, out var current) && ReferenceEquals(current, node))
            _instances[node.NodeId] = null;
    }

    /// <summary>
    /// 所有文档先登记 URI，再建立跨文件类型目录，最后以完整节点和规范化引用准备一次替换。
    /// </summary>
    internal UaAddressSpaceUpdate PrepareInstall(IReadOnlyList<UaNodeSet> documents, UaAddressSpace target,
        IReadOnlyList<string> namespaces, CancellationToken cancellationToken)
    {
        var incoming = new Dictionary<string, UaAddressSpaceModel>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var uri in document.NamespaceUris) target.RegisterNamespace(uri);
            foreach (var model in document.Models)
                if (model.ModelUri == UaBinarySchema.UaNamespaceUri || !incoming.TryAdd(model.ModelUri, model)
                    || incoming.Count > MaximumModels)
                    throw new ArgumentException("The NodeSet batch contains a standard, duplicate or excessive model declaration.", nameof(documents));
        }
        if (incoming.Count == 0) throw new ArgumentException("The NodeSet batch contains no custom model.", nameof(documents));
        foreach (var previous in _models.Values)
            if (!incoming.ContainsKey(previous.ModelUri) && previous.RequiredModels.Any(item => incoming.ContainsKey(item.ModelUri)))
                throw new UaException(UaStatusCodes.BadInvalidState, "A dependent NodeSet model must be rebuilt in the same replacement batch.");
        var removed = new HashSet<UaNodeId>();
        var retiredOwnership = new HashSet<UaNodeId>();
        foreach (var uri in incoming.Keys)
            if (_models.TryGetValue(uri, out var previous))
                foreach (var id in previous.Nodes)
                {
                    retiredOwnership.Add(id);
                    if (target.TryGetNode(id, out var current) && _instances.TryGetValue(id, out var ownedNode)
                        && ReferenceEquals(current, ownedNode)) removed.Add(id);
                }
        var bindings = new List<UaNodeSetBinding>(documents.Count);
        var owners = new Dictionary<UaNodeId, UaNodeSetBinding>();
        foreach (var document in documents)
        {
            var binding = new UaNodeSetBinding(document, target, namespaces, cancellationToken);
            bindings.Add(binding);
            foreach (var id in binding.NodeIds)
                if (!owners.TryAdd(id, binding) || _instances.ContainsKey(id) && !retiredOwnership.Contains(id)
                    || target.TryGetNode(id, out _) && !removed.Contains(id))
                    throw new UaException(UaStatusCodes.BadNodeIdExists, "A NodeSet node is already owned by another model or registration.");
        }
        foreach (var binding in bindings)
            binding.DefinitionResolver = (id, active, token) =>
            {
                if (owners.TryGetValue(id, out var owner)) return owner.Definition(id, active, token);
                if (target.TryGetNode(id, out var node) && node!.Read(UaAttributeIds.DataTypeDefinition).Value is { } value
                    && value.Value is UaExtensionObject encoded) return UaMessageEncoding.DecodeExtension(encoded);
                return null;
            };
        var nodes = new List<UaNode>();
        var references = new HashSet<UaModelReference>();
        var owned = incoming.Keys.ToDictionary(static uri => uri, static _ => new List<UaNodeId>(), StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            var bound = binding.Bind(cancellationToken);
            foreach (var node in bound.Nodes)
            {
                var uri = namespaces[node.NodeId.NamespaceIndex];
                if (!owned.TryGetValue(uri, out var modelNodes))
                    throw new UaException(UaStatusCodes.BadDecodingError, "A NodeSet node has no owning model declaration.");
                modelNodes.Add(node.NodeId);
                nodes.Add(node);
            }
            references.UnionWith(bound.References);
        }
        if (target.HasNodeSetConsumers(removed, removed))
            throw new UaException(UaStatusCodes.BadInvalidState, "A retained address space node depends on replaced NodeSet types.");
        foreach (var id in retiredOwnership) _instances.Remove(id);
        foreach (var node in nodes) _instances.Add(node.NodeId, node);
        foreach (var model in incoming.Values)
            _models[model.ModelUri] = new(model.ModelUri, model.Version, model.PublicationDate, model.RequiredModels, owned[model.ModelUri]);
        if (_models.Count > MaximumModels)
            throw new UaException(UaStatusCodes.BadOutOfMemory, "The address space model catalog limit was exceeded.");
        ValidateDependencies();
        return new UaAddressSpaceUpdate(nodes, removed, references);
    }

    /// <summary>
    /// 卸载前检查命名依赖与仍存活的声明消费者，不通过清除引用悄悄破坏其它模型的类型合同。
    /// </summary>
    internal UaAddressSpaceUpdate PrepareRemoval(HashSet<string> uris, UaAddressSpace target)
    {
        var removed = new HashSet<UaNodeId>();
        foreach (var uri in uris)
        {
            if (!_models.TryGetValue(uri, out var model)) throw new ArgumentException("The NodeSet model is not installed: " + uri, nameof(uris));
            foreach (var id in model.Nodes)
                if (target.TryGetNode(id, out var current) && _instances.TryGetValue(id, out var ownedNode)
                    && ReferenceEquals(current, ownedNode)) removed.Add(id);
        }
        if (target.HasNodeSetConsumers(removed))
            throw new UaException(UaStatusCodes.BadInvalidState, "A retained address space node depends on the NodeSet model.");
        foreach (var uri in uris)
        {
            foreach (var id in _models[uri].Nodes) _instances.Remove(id);
            _models.Remove(uri);
        }
        ValidateDependencies();
        return new UaAddressSpaceUpdate(removedNodes: removed);
    }

    /// <summary>
    /// 模型依赖必须存在且满足来源的版本/最低日期约束，父链环不会被声明顺序掩盖。
    /// </summary>
    private void ValidateDependencies()
    {
        foreach (var model in _models.Values)
            foreach (var required in model.RequiredModels)
            {
                if (required.ModelUri == UaBinarySchema.UaNamespaceUri) continue;
                if (!_models.TryGetValue(required.ModelUri, out var dependency)
                    || required.PublicationDate is { } date && (dependency.PublicationDate == null || dependency.PublicationDate < date)
                    || required.PublicationDate == null && !string.IsNullOrEmpty(required.Version) && dependency.Version != required.Version)
                    throw new UaException(UaStatusCodes.BadInvalidState, "A required NodeSet model or version is unavailable: " + required.ModelUri);
            }
        var completed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uri in _models.Keys) Visit(uri, new(StringComparer.Ordinal), completed);
    }

    /// <summary>
    /// 依赖深度有界并共享已完成集合，菱形模型依赖不会重复遍历整个子图。
    /// </summary>
    private void Visit(string uri, HashSet<string> active, HashSet<string> completed)
    {
        if (completed.Contains(uri)) return;
        if (!active.Add(uri) || active.Count > UaEncodingLimits.Default.MaxDepth)
            throw new UaException(UaStatusCodes.BadInvalidState, "The NodeSet model dependency graph is cyclic or too deep.");
        foreach (var requirement in _models[uri].RequiredModels)
            if (requirement.ModelUri != UaBinarySchema.UaNamespaceUri) Visit(requirement.ModelUri, active, completed);
        active.Remove(uri);
        completed.Add(uri);
    }
}
