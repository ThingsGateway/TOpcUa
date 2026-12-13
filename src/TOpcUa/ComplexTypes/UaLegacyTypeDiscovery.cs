using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 通过旧版描述引用和标准 Binary 字典容器发现模型；全部网络结果仅属于本次装载事务。
/// </summary>
internal sealed class UaLegacyTypeDiscovery
{
    /// <summary>
    /// 控制单批类型浏览大小，避免向服务器发送超大 Browse 请求。
    /// </summary>
    private const int BrowseBatchSize = 64;

    /// <summary>
    /// 类型目录遍历为标准命名空间预留独立预算，不挤占调用方的业务类型注册容量。
    /// </summary>
    private const int StandardTypeReserve = 10_000;

    /// <summary>
    /// 对已有服务通道发起请求，通道生命周期仍归调用方所有。
    /// </summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>
    /// 与当前装载代次一致的 URI 表，解析 ExpandedNodeId 时不得使用新会话索引。
    /// </summary>
    private readonly string[] _namespaceUris;

    /// <summary>
    /// 约束远端目录、引用与模型定义的累计规模。
    /// </summary>
    private readonly int _maximumTypes;

    /// <summary>从所属装载器读取当前会话已公布或学习到的浏览上限。</summary>
    private readonly Func<int, int> _getBrowseBatchSize;

    /// <summary>服务端拒绝浏览批次后更新所属会话的学习结果。</summary>
    private readonly Action<int> _reduceBrowseBatchSize;

    /// <summary>
    /// 包括目录扫描读取但最终不采用的字典，防止多个大字典绕过累计内存预算。
    /// </summary>
    private long _dictionaryBytes;

    /// <summary>
    /// 同一次装载共享已读 XML 字典，跨类型描述仅匹配声明，不重复请求、解析或计量同一正文。
    /// </summary>
    private readonly Dictionary<UaNodeId, UaXmlTypeDictionary> _xmlSchemas = new();

    /// <summary>
    /// 创建一次性发现上下文，不保留服务器或会话外的模型缓存。
    /// </summary>
    internal UaLegacyTypeDiscovery(IUaServiceTransport transport, string[] namespaceUris, int maximumTypes,
        Func<int, int> getBrowseBatchSize, Action<int> reduceBrowseBatchSize)
    {
        _transport = transport;
        _namespaceUris = namespaceUris;
        _maximumTypes = maximumTypes;
        _getBrowseBatchSize = getBrowseBatchSize;
        _reduceBrowseBatchSize = reduceBrowseBatchSize;
    }

    /// <summary>
    /// 验证所请求类型的编码和描述链后，解析其字典及已发布的 URI 导入闭包。
    /// </summary>
    internal async ValueTask<IReadOnlyList<UaTypeDescriptor>> LoadAsync(UaNodeId typeId, CancellationToken cancellationToken)
    {
        try
        {
            var encoding = BinaryEncoding(await BrowseAsync(typeId, UaNodeIds.HasEncoding, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false));
            var description = Single(await BrowseAsync(encoding, UaNodeIds.HasDescription, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false));
            var dictionaryId = Single(await BrowseAsync(description, UaNodeIds.HasComponent, BrowseDirection.Inverse, cancellationToken).ConfigureAwait(false));
            var descriptionValue = await ReadAsync(description, cancellationToken).ConfigureAwait(false);
            if (descriptionValue.Value?.Value is not string { Length: > 0 } requestedName)
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Binary type description has no schema type name.");
            }
            var first = await ReadDictionaryAsync(dictionaryId, cancellationToken).ConfigureAwait(false);
            var available = new Dictionary<string, UaLegacyDictionary>(StringComparer.Ordinal) { [first.NamespaceUri] = first };
            var selected = new Dictionary<string, UaLegacyDictionary>(StringComparer.Ordinal);
            var pending = new Queue<string>();
            pending.Enqueue(first.NamespaceUri);
            var inventoryRead = false;
            while (pending.TryDequeue(out var uri))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (selected.ContainsKey(uri) || uri is UaBinarySchema.NamespaceUri or UaBinarySchema.UaNamespaceUri or UaBinarySchema.BuiltInNamespaceUri)
                {
                    continue;
                }
                if (!available.TryGetValue(uri, out var document) && !inventoryRead)
                {
                    inventoryRead = true;
                    var dictionaries = await BrowseAsync(UaNodeIds.OPCBinarySchemaTypeSystem, UaNodeIds.HasComponent,
                        BrowseDirection.Forward, cancellationToken).ConfigureAwait(false);
                    foreach (var reference in dictionaries)
                    {
                        var id = LocalId(reference.NodeId);
                        if (id == dictionaryId)
                        {
                            continue;
                        }
                        var candidate = await ReadDictionaryAsync(id, cancellationToken).ConfigureAwait(false);
                        if (candidate.NamespaceUri is UaBinarySchema.NamespaceUri or UaBinarySchema.UaNamespaceUri or UaBinarySchema.BuiltInNamespaceUri)
                        {
                            continue;
                        }
                        if (!available.TryAdd(candidate.NamespaceUri, candidate))
                        {
                            throw new UaException(UaStatusCodes.BadDecodingError, "Duplicate Binary type dictionary namespace.");
                        }
                    }
                    available.TryGetValue(uri, out document);
                }
                if (document == null || selected.Count >= _maximumTypes)
                {
                    throw new UaException(UaStatusCodes.BadDecodingError, "Imported Binary type dictionary is not published by the server.");
                }
                selected.Add(uri, document);
                foreach (var import in document.Root.Elements(XName.Get("Import", UaBinarySchema.NamespaceUri)))
                {
                    pending.Enqueue(import.Attribute("Namespace")?.Value
                        ?? throw new UaException(UaStatusCodes.BadDecodingError, "Binary schema import namespace is missing."));
                }
            }
            var identities = await ReadTypeNamesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var document in selected.Values)
            {
                var descriptions = await BrowseAsync(document.NodeId, UaNodeIds.HasComponent, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false);
                foreach (var reference in descriptions)
                {
                    var id = LocalId(reference.NodeId);
                    var value = await ReadAsync(id, cancellationToken).ConfigureAwait(false);
                    if (value.Value?.Value is not string { Length: > 0 } name)
                    {
                        throw new UaException(UaStatusCodes.BadDecodingError, "Binary type description name is invalid.");
                    }
                    var encodings = await BrowseAsync(id, UaNodeIds.HasDescription, BrowseDirection.Inverse, cancellationToken).ConfigureAwait(false);
                    if (encodings.Count == 0)
                    {
                        continue;
                    }
                    var binary = BinaryEncoding(encodings);
                    var dataType = Single(await BrowseAsync(binary, UaNodeIds.HasEncoding, BrowseDirection.Inverse, cancellationToken).ConfigureAwait(false));
                    var xml = await FindEncodingAsync(dataType, UaXmlNames.DefaultXml, cancellationToken).ConfigureAwait(false);
                    identities[XName.Get(name, document.NamespaceUri)] = new UaBinaryTypeBinding(document.NamespaceUri, name, dataType, binary, xml);
                }
            }
            if (!identities.TryGetValue(XName.Get(requestedName, first.NamespaceUri), out var requested)
                || requested.DataTypeId != typeId || requested.BinaryEncodingId != encoding)
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Binary type description and encoding identities disagree.");
            }
            return UaBinarySchema.Parse(selected.Values.Select(static document => document.Bytes), identities.Values,
                maximumTypes: _maximumTypes, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is XmlException or ArgumentException or InvalidOperationException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid legacy Binary type discovery response.", exception);
        }
    }

    /// <summary>
    /// 按完整分页的标准零命名空间名称选择编码，重复或无效远程身份不会成为另一类型的本地编码。
    /// </summary>
    internal async ValueTask<UaNodeId> FindEncodingAsync(UaNodeId dataTypeId, string name, CancellationToken cancellationToken)
    {
        var references = await BrowseAsync(dataTypeId, UaNodeIds.HasEncoding, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false);
        UaNodeId selected = default;
        foreach (var reference in references)
        {
            if (reference.BrowseName.NamespaceIndex != 0 || reference.BrowseName.Name != name) continue;
            var encoding = LocalId(reference.NodeId);
            if (!selected.IsNull && selected != encoding)
                throw new UaException(UaStatusCodes.BadDecodingError, "A data type has multiple encodings with the same standard name.");
            selected = encoding;
        }
        return selected;
    }

    /// <summary>
    /// XML 编码公布描述链时采用字典的实际 targetNamespace，没有描述链时保留模型 URI。
    /// </summary>
    internal async ValueTask<string?> FindXmlNamespaceAsync(UaNodeId encodingId, CancellationToken cancellationToken)
    {
        if (encodingId.IsNull)
            return null;
        if (encodingId.NamespaceIndex == 0 && encodingId.Kind == 0
            && UaXmlProtocolCodec.DataTypeForXmlEncoding(encodingId.NumericIdentifier) != 0)
            return UaXmlNames.TypesNamespace;
        var references = await BrowseAsync(encodingId, UaNodeIds.HasDescription, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false);
        if (references.Count == 0)
            return null;
        var descriptionId = Single(references);
        var parents = await BrowseAsync(descriptionId, UaNodeIds.HasComponent, BrowseDirection.Inverse, cancellationToken).ConfigureAwait(false);
        var schema = await ReadXmlSchemaAsync(Single(parents), cancellationToken).ConfigureAwait(false);
        var value = await ReadAsync(descriptionId, cancellationToken).ConfigureAwait(false);
        if (value.Value?.Value is not string name || !schema.ContainsDeclaration(name))
            throw new UaException(UaStatusCodes.BadDecodingError, "XML type description does not identify a dictionary declaration.");
        return schema.NamespaceUri;
    }

    /// <summary>
    /// 完整分页读取 XML 类型系统，所有字典和描述均成功后才返回目录，不下载 import、include 或 redefine 地址。
    /// </summary>
    internal async ValueTask<IReadOnlyList<UaXmlDictionary>> LoadXmlDictionariesAsync(CancellationToken cancellationToken)
    {
        List<ReferenceDescription> references;
        try
        {
            references = await BrowseAsync(UaNodeIds.XmlSchemaTypeSystem, UaNodeIds.HasComponent,
                BrowseDirection.Forward, cancellationToken).ConfigureAwait(false);
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadNodeIdUnknown)
        {
            return Array.Empty<UaXmlDictionary>();
        }
        var dictionaries = new List<UaXmlDictionary>();
        var identities = new HashSet<UaNodeId>();
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in references)
        {
            var id = LocalId(reference.NodeId);
            if (!identities.Add(id))
                continue;
            if (dictionaries.Count >= _maximumTypes)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "XML dictionary inventory count exceeded.");
            var schema = await ReadXmlSchemaAsync(id, cancellationToken).ConfigureAwait(false);
            if (!namespaces.Add(schema.NamespaceUri))
                throw new UaException(UaStatusCodes.BadDecodingError, "XML dictionaries share a target namespace.");
            var descriptions = new Dictionary<UaNodeId, string>();
            foreach (var component in await BrowseAsync(id, UaNodeIds.HasComponent, BrowseDirection.Forward, cancellationToken).ConfigureAwait(false))
            {
                var descriptionId = LocalId(component.NodeId);
                var value = await ReadAsync(descriptionId, cancellationToken).ConfigureAwait(false);
                if (value.Value?.Value is not string name || !schema.ContainsDeclaration(name)
                    || descriptions.Count >= _maximumTypes || !descriptions.TryAdd(descriptionId, name))
                    throw new UaException(UaStatusCodes.BadDecodingError, "XML dictionary has an invalid, duplicate, or excessive type description.");
            }
            dictionaries.Add(new UaXmlDictionary(id, schema, descriptions));
        }
        return dictionaries.AsReadOnly();
    }

    /// <summary>
    /// 包括未选用字典的读取成本也计入本次发现预算，解析结果不共享可变服务器正文。
    /// </summary>
    private async ValueTask<UaXmlTypeDictionary> ReadXmlSchemaAsync(UaNodeId id, CancellationToken cancellationToken)
    {
        if (_xmlSchemas.TryGetValue(id, out var existing))
            return existing;
        var value = await ReadAsync(id, cancellationToken).ConfigureAwait(false);
        if (value.Value?.Value is not byte[] { Length: > 0 } bytes)
            throw new UaException(UaStatusCodes.BadDecodingError, "XML type dictionary value is not a ByteString.");
        _dictionaryBytes += bytes.Length;
        if (_dictionaryBytes > UaEncodingLimits.Default.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "XML dictionary inventory byte budget exceeded.");
        if (_xmlSchemas.Count >= _maximumTypes)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "XML dictionary inventory count exceeded.");
        var schema = UaXmlTypeDictionary.Parse(bytes, cancellationToken: cancellationToken);
        _xmlSchemas.Add(id, schema);
        return schema;
    }

    /// <summary>
    /// 旧版枚举没有编码对象，按类型 URI 和名称在服务器字典中读取元数据；无字典时允许无成员枚举。
    /// </summary>
    internal async ValueTask<UaTypeDescriptor?> LoadEnumerationAsync(UaNodeId typeId, string name, string namespaceUri,
        CancellationToken cancellationToken)
    {
        List<ReferenceDescription> dictionaries;
        try
        {
            dictionaries = await BrowseAsync(UaNodeIds.OPCBinarySchemaTypeSystem, UaNodeIds.HasComponent,
                BrowseDirection.Forward, cancellationToken).ConfigureAwait(false);
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadNodeIdUnknown)
        {
            return null;
        }
        foreach (var reference in dictionaries)
        {
            var document = await ReadDictionaryAsync(LocalId(reference.NodeId), cancellationToken).ConfigureAwait(false);
            if (document.NamespaceUri != namespaceUri)
            {
                continue;
            }
            var enumeration = document.Root.Elements(XName.Get("EnumeratedType", UaBinarySchema.NamespaceUri))
                .Where(element => (string?)element.Attribute("Name") == name).ToArray();
            if (enumeration.Length == 0)
            {
                continue;
            }
            if (enumeration.Length != 1)
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Duplicate legacy Binary enumeration definition.");
            }
            var root = new XElement(document.Root.Name, document.Root.Attributes(), new XElement(enumeration[0]));
            var bytes = System.Text.Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting));
            return UaBinarySchema.Parse(new[] { bytes }, new[] { new UaBinaryTypeBinding(namespaceUri, name, typeId) },
                maximumTypes: _maximumTypes, cancellationToken: cancellationToken)[0];
        }
        return null;
    }

    /// <summary>
    /// 单次遍历已发布类型图，为不具有编码对象的枚举与外部依赖解析真实节点身份。
    /// </summary>
    private async ValueTask<Dictionary<XName, UaBinaryTypeBinding>> ReadTypeNamesAsync(CancellationToken cancellationToken)
    {
        var identities = new Dictionary<XName, UaBinaryTypeBinding>();
        var visited = new HashSet<UaNodeId> { UaNodeIds.BaseDataType };
        var pending = new List<UaNodeId> { UaNodeIds.BaseDataType };
        var offset = 0;
        while (offset < pending.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(BrowseBatchSize, _getBrowseBatchSize(pending.Count - offset));
            var descriptions = pending.GetRange(offset, count)
                .Select(static id => Description(id, UaNodeIds.HasSubtype, BrowseDirection.Forward)).ToArray();
            BrowseResponse response;
            try
            {
                response = await _transport.BrowseAsync(new BrowseRequest
                {
                    RequestedMaxReferencesPerNode = BrowseBatchSize,
                    NodesToBrowse = descriptions
                }, cancellationToken).ConfigureAwait(false);
                if (response.ResponseHeader.ServiceResult == UaStatusCodes.BadTooManyOperations && descriptions.Length > 1)
                {
                    _reduceBrowseBatchSize(descriptions.Length);
                    continue;
                }
                if ((response.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) != 0)
                    throw new UaException(response.ResponseHeader.ServiceResult, "The Binary type hierarchy browse failed.") { IsServiceResponse = true };
            }
            catch (UaException exception) when (exception.IsServiceResponse
                && exception.StatusCode == UaStatusCodes.BadTooManyOperations && descriptions.Length > 1)
            {
                _reduceBrowseBatchSize(descriptions.Length);
                continue;
            }
            if (response.Results?.Length != descriptions.Length)
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Incomplete Binary type hierarchy response.");
            }
            var processed = 0;
            try
            {
                for (; processed < descriptions.Length;)
                {
                    offset++;
                    var result = response.Results[processed++];
                    var references = await CollectAsync(result, cancellationToken).ConfigureAwait(false);
                    foreach (var reference in references)
                    {
                        var id = LocalId(reference.NodeId);
                        if (!visited.Add(id))
                        {
                            continue;
                        }
                        if (visited.Count > (long)_maximumTypes + StandardTypeReserve)
                        {
                            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "Binary data type hierarchy budget exceeded.");
                        }
                        pending.Add(id);
                        if (reference.BrowseName.NamespaceIndex >= _namespaceUris.Length || string.IsNullOrEmpty(reference.BrowseName.Name))
                        {
                            throw new UaException(UaStatusCodes.BadDecodingError, "Binary data type browse name is invalid.");
                        }
                        var uri = _namespaceUris[reference.BrowseName.NamespaceIndex];
                        if (uri == UaBinarySchema.UaNamespaceUri)
                        {
                            continue;
                        }
                        var binding = new UaBinaryTypeBinding(uri, reference.BrowseName.Name, id);
                        if (identities.Count >= _maximumTypes || !identities.TryAdd(XName.Get(binding.Name, uri), binding))
                        {
                            throw new UaException(UaStatusCodes.BadDecodingError, "Ambiguous or excessive Binary data type names.");
                        }
                    }
                }
                if (offset >= BrowseBatchSize)
                {
                    pending.RemoveRange(0, offset);
                    offset = 0;
                }
            }
            finally
            {
                for (; processed < response.Results.Length; processed++)
                {
                    await ReleaseAsync(response.Results[processed].ContinuationPoint).ConfigureAwait(false);
                }
            }
        }
        return identities;
    }

    /// <summary>
    /// 获取实际 ByteString 字典并先执行 XML 深度与大小检查，未授权的外部资源不参与解析。
    /// </summary>
    private async ValueTask<UaLegacyDictionary> ReadDictionaryAsync(UaNodeId id, CancellationToken cancellationToken)
    {
        var value = await ReadAsync(id, cancellationToken).ConfigureAwait(false);
        if (value.Value?.Value is not byte[] { Length: > 0 } bytes || bytes.Length > UaEncodingLimits.Default.MaxByteStringLength)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Binary type dictionary value is not a bounded ByteString.");
        }
        _dictionaryBytes += bytes.Length;
        if (_dictionaryBytes > UaEncodingLimits.Default.MaxMessageLength)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "Binary dictionary inventory byte budget exceeded.");
        }
        var root = UaBinarySchema.ReadDocument(bytes, UaEncodingLimits.Default, cancellationToken);
        if (root.Name != XName.Get("TypeDictionary", UaBinarySchema.NamespaceUri)
            || root.Attribute("TargetNamespace")?.Value is not { Length: > 0 } uri)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Binary type dictionary has no target namespace.");
        }
        return new UaLegacyDictionary(id, uri, root, bytes);
    }

    /// <summary>
    /// 字典和描述值均通过标准 Read 读取，服务与逐项错误保持原状态码。
    /// </summary>
    private async ValueTask<UaDataValue> ReadAsync(UaNodeId id, CancellationToken cancellationToken)
    {
        var response = await _transport.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken).ConfigureAwait(false);
        if (response.Results is not { Length: 1 })
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Incomplete Binary type value response.");
        }
        if ((response.Results[0].StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
        {
            throw new UaException(response.Results[0].StatusCode, "Binary type dictionary or description read failed.");
        }
        return response.Results[0];
    }

    /// <summary>
    /// 保留每页完整引用；成功或失败均由本上下文负责释放其持有的服务器续点。
    /// </summary>
    internal async ValueTask<List<ReferenceDescription>> BrowseAsync(UaNodeId id, UaNodeId referenceType,
        BrowseDirection direction, CancellationToken cancellationToken)
    {
        var response = await _transport.BrowseAsync(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = BrowseBatchSize,
            NodesToBrowse = new[] { Description(id, referenceType, direction) }
        }, cancellationToken).ConfigureAwait(false);
        if (response.Results is not { Length: 1 })
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Incomplete Binary type browse response.");
        }
        return await CollectAsync(response.Results[0], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 每次最多保留有界引用；异常与取消时使用独立短期限归还尚未耗尽的续点。
    /// </summary>
    private async ValueTask<List<ReferenceDescription>> CollectAsync(BrowseResult result, CancellationToken cancellationToken)
    {
        var references = new List<ReferenceDescription>();
        byte[]? continuation = result.ContinuationPoint;
        try
        {
            var pages = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((result.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
                {
                    throw new UaException(result.StatusCode, "Binary type browse failed.");
                }
                if (++pages > _maximumTypes || result.References?.Length > _maximumTypes - references.Count)
                {
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "Binary type browse budget exceeded.");
                }
                if (result.References != null)
                {
                    references.AddRange(result.References);
                }
                if (continuation is not { Length: > 0 })
                {
                    return references;
                }
                var next = await _transport.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation } }, cancellationToken).ConfigureAwait(false);
                if (next.Results is not { Length: 1 })
                {
                    throw new UaException(UaStatusCodes.BadDecodingError, "Incomplete Binary type continuation response.");
                }
                result = next.Results[0];
                continuation = result.ContinuationPoint;
            }
        }
        finally
        {
            await ReleaseAsync(continuation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 取消后的资源释放不沿用已取消令牌，连接不可用时保留原始业务异常。
    /// </summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "连接不可用时归还续点可能失败，补偿清理不能覆盖原始发现异常。")]
    private async ValueTask ReleaseAsync(byte[]? continuation)
    {
        if (continuation is { Length: > 0 })
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await _transport.BrowseNextAsync(new BrowseNextRequest
                {
                    ReleaseContinuationPoints = true,
                    ContinuationPoints = new[] { continuation }
                }, cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>
    /// 固定全部结果字段与引用方向，字段名称与节点身份均由服务器响应提供。
    /// </summary>
    private static BrowseDescription Description(UaNodeId id, UaNodeId referenceType, BrowseDirection direction)
    {
        return new BrowseDescription
        {
            NodeId = id,
            ReferenceTypeId = referenceType,
            BrowseDirection = direction,
            ResultMask = UaBrowseResultMasks.All
        };
    }

    /// <summary>
    /// 标准默认二进制编码必须唯一，不能误取 XML 编码或远端服务器的同名节点。
    /// </summary>
    private UaNodeId BinaryEncoding(List<ReferenceDescription> references)
    {
        var encodings = references.Where(static reference => reference.BrowseName.NamespaceIndex == 0
            && reference.BrowseName.Name == "Default Binary").ToArray();
        return Single(encodings);
    }

    /// <summary>
    /// 一对一描述关系出现缺失或歧义时拒绝，避免把另一个类型的编码绑定到当前模型。
    /// </summary>
    private UaNodeId Single(IReadOnlyList<ReferenceDescription> references)
    {
        return references.Count == 1 ? LocalId(references[0].NodeId)
            : throw new UaException(UaStatusCodes.BadDecodingError, "Binary type description relation is missing or ambiguous.");
    }

    /// <summary>
    /// 接受本服务器的 URI 形式标识并按当前命名空间表重映射，远端引用不可用于本地 Read。
    /// </summary>
    internal UaNodeId LocalId(UaExpandedNodeId expanded)
    {
        if (expanded.ServerIndex != 0)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Binary type discovery cannot read a remote server reference.");
        }
        var id = expanded.NodeId;
        if (expanded.NamespaceUri != null)
        {
            var index = Array.IndexOf(_namespaceUris, expanded.NamespaceUri);
            if (index < 0)
            {
                throw new UaException(UaStatusCodes.BadDecodingError, "Binary type reference namespace URI is unknown.");
            }
            id = id.Kind switch
            {
                0 => new UaNodeId(id.NumericIdentifier, checked((ushort)index)),
                1 => new UaNodeId(id.StringIdentifier!, checked((ushort)index)),
                2 => new UaNodeId(id.GuidIdentifier, checked((ushort)index)),
                _ => new UaNodeId(id.OpaqueIdentifier.Span, checked((ushort)index))
            };
        }
        if (id.IsNull || id.NamespaceIndex >= _namespaceUris.Length)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Binary type reference node identity is invalid.");
        }
        return id;
    }
}

/// <summary>
/// 同一次发现中已经读取的字典，保留原始输入供最终原子编译而不下载导入地址。
/// </summary>
internal sealed record UaLegacyDictionary(UaNodeId NodeId, string NamespaceUri, XElement Root, byte[] Bytes);
