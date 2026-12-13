using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 通过标准服务发现运行时类型，合并同类型并发装载并固定会话命名空间代次。
/// </summary>
public sealed class UaComplexTypeLoader : IDisposable
{
    /// <summary>
    /// 装载使用调用方已有的服务通道，不建立隐藏连接。
    /// </summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>按当前服务会话已验证的读取批次，避免复杂类型元数据反复试探已拒绝的数量。</summary>
    private int _maxNodesPerRead;

    /// <summary>按当前服务会话已验证的浏览批次，避免类型目录反复试探已拒绝的数量。</summary>
    private int _maxNodesPerBrowse;

    /// <summary>
    /// 真实客户端提供会话代次通知，自定义传输仍由其所有者显式失效。
    /// </summary>
    private readonly IUaSessionSource? _client;

    /// <summary>
    /// 保护装载登记、命名空间快照和模型代次。
    /// </summary>
    private readonly object _stateGate = new();

    /// <summary>
    /// 同类型请求共享一个任务，完成后移除登记避免保留任务结果。
    /// </summary>
    private readonly Dictionary<UaNodeId, Lazy<Task<UaTypeDescriptor>>> _loads = new();

    /// <summary>
    /// 串行发现与发布依赖闭包，避免交叉注册相同依赖。
    /// </summary>
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    /// <summary>
    /// 装载器释放时取消所有共享网络操作，单个等待者取消不影响其他等待者。
    /// </summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>
    /// 只允许同一代装载结果回填缓存。
    /// </summary>
    private int _generation;

    /// <summary>
    /// 当前代已完成读取的命名空间 URI 表。
    /// </summary>
    private string[]? _namespaceUris;

    /// <summary>
    /// 释放后拒绝新装载与失效操作。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 绑定服务传输与可选共享注册表。
    /// </summary>
    public UaComplexTypeLoader(IUaServiceTransport transport, UaComplexTypeRegistry? registry = null)
        : this(transport, 0, 0, registry)
    {
    }

    /// <summary>绑定现有服务通道及已公布的 Read、Browse 节点上限；零表示尚未获知。</summary>
    /// <param name="transport">当前会话使用的服务传输。</param>
    /// <param name="maxNodesPerRead">单次 Read 的已知节点上限；零表示未知，负数无效。</param>
    /// <param name="maxNodesPerBrowse">单次 Browse 的已知节点上限；零表示未知，负数无效。</param>
    /// <param name="registry">可选的类型注册表；省略时为本装载器创建注册表。</param>
    /// <exception cref="ArgumentOutOfRangeException">任一节点上限为负数。</exception>
    public UaComplexTypeLoader(IUaServiceTransport transport, int maxNodesPerRead, int maxNodesPerBrowse,
        UaComplexTypeRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (maxNodesPerRead < 0) throw new ArgumentOutOfRangeException(nameof(maxNodesPerRead));
        if (maxNodesPerBrowse < 0) throw new ArgumentOutOfRangeException(nameof(maxNodesPerBrowse));
        _transport = transport;
        _maxNodesPerRead = maxNodesPerRead;
        _maxNodesPerBrowse = maxNodesPerBrowse;
        Registry = registry ?? new UaComplexTypeRegistry();
        _client = transport as IUaSessionSource;
        if (_client != null)
        {
            _client.SessionContextChanged += OnSessionContextChanged;
        }
    }

    /// <summary>
    /// 发布完整依赖图后才可查询到的执行计划。
    /// </summary>
    public UaComplexTypeRegistry Registry { get; }

    /// <summary>
    /// 模型监控必须复用装载器的实际传输，防止同句柄的另一会话误清除当前目录。
    /// </summary>
    internal IUaServiceTransport Transport => _transport;

    /// <summary>捕获已发现类型及同代命名空间的不可变闭包，可在源会话退出后导入其他服务器。</summary>
    public UaComplexTypeSnapshot CaptureModel(UaNodeId dataTypeId)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_namespaceUris == null) throw new InvalidOperationException("Discover the data type before capturing its model.");
            return new(dataTypeId, _namespaceUris, Registry.GetDescriptors());
        }
    }

    /// <summary>
    /// 通知只使同代会话的模型失效；释放后的排队通知和旧会话迟到结果均不触碰新目录。
    /// </summary>
    internal void InvalidateModel(UaNodeId authenticationToken)
    {
        lock (_stateGate)
        {
            if (!_disposed && (_client == null || _client.AuthenticationToken == authenticationToken))
            {
                InvalidateCore();
            }
        }
    }

    /// <summary>
    /// 捕获当前已发现类型与同代 URI 表后导出 NodeSet2，后继失效不会改写已经捕获的模型快照。
    /// </summary>
    public byte[] ExportNodeSet(UaEncodingLimits? limits = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<UaTypeDescriptor> descriptors;
        string[] namespaces;
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            descriptors = Registry.GetDescriptors();
            if (_namespaceUris == null || descriptors.Count == 0)
            {
                throw new InvalidOperationException("Discover a complete model before exporting a NodeSet.");
            }
            namespaces = _namespaceUris;
        }
        return UaNodeSetExporter.Export(descriptors, namespaces, limits, cancellationToken);
    }

    /// <summary>
    /// 将同代完整闭包导出为 NodeSet 与 BSD 模型包，保留旧版字典的非 Int32 枚举线宽。
    /// </summary>
    public UaBinaryModelPackage ExportBinaryModel(UaEncodingLimits? limits = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<UaTypeDescriptor> descriptors;
        string[] namespaces;
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            descriptors = Registry.GetDescriptors();
            if (_namespaceUris == null || descriptors.Count == 0)
            {
                throw new InvalidOperationException("Discover a complete model before exporting a Binary model package.");
            }
            namespaces = _namespaceUris;
        }
        return UaBinaryModelExporter.Export(descriptors, namespaces, limits, cancellationToken);
    }

    /// <summary>
    /// 捕获同一会话代次的 XML 类型系统和全部描述，不编译远端 XSD，失败或失效不返回部分目录。
    /// </summary>
    public async ValueTask<IReadOnlyList<UaXmlDictionary>> LoadXmlDictionariesAsync(CancellationToken cancellationToken = default)
    {
        int generation;
        CancellationToken lifetime;
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation;
            lifetime = _lifetime.Token;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
        await _loadGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            string[]? namespaces;
            lock (_stateGate)
            {
                EnsureGeneration(generation);
                namespaces = _namespaceUris;
            }
            if (namespaces == null)
            {
                var response = await _transport.ReadAsync(new ReadRequest
                {
                    TimestampsToReturn = TimestampsToReturn.Neither,
                    NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } }
                }, linked.Token).ConfigureAwait(false);
                if (response.Results is not { Length: 1 } || (response.Results[0].StatusCode & UaStatusCodeMasks.BadSeverity) != 0
                    || response.Results[0].Value?.Value is not string[] uris || uris.Length == 0
                    || uris.Length > ushort.MaxValue + 1 || uris[0] != UaBinarySchema.UaNamespaceUri)
                    throw new UaException(UaStatusCodes.BadDecodingError, "Server namespace table is not available or invalid.");
                namespaces = (string[])uris.Clone();
            }
            var discovery = CreateLegacyTypeDiscovery(namespaces);
            var result = await discovery.LoadXmlDictionariesAsync(linked.Token).ConfigureAwait(false);
            lock (_stateGate)
            {
                EnsureGeneration(generation);
                _namespaceUris = namespaces;
            }
            return result;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// 装载自定义类型或 Decimal 特殊内置声明；取消只结束当前调用方的等待，不取消其他共享等待者。
    /// </summary>
    public async ValueTask<UaTypeDescriptor> LoadAsync(UaNodeId dataTypeId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (dataTypeId.IsNull || UaComplexTypeRegistry.TryBuiltIn(dataTypeId, out _) && dataTypeId != new UaNodeId(UaDataTypeIds.Decimal))
            throw new ArgumentException("Type discovery requires a custom data type or Decimal identifier.", nameof(dataTypeId));
        Lazy<Task<UaTypeDescriptor>> load;
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Registry.TryGet(dataTypeId, out var existing))
                return existing!;
            if (!_loads.TryGetValue(dataTypeId, out load!))
            {
                if (_loads.Count >= Registry.MaximumTypes)
                    throw new UaException(UaStatusCodes.BadOutOfMemory, "Complex type discovery capacity exceeded.");
                var generation = _generation;
                var lifetime = _lifetime.Token;
                load = new Lazy<Task<UaTypeDescriptor>>(() => LoadGraphAsync(dataTypeId, generation, lifetime),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                _loads.Add(dataTypeId, load);
            }
        }
        return await load.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 命名空间表和依赖图使用同一代次；失败不留下类型或故障任务缓存。
    /// </summary>
    private async Task<UaTypeDescriptor> LoadGraphAsync(UaNodeId id, int generation, CancellationToken cancellationToken)
    {
        var entered = false;
        try
        {
            await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            string[]? namespaces;
            lock (_stateGate)
            {
                EnsureGeneration(generation);
                if (Registry.TryGet(id, out var existing))
                    return existing!;
                namespaces = _namespaceUris;
            }
            if (namespaces == null)
            {
                var response = await _transport.ReadAsync(new ReadRequest
                {
                    TimestampsToReturn = TimestampsToReturn.Neither,
                    NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } }
                }, cancellationToken).ConfigureAwait(false);
                if (response.Results is not { Length: 1 } || (response.Results[0].StatusCode & UaStatusCodeMasks.BadSeverity) != 0
                    || response.Results[0].Value?.Value is not string[] uris || uris.Length == 0
                    || uris.Length > ushort.MaxValue + 1 || uris[0] != "http://opcfoundation.org/UA/")
                    throw new UaException(UaStatusCodes.BadDecodingError, "Server namespace table is not available or invalid.");
                namespaces = (string[])uris.Clone();
                lock (_stateGate)
                {
                    EnsureGeneration(generation);
                    _namespaceUris = namespaces;
                }
            }
            var graph = new Dictionary<UaNodeId, UaTypeDescriptor>();
            var discovery = CreateLegacyTypeDiscovery(namespaces);
            await DiscoverAsync(id, namespaces, graph, new HashSet<UaNodeId>(), discovery, 0, cancellationToken).ConfigureAwait(false);
            lock (_stateGate)
            {
                EnsureGeneration(generation);
                Registry.Register(graph.Values);
            }
            return graph[id];
        }
        finally
        {
            lock (_stateGate)
            {
                if (generation == _generation)
                    _loads.Remove(id);
            }
            if (entered)
                _loadGate.Release();
        }
    }

    /// <summary>
    /// 读取 DataTypeDefinition 和名称；递归字段允许引用正在发现的类型，深度和类型数受限。
    /// </summary>
    private async ValueTask DiscoverAsync(UaNodeId id, string[] namespaces, Dictionary<UaNodeId, UaTypeDescriptor> graph,
        HashSet<UaNodeId> active, UaLegacyTypeDiscovery discovery, int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (UaComplexTypeRegistry.TryBuiltIn(id, out _) && id != new UaNodeId(UaDataTypeIds.Decimal)
            || graph.ContainsKey(id) || Registry.TryGet(id, out _) || active.Contains(id))
            return;
        if (depth >= 100 || graph.Count + active.Count >= Registry.MaximumTypes)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "Complex type dependency limit exceeded.");
        if (id.NamespaceIndex >= namespaces.Length)
            throw new UaException(UaStatusCodes.BadDecodingError, "Unknown data type namespace index.");
        active.Add(id);
        var values = await ReadDefinitionAttributesAsync(id, cancellationToken).ConfigureAwait(false);
        if ((values[1].StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Incomplete data type definition or browse name response.");
        var name = values[1].Value?.Value is UaQualifiedName browseName ? browseName.Name ?? id.ToString() : id.ToString();
        var definitionValue = values[0];
        var definition = (definitionValue.StatusCode & UaStatusCodeMasks.BadSeverity) == 0 && definitionValue.Value?.Value is UaExtensionObject extension
            ? UaMessageEncoding.DecodeExtension(extension) : null;
        UaTypeDescriptor descriptor;
        if (definition is StructureDefinition structure)
        {
            var abstractValue = values[2];
            if ((abstractValue.StatusCode & UaStatusCodeMasks.BadSeverity) != 0 || abstractValue.Value?.Value is not bool isAbstract)
                throw new UaException((abstractValue.StatusCode & UaStatusCodeMasks.BadSeverity) != 0
                    ? abstractValue.StatusCode : UaStatusCodes.BadDecodingError, "Structure abstract metadata is not available or invalid.");
            UaTypeDescriptor? parent = null;
            if (!structure.BaseDataType.IsNull && structure.BaseDataType.NamespaceIndex != 0)
            {
                await DiscoverAsync(structure.BaseDataType, namespaces, graph, active, discovery, depth + 1, cancellationToken).ConfigureAwait(false);
                if (!graph.TryGetValue(structure.BaseDataType, out parent) && !Registry.TryGet(structure.BaseDataType, out parent))
                    throw new UaException(UaStatusCodes.BadDecodingError, "Structure base is missing or cyclic.");
            }
            var fields = new List<UaFieldDescriptor>();
            foreach (var field in structure.Fields ?? Array.Empty<StructureField>())
            {
                if (field.ValueRank is not (UaValueRanks.Scalar or >= UaValueRanks.OneDimension) || field.ValueRank > 32)
                    throw new UaException(UaStatusCodes.BadDecodingError, "Structure field requires a fixed scalar or array rank.");
                var subtyped = structure.StructureType is StructureType.StructureWithSubtypedValues or StructureType.UnionWithSubtypedValues;
                var allowSubtypes = subtyped && field.IsOptional;
                fields.Add(new UaFieldDescriptor(field.Name ?? throw new UaException(UaStatusCodes.BadDecodingError, "Structure field has no name."),
                    field.DataType, field.ValueRank >= 0,
                    structure.StructureType == StructureType.StructureWithOptionalFields && field.IsOptional,
                    allowSubtypes, Math.Max(1, field.ValueRank)));
                if (!allowSubtypes)
                    await DiscoverAsync(field.DataType, namespaces, graph, active, discovery, depth + 1, cancellationToken).ConfigureAwait(false);
            }
            var kind = structure.StructureType switch
            {
                StructureType.Structure or StructureType.StructureWithSubtypedValues => UaTypeKind.Structure,
                StructureType.StructureWithOptionalFields => UaTypeKind.OptionalStructure,
                StructureType.Union or StructureType.UnionWithSubtypedValues => UaTypeKind.Union,
                _ => throw new UaException(UaStatusCodes.BadDecodingError, "Invalid runtime StructureType.")
            };
            var xmlEncoding = await discovery.FindEncodingAsync(id, UaXmlNames.DefaultXml, cancellationToken).ConfigureAwait(false);
            var xmlNamespace = await discovery.FindXmlNamespaceAsync(xmlEncoding, cancellationToken).ConfigureAwait(false);
            var inherited = parent?.Fields.Count ?? 0;
            if (inherited > fields.Count)
                throw new UaException(UaStatusCodes.BadDecodingError, "Structure definition omits inherited fields.");
            for (var index = 0; index < inherited; index++)
                fields[index] = fields[index] with { XmlNamespaceUri = parent!.Fields[index].XmlNamespaceUri ?? parent.XmlNamespaceUri };
            descriptor = new UaTypeDescriptor(id, structure.DefaultEncodingId, name, kind, fields,
                namespaceUri: namespaces[id.NamespaceIndex], xmlEncodingId: xmlEncoding,
                xmlNamespaceUri: xmlNamespace, baseDataTypeId: structure.BaseDataType, inheritedFieldCount: inherited, isAbstract: isAbstract);
        }
        else if (definition is EnumDefinition enumeration)
        {
            var storage = await FindBaseStorageAsync(id, namespaces, new HashSet<UaNodeId>(), depth, cancellationToken).ConfigureAwait(false);
            var members = new List<UaEnumMember>();
            foreach (var field in enumeration.Fields ?? Array.Empty<EnumField>())
                members.Add(new UaEnumMember(field.Name ?? field.Value.ToString(CultureInfo.InvariantCulture),
                    field.Value, field.DisplayName, field.Description));
            try
            {
                if (storage.OptionSet)
                {
                    var encoding = await FindOptionSetEncodingAsync(id, namespaces, cancellationToken).ConfigureAwait(false);
                    var xml = await discovery.FindEncodingAsync(id, UaXmlNames.DefaultXml, cancellationToken).ConfigureAwait(false);
                    var xmlNamespace = await discovery.FindXmlNamespaceAsync(xml, cancellationToken).ConfigureAwait(false);
                    descriptor = CreateOptionSet(id, encoding, name, UaBuiltInType.ExtensionObject, members, namespaces[id.NamespaceIndex], xml, xmlNamespace);
                }
                else if (storage.Enumeration)
                {
                    descriptor = new UaTypeDescriptor(id, default, name, UaTypeKind.Enumeration, enumMembers: members,
                        namespaceUri: namespaces[id.NamespaceIndex]);
                }
                else
                {
                    descriptor = CreateOptionSet(id, default, name, storage.Storage, members, namespaces[id.NamespaceIndex]);
                }
            }
            catch (ArgumentException exception)
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Invalid OptionSet or enumeration definition.", exception);
            }
        }
        else
        {
            if ((definitionValue.StatusCode & UaStatusCodeMasks.BadSeverity) != 0 && definitionValue.StatusCode is not (UaStatusCodes.BadAttributeIdInvalid or UaStatusCodes.BadNotReadable))
                throw new UaException(definitionValue.StatusCode, "Data type definition read failed.");
            var baseType = await FindBaseStorageAsync(id, namespaces, new HashSet<UaNodeId>(), depth, cancellationToken).ConfigureAwait(false);
            if (baseType.OptionSet)
            {
                var members = await FindOptionSetMembersAsync(id, namespaces, cancellationToken).ConfigureAwait(false);
                var encoding = await FindOptionSetEncodingAsync(id, namespaces, cancellationToken).ConfigureAwait(false);
                var xml = await discovery.FindEncodingAsync(id, UaXmlNames.DefaultXml, cancellationToken).ConfigureAwait(false);
                var xmlNamespace = await discovery.FindXmlNamespaceAsync(xml, cancellationToken).ConfigureAwait(false);
                descriptor = CreateOptionSet(id, encoding, name, UaBuiltInType.ExtensionObject, members, namespaces[id.NamespaceIndex], xml, xmlNamespace);
            }
            else if (baseType.Storage == UaBuiltInType.ExtensionObject && !baseType.Decimal)
            {
                var plans = await discovery.LoadAsync(id, cancellationToken).ConfigureAwait(false);
                foreach (var plan in plans)
                {
                    if (!Registry.TryGet(plan.DataTypeId, out _))
                    {
                        graph.TryAdd(plan.DataTypeId, plan);
                    }
                }
                if (!graph.ContainsKey(id))
                {
                    throw new UaException(UaStatusCodes.BadDecodingError, "Binary type dictionary does not define the requested data type.");
                }
                foreach (var plan in plans)
                {
                    foreach (var field in plan.Fields)
                    {
                        await DiscoverAsync(field.DataTypeId, namespaces, graph, active, discovery, depth + 1, cancellationToken).ConfigureAwait(false);
                    }
                }
                active.Remove(id);
                return;
            }
            else if (baseType.Enumeration)
            {
                descriptor = await DiscoverEnumerationAsync(id, name, namespaces, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var options = baseType.Storage is UaBuiltInType.Byte or UaBuiltInType.UInt16 or UaBuiltInType.UInt32 or UaBuiltInType.UInt64
                    ? await FindOptionSetMembersAsync(id, namespaces, cancellationToken).ConfigureAwait(false) : null;
                if (options == null && baseType.Parent.NamespaceIndex != 0)
                    await DiscoverAsync(baseType.Parent, namespaces, graph, active, discovery, depth + 1, cancellationToken).ConfigureAwait(false);
                descriptor = options == null
                    ? new UaTypeDescriptor(id, default, name, UaTypeKind.ScalarAlias, enumStorage: baseType.Storage,
                        namespaceUri: namespaces[id.NamespaceIndex], baseDataTypeId: baseType.Parent)
                    : CreateOptionSet(id, default, name, baseType.Storage, options, namespaces[id.NamespaceIndex]);
            }
        }
        graph.Add(id, descriptor);
        active.Remove(id);
    }

    /// <summary>按已知读取上限提交三项类型元数据，服务端拒绝时缩批并按请求位置还原结果。</summary>
    private async ValueTask<UaDataValue[]> ReadDefinitionAttributesAsync(UaNodeId id, CancellationToken cancellationToken)
    {
        var reads = new[]
        {
            new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.DataTypeDefinition },
            new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.BrowseName },
            new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.IsAbstract }
        };
        var values = new UaDataValue[reads.Length];
        var offset = 0;
        while (offset < reads.Length)
        {
            var count = GetReadBatchSize(reads.Length - offset);
            var batch = reads.AsSpan(offset, count).ToArray();
            try
            {
                var response = await _transport.ReadAsync(new ReadRequest
                {
                    TimestampsToReturn = TimestampsToReturn.Neither,
                    NodesToRead = batch
                }, cancellationToken).ConfigureAwait(false);
                if (response.ResponseHeader.ServiceResult == UaStatusCodes.BadTooManyOperations)
                    throw new UaException(response.ResponseHeader.ServiceResult, "The server rejected the type metadata read batch.") { IsServiceResponse = true };
                if ((response.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) != 0)
                    throw new UaException(response.ResponseHeader.ServiceResult, "The type metadata read failed.") { IsServiceResponse = true };
                if (response.Results is not { } results || results.Length != count)
                    throw new UaException(UaStatusCodes.BadUnexpectedError, "The type metadata response does not match its request count.");
                Array.Copy(results, 0, values, offset, count);
                offset += count;
            }
            catch (UaException exception) when (exception.IsServiceResponse
                && exception.StatusCode == UaStatusCodes.BadTooManyOperations && count > 1)
            {
                ReduceReadBatchSize(count);
            }
        }
        return values;
    }

    /// <summary>并发或递归装载遇到服务限制时，原子保留已经验证的较小读取批次。</summary>
    private void ReduceReadBatchSize(int rejectedCount)
    {
        LowerBatchLimit(ref _maxNodesPerRead, rejectedCount);
    }

    /// <summary>使用服务端已公布或请求失败后学习的读取上限。</summary>
    private int GetReadBatchSize(int remaining) => GetBatchSize(Volatile.Read(ref _maxNodesPerRead), remaining);

    /// <summary>使用服务端已公布或请求失败后学习的浏览上限。</summary>
    private int GetBrowseBatchSize(int remaining) => GetBatchSize(Volatile.Read(ref _maxNodesPerBrowse), remaining);

    /// <summary>服务端拒绝浏览批次后保留已验证的较小上限。</summary>
    private void ReduceBrowseBatchSize(int rejectedCount) => LowerBatchLimit(ref _maxNodesPerBrowse, rejectedCount);

    /// <summary>所有类型发现路径复用本装载器的会话级浏览限制状态。</summary>
    private UaLegacyTypeDiscovery CreateLegacyTypeDiscovery(string[] namespaces)
        => new(_transport, namespaces, Registry.MaximumTypes, GetBrowseBatchSize, ReduceBrowseBatchSize);

    /// <summary>零表示未知上限；正值限制下一批不超过服务端能力。</summary>
    private static int GetBatchSize(int limit, int remaining) => limit > 0 ? Math.Min(limit, remaining) : remaining;

    /// <summary>读取或浏览遇到服务限制时，原子保留已经验证的较小批次。</summary>
    private static void LowerBatchLimit(ref int currentLimit, int rejectedCount)
    {
        var learnedLimit = Math.Max(1, (rejectedCount + 1) / 2);
        while (true)
        {
            var current = Volatile.Read(ref currentLimit);
            if (current != 0 && current <= learnedLimit) return;
            if (Interlocked.CompareExchange(ref currentLimit, learnedLimit, current) == current) return;
        }
    }

    /// <summary>
    /// 两种发现入口共享位索引与固定布局校验，远端无效元数据统一转换为协议解码错误。
    /// </summary>
    private static UaTypeDescriptor CreateOptionSet(UaNodeId id, UaNodeId encoding, string name, UaBuiltInType storage,
        IEnumerable<UaEnumMember>? members, string namespaceUri, UaNodeId xmlEncodingId = default, string? xmlNamespaceUri = null)
    {
        try
        {
            var structured = storage == UaBuiltInType.ExtensionObject;
            return new UaTypeDescriptor(id, encoding, name, structured ? UaTypeKind.OptionSet : UaTypeKind.IntegerOptionSet,
                structured ? new[] { new UaFieldDescriptor("Value", UaNodeIds.ByteString, XmlNamespaceUri: UaXmlNames.TypesNamespace),
                    new UaFieldDescriptor("ValidBits", UaNodeIds.ByteString, XmlNamespaceUri: UaXmlNames.TypesNamespace) } : null,
                enumStorage: structured ? UaBuiltInType.Int32 : storage, enumMembers: members, namespaceUri: namespaceUri,
                xmlEncodingId: xmlEncodingId, xmlNamespaceUri: xmlNamespaceUri);
        }
        catch (ArgumentException exception)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid OptionSet definition.", exception);
        }
    }

    /// <summary>
    /// 沿反向 HasSubtype 查找标量存储；不接受远端服务器引用、含糊父类或继承环。
    /// </summary>
    private async ValueTask<(UaBuiltInType Storage, bool Enumeration, bool OptionSet, UaNodeId Parent, bool Decimal)> FindBaseStorageAsync(UaNodeId id, string[] namespaces, HashSet<UaNodeId> visited,
        int depth, CancellationToken cancellationToken)
    {
        if (id == new UaNodeId(UaDataTypeIds.Decimal))
            return (UaBuiltInType.ExtensionObject, false, false, UaNodeIds.Number, true);
        if (UaComplexTypeRegistry.TryBuiltIn(id, out var primitive))
            return (primitive, false, false, default, false);
        if (id == UaNodeIds.Enumeration)
            return (UaBuiltInType.Int32, true, false, default, false);
        if (id == UaNodeIds.OptionSet)
            return (UaBuiltInType.ExtensionObject, false, true, default, false);
        if (depth >= 100 || !visited.Add(id))
            throw new UaException(UaStatusCodes.BadDecodingError, "Cyclic data type inheritance.");
        var legacy = CreateLegacyTypeDiscovery(namespaces);
        var parents = await legacy.BrowseAsync(id, UaNodeIds.HasSubtype, BrowseDirection.Inverse, cancellationToken).ConfigureAwait(false);
        if (parents.Count != 1)
            throw new UaException(UaStatusCodes.BadDecodingError, "Data type definition and unambiguous local base type are not available.");
        var parent = legacy.LocalId(parents[0].NodeId);
        var storage = await FindBaseStorageAsync(parent, namespaces, visited, depth + 1, cancellationToken).ConfigureAwait(false);
        return (storage.Storage, storage.Enumeration, storage.OptionSet, parent, storage.Decimal);
    }

    /// <summary>
    /// 结构 OptionSet 的 EnumDefinition 不携带编码身份，通过标准正向 HasEncoding 完整浏览后选择 Default Binary。
    /// </summary>
    private async ValueTask<UaNodeId> FindOptionSetEncodingAsync(UaNodeId id, string[] namespaces, CancellationToken cancellationToken)
    {
        var discovery = CreateLegacyTypeDiscovery(namespaces);
        var selected = await discovery.FindEncodingAsync(id, UaXmlNames.DefaultBinary, cancellationToken).ConfigureAwait(false);
        if (selected.IsNull)
        {
            throw new UaException(UaStatusCodes.BadDataEncodingUnsupported, "Structure OptionSet has no Default Binary encoding.");
        }
        return selected;
    }

    /// <summary>
    /// 没有 DataTypeDefinition 的位集合按标准 OptionSetValues 属性取得位索引；空标签保留为未命名位。
    /// </summary>
    private async ValueTask<List<UaEnumMember>?> FindOptionSetMembersAsync(UaNodeId id, string[] namespaces, CancellationToken cancellationToken)
    {
        var discovery = CreateLegacyTypeDiscovery(namespaces);
        var properties = await discovery.BrowseAsync(id, UaNodeIds.HasProperty, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false);
        UaNodeId selected = default;
        foreach (var property in properties)
        {
            if (property.BrowseName.NamespaceIndex != 0 || property.BrowseName.Name != "OptionSetValues")
            {
                continue;
            }
            if (!selected.IsNull)
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Duplicate OptionSetValues property.");
            }
            selected = discovery.LocalId(property.NodeId);
        }
        if (selected.IsNull)
        {
            return null;
        }
        var response = await _transport.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = selected, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken).ConfigureAwait(false);
        if (response.Results is not { Length: 1 } || (response.Results[0].StatusCode & UaStatusCodeMasks.BadSeverity) != 0
            || response.Results[0].Value is not { Type: UaBuiltInType.LocalizedText, IsArray: true } variant
            || variant.Value is not UaLocalizedText[] labels)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "OptionSetValues must contain a LocalizedText array.");
        }
        var members = new List<UaEnumMember>();
        for (var index = 0; index < labels.Length; index++)
        {
            if (!string.IsNullOrEmpty(labels[index].Text))
            {
                members.Add(new UaEnumMember(labels[index].Text!, index, labels[index]));
            }
        }
        return members;
    }

    /// <summary>
    /// 旧版枚举优先读取标准属性，稀疏值保留实际 Int64 元数据；没有属性时再查询 Binary 字典。
    /// </summary>
    private async ValueTask<UaTypeDescriptor> DiscoverEnumerationAsync(UaNodeId id, string name, string[] namespaces,
        CancellationToken cancellationToken)
    {
        var legacy = CreateLegacyTypeDiscovery(namespaces);
        var properties = await legacy.BrowseAsync(id, UaNodeIds.HasProperty, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false);
        ReferenceDescription? values = null;
        ReferenceDescription? strings = null;
        foreach (var property in properties)
        {
            if (property.BrowseName.NamespaceIndex != 0 || property.NodeId.ServerIndex != 0 || property.NodeId.NamespaceUri != null)
            {
                continue;
            }
            if (property.BrowseName.Name == "EnumValues")
            {
                if (values != null)
                {
                    throw new UaException(UaStatusCodes.BadDecodingError, "Duplicate EnumValues property.");
                }
                values = property;
            }
            else if (property.BrowseName.Name == "EnumStrings")
            {
                if (strings != null)
                {
                    throw new UaException(UaStatusCodes.BadDecodingError, "Duplicate EnumStrings property.");
                }
                strings = property;
            }
        }
        var selected = values ?? strings;
        var members = new List<UaEnumMember>();
        if (selected != null)
        {
            var response = await _transport.ReadAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = selected.NodeId.NodeId, AttributeId = UaAttributeIds.Value } }
            }, cancellationToken).ConfigureAwait(false);
            if (response.Results is not { Length: 1 })
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Incomplete enumeration property response.");
            }
            var result = response.Results[0];
            if ((result.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
            {
                throw new UaException(result.StatusCode, "Enumeration property read failed.");
            }
            if (values != null && result.Value?.Value is UaExtensionObject[] entries)
            {
                foreach (var entry in entries)
                {
                    if (UaMessageEncoding.DecodeExtension(entry) is not EnumValueType member)
                    {
                        throw new UaException(UaStatusCodes.BadDecodingError, "EnumValues contains an invalid entry.");
                    }
                    members.Add(new UaEnumMember(member is EnumField field && !string.IsNullOrWhiteSpace(field.Name) ? field.Name
                        : member.DisplayName.Text ?? member.Value.ToString(CultureInfo.InvariantCulture),
                        member.Value, member.DisplayName, member.Description));
                }
            }
            else if (values == null && result.Value?.Value is UaLocalizedText[] labels)
            {
                for (var index = 0; index < labels.Length; index++)
                {
                    members.Add(new UaEnumMember(labels[index].Text ?? index.ToString(CultureInfo.InvariantCulture), index, labels[index]));
                }
            }
            else
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Enumeration property value has the wrong type.");
            }
        }
        else
        {
            var dictionary = await legacy.LoadEnumerationAsync(id, name, namespaces[id.NamespaceIndex], cancellationToken).ConfigureAwait(false);
            if (dictionary != null)
            {
                return dictionary;
            }
        }
        return new UaTypeDescriptor(id, default, name, UaTypeKind.Enumeration, enumMembers: members, namespaceUri: namespaces[id.NamespaceIndex]);
    }

    /// <summary>
    /// 锁内确认装载仍属于当前会话模型，不允许旧网络结果污染新缓存。
    /// </summary>
    private void EnsureGeneration(int generation)
    {
        if (_disposed || generation != _generation)
            throw new UaException(UaStatusCodes.BadSessionIdInvalid, "Complex type mapping changed during discovery.");
    }

    /// <summary>
    /// 会话映射或模型变化时整体失效；旧装载可以退场但不能发布结果。
    /// </summary>
    public void Invalidate()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            InvalidateCore();
        }
    }

    /// <summary>
    /// 客户端的实际会话转换同步失效全部索引；已解除订阅的在途通知不再操作已释放装载器。
    /// </summary>
    private void OnSessionContextChanged()
    {
        lock (_stateGate)
        {
            if (!_disposed)
            {
                InvalidateCore();
            }
        }
    }

    /// <summary>
    /// 状态锁内同时退役任务登记、URI表和类型目录，旧网络结果只允许退场。
    /// </summary>
    private void InvalidateCore()
    {
        _generation++;
        _loads.Clear();
        _namespaceUris = null;
        Registry.Clear();
    }

    /// <summary>
    /// 取消共享操作并使缓存失效；不关闭调用方拥有的传输或客户端。
    /// </summary>
    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (_client != null)
            {
                _client.SessionContextChanged -= OnSessionContextChanged;
            }
            InvalidateCore();
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
