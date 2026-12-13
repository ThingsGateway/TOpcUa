using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// Part17别名目录，查询借用不可变快照，变更与可浏览模型在同一事务提交，外部后端由注册层协调刷新。
/// </summary>
public sealed class UaAliasManager
{
    /// <summary>
    /// 标准根Aliases及其TagVariables、Topics始终占用分类预算。
    /// </summary>
    internal const int StandardCategoryCount = 3;

    /// <summary>
    /// 分类父链有界，查询不会因宿主提供的深树耗尽调用栈。
    /// </summary>
    private const int MaximumCategoryDepth = 64;

    /// <summary>
    /// VersionTime以2000年UTC纪元的秒表达，重复或回拨时仍推进变更版本。
    /// </summary>
    private static readonly DateTimeOffset VersionEpoch = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// 服务器负责图、时钟、授权与最终停机，目录不拥有额外连接或调度器。
    /// </summary>
    private readonly UaServer _server;

    /// <summary>
    /// 全部写入由地址空间事务串行化，查询只捕获一次当前版本。
    /// </summary>
    private UaAliasCatalog _catalog = new(new(), 0);

    /// <summary>
    /// 停止以后不接受新的宿主或线上业务操作。
    /// </summary>
    private int _stopped;

    /// <summary>
    /// 当前实例的外部别名后端和只读贡献者目录。宿主负责释放自己登记的后端。
    /// </summary>
    public UaAliasStoreRegistry Stores { get; }

    /// <summary>
    /// 返回已校验的别名配置，外部后端的批处理与本地操作共用其中的限额。
    /// </summary>
    internal UaAliasOptions Options => Limits();

    /// <summary>
    /// 服务器构造期间安装标准静态类型和三个根，不消费运行时模型版本或启动外部资源。
    /// </summary>
    internal UaAliasManager(UaServer server)
    {
        _server = server;
        Stores = new(this);
        var space = server.AddressSpace;
        foreach (var item in new[] { (UaNodeIds.AliasNameType, "AliasNameType", UaNodeIds.BaseObjectType),
                     (UaNodeIds.AliasNameCategoryType, "AliasNameCategoryType", UaNodeIds.FolderType) })
        {
            space.AddNode(new UaNode(item.Item1, NodeClass.ObjectType, new(0, item.Item2), new(item.Item2)));
            space.AddReference(item.Item3, UaNodeIds.HasSubtype, item.Item1);
        }
        space.AddNode(new UaNode(UaNodeIds.AliasFor, NodeClass.ReferenceType, new(0, "AliasFor"), new("AliasFor"),
            options: new UaNodeOptions { InverseName = new("HasAlias") }));
        space.AddReference(UaNodeIds.NonHierarchicalReferences, UaNodeIds.HasSubtype, UaNodeIds.AliasFor);
        space.AddNode(new UaNode(UaNodeIds.AliasNameCategoryTypeLastChange, NodeClass.Variable, new(0, "LastChange"), new("LastChange"),
            UaNodeIds.VersionTime, new(UaVariant.FromUInt32(0)), typeDefinition: UaNodeIds.PropertyType));
        space.AddReference(UaNodeIds.AliasNameCategoryType, UaNodeIds.HasProperty, UaNodeIds.AliasNameCategoryTypeLastChange);
        space.AddReference(UaNodeIds.AliasNameCategoryTypeLastChange, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional);
        foreach (var declaration in UaAliasDeclarations.Methods)
        {
            space.AddMethod(UaNodeIds.AliasNameCategoryType,
                MethodNode(declaration.Id, declaration, new UaAliasCategoryOptions { Id = UaNodeIds.AliasNameCategoryType, BrowseName = new(0, "AliasNameCategoryType") }),
                declaration.InputId, declaration.OutputId);
            space.AddReference(declaration.Id, UaNodeIds.HasModellingRule,
                declaration.Name == "FindAlias" ? UaNodeIds.ModellingRuleMandatory : UaNodeIds.ModellingRuleOptional);
        }
        space.AddNode(new UaNode(UaNodeIds.AliasNameCategoryTypeAliasPlaceholder, NodeClass.Object, new(0, "<Alias>"), new("<Alias>"), typeDefinition: UaNodeIds.AliasNameType));
        space.AddReference(UaNodeIds.AliasNameCategoryType, UaNodeIds.Organizes, UaNodeIds.AliasNameCategoryTypeAliasPlaceholder);
        space.AddReference(UaNodeIds.AliasNameCategoryTypeAliasPlaceholder, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptionalPlaceholder);
        var placeholderOptions = new UaAliasCategoryOptions
        {
            Id = UaNodeIds.AliasNameCategoryTypeSubAliasNameCategoriesPlaceholder,
            BrowseName = new(0, "<SubAliasNameCategories>"),
            ParentId = UaNodeIds.AliasNameCategoryType
        };
        var placeholderReferences = new List<UaModelReference>();
        var placeholder = CreateCategory(placeholderOptions, UaNodeIds.AliasNameCategoryTypeSubAliasNameCategoriesPlaceholderLastChange,
            UaAliasDeclarations.PlaceholderMethods, placeholderReferences);
        InstallInitialCategory(space, placeholder, placeholderReferences);
        space.AddReference(placeholderOptions.Id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptionalPlaceholder);
        var categories = new Dictionary<UaNodeId, UaAliasCategoryState>();
        foreach (var declaration in UaAliasDeclarations.Categories)
        {
            var options = new UaAliasCategoryOptions
            {
                Id = declaration.Id,
                BrowseName = new(0, declaration.Name),
                ParentId = declaration.ParentId,
                MaterializeNodes = false
            };
            var references = new List<UaModelReference>();
            var state = CreateCategory(options, declaration.LastChangeId, declaration.Methods, references);
            InstallInitialCategory(space, state, references);
            categories.Add(options.Id, state);
        }
        _catalog = new(categories, 0);
    }

    /// <summary>
    /// 标准实例及类型占位在构造期使用正式方法安装边界，参数节点由方法拥有且不消费运行时模型版本。
    /// </summary>
    private static void InstallInitialCategory(UaAddressSpace space, UaAliasCategoryState state, List<UaModelReference> references)
    {
        foreach (var node in state.Nodes)
        {
            var argument = false;
            foreach (var binding in state.Methods) argument |= node.NodeId == binding.InputId || node.NodeId == binding.OutputId;
            if (node.Method == null && !argument) space.AddNode(node);
        }
        foreach (var binding in state.Methods)
        {
            UaNode? method = null;
            foreach (var node in state.Nodes) if (node.NodeId == binding.Id) method = node;
            space.AddMethod(state.Options.Id, method!, binding.InputId, binding.OutputId);
        }
        foreach (var reference in references)
            if (reference.Source == state.Options.ParentId || reference.Source == state.Options.Id && reference.ReferenceType == UaNodeIds.HasProperty)
                space.AddReference(reference.Source, reference.ReferenceType, reference.Target);
        for (var index = 0; index < state.Nodes.Length; index++)
            if (space.TryGetNode(state.Nodes[index].NodeId, out var installed)) state.Nodes[index] = installed!;
    }

    /// <summary>
    /// 安装一个独立分类；父分类必须属于当前目录，非法身份、重复名字或容量不足时没有半份模型。
    /// </summary>
    public void AddCategory(UaAliasCategoryOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var limits = Limits();
        if (options.Id.IsNull || options.Id.NamespaceIndex == 0 || !ValidName(options.BrowseName.Name, limits.MaximumNameLength))
            throw new UaException(UaStatusCodes.BadNodeIdInvalid, "A custom alias category requires a valid nonstandard identity and browse name.");
        UaAliasCatalog? candidate = null;
        _server.AddressSpace.ApplyManagedUpdate(space =>
        {
            ThrowIfStopped();
            var current = Volatile.Read(ref _catalog);
            var parent = Category(current, options.ParentId, space);
            if (options.Id.NamespaceIndex >= space.TextEncodingContext.NamespaceUris.Count
                || options.BrowseName.NamespaceIndex >= space.TextEncodingContext.NamespaceUris.Count)
                throw new UaException(UaStatusCodes.BadNodeIdInvalid, "The alias category namespace is not registered.");
            if (current.Categories.Count >= limits.MaximumCategories) throw new UaException(UaStatusCodes.BadOutOfRange, "The alias category capacity is exhausted.");
            if (current.Categories.ContainsKey(options.Id)) throw new UaException(UaStatusCodes.BadNodeIdExists, "The alias category already exists.");
            foreach (var existing in current.Categories.Values)
                if (existing.Options.ParentId == options.ParentId && existing.Options.BrowseName == options.BrowseName)
                    throw new UaException(UaStatusCodes.BadBrowseNameDuplicated, "The alias category browse name is already used by a sibling.");
            if (Depth(current, parent.Options.Id) >= MaximumCategoryDepth)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The alias category depth budget is exhausted.");
            var references = new List<UaModelReference>(); var bindings = new List<UaAliasMethodBinding>();
            foreach (var method in UaAliasDeclarations.Methods)
                if (Enabled(options, method.Id)) bindings.Add(new(method.Id, ChildId(options.Id), ChildId(options.Id), ChildId(options.Id)));
            var state = CreateCategory(options, options.LastChange ? ChildId(options.Id) : default, bindings.ToArray(), references);
            var categories = new Dictionary<UaNodeId, UaAliasCategoryState>(current.Categories) { [options.Id] = state };
            candidate = new(categories, current.MappingCount);
            return new(state.Nodes, addedReferences: references);
        }, () => Volatile.Write(ref _catalog, candidate!), cancellationToken);
    }

    /// <summary>
    /// 移除自定义分类及全部后代，只删除仍属于目录的原节点；标准根不能退场。
    /// </summary>
    public bool RemoveCategory(UaNodeId categoryId, CancellationToken cancellationToken = default)
    {
        if (IsStandard(categoryId)) throw new UaException(UaStatusCodes.BadNoDeleteRights, "Standard alias categories cannot be removed.");
        UaAliasCatalog? candidate = null; var removed = false;
        _server.AddressSpace.ApplyManagedUpdate(space =>
        {
            ThrowIfStopped(); var current = Volatile.Read(ref _catalog);
            if (!current.Categories.ContainsKey(categoryId)) { candidate = current; return new(); }
            var categories = new Dictionary<UaNodeId, UaAliasCategoryState>(current.Categories);
            var nodes = new List<UaNodeId>(); var count = current.MappingCount;
            foreach (var pair in current.Categories)
            {
                if (!Descendant(current, pair.Key, categoryId)) continue;
                categories.Remove(pair.Key);
                foreach (var node in pair.Value.Nodes) if (Owned(space, node)) nodes.Add(node.NodeId);
                foreach (var entry in pair.Value.Entries.Values)
                    count -= entry.Targets.Length;
                foreach (var entry in pair.Value.BrowseEntries.Values)
                {
                    if (entry.Node != null && Owned(space, entry.Node)) nodes.Add(entry.Node.NodeId);
                }
            }
            candidate = new(categories, count); removed = true;
            return new(removedNodes: nodes);
        }, () => Volatile.Write(ref _catalog, candidate!), cancellationToken);
        return removed;
    }

    /// <summary>
    /// 按标准并行数组添加映射，逐项错误不影响其他合法项，只有成功的非空批推进一次版本。
    /// </summary>
    public uint[] AddAliases(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets, string[]? servers,
        UaNodeId referenceType, CancellationToken cancellationToken = default)
        => ChangeMappings(categoryId, names, targets, servers, referenceType, false, cancellationToken);

    /// <summary>
    /// 删除仅作用于指定分类；相同名称下与目标相等的所有服务器映射一起删除，未命中返回BadNotFound。
    /// </summary>
    public uint[] DeleteAliases(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets, CancellationToken cancellationToken = default)
        => ChangeMappings(categoryId, names, targets, null, default, true, cancellationToken);

    /// <summary>
    /// 当前VersionTime只在成功映射变更后推进，可选属性没有发布时本地查询仍可读取实际版本。
    /// </summary>
    public uint GetLastChange(UaNodeId categoryId)
    {
        ThrowIfStopped();
        return Category(Volatile.Read(ref _catalog), categoryId, _server.AddressSpace).Version;
    }

    /// <summary>
    /// 普通查询保留限定名称及全部目标，返回独占数组而不泄漏已发布目录。
    /// </summary>
    public AliasNameDataType[] FindAlias(UaNodeId categoryId, string? pattern, UaNodeId referenceTypeFilter = default,
        CancellationToken cancellationToken = default)
    {
        var matches = Find(categoryId, pattern, referenceTypeFilter, cancellationToken);
        var result = new AliasNameDataType[matches.Count];
        for (var index = 0; index < result.Length; index++)
            result[index] = new() { AliasName = matches[index].Entry.Name, ReferencedNodes = matches[index].Entry.Targets.AsSpan().ToArray() };
        return result;
    }

    /// <summary>
    /// 详细查询同时返回与目标逐一对应的服务器URI和实际所属分类，不把父查询误报为每个结果的所属分类。
    /// </summary>
    public AliasNameVerboseDataType[] FindAliasVerbose(UaNodeId categoryId, string? pattern, UaNodeId referenceTypeFilter = default,
        CancellationToken cancellationToken = default)
    {
        if (!Category(Volatile.Read(ref _catalog), categoryId, _server.AddressSpace).Options.FindAliasVerbose)
            throw new UaException(UaStatusCodes.BadNotSupported, "The alias category does not support verbose queries.");
        var matches = Find(categoryId, pattern, referenceTypeFilter, cancellationToken);
        var result = new AliasNameVerboseDataType[matches.Count];
        for (var index = 0; index < result.Length; index++)
        {
            var item = matches[index];
            result[index] = new()
            {
                AliasName = item.Entry.Name,
                ReferencedNodes = item.Entry.Targets.AsSpan().ToArray(),
                ServerUris = item.Entry.Servers.AsSpan().ToArray(),
                AliasNameCategoryId = item.CategoryId
            };
        }
        return result;
    }

    /// <summary>
    /// 手动刷新也在单次事务重建本分类物化引用，可在原目标模型后来加载后建立本地逆引用；查询值及版本不变。
    /// </summary>
    public void RefreshNodes(UaNodeId categoryId, CancellationToken cancellationToken = default)
    {
        UaAliasCatalog? candidate = null;
        _server.AddressSpace.ApplyManagedUpdate(space =>
        {
            ThrowIfStopped(); var current = Volatile.Read(ref _catalog); var category = Category(current, categoryId, space);
            var entries = new Dictionary<UaQualifiedName, UaAliasEntry>(category.Entries);
            var browsed = new Dictionary<UaQualifiedName, UaAliasEntry>(category.BrowseEntries);
            var added = new List<UaNode>(); var removed = new List<UaNodeId>(); var references = new List<UaModelReference>();
            if (category.Options.MaterializeNodes)
            {
                var names = new HashSet<UaQualifiedName>(category.BrowseEntries.Keys); names.UnionWith(category.Entries.Keys);
                foreach (var name in names) Materialize(space, category, name, entries, browsed, added, removed, references);
                ValidateBrowseBudget(current, categoryId, browsed.Values);
            }
            var categories = new Dictionary<UaNodeId, UaAliasCategoryState>(current.Categories)
            {
                [categoryId] = category with { Entries = entries, BrowseEntries = browsed, Materialized = category.Options.MaterializeNodes }
            };
            candidate = new(categories, current.MappingCount);
            return new(added, removed, references);
        }, () => Volatile.Write(ref _catalog, candidate!), cancellationToken);
    }

    /// <summary>
    /// 批次输入在事务外复制，时钟回调也在锁外执行；事务内只验证和准备已拥有的数据。
    /// </summary>
    private uint[] ChangeMappings(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets, string[]? servers,
        UaNodeId referenceType, bool deleting, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names); ArgumentNullException.ThrowIfNull(targets);
        var limits = Limits(); cancellationToken.ThrowIfCancellationRequested();
        if (names.Length != targets.Length || servers != null && servers.Length != 0 && servers.Length != names.Length)
            throw new UaException(UaStatusCodes.BadInvalidArgument, "Alias input array lengths do not match.");
        if (names.Length > limits.MaximumBatchSize) throw new UaException(UaStatusCodes.BadTooManyOperations, "The alias mutation batch exceeds its budget.");
        names = names.AsSpan().ToArray(); targets = targets.AsSpan().ToArray(); servers = servers?.AsSpan().ToArray();
        var now = _server.TimeProvider.GetUtcNow(); var statuses = new uint[names.Length]; UaAliasCatalog? candidate = null;
        _server.AddressSpace.ApplyManagedUpdate(space =>
        {
            ThrowIfStopped(); var current = Volatile.Read(ref _catalog); var category = Category(current, categoryId, space);
            if (deleting ? !category.Options.DeleteAliases : !category.Options.AddAliases)
                throw new UaException(UaStatusCodes.BadNotSupported, "The alias category does not support this mutation.");
            var referenceStatus = deleting ? UaStatusCodes.Good : ValidateReference(space, referenceType);
            var entries = new Dictionary<UaQualifiedName, UaAliasEntry>(category.Entries);
            var builders = new Dictionary<UaQualifiedName, UaAliasEntryBuilder>();
            var changed = new HashSet<UaQualifiedName>(); var count = current.MappingCount;
            for (var index = 0; index < names.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = new UaQualifiedName(category.Options.BrowseName.NamespaceIndex, names[index]);
                if (!ValidName(name.Name, limits.MaximumNameLength))
                { statuses[index] = UaStatusCodes.BadBrowseNameInvalid; continue; }
                var target = targets[index]; var server = servers is { Length: > 0 } ? servers[index] ?? string.Empty : string.Empty;
                var targetStatus = ValidateTarget(space, target, server);
                if (targetStatus != UaStatusCodes.Good) { statuses[index] = targetStatus; continue; }
                if (server == _server.ApplicationUri) server = string.Empty;
                if (referenceStatus != UaStatusCodes.Good) { statuses[index] = referenceStatus; continue; }
                if (!builders.TryGetValue(name, out var builder))
                {
                    entries.TryGetValue(name, out var entry);
                    builder = new(name, referenceType, entry, deleting, space.TextEncodingContext); builders.Add(name, builder);
                }
                if (deleting)
                {
                    var removedCount = builder.Remove(target);
                    if (removedCount == 0) { statuses[index] = UaStatusCodes.BadNotFound; continue; }
                    count -= removedCount;
                }
                else
                {
                    var status = builder.Add(target, server, referenceType, count < limits.MaximumMappings);
                    if (status != UaStatusCodes.Good) { statuses[index] = status; continue; }
                    count++;
                }
                statuses[index] = UaStatusCodes.Good; changed.Add(name);
            }
            if (changed.Count == 0) { candidate = current; return new(); }
            foreach (var name in changed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var builder = builders[name];
                if (builder.Count == 0) entries.Remove(name); else entries[name] = builder.Build();
            }
            var addedNodes = new List<UaNode>(); var removedNodes = new List<UaNodeId>(); var references = new List<UaModelReference>();
            var materialized = category.Materialized;
            var browsed = category.BrowseEntries;
            if (category.Options.MaterializeNodes && (category.Options.RefreshNodesOnChange || !materialized))
            {
                browsed = new(category.BrowseEntries);
                foreach (var name in changed) Materialize(space, category, name, entries, browsed, addedNodes, removedNodes, references);
                ValidateBrowseBudget(current, categoryId, browsed.Values);
                materialized = true;
            }
            var categories = new Dictionary<UaNodeId, UaAliasCategoryState>(current.Categories)
            {
                [categoryId] = category with { Entries = entries, BrowseEntries = browsed, Version = NextVersion(category.Version, now), Materialized = materialized }
            };
            candidate = new(categories, count);
            return new(addedNodes, removedNodes, references);
        }, () => Volatile.Write(ref _catalog, candidate!), cancellationToken);
        return statuses;
    }

    /// <summary>
    /// 目录和模型共用同一快照语义，整个查询共享模式工作预算和输出上限，不在每个别名上重新编译模式。
    /// </summary>
    /// <remarks>无通配和转义的本地名称按分类命名空间查索引；外部来源仍匹配全部命名空间，预算按实际检查工作消耗。</remarks>
    private List<(UaNodeId CategoryId, UaAliasEntry Entry)> Find(UaNodeId categoryId, string? text, UaNodeId referenceType, CancellationToken token,
        UaAliasSearchSources? sources = null)
    {
        ThrowIfStopped(); var limits = Limits(); var catalog = sources?.Catalog ?? Volatile.Read(ref _catalog);
        Category(catalog, categoryId, _server.AddressSpace); token.ThrowIfCancellationRequested();
        if (!referenceType.IsNull && (!_server.AddressSpace.TryGetNode(referenceType, out var type) || type!.NodeClass != NodeClass.ReferenceType))
            throw new UaException(UaStatusCodes.BadReferenceTypeIdInvalid, "The alias reference filter is not an installed reference type.");
        var result = new List<(UaNodeId, UaAliasEntry)>();
        if (string.IsNullOrEmpty(text)) return result;
        var budget = limits.MaximumSearchSteps;
        if (text.Length > limits.MaximumNameLength || !UaLikePattern.TryCompile(text, ref budget, out var pattern))
            throw new UaException(UaStatusCodes.BadInvalidArgument, "The alias search pattern is invalid or exceeds its budget.");
        var literal = text.AsSpan().IndexOfAny('%', '_', '[') < 0 && !text.Contains('\\') ? text : null;
        foreach (var category in catalog.Categories.Values)
        {
            token.ThrowIfCancellationRequested();
            if (--budget < 0) throw SearchBudget();
            if (!Descendant(catalog, category.Options.Id, categoryId)) continue;
            if (category.Options.Id != categoryId) Category(catalog, category.Options.Id, _server.AddressSpace);
            if (literal != null && (sources == null || !sources.Owners.ContainsKey(category.Options.Id)))
            {
                if (--budget < 0) throw SearchBudget();
                if (category.Entries.TryGetValue(new(category.Options.BrowseName.NamespaceIndex, literal), out var entry)
                    && _server.AddressSpace.IsReferenceSubtype(entry.ReferenceType, referenceType))
                {
                    if (result.Count == limits.MaximumResults) throw new UaException(UaStatusCodes.BadTooManyMatches, "The alias search result budget is exhausted.");
                    result.Add((category.Options.Id, entry));
                }
            }
            else
            {
                IEnumerable<UaAliasEntry> entries = sources != null && sources.Owners.TryGetValue(category.Options.Id, out var owned) ? owned : category.Entries.Values;
                CollectMatches(category.Options.Id, entries, referenceType, pattern!, limits.MaximumResults, result, ref budget, token);
            }
            if (sources != null && sources.Contributors.TryGetValue(category.Options.Id, out var contributed))
                CollectMatches(category.Options.Id, contributed, referenceType, pattern!, limits.MaximumResults, result, ref budget, token);
        }
        return result;
    }

    /// <summary>
    /// 内存、后端及贡献者共享同一个工作和输出预算，不允许各来源单独重置上限。
    /// </summary>
    private void CollectMatches(UaNodeId categoryId, IEnumerable<UaAliasEntry> entries, UaNodeId referenceType, UaLikePattern pattern,
        int maximumResults, List<(UaNodeId CategoryId, UaAliasEntry Entry)> result, ref int budget, CancellationToken token)
    {
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (--budget < 0) throw SearchBudget();
            if (!_server.AddressSpace.IsReferenceSubtype(entry.ReferenceType, referenceType)) continue;
            var matched = pattern.Matches(entry.Name.Name!, ref budget);
            if (matched == null) throw SearchBudget();
            if (matched != true) continue;
            if (result.Count == maximumResults) throw new UaException(UaStatusCodes.BadTooManyMatches, "The alias search result budget is exhausted.");
            result.Add((categoryId, entry));
        }
    }

    /// <summary>
    /// 后端查询完成后统一投影标准结构；结果只分配请求的形态并保留实际所属分类。
    /// </summary>
    internal (AliasNameDataType[] Simple, AliasNameVerboseDataType[] Verbose) FindCombined(UaNodeId categoryId, string? pattern,
        UaNodeId referenceType, UaAliasSearchSources sources, bool verbose, CancellationToken token)
    {
        var matches = Find(categoryId, pattern, referenceType, token, sources);
        var simple = verbose ? Array.Empty<AliasNameDataType>() : new AliasNameDataType[matches.Count];
        var details = verbose ? new AliasNameVerboseDataType[matches.Count] : Array.Empty<AliasNameVerboseDataType>();
        for (var index = 0; index < matches.Count; index++)
        {
            var item = matches[index]; var targets = item.Entry.Targets.AsSpan().ToArray();
            if (verbose) details[index] = new()
            {
                AliasName = item.Entry.Name,
                ReferencedNodes = targets,
                ServerUris = item.Entry.Servers.AsSpan().ToArray(),
                AliasNameCategoryId = item.CategoryId
            };
            else simple[index] = new() { AliasName = item.Entry.Name, ReferencedNodes = targets };
        }
        return (simple, details);
    }

    /// <summary>
    /// 注册固定现有分类的原节点身份；在途调用后来不能把结果交给同编号的新分类。
    /// </summary>
    internal Dictionary<UaNodeId, UaNode> CaptureCategories(IEnumerable<UaNodeId> categories)
    {
        ThrowIfStopped(); var catalog = Volatile.Read(ref _catalog); var result = new Dictionary<UaNodeId, UaNode>();
        foreach (var id in categories) result.Add(id, Category(catalog, id, _server.AddressSpace).Nodes[0]);
        return result;
    }

    /// <summary>
    /// 统一列出实际归当前目录所有的后代，不允许贡献者自己伪造一个未安装的分类。
    /// </summary>
    internal (UaNodeId[] Ids, int NativeMappings, UaAliasCatalog Catalog) CaptureDescendants(UaNodeId categoryId, HashSet<UaNodeId> externalCategories)
    {
        ThrowIfStopped(); var catalog = Volatile.Read(ref _catalog); Category(catalog, categoryId, _server.AddressSpace);
        var result = new List<UaNodeId>(); var mappings = 0;
        foreach (var category in catalog.Categories.Values)
            if (Descendant(catalog, category.Options.Id, categoryId))
            {
                Category(catalog, category.Options.Id, _server.AddressSpace); result.Add(category.Options.Id);
                if (!externalCategories.Contains(category.Options.Id))
                    foreach (var entry in category.Entries.Values) mappings = checked(mappings + entry.Targets.Length);
            }
        return (result.ToArray(), mappings, catalog);
    }

    /// <summary>
    /// 后端读写前后核对整组分类节点，方法或LastChange被替换也视为旧注册失效。
    /// </summary>
    internal void CheckCategory(UaNodeId categoryId, UaNode expected)
    {
        ThrowIfStopped();
        if (!ReferenceEquals(Category(Volatile.Read(ref _catalog), categoryId, _server.AddressSpace).Nodes[0], expected))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alias store category was replaced.");
    }

    /// <summary>
    /// 外部分类首次物化及后续自动刷新遵守实例选项，关闭自动刷新时保留已经发布的浏览快照。
    /// </summary>
    internal bool ShouldRefreshStoreNodes(UaNodeId categoryId, UaNode expected)
    {
        ThrowIfStopped();
        var category = Category(Volatile.Read(ref _catalog), categoryId, _server.AddressSpace);
        return ReferenceEquals(category.Nodes[0], expected) && category.Options.MaterializeNodes
            && (category.Options.RefreshNodesOnChange || !category.Materialized);
    }

    /// <summary>
    /// 外部后端与本地操作遵守同一可选能力，类型声明的调用入口也不能绕开实例配置。
    /// </summary>
    internal void RequireCapability(UaNodeId categoryId, UaNodeId method)
    {
        ThrowIfStopped();
        if (!Enabled(Category(Volatile.Read(ref _catalog), categoryId, _server.AddressSpace).Options, method))
            throw new UaException(UaStatusCodes.BadNotSupported, "The alias category does not support this operation.");
    }

    /// <summary>
    /// 后端正文逐字段验证并复制后才进入搜索或模型，坏快照不能借用目录内部数组或放大跨来源预算。
    /// </summary>
    internal UaAliasEntry[] ValidateStoreSnapshot(UaNodeId categoryId, IReadOnlyList<UaAliasDefinition> definitions, CancellationToken token,
        int? mappingBudget = null)
    {
        token.ThrowIfCancellationRequested(); ArgumentNullException.ThrowIfNull(definitions); ThrowIfStopped(); var limits = Limits();
        Category(Volatile.Read(ref _catalog), categoryId, _server.AddressSpace);
        var remaining = mappingBudget ?? limits.MaximumMappings;
        if (definitions.Count > remaining) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The alias backend snapshot exceeds its budget.");
        var names = new HashSet<UaQualifiedName>(); var entries = new UaAliasEntry[definitions.Count];
        var context = _server.AddressSpace.TextEncodingContext;
        for (var index = 0; index < entries.Length; index++)
        {
            token.ThrowIfCancellationRequested(); var definition = definitions[index];
            if (definition == null || !ValidName(definition.Name.Name, limits.MaximumNameLength) || !names.Add(definition.Name)
                || definition.Name.NamespaceIndex >= context.NamespaceUris.Count || definition.Targets.IsEmpty
                || definition.Servers.Length > definition.Targets.Length || ValidateReference(_server.AddressSpace, definition.ReferenceType) != UaStatusCodes.Good)
                throw new UaException(UaStatusCodes.BadDecodingError, "The alias backend snapshot has an invalid declaration.");
            remaining -= definition.Targets.Length;
            if (remaining < 0) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The alias backend mapping budget is exhausted.");
            var builder = new UaAliasEntryBuilder(definition.Name, definition.ReferenceType, null, false, context);
            for (var targetIndex = 0; targetIndex < definition.Targets.Length; targetIndex++)
            {
                token.ThrowIfCancellationRequested(); var target = definition.Targets.Span[targetIndex];
                var server = targetIndex < definition.Servers.Length ? definition.Servers.Span[targetIndex] ?? string.Empty : string.Empty;
                if (ValidateTarget(_server.AddressSpace, target, server) != UaStatusCodes.Good || builder.Add(target, server, definition.ReferenceType, true) != UaStatusCodes.Good)
                    throw new UaException(UaStatusCodes.BadDecodingError, "The alias backend snapshot has an invalid or duplicate target.");
            }
            entries[index] = builder.Build();
        }
        return entries;
    }

    /// <summary>
    /// 外部版本与原分类及当前注册一起复核，失效事件不改变模型或新代目录。
    /// </summary>
    internal void PublishStoreVersion(UaNodeId categoryId, uint version, UaNode expected, Func<bool> current)
    {
        UaAliasCatalog? candidate = null;
        _server.AddressSpace.ApplyManagedUpdate(space =>
        {
            var catalog = Volatile.Read(ref _catalog); candidate = catalog;
            if (Volatile.Read(ref _stopped) != 0 || !current() || !catalog.Categories.TryGetValue(categoryId, out var category)
                || !ReferenceEquals(category.Nodes[0], expected) || !Owned(space, expected)) return new();
            var categories = new Dictionary<UaNodeId, UaAliasCategoryState>(catalog.Categories) { [categoryId] = category with { Version = version } };
            candidate = new(categories, catalog.MappingCount); return new();
        }, () => Volatile.Write(ref _catalog, candidate!));
    }

    /// <summary>
    /// 后端浏览快照不覆盖本地映射，整个分类物化在一份事务中发布；模型或注册变化时没有半刷新。
    /// </summary>
    internal void PublishStoreNodes(UaNodeId categoryId, UaAliasEntry[] snapshot, uint? version, UaNode expected,
        Func<bool> current, Func<bool> snapshotCurrent, CancellationToken token)
    {
        UaAliasCatalog? candidate = null;
        _server.AddressSpace.ApplyManagedUpdate(space =>
        {
            ThrowIfStopped(); var catalog = Volatile.Read(ref _catalog); var category = Category(catalog, categoryId, space);
            if (!current() || !ReferenceEquals(category.Nodes[0], expected)) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alias store registration was replaced.");
            if (!snapshotCurrent()) throw new UaException(UaStatusCodes.BadInvalidState, "The alias store changed while its snapshot was being refreshed.");
            if (category.Options.MaterializeNodes) ValidateBrowseBudget(catalog, categoryId, snapshot);
            var entries = new Dictionary<UaQualifiedName, UaAliasEntry>(); foreach (var entry in snapshot) entries.Add(entry.Name, entry);
            var browsed = new Dictionary<UaQualifiedName, UaAliasEntry>(category.BrowseEntries);
            var added = new List<UaNode>(); var removed = new List<UaNodeId>(); var references = new List<UaModelReference>();
            if (category.Options.MaterializeNodes)
            {
                var names = new HashSet<UaQualifiedName>(browsed.Keys); names.UnionWith(entries.Keys);
                foreach (var name in names) { token.ThrowIfCancellationRequested(); Materialize(space, category, name, entries, browsed, added, removed, references); }
            }
            var categories = new Dictionary<UaNodeId, UaAliasCategoryState>(catalog.Categories)
            {
                [categoryId] = category with { BrowseEntries = browsed, Materialized = category.Options.MaterializeNodes, Version = version ?? category.Version }
            };
            candidate = new(categories, catalog.MappingCount); return new(added, removed, references);
        }, () => Volatile.Write(ref _catalog, candidate!), token);
    }

    /// <summary>
    /// 本地、冻结及外部后端的可浏览映射共用实例预算，模型发布前整批检查，错误不会留下半份引用。
    /// </summary>
    private void ValidateBrowseBudget(UaAliasCatalog catalog, UaNodeId categoryId, IEnumerable<UaAliasEntry> snapshot)
    {
        long remaining = Limits().MaximumMappings;
        foreach (var existing in catalog.Categories.Values)
            if (existing.Options.Id != categoryId)
                foreach (var entry in existing.BrowseEntries.Values) remaining -= entry.Targets.Length;
        foreach (var entry in snapshot) remaining -= entry.Targets.Length;
        if (remaining < 0) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The alias browse snapshot budget is exhausted.");
    }

    /// <summary>
    /// 分类基础节点及方法先在局部构造，动态VersionTime只读取已发布内部快照，不在节点锁内调用宿主时钟。
    /// </summary>
    private UaAliasCategoryState CreateCategory(UaAliasCategoryOptions options, UaNodeId lastChangeId,
        UaAliasMethodBinding[] bindings, List<UaModelReference> references)
    {
        var nodes = new List<UaNode> { new(options.Id, NodeClass.Object, options.BrowseName, new(options.BrowseName.Name), typeDefinition: UaNodeIds.AliasNameCategoryType) };
        references.Add(new(options.ParentId, UaNodeIds.Organizes, options.Id));
        if (options.LastChange)
        {
            nodes.Add(new UaNode(lastChangeId, NodeClass.Variable, new(0, "LastChange"), new("LastChange"), UaNodeIds.VersionTime,
                typeDefinition: UaNodeIds.PropertyType, options: new UaNodeOptions
                {
                    ValueReader = () =>
                    {
                        var current = Volatile.Read(ref _catalog);
                        return current.Categories.TryGetValue(options.Id, out var category)
                            ? new(UaVariant.FromUInt32(category.Version)) : new(null, UaStatusCodes.BadNodeIdUnknown);
                    }
                }));
            references.Add(new(options.Id, UaNodeIds.HasProperty, lastChangeId));
        }
        foreach (var binding in bindings)
        {
            var declaration = Declaration(binding.DeclarationId); var node = MethodNode(binding.Id, declaration, options);
            nodes.Add(node); nodes.Add(node.Method!.CreateArgumentsNode(binding.InputId, true)); nodes.Add(node.Method.CreateArgumentsNode(binding.OutputId, false));
            references.Add(new(options.Id, UaNodeIds.HasComponent, node.NodeId));
            references.Add(new(node.NodeId, UaNodeIds.HasProperty, binding.InputId)); references.Add(new(node.NodeId, UaNodeIds.HasProperty, binding.OutputId));
        }
        return new(options, nodes.ToArray(), bindings, new(), new(), 0, false);
    }

    /// <summary>
    /// 只有变更方法附加加密和SecurityAdmin许可，查询方法仍沿普通服务器授权合同执行。
    /// </summary>
    private UaNode MethodNode(UaNodeId id, UaAliasMethod declaration, UaAliasCategoryOptions options)
    {
        var mutation = declaration.Id == UaNodeIds.AliasNameCategoryTypeAddAliasesToCategory || declaration.Id == UaNodeIds.AliasNameCategoryTypeDeleteAliasesFromCategory;
        var protection = mutation && options.RequireSecurityAdminForMutations ? new UaNodeOptions
        {
            AccessRestrictions = AccessRestrictionType.EncryptionRequired,
            RolePermissions = new[] {
                new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = PermissionType.Browse },
                new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAuthenticatedUser, Permissions = PermissionType.Browse },
                new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleSecurityAdmin, Permissions = PermissionType.Browse | PermissionType.Call } }
        } : null;
        var method = new UaMethod(declaration.Inputs, declaration.Outputs, HandleMethod)
        {
            Executable = options.Id != UaNodeIds.AliasNameCategoryType && options.Id != UaNodeIds.AliasNameCategoryTypeSubAliasNameCategoriesPlaceholder
        };
        return new(id, NodeClass.Method, new(0, declaration.Name), new(declaration.Name), method: method, options: protection);
    }

    /// <summary>
    /// 一个别名的目标在事务中整体替换，同编号重建前复核原实例；离线目标只保留标准正向身份。
    /// </summary>
    private static void Materialize(UaAddressSpace space, UaAliasCategoryState category, UaQualifiedName name,
        Dictionary<UaQualifiedName, UaAliasEntry> entries, Dictionary<UaQualifiedName, UaAliasEntry> browsed,
        List<UaNode> added, List<UaNodeId> removed, List<UaModelReference> references)
    {
        category.BrowseEntries.TryGetValue(name, out var previous);
        if (previous?.Node != null)
        {
            if (!Owned(space, previous.Node)) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "An alias node has been removed or replaced.");
            removed.Add(previous.Node.NodeId);
        }
        if (!entries.TryGetValue(name, out var entry)) { browsed.Remove(name); return; }
        var node = new UaNode(previous?.Node?.NodeId ?? ChildId(category.Options.Id), NodeClass.Object, name, new(name.Name), typeDefinition: UaNodeIds.AliasNameType);
        entry = entry with { Node = node }; entries[name] = entry; browsed[name] = entry; added.Add(node);
        references.Add(new(category.Options.Id, UaNodeIds.Organizes, node.NodeId));
        for (var index = 0; index < entry.Targets.Length; index++)
        {
            var target = entry.Targets[index];
            references.Add(new(node.NodeId, entry.ReferenceType, target.NodeId)
            {
                TargetNamespaceUri = target.NamespaceUri,
                TargetServerIndex = target.ServerIndex,
                TargetServerUri = entry.Servers[index],
                AllowUnresolvedAliasTarget = true
            });
        }
    }

    /// <summary>
    /// 线上输入已由UaMethod按源生成签名验证，实际操作仍依据当前对象分类和可选能力重新检查。
    /// </summary>
    private async ValueTask<CallMethodResult> HandleMethod(UaMethodContext context, CancellationToken cancellationToken)
    {
        ThrowIfStopped(); var catalog = Volatile.Read(ref _catalog); var category = Category(catalog, context.ObjectId, _server.AddressSpace);
        var id = context.MethodId;
        foreach (var binding in category.Methods) if (binding.Id == id) { id = binding.DeclarationId; break; }
        if (!Enabled(category.Options, id)) return new CallMethodResult { StatusCode = UaStatusCodes.BadNotSupported };
        var inputs = context.InputArguments; UaVariant output;
        if (id == UaNodeIds.AliasNameCategoryTypeFindAlias)
        {
            var matches = await Stores.FindAliasAsync(context.ObjectId, (string?)inputs.Span[0].Value, (UaNodeId)inputs.Span[1].Value!, cancellationToken).ConfigureAwait(false);
            var values = new UaExtensionObject[matches.Length];
            for (var index = 0; index < values.Length; index++) values[index] = UaMessageEncoding.EncodeExtension(matches[index]);
            output = new(UaBuiltInType.ExtensionObject, values, true);
        }
        else if (id == UaNodeIds.AliasNameCategoryTypeFindAliasVerbose)
        {
            var matches = await Stores.FindAliasVerboseAsync(context.ObjectId, (string?)inputs.Span[0].Value, (UaNodeId)inputs.Span[1].Value!, cancellationToken).ConfigureAwait(false);
            var values = new UaExtensionObject[matches.Length];
            for (var index = 0; index < values.Length; index++) values[index] = UaMessageEncoding.EncodeExtension(matches[index]);
            output = new(UaBuiltInType.ExtensionObject, values, true);
        }
        else if (id == UaNodeIds.AliasNameCategoryTypeAddAliasesToCategory)
            output = new(UaBuiltInType.StatusCode, await Stores.AddAliasesAsync(context.ObjectId, (string[]?)inputs.Span[0].Value ?? Array.Empty<string>(),
                (UaExpandedNodeId[]?)inputs.Span[1].Value ?? Array.Empty<UaExpandedNodeId>(), (string[]?)inputs.Span[2].Value,
                (UaNodeId)inputs.Span[3].Value!, cancellationToken).ConfigureAwait(false), true);
        else if (id == UaNodeIds.AliasNameCategoryTypeDeleteAliasesFromCategory)
            output = new(UaBuiltInType.StatusCode, await Stores.DeleteAliasesAsync(context.ObjectId, (string[]?)inputs.Span[0].Value ?? Array.Empty<string>(),
                (UaExpandedNodeId[]?)inputs.Span[1].Value ?? Array.Empty<UaExpandedNodeId>(), cancellationToken).ConfigureAwait(false), true);
        else return new CallMethodResult { StatusCode = UaStatusCodes.BadMethodInvalid };
        return new CallMethodResult { StatusCode = UaStatusCodes.Good, OutputArguments = new[] { output } };
    }

    /// <summary>
    /// 标准方法与实例绑定共享同一可选能力判断，不能通过类型方法绕开实例未发布的操作。
    /// </summary>
    private static bool Enabled(UaAliasCategoryOptions options, UaNodeId id)
        => id == UaNodeIds.AliasNameCategoryTypeFindAlias || id == UaNodeIds.AliasNameCategoryTypeFindAliasVerbose && options.FindAliasVerbose
            || id == UaNodeIds.AliasNameCategoryTypeAddAliasesToCategory && options.AddAliases
            || id == UaNodeIds.AliasNameCategoryTypeDeleteAliasesFromCategory && options.DeleteAliases;

    /// <summary>
    /// 内部方法身份必须存在于源生成目录，未知声明不会按字符串猜测参数合同。
    /// </summary>
    private static UaAliasMethod Declaration(UaNodeId id)
    {
        foreach (var method in UaAliasDeclarations.Methods) if (method.Id == id) return method;
        throw new UaException(UaStatusCodes.BadMethodInvalid, "The alias method declaration is unknown.");
    }

    /// <summary>
    /// 别名只允许非层次目标引用，不允许使用类型定义、编码或建模规则破坏节点模型。
    /// </summary>
    private static uint ValidateReference(UaAddressSpace space, UaNodeId id)
        => !id.IsNull && space.TryGetNode(id, out var node) && node!.NodeClass == NodeClass.ReferenceType
            && !node.IsAbstract && space.IsReferenceSubtype(id, UaNodeIds.NonHierarchicalReferences)
            && id != UaNodeIds.HasTypeDefinition && id != UaNodeIds.HasEncoding && id != UaNodeIds.HasModellingRule
            ? UaStatusCodes.Good : UaStatusCodes.BadReferenceTypeIdInvalid;

    /// <summary>
    /// 名称必须由完整Unicode标量组成，不能接受在线编码会替换为其他名称的孤立代理项。
    /// </summary>
    private static bool ValidName(string? name, int maximumLength)
    {
        if (string.IsNullOrEmpty(name) || name.Length > maximumLength) return false;
        var remaining = name.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out var consumed) != OperationStatus.Done) return false;
            remaining = remaining[consumed..];
        }
        return true;
    }

    /// <summary>
    /// 本地数字索引必须已注册，远端数字服务器索引必须可解析并与显式URI一致；离线命名空间使用绝对URI。
    /// </summary>
    private static uint ValidateTarget(UaAddressSpace space, UaExpandedNodeId target, string server)
    {
        if (target.NodeId.IsNull && string.IsNullOrEmpty(target.NamespaceUri)
            || !string.IsNullOrEmpty(target.NamespaceUri) && !Uri.TryCreate(target.NamespaceUri, UriKind.Absolute, out _))
            return UaStatusCodes.BadNodeIdInvalid;
        if (!string.IsNullOrEmpty(server) && !Uri.TryCreate(server, UriKind.Absolute, out _)) return UaStatusCodes.BadInvalidArgument;
        var context = space.TextEncodingContext;
        if (target.ServerIndex != 0)
        {
            if (target.ServerIndex >= context.ServerUris.Count
                || !string.IsNullOrEmpty(server) && context.ServerUris[(int)target.ServerIndex] != server)
                return UaStatusCodes.BadNodeIdInvalid;
        }
        else if ((string.IsNullOrEmpty(server) || server == context.ServerUris[0]) && string.IsNullOrEmpty(target.NamespaceUri)
            && target.NodeId.NamespaceIndex >= context.NamespaceUris.Count)
            return UaStatusCodes.BadNodeIdInvalid;
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 同一编号的替代节点不会被旧目录继续使用，分类方法和LastChange也共同核对原节点所有权。
    /// </summary>
    private static UaAliasCategoryState Category(UaAliasCatalog catalog, UaNodeId id, UaAddressSpace space)
    {
        if (!catalog.Categories.TryGetValue(id, out var category)) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alias category is unknown.");
        foreach (var node in category.Nodes)
            if (!Owned(space, node)) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "An alias category node has been removed or replaced.");
        return category;
    }

    /// <summary>
    /// 原节点引用是资源所有权依据，NodeId相等不能证明仍为同一实例。
    /// </summary>
    private static bool Owned(UaAddressSpace space, UaNode node)
        => space.TryGetNode(node.NodeId, out var current) && ReferenceEquals(node, current);

    /// <summary>
    /// 分类父链由安装路径保证无环，祖先判断仍保留固定工作边界。
    /// </summary>
    private static bool Descendant(UaAliasCatalog catalog, UaNodeId current, UaNodeId ancestor)
    {
        for (var depth = 0; depth <= MaximumCategoryDepth; depth++)
        {
            if (current == ancestor) return true;
            if (!catalog.Categories.TryGetValue(current, out var category)) return false;
            current = category.Options.ParentId;
        }
        return false;
    }

    /// <summary>
    /// 深度只在新增冷路径计算，不为每次浏览或协议采样创建永久索引。
    /// </summary>
    private static int Depth(UaAliasCatalog catalog, UaNodeId id)
    {
        var depth = 0;
        while (catalog.Categories.TryGetValue(id, out var category)) { depth++; id = category.Options.ParentId; }
        return depth;
    }

    /// <summary>
    /// 短时连续变更及墙钟回拨仍得到不同VersionTime，UInt32回卷跳过未初始化的零版本。
    /// </summary>
    private static uint NextVersion(uint previous, DateTimeOffset now)
    {
        var seconds = Math.Max(0, (now - VersionEpoch).Ticks / TimeSpan.TicksPerSecond);
        var current = unchecked((uint)seconds);
        return current > previous ? current : previous == uint.MaxValue ? 1 : previous + 1;
    }

    /// <summary>
    /// 实例子节点使用已注册应用命名空间中的独立GUID，不把业务编号混进标准数字常量。
    /// </summary>
    private static UaNodeId ChildId(UaNodeId parent) => new(Guid.NewGuid(), parent.NamespaceIndex == 0 ? (ushort)1 : parent.NamespaceIndex);

    /// <summary>
    /// 三个标准分类由服务器终身持有，自定义分类才允许运行时整组退场。
    /// </summary>
    private static bool IsStandard(UaNodeId id) => id == UaNodeIds.Aliases || id == UaNodeIds.TagVariables || id == UaNodeIds.Topics;

    /// <summary>
    /// 当前服务器配置先验后才能进入任何有界目录操作。
    /// </summary>
    private UaAliasOptions Limits()
    {
        var limits = _server.AliasOptions; ArgumentNullException.ThrowIfNull(limits); limits.Validate(); return limits;
    }

    /// <summary>
    /// 查询工作耗尽与合法无匹配分别返回，避免把拒绝伪装为成功空结果。
    /// </summary>
    private static UaException SearchBudget() => new(UaStatusCodes.BadQueryTooComplex, "The alias search work budget is exhausted.");

    /// <summary>
    /// 目录已停止时不允许宿主借用句柄在服务器退场后创建新模型。
    /// </summary>
    private void ThrowIfStopped() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) != 0, this);

    /// <summary>
    /// 无额外后台任务需要等待，停止标记仍通过模型事务排序，已进入的变更会先完整提交。
    /// </summary>
    internal void Stop()
        => _server.AddressSpace.ApplyManagedUpdate(static _ => new(), () => Volatile.Write(ref _stopped, 1));
}
