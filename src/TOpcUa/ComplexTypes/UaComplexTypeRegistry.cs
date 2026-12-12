using System;
using System.Collections.Generic;
using System.Threading;

namespace TOpcUa;

/// <summary>
/// 有界运行时类型注册表，整批发布只读快照，编解码过程固定使用同一模型代次。
/// </summary>
public sealed class UaComplexTypeRegistry : IUaJsonModelCodec, IUaXmlModelCodec
{
    /// <summary>可复用正文缓冲的容量上限，单位为字节。</summary>
    private const int MaximumRetainedEncodingCapacity = 4096;

    /// <summary>并发编码各自独占缓冲，仅保留一个不超过四KiB且已清空的小正文缓冲。</summary>
    private static System.Buffers.ArrayBufferWriter<byte>? _encodingBuffer;

    /// <summary>
    /// 只在模型注册与失效时串行发布，字段访问不取得此锁。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 发布后不再修改的类型与编码反向索引。
    /// </summary>
    private UaTypeCatalog _catalog = new(new(), new());

    /// <summary>
    /// 固定注册容量，避免远端模型无限占用内存。
    /// </summary>
    public UaComplexTypeRegistry(int maximumTypes = 10000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumTypes, 1);
        MaximumTypes = maximumTypes;
    }

    /// <summary>
    /// 注册表允许的类型总数上限。
    /// </summary>
    public int MaximumTypes { get; }

    /// <summary>
    /// 原子注册相互依赖的一批定义，任何错误均不发布部分模型。
    /// </summary>
    public void Register(IEnumerable<UaTypeDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        var batch = new Dictionary<UaNodeId, UaTypeDescriptor>();
        foreach (var descriptor in descriptors)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (batch.Count >= MaximumTypes || !batch.TryAdd(descriptor.DataTypeId, descriptor))
                throw new ArgumentException("Duplicate data type or registration capacity exceeded.", nameof(descriptors));
        }
        lock (_gate)
        {
            var current = _catalog;
            if (batch.Count > MaximumTypes - current.Types.Count)
                throw new UaException(UaStatusCodes.BadOutOfMemory, "Complex type registry capacity exceeded.");
            var types = new Dictionary<UaNodeId, UaTypeDescriptor>(current.Types);
            var encodings = new Dictionary<UaNodeId, UaTypeDescriptor>(current.Encodings);
            foreach (var descriptor in batch.Values)
            {
                if (!types.TryAdd(descriptor.DataTypeId, descriptor))
                    throw new ArgumentException("Complex data type identifier already exists.", nameof(descriptors));
                if (descriptor.Kind is not (UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
                    && !descriptor.IsAbstract && descriptor.BinaryEncodingId.IsNull)
                    throw new ArgumentException("Complex structure requires a binary encoding identifier.", nameof(descriptors));
                if (!descriptor.BinaryEncodingId.IsNull && !encodings.TryAdd(descriptor.BinaryEncodingId, descriptor))
                    throw new ArgumentException("Complex encoding identifier already exists.", nameof(descriptors));
                if (!descriptor.XmlEncodingId.IsNull && !encodings.TryAdd(descriptor.XmlEncodingId, descriptor))
                    throw new ArgumentException("Complex XML encoding identifier already exists.", nameof(descriptors));
            }
            foreach (var descriptor in batch.Values)
            {
                foreach (var field in descriptor.Fields)
                {
                    if (!field.AllowSubtypes && !TryBuiltIn(field.DataTypeId, out _) && !types.ContainsKey(field.DataTypeId))
                        throw new ArgumentException("Complex field dependency is not registered: " + field.DataTypeId, nameof(descriptors));
                }
            }
            ValidateModelCatalog(current, types, encodings);
            Volatile.Write(ref _catalog, new UaTypeCatalog(types, encodings, current.Models));
        }
    }

    /// <summary>
    /// 原子安装或替换完整模型闭包；仍引用变化类型的旧计划必须同时重建，失败保留全部原目录。
    /// </summary>
    public void InstallModels(IEnumerable<UaComplexTypeModel> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        var batch = new Dictionary<string, UaComplexTypeModel>(StringComparer.Ordinal);
        foreach (var model in models)
        {
            ArgumentNullException.ThrowIfNull(model);
            if (batch.Count >= MaximumTypes || !batch.TryAdd(model.ModelUri, model))
            {
                throw new ArgumentException("Duplicate model URI or model capacity exceeded.", nameof(models));
            }
        }
        if (batch.Count == 0)
        {
            return;
        }
        lock (_gate)
        {
            var current = _catalog;
            CopyWithoutModels(current, batch.Keys, out var types, out var encodings);
            var nextModels = current.Models == null ? new Dictionary<string, UaComplexTypeModel>(StringComparer.Ordinal)
                : new Dictionary<string, UaComplexTypeModel>(current.Models, StringComparer.Ordinal);
            foreach (var model in batch.Values)
            {
                nextModels[model.ModelUri] = model;
                foreach (var descriptor in model.Descriptors)
                {
                    if (types.Count >= MaximumTypes)
                    {
                        throw new UaException(UaStatusCodes.BadOutOfMemory, "Complex type registry capacity exceeded.");
                    }
                    if (!types.TryAdd(descriptor.DataTypeId, descriptor))
                    {
                        throw new ArgumentException("A model cannot replace a data type owned by another registration.", nameof(models));
                    }
                    if (descriptor.Kind is not (UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
                        && !descriptor.IsAbstract && descriptor.BinaryEncodingId.IsNull)
                    {
                        throw new ArgumentException("Complex structure requires a binary encoding identifier.", nameof(models));
                    }
                    if (!descriptor.BinaryEncodingId.IsNull && !encodings.TryAdd(descriptor.BinaryEncodingId, descriptor))
                    {
                        throw new ArgumentException("Complex encoding identifier already exists.", nameof(models));
                    }
                    if (!descriptor.XmlEncodingId.IsNull && !encodings.TryAdd(descriptor.XmlEncodingId, descriptor))
                        throw new ArgumentException("Complex XML encoding identifier already exists.", nameof(models));
                }
            }
            ValidateModelCatalog(current, types, encodings);
            Volatile.Write(ref _catalog, new UaTypeCatalog(types, encodings, nextModels));
        }
    }

    /// <summary>
    /// 原子移除指定模型，任何未移除类型仍依赖其具体字段时明确拒绝，不隐式级联删除其它模型。
    /// </summary>
    public void RemoveModels(IEnumerable<string> modelUris)
    {
        ArgumentNullException.ThrowIfNull(modelUris);
        var batch = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uri in modelUris)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(uri);
            if (batch.Count >= MaximumTypes || !batch.Add(uri))
            {
                throw new ArgumentException("Duplicate model URI or model capacity exceeded.", nameof(modelUris));
            }
        }
        if (batch.Count == 0)
        {
            return;
        }
        lock (_gate)
        {
            var current = _catalog;
            foreach (var uri in batch)
            {
                if (current.Models == null || !current.Models.ContainsKey(uri))
                {
                    throw new KeyNotFoundException("The type model is not installed: " + uri);
                }
            }
            CopyWithoutModels(current, batch, out var types, out var encodings);
            ValidateModelCatalog(current, types, encodings);
            var nextModels = new Dictionary<string, UaComplexTypeModel>(current.Models!, StringComparer.Ordinal);
            foreach (var uri in batch)
            {
                nextModels.Remove(uri);
            }
            Volatile.Write(ref _catalog, new UaTypeCatalog(types, encodings, nextModels.Count == 0 ? null : nextModels));
        }
    }

    /// <summary>
    /// 捕获同一代完整模型与版本目录；未命名的 Register 定义不伪造模型归属。
    /// </summary>
    public IReadOnlyList<UaComplexTypeModel> GetModels()
    {
        var models = Volatile.Read(ref _catalog).Models;
        if (models == null)
        {
            return Array.Empty<UaComplexTypeModel>();
        }
        var snapshot = new UaComplexTypeModel[models.Count];
        models.Values.CopyTo(snapshot, 0);
        return Array.AsReadOnly(snapshot);
    }

    /// <summary>
    /// 冷路径复制成对索引后只剔除指定模型拥有的身份，原快照及匿名注册始终保持完整。
    /// </summary>
    private static void CopyWithoutModels(UaTypeCatalog current, IEnumerable<string> removedModels,
        out Dictionary<UaNodeId, UaTypeDescriptor> types, out Dictionary<UaNodeId, UaTypeDescriptor> encodings)
    {
        types = new Dictionary<UaNodeId, UaTypeDescriptor>(current.Types);
        encodings = new Dictionary<UaNodeId, UaTypeDescriptor>(current.Encodings);
        if (current.Models == null)
        {
            return;
        }
        foreach (var uri in removedModels)
        {
            if (!current.Models.TryGetValue(uri, out var model))
            {
                continue;
            }
            foreach (var descriptor in model.Descriptors)
            {
                types.Remove(descriptor.DataTypeId);
                if (!descriptor.BinaryEncodingId.IsNull)
                {
                    encodings.Remove(descriptor.BinaryEncodingId);
                }
                if (!descriptor.XmlEncodingId.IsNull) encodings.Remove(descriptor.XmlEncodingId);
            }
        }
    }

    /// <summary>
    /// 发布前检查剩余依赖、跨模型命名空间和节点身份；旧消费者不能借复用原描述器混入新依赖布局。
    /// </summary>
    private static void ValidateModelCatalog(UaTypeCatalog current, Dictionary<UaNodeId, UaTypeDescriptor> types,
        Dictionary<UaNodeId, UaTypeDescriptor> encodings)
    {
        var namespaces = new Dictionary<string, ushort>(StringComparer.Ordinal) { [UaBinarySchema.UaNamespaceUri] = 0 };
        var indexes = new Dictionary<ushort, string> { [0] = UaBinarySchema.UaNamespaceUri };
        foreach (var descriptor in types.Values)
        {
            descriptor.ValidateInheritance(types);
            if (encodings.ContainsKey(descriptor.DataTypeId))
            {
                throw new ArgumentException("A node cannot identify both a data type and an encoding.");
            }
            if (descriptor.NamespaceUri.Length != 0)
            {
                var index = descriptor.DataTypeId.NamespaceIndex;
                if (namespaces.TryGetValue(descriptor.NamespaceUri, out var knownIndex) && knownIndex != index
                    || indexes.TryGetValue(index, out var knownUri) && knownUri != descriptor.NamespaceUri)
                {
                    throw new ArgumentException("Model namespace URI bindings are inconsistent.");
                }
                namespaces[descriptor.NamespaceUri] = index;
                indexes[index] = descriptor.NamespaceUri;
            }
            var unchanged = current.Types.TryGetValue(descriptor.DataTypeId, out var previous) && ReferenceEquals(descriptor, previous);
            if (unchanged && !descriptor.BaseDataTypeId.IsNull && descriptor.BaseDataTypeId.NamespaceIndex != 0
                && current.Types.TryGetValue(descriptor.BaseDataTypeId, out var oldBase)
                && !ReferenceEquals(oldBase, types[descriptor.BaseDataTypeId]))
                throw new InvalidOperationException("Rebuild every retained subtype of a changed complex type in the same model batch.");
            foreach (var field in descriptor.Fields)
            {
                if (field.AllowSubtypes || TryBuiltIn(field.DataTypeId, out _))
                {
                    continue;
                }
                if (!types.TryGetValue(field.DataTypeId, out var dependency))
                {
                    throw new ArgumentException("Complex field dependency is not registered: " + field.DataTypeId);
                }
                if (unchanged && current.Types.TryGetValue(field.DataTypeId, out var oldDependency)
                    && !ReferenceEquals(oldDependency, dependency))
                {
                    throw new InvalidOperationException("Rebuild every retained consumer of a changed complex type in the same model batch.");
                }
            }
        }
    }

    /// <summary>
    /// 以当前已发布快照查询数据类型，不分配查询包装对象。
    /// </summary>
    public bool TryGet(UaNodeId dataTypeId, out UaTypeDescriptor? descriptor)
    {
        return Volatile.Read(ref _catalog).Types.TryGetValue(dataTypeId, out descriptor);
    }

    /// <summary>
    /// 取得同一已发布代次的独立只读目录，模型导出和外部浏览不暴露注册表的可变字典。
    /// </summary>
    public IReadOnlyList<UaTypeDescriptor> GetDescriptors()
    {
        var catalog = Volatile.Read(ref _catalog);
        var descriptors = new UaTypeDescriptor[catalog.Types.Count];
        catalog.Types.Values.CopyTo(descriptors, 0);
        return Array.AsReadOnly(descriptors);
    }

    /// <summary>内部绑定共享单个已发布代次的类型目录；发布后目录不再修改，调用方只能读取。</summary>
    internal Dictionary<UaNodeId, UaTypeDescriptor> CaptureTypeSnapshot() => Volatile.Read(ref _catalog).Types;

    /// <summary>
    /// 上下文注册时捕获独占的完整描述器快照，后续模型安装不能修改已捕获集合。
    /// </summary>
    IReadOnlyList<UaTypeDescriptor> IUaJsonModelCodec.Descriptors => GetDescriptors();

    /// <summary>
    /// 在文本上下文发布前验证当前目录的 URI 绑定，不把数据类型索引静默解释为另一命名空间。
    /// </summary>
    void IUaJsonModelCodec.ValidateContext(UaTextEncodingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var catalog = Volatile.Read(ref _catalog);
        foreach (var descriptor in catalog.Types.Values)
            RequireJsonBinding(descriptor, context);
    }

    /// <summary>
    /// 同一次转换固定单代目录，根描述器仍须与注册时相同，Binary 正文必须完整且编码身份正确。
    /// </summary>
    void IUaJsonModelCodec.WriteExtensionObject(UaJsonWriter writer, UaTypeDescriptor descriptor, UaExtensionObject value)
    {
        var catalog = Volatile.Read(ref _catalog);
        RequireJsonDescriptor(catalog, descriptor);
        if (value.Encoding != UaExtensionObjectEncodings.Binary || value.Body == null || value.EncodingId != descriptor.BinaryEncodingId)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The extension object does not match its registered Binary encoding.");
        var reader = new UaBinaryReader(value.Body, writer.Limits);
        var decoded = ReadStructure(ref reader, catalog, descriptor);
        reader.EnsureEnd();
        WriteJsonStructure(writer, catalog, descriptor, decoded, true);
    }

    /// <summary>
    /// 业务字段和反向 Binary 输出共用外层 JSON 预算，目录替换后拒绝已发布上下文中的旧描述器。
    /// </summary>
    void IUaJsonModelCodec.ReadExtensionObject(ref UaJsonReader reader, UaTypeDescriptor descriptor, ref UaBinaryWriter writer)
    {
        var catalog = Volatile.Read(ref _catalog);
        RequireJsonDescriptor(catalog, descriptor);
        var value = ReadJsonStructure(ref reader, catalog, descriptor, true)
            ?? throw new UaException(UaStatusCodes.BadDecodingError, "A registered JSON extension body cannot be null.");
        WriteStructure(ref writer, catalog, value);
    }

    /// <summary>
    /// 身份数值相同不能替代同一描述器实例，过期布局及非结构根必须在读取字段前拒绝。
    /// </summary>
    private static void RequireJsonDescriptor(UaTypeCatalog catalog, UaTypeDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!catalog.Types.TryGetValue(descriptor.DataTypeId, out var current) || !ReferenceEquals(current, descriptor)
            || descriptor.IsAbstract || descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The JSON extension descriptor does not belong to the current registry generation.");
    }

    /// <summary>
    /// 将已注册描述器的值编码为二进制扩展对象，失效的描述器不得继续提交。
    /// </summary>
    public UaExtensionObject Encode(UaStructureValue value, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var catalog = Volatile.Read(ref _catalog);
        var descriptor = GetRequired(catalog, value.Descriptor.DataTypeId);
        if (!ReferenceEquals(descriptor, value.Descriptor))
            throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex value descriptor does not belong to this registry generation.");
        var buffer = Interlocked.Exchange(ref _encodingBuffer, null) ?? new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, limits);
        try
        {
            WriteStructure(ref writer, catalog, value);
            return new UaExtensionObject(descriptor.BinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, buffer.WrittenSpan.ToArray());
        }
        catch (Exception exception) when (exception is InvalidCastException or NullReferenceException)
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex field value does not match its declared wire type.", exception);
        }
        finally
        {
            if (buffer.Capacity <= MaximumRetainedEncodingCapacity)
            {
                buffer.Clear();
                Interlocked.CompareExchange(ref _encodingBuffer, buffer, null);
            }
        }
    }

    /// <summary>
    /// 已知二进制编码返回运行时值；未知正文由调用方保留原扩展对象继续转发。
    /// </summary>
    public UaStructureValue? Decode(UaExtensionObject extension, UaEncodingLimits? limits = null)
    {
        var catalog = Volatile.Read(ref _catalog);
        if (extension.Encoding != (byte)UaExtensionObjectEncodings.Binary || extension.Body == null
            || !catalog.Encodings.TryGetValue(extension.EncodingId, out var descriptor)
            || extension.EncodingId != descriptor.BinaryEncodingId
            || descriptor.IsAbstract
            || descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
            return null;
        var reader = new UaBinaryReader(extension.Body, limits);
        var value = ReadStructure(ref reader, catalog, descriptor);
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// XML 注册捕获同代描述器集合，后续替换模型仍必须重新创建文本上下文。
    /// </summary>
    IReadOnlyList<UaTypeDescriptor> IUaXmlModelCodec.Descriptors => GetDescriptors();

    /// <summary>
    /// 显式 XML 注册只验证 URI 和 XML 名称，不应用 JSON 字段制品规则。
    /// </summary>
    void IUaXmlModelCodec.ValidateContext(UaTextEncodingContext context)
    {
        var catalog = Volatile.Read(ref _catalog);
        foreach (var descriptor in catalog.Types.Values) RequireXmlBinding(descriptor, context);
    }

    /// <summary>
    /// 按准确 Binary 编码和同代布局直接写出业务 XML，未知或陈旧身份在字段访问前拒绝。
    /// </summary>
    void IUaXmlModelCodec.WriteExtensionObject(UaXmlWriter writer, UaTypeDescriptor descriptor, UaExtensionObject value)
    {
        var catalog = Volatile.Read(ref _catalog);
        RequireXmlDescriptor(catalog, descriptor);
        if (value.Encoding != UaExtensionObjectEncodings.Binary || value.EncodingId != descriptor.BinaryEncodingId || value.Body == null)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The XML extension does not match its registered Binary identity.");
        var reader = new UaBinaryReader(value.Body, writer.Limits);
        var decoded = ReadStructure(ref reader, catalog, descriptor);
        reader.EnsureEnd();
        WriteXmlStructure(writer, catalog, descriptor, decoded, descriptor.Name, descriptor.XmlNamespaceUri);
    }

    /// <summary>
    /// 反向 XML 字段与 Binary 输出共用外层预算，同一次转换固定完整目录代次。
    /// </summary>
    void IUaXmlModelCodec.ReadExtensionObject(UaXmlReader reader, UaTypeDescriptor descriptor, ref UaBinaryWriter writer)
    {
        var catalog = Volatile.Read(ref _catalog);
        RequireXmlDescriptor(catalog, descriptor);
        var value = ReadXmlStructure(reader, catalog, descriptor, descriptor.Name, descriptor.XmlNamespaceUri)
            ?? throw new UaException(UaStatusCodes.BadDecodingError, "An XML extension body cannot be null.");
        WriteStructure(ref writer, catalog, value);
    }

    /// <summary>
    /// 独立编码动态业务结构的 XML 正文，根和嵌套结构均要求固定同代描述器。
    /// </summary>
    public byte[] EncodeXml(UaStructureValue value, UaTextEncodingContext context, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(context);
        var catalog = Volatile.Read(ref _catalog);
        using var writer = new UaXmlWriter(context, limits);
        try
        {
            WriteXmlStructure(writer, catalog, value.Descriptor, value, value.Descriptor.Name, value.Descriptor.XmlNamespaceUri);
            return writer.GetEncodedBytes();
        }
        catch (Exception exception) when (exception is InvalidCastException or NullReferenceException)
        { throw new UaException(UaStatusCodes.BadTypeMismatch, "A complex XML field does not match its declared storage.", exception); }
    }

    /// <summary>
    /// 按明确数据类型及准确展开根名读取 XML，返回字段和数组独占且拒绝尾随正文。
    /// </summary>
    public UaStructureValue DecodeXml(UaNodeId dataTypeId, ReadOnlyMemory<byte> input, UaTextEncodingContext context,
        UaEncodingLimits? limits = null)
    {
        var catalog = Volatile.Read(ref _catalog);
        var descriptor = GetRequired(catalog, dataTypeId);
        RequireXmlDescriptor(catalog, descriptor);
        using var reader = new UaXmlReader(input, context, limits);
        var value = ReadXmlStructure(reader, catalog, descriptor, descriptor.Name, descriptor.XmlNamespaceUri)
            ?? throw new UaException(UaStatusCodes.BadDecodingError, "A complex XML root cannot be null.");
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// XML 和 Binary 的节点索引不同；只有当前目录中同一结构实例可成为业务根。
    /// </summary>
    private static void RequireXmlDescriptor(UaTypeCatalog catalog, UaTypeDescriptor descriptor)
    {
        if (!catalog.Types.TryGetValue(descriptor.DataTypeId, out var current) || !ReferenceEquals(current, descriptor)
            || descriptor.IsAbstract || descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The XML descriptor does not belong to the current registry generation.");
    }

    /// <summary>
    /// 固定文本 URI 和有效 XML 本地名，错误模型不能在写入一半正文后才暴露为 BCL 异常。
    /// </summary>
    private static void RequireXmlBinding(UaTypeDescriptor descriptor, UaTextEncodingContext context)
    {
        var index = descriptor.DataTypeId.NamespaceIndex;
        if (index >= context.NamespaceUris.Count || descriptor.NamespaceUri.Length != 0
            && !string.Equals(descriptor.NamespaceUri, context.NamespaceUris[index], StringComparison.Ordinal))
            throw new UaException(UaStatusCodes.BadTypeMismatch, "XML context does not match the complex type namespace binding.");
        if (!descriptor.HasValidXmlNames)
            throw new UaException(UaStatusCodes.BadEncodingError, "A complex XML name is invalid or conflicts with a control field.");
    }

    /// <summary>
    /// XML 字段按模型声明顺序输出；显式可选 null、空数组及 Union 的唯一分支均参与编码。
    /// </summary>
    private static void WriteXmlStructure(UaXmlWriter writer, UaTypeCatalog catalog, UaTypeDescriptor descriptor,
        UaStructureValue? value, string name, string namespaceUri)
    {
        RequireXmlBinding(descriptor, writer.Context);
        writer.StartElement(name, namespaceUri);
        if (value == null) { writer.WriteNull(); writer.EndElement(); return; }
        RequireValue(catalog, descriptor, value);
        if (descriptor.Kind == UaTypeKind.Union)
            writer.WriteUInt32("SwitchField", value.UnionSwitch, descriptor.XmlNamespaceUri);
        else if (descriptor.Kind == UaTypeKind.OptionalStructure)
        {
            uint mask = 0;
            var optional = 0;
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                if (!descriptor.Fields[index].IsOptional) continue;
                if (value.IsPresent(index)) mask |= 1u << optional;
                optional++;
            }
            writer.WriteUInt32("EncodingMask", mask, descriptor.XmlNamespaceUri);
        }
        for (var index = 0; index < descriptor.Fields.Count; index++)
        {
            if (!value.IsPresent(index)) continue;
            var field = descriptor.Fields[index];
            var fieldNamespace = field.XmlNamespaceUri ?? descriptor.XmlNamespaceUri;
            ValidateField(catalog, field, value[index]);
            var storage = ResolveStorage(catalog, field);
            var target = !field.AllowSubtypes && !TryBuiltIn(field.DataTypeId, out _) ? GetRequired(catalog, field.DataTypeId) : null;
            if (target != null) RequireXmlBinding(target, writer.Context);
            if (storage != UaBuiltInType.Null)
                UaXmlVariantCodec.WriteField(writer, field.Name, value[index], storage, field.IsArray,
                    field.IsArray ? field.ArrayRank : 0, fieldNamespace, target?.Kind == UaTypeKind.Enumeration ? target : null);
            else if (field.IsArray)
            {
                var arrayCatalog = catalog; var elementType = target!;
                if (field.ArrayRank > 1)
                    writer.WriteMatrix<UaStructureValue>(field.Name, (UaMatrix?)value[index], field.ArrayRank,
                        (writer, item) => WriteXmlStructure(writer, arrayCatalog, elementType, item, elementType.Name, elementType.XmlNamespaceUri), fieldNamespace);
                else writer.WriteArray(field.Name, (UaStructureValue[]?)value[index],
                    (writer, item) => WriteXmlStructure(writer, arrayCatalog, elementType, item, elementType.Name, elementType.XmlNamespaceUri), fieldNamespace);
            }
            else WriteXmlStructure(writer, catalog, target!, (UaStructureValue?)value[index], field.Name, fieldNamespace);
        }
        writer.EndElement();
    }

    /// <summary>
    /// XML 已知字段使用固定索引和存在位，读完后再核对掩码，字段顺序不能改变实际语义。
    /// </summary>
    private static UaStructureValue? ReadXmlStructure(UaXmlReader reader, UaTypeCatalog catalog, UaTypeDescriptor descriptor,
        string name, string namespaceUri)
    {
        RequireXmlBinding(descriptor, reader.Context);
        if (!reader.StartElement(name, namespaceUri)) { reader.EndElement(); return null; }
        reader.ClaimAllocation(64L + descriptor.Fields.Count * 17L);
        var value = new UaStructureValue(descriptor);
        var seen = new bool[descriptor.Fields.Count];
        uint control = 0;
        var controlSeen = false;
        for (var index = 0; index < descriptor.Fields.Count; index++)
        {
            var field = descriptor.Fields[index];
            if (!field.IsOptional && descriptor.Kind != UaTypeKind.Union)
                value[index] = UaJsonVariantCodec.DefaultValue(ResolveStorage(catalog, field), field.IsArray);
        }
        while (reader.HasElement)
        {
            var artifact = descriptor.Kind == UaTypeKind.Union ? "SwitchField" : "EncodingMask";
            if (descriptor.Kind is UaTypeKind.Union or UaTypeKind.OptionalStructure && reader.HasName(artifact, descriptor.XmlNamespaceUri))
            {
                if (controlSeen) throw new UaException(UaStatusCodes.BadDecodingError, "An XML control field is duplicated.");
                controlSeen = true;
                control = reader.ReadUInt32(artifact, descriptor.XmlNamespaceUri);
                continue;
            }
            if (!descriptor.TryGetFieldIndex(reader.ElementName, out var fieldIndex)
                || reader.NamespaceUri != (descriptor.Fields[fieldIndex].XmlNamespaceUri ?? descriptor.XmlNamespaceUri))
            { reader.SkipElement(); continue; }
            if (seen[fieldIndex]) throw new UaException(UaStatusCodes.BadDecodingError, "An XML field is duplicated.");
            seen[fieldIndex] = true;
            if (descriptor.Kind == UaTypeKind.Union && value.UnionSwitch != 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "An XML Union contains multiple branches.");
            var field = descriptor.Fields[fieldIndex];
            var fieldNamespace = field.XmlNamespaceUri ?? descriptor.XmlNamespaceUri;
            var storage = ResolveStorage(catalog, field);
            var target = !field.AllowSubtypes && !TryBuiltIn(field.DataTypeId, out _) ? GetRequired(catalog, field.DataTypeId) : null;
            if (target != null) RequireXmlBinding(target, reader.Context);
            if (storage != UaBuiltInType.Null)
                value[fieldIndex] = UaXmlVariantCodec.ReadField(reader, field.Name, storage, field.IsArray,
                    field.IsArray ? field.ArrayRank : 0, fieldNamespace, target?.Kind == UaTypeKind.Enumeration ? target : null);
            else if (field.IsArray)
            {
                var arrayCatalog = catalog; var elementType = target!;
                value[fieldIndex] = field.ArrayRank > 1
                    ? reader.ReadMatrix(field.Name, field.ArrayRank,
                        reader => ReadXmlStructure(reader, arrayCatalog, elementType, elementType.Name, elementType.XmlNamespaceUri)!, fieldNamespace)
                    : reader.ReadArray(field.Name,
                        reader => ReadXmlStructure(reader, arrayCatalog, elementType, elementType.Name, elementType.XmlNamespaceUri)!, fieldNamespace);
            }
            else value[fieldIndex] = ReadXmlStructure(reader, catalog, target!, field.Name, fieldNamespace);
            ValidateField(catalog, field, value[fieldIndex]);
        }
        reader.EndElement();
        if (descriptor.Kind == UaTypeKind.Union && (control > descriptor.Fields.Count || control != value.UnionSwitch))
            throw new UaException(UaStatusCodes.BadDecodingError, "The XML Union selector conflicts with its fields.");
        if (descriptor.Kind == UaTypeKind.OptionalStructure)
        {
            var optional = 0;
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                if (!descriptor.Fields[index].IsOptional) continue;
                if (value.IsPresent(index) != ((control & (1u << optional++)) != 0))
                    throw new UaException(UaStatusCodes.BadDecodingError, "The XML optional mask conflicts with its fields.");
            }
            if (optional < 32 && (control >> optional) != 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "The XML optional mask contains unknown bits.");
        }
        return value;
    }

    /// <summary>
    /// 在固定目录代次中直接编码业务JSON，根和每个嵌套值都必须属于该代描述器。
    /// </summary>
    public byte[] EncodeJson(UaStructureValue value, UaTextEncodingContext context, UaEncodingLimits? limits = null,
        UaJsonEncodingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(context);
        var catalog = Volatile.Read(ref _catalog);
        using var writer = new UaJsonWriter(context, limits, options);
        try
        {
            WriteJsonStructure(writer, catalog, value.Descriptor, value, !writer.Options.SuppressArtifacts);
            return writer.GetEncodedBytes();
        }
        catch (Exception exception) when (exception is InvalidCastException or NullReferenceException)
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex JSON field does not match its declared storage.", exception);
        }
    }

    /// <summary>
    /// 根据明确的数据类型读取JSON，已有UaTypeId必须匹配；RawData仅在明确允许时省略身份。
    /// </summary>
    public UaStructureValue DecodeJson(UaNodeId dataTypeId, ReadOnlySpan<byte> input, UaTextEncodingContext context,
        UaEncodingLimits? limits = null, bool requireTypeId = true)
    {
        ArgumentNullException.ThrowIfNull(context);
        var catalog = Volatile.Read(ref _catalog);
        var descriptor = GetRequired(catalog, dataTypeId);
        if (descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "A complex JSON root requires a structure data type.");
        var reader = new UaJsonReader(input, context, limits);
        var value = ReadJsonStructure(ref reader, catalog, descriptor, requireTypeId)
            ?? throw new UaException(UaStatusCodes.BadDecodingError, "A complex JSON root cannot be null.");
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// 文本身份必须对应描述器已绑定的URI，保留空NamespaceUri的手工描述器所声明的索引合同。
    /// </summary>
    private static void RequireJsonBinding(UaTypeDescriptor descriptor, UaTextEncodingContext context)
    {
        var index = descriptor.DataTypeId.NamespaceIndex;
        if (index >= context.NamespaceUris.Count || descriptor.NamespaceUri.Length != 0
            && !string.Equals(descriptor.NamespaceUri, context.NamespaceUris[index], StringComparison.Ordinal))
            throw new UaException(UaStatusCodes.BadTypeMismatch, "JSON context does not match the complex type namespace binding.");
        if (descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
            return;
        foreach (var field in descriptor.Fields)
        {
            if (field.Name is "UaTypeId" or "UaEncoding" or "UaBody" || descriptor.Kind == UaTypeKind.OptionalStructure && field.Name == "EncodingMask"
                || descriptor.Kind == UaTypeKind.Union && field.Name == "SwitchField")
                throw new UaException(UaStatusCodes.BadEncodingError, "A complex JSON field conflicts with a reserved encoding artifact.");
        }
    }

    /// <summary>
    /// 字段按当前描述器和选项直接写出，可选值和Union有效分支始终保留，抽象边界强制携带身份。
    /// </summary>
    private static void WriteJsonStructure(UaJsonWriter writer, UaTypeCatalog catalog, UaTypeDescriptor descriptor,
        UaStructureValue? value, bool includeTypeId = false)
    {
        if (value == null)
        {
            writer.WriteNull();
            return;
        }
        RequireValue(catalog, descriptor, value);
        RequireJsonBinding(descriptor, writer.Context);
        writer.StartObject();
        if (includeTypeId)
        {
            writer.WriteProperty("UaTypeId");
            writer.WriteNodeId(descriptor.DataTypeId);
        }
        if (descriptor.Kind == UaTypeKind.Union && !writer.Options.IgnoreUnionSwitchField && !writer.Options.SuppressArtifacts)
        {
            writer.WriteProperty("SwitchField");
            writer.WriteUInt32(value.UnionSwitch);
        }
        else if (descriptor.Kind == UaTypeKind.OptionalStructure && !writer.Options.IgnoreOptionalFieldEncodingMask && !writer.Options.SuppressArtifacts)
        {
            uint mask = 0;
            var optional = 0;
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                if (!descriptor.Fields[index].IsOptional)
                    continue;
                if (value.IsPresent(index)) mask |= 1u << optional;
                optional++;
            }
            if (mask != 0 || !writer.Options.IgnoreDefaultValues)
            {
                writer.WriteProperty("EncodingMask");
                writer.WriteUInt32(mask);
            }
        }
        for (var index = 0; index < descriptor.Fields.Count; index++)
        {
            var field = descriptor.Fields[index];
            if (!value.IsPresent(index))
                continue;
            var storage = ResolveJsonStorage(catalog, field, writer.Context);
            if (!field.IsOptional && descriptor.Kind != UaTypeKind.Union
                && (value[index] == null && (writer.Options.IgnoreNullValues || writer.Options.IgnoreDefaultValues)
                    || writer.Options.IgnoreDefaultValues && field.ArrayRank == 1
                        && UaJsonVariantCodec.IsDefault(storage, value[index], field.IsArray)
                    || writer.Options.IgnoreNullValues && UaJsonVariantCodec.IsNull(storage, value[index], field.IsArray)))
                continue;
            writer.WriteProperty(field.Name);
            WriteJsonField(writer, catalog, field, value[index], storage);
        }
        writer.EndObject();
    }

    /// <summary>
    /// 结构矩阵使用Array与Dimensions对象，内置字段使用同一源生成分派，结构数组不通过Variant装箱。
    /// </summary>
    private static void WriteJsonField(UaJsonWriter writer, UaTypeCatalog catalog, UaFieldDescriptor field,
        object? value, UaBuiltInType storage)
    {
        ValidateField(catalog, field, value);
        if (value == null)
        {
            writer.WriteNull();
            return;
        }
        var matrix = field.IsArray && field.ArrayRank > 1;
        if (matrix)
        {
            var shape = value as UaMatrix ?? throw new UaException(UaStatusCodes.BadTypeMismatch, "A complex JSON matrix requires matrix storage.");
            writer.StartMatrix(shape, field.ArrayRank);
            value = shape.Values;
        }
        if (storage != UaBuiltInType.Null)
        {
            var enumeration = !field.AllowSubtypes && !TryBuiltIn(field.DataTypeId, out _)
                ? GetRequired(catalog, field.DataTypeId) : null;
            if (enumeration?.Kind == UaTypeKind.Enumeration)
                UaJsonVariantCodec.WriteEnumerationBody(writer, new UaVariant(storage, value, field.IsArray), enumeration);
            else
                UaJsonVariantCodec.WriteBody(writer, new UaVariant(storage, value, field.IsArray));
        }
        else
        {
            var descriptor = GetRequired(catalog, field.DataTypeId);
            if (field.IsArray)
            {
                var values = (UaStructureValue[])value;
                writer.StartArray(values.Length);
                foreach (var item in values)
                    WriteJsonStructure(writer, catalog, descriptor, item);
                writer.EndArray();
            }
            else
                WriteJsonStructure(writer, catalog, descriptor, (UaStructureValue)value);
        }
        if (matrix)
            writer.EndObject();
    }

    /// <summary>
    /// 掩码声明存在但省略默认正文时恢复存在位；实际字段与掩码冲突、多Union分支及未知位明确失败。
    /// </summary>
    private static UaStructureValue? ReadJsonStructure(ref UaJsonReader reader, UaTypeCatalog catalog,
        UaTypeDescriptor descriptor, bool requireTypeId = false)
    {
        if (reader.TryReadNull())
            return null;
        RequireJsonBinding(descriptor, reader.Context);
        reader.ClaimAllocation(64L + descriptor.Fields.Count * 16L);
        var value = new UaStructureValue(descriptor);
        for (var index = 0; index < descriptor.Fields.Count; index++)
        {
            if (descriptor.Kind != UaTypeKind.Union && !descriptor.Fields[index].IsOptional)
                value[index] = DefaultJsonField(catalog, descriptor.Fields[index], reader.Context);
        }
        reader.StartObject();
        var hasTypeId = false;
        uint? control = null;
        while (reader.HasProperty)
        {
            if (reader.PropertyEquals("UaTypeId"u8))
            {
                reader.ReadPropertyValue();
                var typeId = reader.ReadNodeId();
                if (typeId != descriptor.DataTypeId)
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "JSON data type does not match the complex type descriptor.");
                hasTypeId = true;
            }
            else if (descriptor.Kind == UaTypeKind.Union && reader.PropertyEquals("SwitchField"u8)
                || descriptor.Kind == UaTypeKind.OptionalStructure && reader.PropertyEquals("EncodingMask"u8))
            {
                reader.ReadPropertyValue();
                control = reader.ReadUInt32();
            }
            else
            {
                var fieldIndex = -1;
                for (var index = 0; index < descriptor.Fields.Count; index++)
                {
                    if (reader.PropertyEquals(descriptor.Fields[index].Name))
                    {
                        fieldIndex = index;
                        break;
                    }
                }
                if (fieldIndex < 0)
                {
                    reader.SkipProperty();
                    continue;
                }
                if (descriptor.Kind == UaTypeKind.Union && value.UnionSwitch != 0)
                    throw new UaException(UaStatusCodes.BadDecodingError, "A complex JSON Union contains multiple branches.");
                reader.ReadPropertyValue();
                value[fieldIndex] = ValidateField(catalog, descriptor.Fields[fieldIndex],
                    ReadJsonField(ref reader, catalog, descriptor.Fields[fieldIndex]));
            }
        }
        reader.EndObject();
        if (requireTypeId && !hasTypeId)
            throw new UaException(UaStatusCodes.BadDecodingError, "A complex JSON root requires UaTypeId.");
        if (descriptor.Kind == UaTypeKind.Union && control.HasValue)
        {
            if (control.Value > descriptor.Fields.Count || value.UnionSwitch != 0 && value.UnionSwitch != control.Value)
                throw new UaException(UaStatusCodes.BadDecodingError, "The complex JSON Union selector conflicts with its fields.");
            if (control.Value != 0 && value.UnionSwitch == 0)
            {
                var index = (int)control.Value - 1;
                value[index] = DefaultJsonField(catalog, descriptor.Fields[index], reader.Context);
            }
        }
        else if (descriptor.Kind == UaTypeKind.OptionalStructure && control.HasValue)
        {
            var optional = 0;
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                var field = descriptor.Fields[index];
                if (!field.IsOptional)
                    continue;
                var present = (control.Value & (1u << optional++)) != 0;
                if (value.IsPresent(index) && !present)
                    throw new UaException(UaStatusCodes.BadDecodingError, "A complex JSON optional field conflicts with its mask.");
                if (present && !value.IsPresent(index))
                    value[index] = DefaultJsonField(catalog, field, reader.Context);
            }
            if (optional < sizeof(uint) * 8 && (control.Value >> optional) != 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "The complex JSON optional mask contains unknown bits.");
        }
        return value;
    }

    /// <summary>
    /// 矩阵切片及字段数组共用外层解码状态，元素数必须与精确维度乘积一致。
    /// </summary>
    private static object? ReadJsonField(ref UaJsonReader reader, UaTypeCatalog catalog, UaFieldDescriptor field)
    {
        var storage = ResolveJsonStorage(catalog, field, reader.Context);
        if (field.IsArray && field.ArrayRank > 1)
        {
            if (reader.TryReadNull())
                return null;
            var elements = reader.ReadMatrixArray(field.ArrayRank, out var dimensions, out var count);
            var array = ReadJsonArray(ref elements, catalog, field, storage);
            elements.EnsureEnd();
            if (array == null || array.Length != count)
                throw new UaException(UaStatusCodes.BadDecodingError, "The complex JSON matrix element count conflicts with its dimensions.");
            return new UaMatrix(array, dimensions);
        }
        if (field.IsArray)
            return ReadJsonArray(ref reader, catalog, field, storage);
        if (storage != UaBuiltInType.Null)
            return ReadJsonPrimitive(ref reader, catalog, field, storage, false).Value;
        return ReadJsonStructure(ref reader, catalog, GetRequired(catalog, field.DataTypeId));
    }

    /// <summary>
    /// 只有结构数组使用容器引用，内置与枚举数组由源生成器直接分配准确CLR元素数组。
    /// </summary>
    private static Array? ReadJsonArray(ref UaJsonReader reader, UaTypeCatalog catalog, UaFieldDescriptor field, UaBuiltInType storage)
    {
        if (storage != UaBuiltInType.Null)
            return (Array?)ReadJsonPrimitive(ref reader, catalog, field, storage, true).Value;
        var count = reader.ReadArrayLength(IntPtr.Size);
        if (count < 0)
            return null;
        var values = new UaStructureValue[count];
        var descriptor = GetRequired(catalog, field.DataTypeId);
        for (var index = 0; index < count; index++)
            values[index] = ReadJsonStructure(ref reader, catalog, descriptor)!;
        reader.EndArray();
        return values;
    }

    /// <summary>
    /// 普通枚举支持数值名称提示，别名和整数OptionSet保持其真实内置JSON合同。
    /// </summary>
    private static UaVariant ReadJsonPrimitive(ref UaJsonReader reader, UaTypeCatalog catalog,
        UaFieldDescriptor field, UaBuiltInType storage, bool isArray)
    {
        var enumeration = !field.AllowSubtypes && !TryBuiltIn(field.DataTypeId, out _)
            && GetRequired(catalog, field.DataTypeId).Kind == UaTypeKind.Enumeration;
        return enumeration ? UaJsonVariantCodec.ReadEnumerationBody(ref reader, storage, isArray)
            : UaJsonVariantCodec.ReadBody(ref reader, storage, isArray);
    }

    /// <summary>
    /// 省略字段恢复精确内置默认值，结构及矩阵保留null而不创建递归默认对象。
    /// </summary>
    private static object? DefaultJsonField(UaTypeCatalog catalog, UaFieldDescriptor field, UaTextEncodingContext context)
        => UaJsonVariantCodec.DefaultValue(ResolveJsonStorage(catalog, field, context), field.IsArray);

    /// <summary>
    /// 字段依赖也核对URI绑定，不能只检查根结构后混入另一目录的枚举或别名。
    /// </summary>
    private static UaBuiltInType ResolveJsonStorage(UaTypeCatalog catalog, UaFieldDescriptor field, UaTextEncodingContext context)
    {
        if (!field.AllowSubtypes && !TryBuiltIn(field.DataTypeId, out _))
            RequireJsonBinding(GetRequired(catalog, field.DataTypeId), context);
        return ResolveStorage(catalog, field);
    }

    /// <summary>
    /// 固定同一目录代次后深复制有效字段，数组及可变包装独占，旧代值和错误嵌套描述器明确拒绝。
    /// </summary>
    public UaStructureValue DeepClone(UaStructureValue value, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var catalog = Volatile.Read(ref _catalog);
        var context = new UaValueOperationContext(limits);
        return CloneValue(ref context, catalog, value.Descriptor, value)!;
    }

    /// <summary>
    /// 在同一目录快照中比较字段内容、可选存在位和 Union 分支，不改变值容器原本的引用相等语义。
    /// </summary>
    public bool ContentEquals(UaStructureValue? left, UaStructureValue? right, UaEncodingLimits? limits = null)
    {
        var catalog = Volatile.Read(ref _catalog);
        var context = new UaValueOperationContext(limits);
        if (left != null)
            RequireValue(catalog, left.Descriptor, left);
        if (right != null)
            RequireValue(catalog, right.Descriptor, right);
        return EqualValue(ref context, catalog, left?.Descriptor, left, right);
    }

    /// <summary>
    /// 嵌套值使用预期字段计划且属于当前快照，不能只因 DataTypeId 相同而混入另一代布局。
    /// </summary>
    private static void RequireValue(UaTypeCatalog catalog, UaTypeDescriptor expected, UaStructureValue value)
    {
        if (!ReferenceEquals(GetRequired(catalog, expected.DataTypeId), expected) || !ReferenceEquals(expected, value.Descriptor))
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex value does not belong to the expected registry generation or field type.");
        }
    }

    /// <summary>
    /// 只复制参与协议的字段，不保留 Union 休眠分支；数组和递归结构共用整个操作预算。
    /// </summary>
    private static UaStructureValue? CloneValue(ref UaValueOperationContext context, UaTypeCatalog catalog,
        UaTypeDescriptor expected, UaStructureValue? value)
    {
        if (value == null)
            return null;
        RequireValue(catalog, expected, value);
        context.EnterStructure();
        try
        {
            context.Claim(64L + expected.Fields.Count * 16L);
            var copy = new UaStructureValue(expected);
            if (expected.Kind == UaTypeKind.Union)
            {
                if (value.UnionSwitch != 0)
                {
                    var index = (int)value.UnionSwitch - 1;
                    copy[index] = CloneFieldValue(ref context, catalog, expected.Fields[index], value[index]);
                }
                return copy;
            }
            for (var index = 0; index < expected.Fields.Count; index++)
            {
                if (value.IsPresent(index))
                    copy[index] = CloneFieldValue(ref context, catalog, expected.Fields[index], value[index]);
            }
            return copy;
        }
        finally
        {
            context.ExitStructure();
        }
    }

    /// <summary>
    /// 确认两侧计划和存在状态后逐字段比较，循环值不能凭引用相同绕过共享深度限制。
    /// </summary>
    private static bool EqualValue(ref UaValueOperationContext context, UaTypeCatalog catalog,
        UaTypeDescriptor? expected, UaStructureValue? left, UaStructureValue? right)
    {
        if (left == null || right == null)
            return ReferenceEquals(left, right);
        RequireValue(catalog, expected!, left);
        if (left.Descriptor.DataTypeId != right.Descriptor.DataTypeId)
            return false;
        RequireValue(catalog, expected!, right);
        context.EnterStructure();
        try
        {
            context.Claim(64L + expected!.Fields.Count * 16L);
            if (left.UnionSwitch != right.UnionSwitch)
                return false;
            if (expected.Kind == UaTypeKind.Union)
            {
                if (left.UnionSwitch == 0)
                    return true;
                var index = (int)left.UnionSwitch - 1;
                return EqualFieldValue(ref context, catalog, expected.Fields[index], left[index], right[index]);
            }
            for (var index = 0; index < expected.Fields.Count; index++)
            {
                if (left.IsPresent(index) != right.IsPresent(index))
                    return false;
                if (left.IsPresent(index) && !EqualFieldValue(ref context, catalog, expected.Fields[index], left[index], right[index]))
                    return false;
            }
            return true;
        }
        finally
        {
            context.ExitStructure();
        }
    }

    /// <summary>
    /// 内置或标量派生字段复用源生成静态存储；结构数组及矩阵在分配前校验实际元素类型和预算。
    /// </summary>
    private static object? CloneFieldValue(ref UaValueOperationContext context, UaTypeCatalog catalog, UaFieldDescriptor field, object? value)
    {
        ValidateField(catalog, field, value);
        if (value == null)
            return null;
        var storage = ResolveStorage(catalog, field);
        UaMatrix? matrix = null;
        if (field.IsArray && field.ArrayRank > 1)
        {
            matrix = value as UaMatrix ?? throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex value operation requires a matrix.");
            context.CheckMatrix(matrix, field.ArrayRank);
            value = matrix.Values;
        }
        object? copy;
        if (storage != UaBuiltInType.Null)
        {
            copy = UaValueOperations.CloneField(ref context, storage, value, field.IsArray);
        }
        else
        {
            var expected = GetRequired(catalog, field.DataTypeId);
            if (!field.IsArray)
            {
                var structure = value as UaStructureValue ?? throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex value operation requires a structure.");
                return CloneValue(ref context, catalog, expected, structure);
            }
            var source = value as UaStructureValue[] ?? throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex value operation requires a structure array.");
            context.CheckArray(source.Length, IntPtr.Size);
            var items = new UaStructureValue[source.Length];
            for (var index = 0; index < source.Length; index++)
                items[index] = CloneValue(ref context, catalog, expected, source[index])!;
            copy = items;
        }
        return matrix == null ? copy : new UaMatrix((Array)copy!, matrix.Dimensions);
    }

    /// <summary>
    /// 矩阵先检查形状，再比较其实际类型数组；null、空数组和不同秩始终保持不同含义。
    /// </summary>
    private static bool EqualFieldValue(ref UaValueOperationContext context, UaTypeCatalog catalog,
        UaFieldDescriptor field, object? left, object? right)
    {
        ValidateField(catalog, field, left);
        ValidateField(catalog, field, right);
        if (left == null || right == null)
            return ReferenceEquals(left, right);
        if (field.IsArray && field.ArrayRank > 1)
        {
            if (left is not UaMatrix first || right is not UaMatrix second)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex value comparison requires matrices.");
            context.CheckMatrix(first, field.ArrayRank);
            context.CheckMatrix(second, field.ArrayRank);
            if (!first.Dimensions.SequenceEqual(second.Dimensions))
                return false;
            left = first.Values;
            right = second.Values;
        }
        var storage = ResolveStorage(catalog, field);
        if (storage != UaBuiltInType.Null)
            return UaValueOperations.EqualField(ref context, storage, left, right, field.IsArray);
        var expected = GetRequired(catalog, field.DataTypeId);
        if (!field.IsArray)
        {
            if (left is not UaStructureValue first || right is not UaStructureValue second)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex value comparison requires structures.");
            return EqualValue(ref context, catalog, expected, first, second);
        }
        if (left is not UaStructureValue[] firstValues || right is not UaStructureValue[] secondValues)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex value comparison requires structure arrays.");
        if (firstValues.Length != secondValues.Length)
            return false;
        context.CheckArray(firstValues.Length, IntPtr.Size);
        context.CheckArray(secondValues.Length, IntPtr.Size);
        for (var index = 0; index < firstValues.Length; index++)
        {
            if (!EqualValue(ref context, catalog, expected, firstValues[index], secondValues[index]))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 执行字段计划；递归嵌套与全部内置字段共用消息深度预算。
    /// </summary>
    private static void WriteStructure(ref UaBinaryWriter writer, UaTypeCatalog catalog, UaStructureValue value)
    {
        writer.EnterStructure();
        try
        {
            var descriptor = value.Descriptor;
            if (descriptor.Kind == UaTypeKind.Union)
            {
                writer.WriteUInt32(value.UnionSwitch);
                if (value.UnionSwitch != 0)
                {
                    var index = checked((int)value.UnionSwitch - 1);
                    WriteField(ref writer, catalog, descriptor.Fields[index], value[index]);
                }
                return;
            }
            if (descriptor.Kind == UaTypeKind.OptionalStructure)
            {
                uint mask = 0;
                var optional = 0;
                for (var index = 0; index < descriptor.Fields.Count; index++)
                {
                    if (!descriptor.Fields[index].IsOptional)
                        continue;
                    if (value.IsPresent(index))
                        mask |= 1u << optional;
                    optional++;
                }
                writer.WriteUInt32(mask);
            }
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                if (value.IsPresent(index))
                    WriteField(ref writer, catalog, descriptor.Fields[index], value[index]);
            }
        }
        finally
        {
            writer.ExitStructure();
        }
    }

    /// <summary>
    /// 根据内置存储或嵌套结构计划写入字段，允许子类型时保留扩展编码身份。
    /// </summary>
    private static void WriteField(ref UaBinaryWriter writer, UaTypeCatalog catalog, UaFieldDescriptor field, object? value)
    {
        ValidateField(catalog, field, value);
        if (field.IsArray && field.ArrayRank > 1)
        {
            WriteMatrix(ref writer, catalog, field, value);
            return;
        }
        if (field.AllowSubtypes)
        {
            if (field.IsArray)
            {
                var values = (UaExtensionObject[]?)value;
                writer.WriteArrayLength(values?.Length ?? -1);
                if (values != null)
                {
                    foreach (var item in values)
                        writer.WriteExtensionObject(item);
                }
            }
            else
            {
                if (value != null && value is not UaExtensionObject)
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "Subtyped field requires an ExtensionObject value.");
                writer.WriteExtensionObject(value is UaExtensionObject extension ? extension : default);
            }
            return;
        }
        if (TryBuiltIn(field.DataTypeId, out var primitive))
        {
            if (value == null)
                UaVariantCodec.WriteDefaultBody(ref writer, primitive, field.IsArray);
            else
                UaVariantCodec.WriteBody(ref writer, new UaVariant(primitive, value, field.IsArray));
            return;
        }
        var descriptor = GetRequired(catalog, field.DataTypeId);
        if (descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
        {
            if (value == null)
                UaVariantCodec.WriteDefaultBody(ref writer, descriptor.EnumStorage, field.IsArray);
            else
                UaVariantCodec.WriteBody(ref writer, new UaVariant(descriptor.EnumStorage, value, field.IsArray));
            return;
        }
        if (field.IsArray)
        {
            var values = (UaStructureValue[]?)value;
            writer.WriteArrayLength(values?.Length ?? -1);
            if (values != null)
            {
                foreach (var item in values)
                    WriteExpectedStructure(ref writer, catalog, descriptor, item);
            }
        }
        else
        {
            if (value != null && value is not UaStructureValue)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex structure field storage does not match its descriptor.");
            WriteExpectedStructure(ref writer, catalog, descriptor, value as UaStructureValue);
        }
    }

    /// <summary>
    /// 嵌套结构必须使用同一描述器；null 按 Binary 默认结构逐字段写出，不物化临时容器。
    /// </summary>
    private static void WriteExpectedStructure(ref UaBinaryWriter writer, UaTypeCatalog catalog,
        UaTypeDescriptor descriptor, UaStructureValue? value)
    {
        if (value == null)
        {
            writer.EnterStructure();
            try
            {
                if (descriptor.Kind is UaTypeKind.Union or UaTypeKind.OptionalStructure)
                    writer.WriteUInt32(0);
                if (descriptor.Kind != UaTypeKind.Union)
                {
                    foreach (var field in descriptor.Fields)
                    {
                        if (!field.IsOptional)
                            WriteField(ref writer, catalog, field, null);
                    }
                }
            }
            finally
            {
                writer.ExitStructure();
            }
            return;
        }
        if (!ReferenceEquals(value.Descriptor, descriptor))
            throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex structure field type does not match its descriptor.");
        WriteStructure(ref writer, catalog, value);
    }

    /// <summary>
    /// 解码存在掩码与 Union 分支，非法位在读完消息之前明确拒绝。
    /// </summary>
    private static UaStructureValue ReadStructure(ref UaBinaryReader reader, UaTypeCatalog catalog, UaTypeDescriptor descriptor)
    {
        reader.EnterStructure();
        try
        {
            reader.ClaimAllocation(64L + descriptor.Fields.Count * 16L);
            var result = new UaStructureValue(descriptor);
            if (descriptor.Kind == UaTypeKind.Union)
            {
                var selected = reader.ReadUInt32();
                if (selected > descriptor.Fields.Count)
                    throw new UaException(UaStatusCodes.BadDecodingError, "Invalid complex Union switch.");
                if (selected != 0)
                {
                    var index = (int)selected - 1;
                    result[index] = ValidateField(catalog, descriptor.Fields[index], ReadField(ref reader, catalog, descriptor.Fields[index]));
                }
                return result;
            }
            var mask = descriptor.Kind == UaTypeKind.OptionalStructure ? reader.ReadUInt32() : 0;
            var optional = 0;
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                var field = descriptor.Fields[index];
                if (field.IsOptional && (mask & (1u << optional++)) == 0)
                    continue;
                result[index] = ValidateField(catalog, field, ReadField(ref reader, catalog, field));
            }
            if (optional < 32 && (mask >> optional) != 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "Unknown complex structure optional field mask.");
            return result;
        }
        finally
        {
            reader.ExitStructure();
        }
    }

    /// <summary>
    /// 数组长度、容器分配与嵌套字段使用同一解码预算，不重新建立无限额子读取器。
    /// </summary>
    private static object? ReadField(ref UaBinaryReader reader, UaTypeCatalog catalog, UaFieldDescriptor field)
    {
        if (field.IsArray && field.ArrayRank > 1)
            return ReadMatrix(ref reader, catalog, field);
        if (field.AllowSubtypes)
        {
            if (!field.IsArray)
                return reader.ReadExtensionObject();
            var count = reader.ReadArrayLength(3);
            if (count < 0)
                return null;
            var values = new UaExtensionObject[count];
            for (var index = 0; index < count; index++)
                values[index] = reader.ReadExtensionObject();
            return values;
        }
        if (TryBuiltIn(field.DataTypeId, out var primitive))
        {
            return UaVariantCodec.ReadBody(ref reader, primitive, field.IsArray).Value;
        }
        var descriptor = GetRequired(catalog, field.DataTypeId);
        if (descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
        {
            return UaVariantCodec.ReadBody(ref reader, descriptor.EnumStorage, field.IsArray).Value;
        }
        if (!field.IsArray)
            return ReadStructure(ref reader, catalog, descriptor);
        var length = reader.ReadArrayLength(0);
        if (length < 0)
            return null;
        var result = new UaStructureValue[length];
        for (var index = 0; index < length; index++)
            result[index] = ReadStructure(ref reader, catalog, descriptor);
        return result;
    }

    /// <summary>
    /// 结构内矩阵先写维度数组，再写没有长度前缀的元素序列。
    /// </summary>
    private static void WriteMatrix(ref UaBinaryWriter writer, UaTypeCatalog catalog, UaFieldDescriptor field, object? value)
    {
        if (value == null)
        {
            writer.WriteArrayLength(-1);
            return;
        }
        if (value is not UaMatrix matrix || matrix.Dimensions.Length != field.ArrayRank)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "Structure matrix rank does not match its field definition.");
        writer.CheckArrayCount(matrix.ShapeLength);
        writer.WriteArrayLength(matrix.Dimensions.Length);
        foreach (var dimension in matrix.Dimensions)
            writer.WriteInt32(dimension);
        var primitive = ResolveStorage(catalog, field);
        if (primitive != UaBuiltInType.Null)
        {
            UaVariantCodec.WriteElements(ref writer, primitive, matrix.Values);
            return;
        }
        var descriptor = GetRequired(catalog, field.DataTypeId);
        foreach (var item in (UaStructureValue[])matrix.Values)
            WriteExpectedStructure(ref writer, catalog, descriptor, item);
    }

    /// <summary>
    /// 校验矩阵秩与乘积，按固定元素类型解码，正文预算与外层结构共享。
    /// </summary>
    private static UaMatrix? ReadMatrix(ref UaBinaryReader reader, UaTypeCatalog catalog, UaFieldDescriptor field)
    {
        var rank = reader.ReadArrayLength(4);
        if (rank == -1)
            return null;
        if (rank != field.ArrayRank)
            throw new UaException(UaStatusCodes.BadDecodingError, "Structure matrix rank does not match its definition.");
        var dimensions = new int[rank];
        var shapeLength = 1;
        var empty = false;
        for (var index = 0; index < rank; index++)
        {
            var dimension = reader.ReadInt32();
            if (dimension <= 0)
            {
                empty = true;
                continue;
            }
            dimensions[index] = dimension;
            if (shapeLength > int.MaxValue / dimension)
                throw new UaException(UaStatusCodes.BadDecodingError, "Invalid structure matrix dimension product.");
            shapeLength *= dimension;
        }
        reader.CheckArrayCount(shapeLength);
        var count = empty ? 0 : shapeLength;
        var primitive = ResolveStorage(catalog, field);
        Array values;
        if (primitive != UaBuiltInType.Null)
        {
            values = UaVariantCodec.ReadElements(ref reader, primitive, count);
        }
        else
        {
            reader.ClaimAllocation((long)count * IntPtr.Size);
            var descriptor = GetRequired(catalog, field.DataTypeId);
            var structures = new UaStructureValue[count];
            for (var index = 0; index < count; index++)
                structures[index] = ReadStructure(ref reader, catalog, descriptor);
            values = structures;
        }
        return new UaMatrix(values, dimensions);
    }

    /// <summary>
    /// 确定字段的内置线存储，嵌套结构返回空类型以选择描述器路径。
    /// </summary>
    private static UaBuiltInType ResolveStorage(UaTypeCatalog catalog, UaFieldDescriptor field)
    {
        if (field.AllowSubtypes)
            return UaBuiltInType.ExtensionObject;
        if (TryBuiltIn(field.DataTypeId, out var primitive))
            return primitive;
        var descriptor = GetRequired(catalog, field.DataTypeId);
        return descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet ? descriptor.EnumStorage : UaBuiltInType.Null;
    }

    /// <summary>
    /// 子类型及 Decimal 字段按同代目录逐元素验证身份，数组和矩阵不额外物化，普通字段直接返回。
    /// </summary>
    private static object? ValidateField(UaTypeCatalog catalog, UaFieldDescriptor field, object? value)
    {
        if (value == null) return value;
        if (field.AllowSubtypes)
        {
            var subtyped = value is UaMatrix matrixValue ? matrixValue.Values : value;
            if (field.IsArray)
            {
                if (subtyped is not UaExtensionObject[] arrayValue)
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "A subtyped array requires ExtensionObject elements.");
                foreach (var element in arrayValue) ValidateSubtypeExtension(catalog, field.DataTypeId, element);
            }
            else if (value is UaExtensionObject extensionValue)
                ValidateSubtypeExtension(catalog, field.DataTypeId, extensionValue);
            else
                throw new UaException(UaStatusCodes.BadTypeMismatch, "A subtyped field requires an ExtensionObject value.");
            return value;
        }
        var id = field.DataTypeId;
        for (var depth = 0; id != new UaNodeId(Protocol.UaDataTypeIds.Decimal); depth++)
        {
            if (id.NamespaceIndex == 0 || depth >= 100 || !catalog.Types.TryGetValue(id, out var descriptor)
                || descriptor.Kind != UaTypeKind.ScalarAlias) return value;
            id = descriptor.BaseDataTypeId;
        }
        var elements = value is UaMatrix matrix ? matrix.Values : value;
        if (field.IsArray)
        {
            if (elements is not UaExtensionObject[] array)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "A Decimal array requires ExtensionObject elements.");
            foreach (var element in array) UaDecimal.ValidateExtension(element);
        }
        else if (value is UaExtensionObject extension)
        {
            UaDecimal.ValidateExtension(extension);
        }
        else
        {
            throw new UaException(UaStatusCodes.BadTypeMismatch, "A Decimal field requires an ExtensionObject value.");
        }
        return value;
    }

    /// <summary>
    /// 已知扩展必须沿同代父链满足字段声明；未知编码和协议空扩展保留原文，不解码正文或创建每字段缓存。
    /// </summary>
    private static void ValidateSubtypeExtension(UaTypeCatalog catalog, UaNodeId expected, UaExtensionObject extension)
    {
        if (extension.EncodingId.IsNull) return;
        UaNodeId actual;
        if (catalog.Encodings.TryGetValue(extension.EncodingId, out var descriptor))
        {
            if (descriptor.IsAbstract || descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "A subtyped extension requires a concrete structure data type.");
            actual = descriptor.DataTypeId;
        }
        else if (extension.EncodingId.NamespaceIndex == 0 && extension.EncodingId.Kind == 0)
        {
            var standard = Protocol.UaProtocolCodec.DataTypeForEncoding(extension.EncodingId.NumericIdentifier);
            if (standard == 0) standard = Protocol.UaXmlProtocolCodec.DataTypeForXmlEncoding(extension.EncodingId.NumericIdentifier);
            if (standard == 0) return;
            actual = new UaNodeId(standard);
        }
        else return;

        var remainingCustomTypes = catalog.Types.Count;
        while (!actual.IsNull)
        {
            if (actual == expected) return;
            if (catalog.Types.TryGetValue(actual, out descriptor))
            {
                if (remainingCustomTypes-- == 0) break;
                actual = !descriptor.BaseDataTypeId.IsNull ? descriptor.BaseDataTypeId
                    : descriptor.Kind == UaTypeKind.OptionSet ? UaNodeIds.OptionSet
                    : descriptor.Kind == UaTypeKind.Union ? UaNodeIds.Union : UaNodeIds.Structure;
                continue;
            }
            if (actual.NamespaceIndex != 0 || actual.Kind != 0) break;
            var parent = Protocol.UaProtocolCodec.ParentDataType(actual.NumericIdentifier);
            if (parent == 0 && actual == UaNodeIds.Structure) actual = UaNodeIds.BaseDataType;
            else actual = new UaNodeId(parent);
        }
        throw new UaException(UaStatusCodes.BadTypeMismatch, "The extension data type is not the declared field type or one of its subtypes.");
    }

    /// <summary>
    /// 固定快照中缺少类型时明确失败，不降级成不同的线类型。
    /// </summary>
    private static UaTypeDescriptor GetRequired(UaTypeCatalog catalog, UaNodeId id)
    {
        return catalog.Types.TryGetValue(id, out var descriptor) ? descriptor
            : throw new UaException(UaStatusCodes.BadDecodingError, "Complex field type is not registered.");
    }

    /// <summary>
    /// 标准数据类型编号对应内置线类型，BaseDataType 使用 Variant。
    /// </summary>
    internal static bool TryBuiltIn(UaNodeId id, out UaBuiltInType type)
    {
        if (id == new UaNodeId(Protocol.UaDataTypeIds.Decimal))
        {
            type = UaBuiltInType.ExtensionObject;
            return true;
        }
        if (id.Kind == 0 && id.NamespaceIndex == 0
            && id.NumericIdentifier is >= UaNodeIdValues.Boolean and <= UaNodeIdValues.DiagnosticInfo)
        {
            type = (UaBuiltInType)id.NumericIdentifier;
            return true;
        }
        type = default;
        return false;
    }

    /// <summary>
    /// 原子失效整个模型；已开始的编解码仍保持完整旧快照，不混合两代字段。
    /// </summary>
    public void Clear()
    {
        lock (_gate)
            Volatile.Write(ref _catalog, new UaTypeCatalog(new(), new()));
    }
}

/// <summary>
/// 注册表发布后不再修改的成对索引，保证类型与编码查询属于同一代次。
/// </summary>
internal sealed record UaTypeCatalog(Dictionary<UaNodeId, UaTypeDescriptor> Types,
    Dictionary<UaNodeId, UaTypeDescriptor> Encodings, Dictionary<string, UaComplexTypeModel>? Models = null);
