using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 在事务暂存图中按 URI 绑定 NodeSet 的节点、定义和引用，源文档在重复安装时保持只读。
/// </summary>
internal sealed class UaNodeSetBinding
{
    /// <summary>
    /// 本次绑定只借用已经通过词法和容量预检的独占文档。
    /// </summary>
    private readonly UaNodeSet _document;

    /// <summary>
    /// 所有依赖查询和命名空间登记都发生在事务副本中。
    /// </summary>
    private readonly UaAddressSpace _target;

    /// <summary>
    /// 源索引对应目标索引，所有四种标识形式使用同一映射。
    /// </summary>
    private readonly ushort[] _mapping;

    /// <summary>
    /// 远程身份的服务器索引按 URI 绑定，不能直接借用目标 ServerArray 中相同的数字位置。
    /// </summary>
    private readonly uint[] _servers;

    /// <summary>
    /// 每个文档只建立一次身份映射器，避免逐引用或逐值扫描整张目录。
    /// </summary>
    private readonly UaNamespaceMapping _valueMapping;

    /// <summary>
    /// 别名只在本文件有效，解析采用显式表和生成的标准名称分派。
    /// </summary>
    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);

    /// <summary>
    /// 原始节点、正向关系和已构建定义使用已经绑定的身份索引。
    /// </summary>
    private readonly Dictionary<UaNodeId, XElement> _nodes = new();

    /// <summary>
    /// 双向重复声明规范化为一条正向关系，不产生重复引用错误。
    /// </summary>
    private readonly HashSet<UaModelReference> _references = new();

    /// <summary>
    /// 定义父链用于展平继承字段，同时检测本文件内的类型环。
    /// </summary>
    private readonly Dictionary<UaNodeId, UaNodeId> _parents = new();

    /// <summary>
    /// 已构建的标准 Definition 不跨文件或服务器缓存。
    /// </summary>
    private readonly Dictionary<UaNodeId, IUaEncodable?> _definitions = new();

    /// <summary>
    /// 源 URI 表只编制一次索引，避免每条引用重复复制和校验完整目录。
    /// </summary>
    private readonly UaTextEncodingContext _sourceContext;

    /// <summary>
    /// 正向关系按来源索引，构造每个节点时不重复扫描整个模型图。
    /// </summary>
    private readonly Dictionary<UaNodeId, List<UaModelReference>> _outgoing = new();

    /// <summary>
    /// 同批其它文档的类型由统一目录解析，支持跨文件父类型和相互引用。
    /// </summary>
    internal Func<UaNodeId, HashSet<UaNodeId>, CancellationToken, IUaEncodable?>? DefinitionResolver { private get; set; }

    /// <summary>
    /// 已绑定身份供事务目录建立跨文档所有权索引，不暴露可变 XML 节点。
    /// </summary>
    internal IEnumerable<UaNodeId> NodeIds => _nodes.Keys;

    /// <summary>
    /// 构造映射、别名和节点索引后才能解析正反引用及类型定义。
    /// </summary>
    internal UaNodeSetBinding(UaNodeSet document, UaAddressSpace target, IReadOnlyList<string> namespaces,
        CancellationToken cancellationToken)
    {
        _document = document;
        _target = target;
        var localUri = target.LocalServerUri;
        while (document.ServerUris.Contains(localUri)) localUri += "#local";
        var sourceServers = new List<string> { localUri };
        sourceServers.AddRange(document.ServerUris);
        _sourceContext = new UaTextEncodingContext(document.NamespaceUris, sourceServers, document.Limits);
        _servers = new uint[sourceServers.Count];
        for (var index = 1; index < _servers.Length; index++) _servers[index] = target.RegisterServerUri(sourceServers[index]);
        _mapping = new ushort[document.NamespaceUris.Count];
        for (var index = 0; index < _mapping.Length; index++)
        {
            var uri = document.NamespaceUris[index];
            var found = -1;
            for (var candidate = 0; candidate < namespaces.Count; candidate++)
                if (namespaces[candidate] == uri) { found = candidate; break; }
            if (found < 0) throw new UaException(UaStatusCodes.BadNodeIdInvalid, "The NodeSet namespace has not been staged.");
            _mapping[index] = checked((ushort)found);
        }
        _valueMapping = new(_mapping, document.Limits, _servers, document.NamespaceUris);
        foreach (var alias in document.Root.Element(UaNodeSet.Namespace + "Aliases")?.Elements(UaNodeSet.Namespace + "Alias") ?? Enumerable.Empty<XElement>())
            if (!_aliases.TryAdd(UaNodeSet.Required(alias, "Alias"), alias.Value))
                throw new UaException(UaStatusCodes.BadDecodingError, "The NodeSet contains duplicate aliases.");
        foreach (var node in document.Root.Elements().Where(static item => item.Name.LocalName.StartsWith("UA", StringComparison.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Name.Namespace != UaNodeSet.Namespace)
                throw new UaException(UaStatusCodes.BadDecodingError, "A NodeSet node uses an invalid element namespace.");
            var id = Id(UaNodeSet.Required(node, "NodeId"));
            if (id.NamespaceIndex == 0 || !_nodes.TryAdd(id, node))
                throw new UaException(UaStatusCodes.BadNodeIdExists, "A custom NodeSet cannot redefine standard or duplicate nodes.");
        }
        foreach (var node in _nodes)
            foreach (var reference in node.Value.Element(UaNodeSet.Namespace + "References")?.Elements(UaNodeSet.Namespace + "Reference") ?? Enumerable.Empty<XElement>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var type = Id(UaNodeSet.Required(reference, "ReferenceType"));
                var referenceText = ResolveAlias(reference.Value);
                var expanded = referenceText.StartsWith("svr=", StringComparison.Ordinal) || referenceText.StartsWith("svu=", StringComparison.Ordinal)
                    ? _sourceContext.ParseExpandedNodeId(referenceText) : default;
                if (expanded.ServerIndex != 0)
                {
                    if (expanded.ServerIndex >= _servers.Length)
                        throw new UaException(UaStatusCodes.BadTargetNodeIdInvalid, "A NodeSet reference uses an unknown server index.");
                    expanded = _valueMapping.Map(expanded);
                    if (expanded.ServerIndex == 0)
                    {
                        var local = expanded.NamespaceUri == null ? expanded.NodeId : Id(_sourceContext.FormatExpandedNodeId(expanded));
                        _references.Add(Boolean(reference, "IsForward", true)
                            ? new(node.Key, type, local) : new(local, type, node.Key));
                        continue;
                    }
                    _references.Add(new(node.Key, type, expanded.NodeId)
                    {
                        TargetNamespaceUri = expanded.NamespaceUri,
                        TargetServerIndex = expanded.ServerIndex,
                        IsInverse = !Boolean(reference, "IsForward", true)
                    });
                    continue;
                }
                var other = Id(referenceText);
                var value = Boolean(reference, "IsForward", true)
                    ? new UaModelReference(node.Key, type, other) : new UaModelReference(other, type, node.Key);
                _references.Add(value);
                if (type == UaNodeIds.HasSubtype && _parents.TryGetValue(value.Target, out var previous) && previous != value.Source)
                    throw new UaException(UaStatusCodes.BadReferenceNotAllowed, "A NodeSet type has multiple parents.");
                if (type == UaNodeIds.HasSubtype) _parents[value.Target] = value.Source;
            }
        foreach (var reference in _references)
        {
            if (!_outgoing.TryGetValue(reference.Source, out var list)) _outgoing.Add(reference.Source, list = new());
            list.Add(reference);
        }
    }

    /// <summary>
    /// 绑定完整节点集合和规范化关系，所有校验成功前不修改当前服务器。
    /// </summary>
    internal (UaNode[] Nodes, UaModelReference[] References) Bind(CancellationToken cancellationToken)
    {
        try
        {
            var result = new List<UaNode>(_nodes.Count);
            foreach (var pair in _nodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(BuildNode(pair.Key, pair.Value, cancellationToken));
            }
            return (result.ToArray(), _references.Where(reference => reference.ReferenceType != UaNodeIds.HasTypeDefinition
                || reference.TargetServerIndex != 0 || !_nodes.ContainsKey(reference.Source)).ToArray());
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or XmlException or InvalidOperationException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "A NodeSet node declaration is invalid.", exception);
        }
    }

    /// <summary>
    /// 每种节点按标准属性显式构造，不根据 CLR 类型名或属性反射建立实例。
    /// </summary>
    private UaNode BuildNode(UaNodeId id, XElement source, CancellationToken cancellationToken)
    {
        var nodeClass = source.Name.LocalName switch
        {
            "UAObject" => NodeClass.Object,
            "UAVariable" => NodeClass.Variable,
            "UAMethod" => NodeClass.Method,
            "UAObjectType" => NodeClass.ObjectType,
            "UAVariableType" => NodeClass.VariableType,
            "UAReferenceType" => NodeClass.ReferenceType,
            "UADataType" => NodeClass.DataType,
            "UAView" => NodeClass.View,
            _ => throw new UaException(UaStatusCodes.BadNodeClassInvalid, "The NodeSet contains an unknown node class.")
        };
        var name = BrowseName(UaNodeSet.Required(source, "BrowseName"));
        var outgoing = _outgoing.TryGetValue(id, out var references) ? references : Enumerable.Empty<UaModelReference>();
        var type = outgoing.Where(static item => item.ReferenceType == UaNodeIds.HasTypeDefinition)
            .Select(static item => item.Target).SingleOrDefault();
        var dataType = source.Attribute("DataType") is { } declared ? Id(declared.Value) : UaNodeIds.BaseDataType;
        var rank = source.Attribute("ValueRank") is { } rankText ? XmlConvert.ToInt32(rankText.Value) : UaValueRanks.Scalar;
        var dimensions = Dimensions((string?)source.Attribute("ArrayDimensions"));
        var value = ReadValue(source.Element(UaNodeSet.Namespace + "Value"));
        if (rank > 1 && value.IsArray && value.Dimensions == null && dimensions is { Length: > 0 }
            && dimensions.All(static item => item is > 0 and <= int.MaxValue))
            value = value with { Dimensions = dimensions.Select(static item => checked((int)item)).ToArray() };
        var options = new UaNodeOptions
        {
            Description = Text(source, "Description"),
            WriteMask = UInt32(source, "WriteMask"),
            UserWriteMask = UInt32(source, "UserWriteMask"),
            IsAbstract = Boolean(source, "IsAbstract"),
            Symmetric = Boolean(source, "Symmetric"),
            InverseName = Text(source, "InverseName"),
            ContainsNoLoops = Boolean(source, "ContainsNoLoops"),
            ArrayDimensions = dimensions,
            AccessLevel = source.Attribute("AccessLevel") is { } access ? (AccessLevelType)XmlConvert.ToByte(access.Value) : null,
            UserAccessLevel = source.Attribute("UserAccessLevel") is { } userAccess ? (AccessLevelType)XmlConvert.ToByte(userAccess.Value) : null,
            MinimumSamplingInterval = source.Attribute("MinimumSamplingInterval") is { } interval ? XmlConvert.ToDouble(interval.Value) : 0,
            Historizing = Boolean(source, "Historizing"),
            Executable = Boolean(source, "Executable", true),
            UserExecutable = Boolean(source, "UserExecutable", Boolean(source, "Executable", true)),
            RolePermissions = ReadRolePermissions(source.Element(UaNodeSet.Namespace + "RolePermissions")),
            UserRolePermissions = ReadRolePermissions(source.Element(UaNodeSet.Namespace + "UserRolePermissions")),
            AccessRestrictions = source.Attribute("AccessRestrictions") is { } restrictions
                ? (AccessRestrictionType)XmlConvert.ToUInt16(restrictions.Value) : null
        };
        var namespaceUri = _target.TextEncodingContext.NamespaceUris[id.NamespaceIndex];
        var model = _document.Root.Element(UaNodeSet.Namespace + "Models")?.Elements(UaNodeSet.Namespace + "Model")
            .FirstOrDefault(item => (string?)item.Attribute("ModelUri") == namespaceUri);
        if (model != null)
            options = options with
            {
                ModelRolePermissions = ReadRolePermissions(model.Element(UaNodeSet.Namespace + "RolePermissions")) is { } modelPermissions
                    ? new UaRolePermissions(modelPermissions) : null,
                ModelAccessRestrictions = model.Attribute("AccessRestrictions") is { } modelRestrictions
                    ? (AccessRestrictionType)XmlConvert.ToUInt16(modelRestrictions.Value) : null
            };
        var eventNotifier = (EventNotifierType)UInt32(source, "EventNotifier");
        if (!double.IsFinite(options.MinimumSamplingInterval) || options.MinimumSamplingInterval < -1
            || rank < UaValueRanks.ScalarOrOneDimension || rank > _document.Limits.MaxDepth
            || (eventNotifier & ~(EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite)) != 0)
            throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "The NodeSet rank, sampling interval or event notifier is invalid.");
        var display = Text(source, "DisplayName");
        return new UaNode(id, nodeClass, name, display.Text == null ? new UaLocalizedText(name.Name) : display,
            dataType, value.Type == UaBuiltInType.Null ? default : new UaDataValue(value),
            writable: (options.AccessLevel.GetValueOrDefault(AccessLevelType.CurrentRead) & AccessLevelType.CurrentWrite) != 0, valueRank: rank,
            typeDefinition: type, dataTypeDefinition: nodeClass == NodeClass.DataType ? Definition(id, new(), cancellationToken) : null,
            eventNotifier: eventNotifier, options: options);
    }

    /// <summary>
    /// 标准NodeSet角色身份使用同一URI绑定器，整个列表先验证再由节点编译，不静默忽略非法子元素。
    /// </summary>
    private RolePermissionType[]? ReadRolePermissions(XElement? source)
    {
        if (source == null) return null;
        var permissions = new List<RolePermissionType>();
        foreach (var item in source.Elements())
        {
            if (item.Name != UaNodeSet.Namespace + "RolePermission" || item.HasElements || permissions.Count == UaRolePermissions.MaximumRoles)
                throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "The NodeSet role permission declaration is invalid.");
            permissions.Add(new RolePermissionType
            {
                RoleId = Id(item.Value),
                Permissions = item.Attribute("Permissions") is { } value ? (PermissionType)XmlConvert.ToUInt32(value.Value) : default
            });
        }
        return permissions.ToArray();
    }

    /// <summary>
    /// 类型字段沿父链合并，结构/枚举/Union 使用生成的标准 Definition，递归与重复字段在安装前拒绝。
    /// </summary>
    internal IUaEncodable? Definition(UaNodeId id, HashSet<UaNodeId> active, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_definitions.TryGetValue(id, out var existing)) return existing;
        if (!_nodes.TryGetValue(id, out var node))
        {
            if (DefinitionResolver != null) return DefinitionResolver(id, active, cancellationToken);
            if (_target.TryGetNode(id, out var external) && external!.Read(UaAttributeIds.DataTypeDefinition).Value is { } externalValue
                && externalValue.Value is UaExtensionObject encoded)
                return UaMessageEncoding.DecodeExtension(encoded);
            return null;
        }
        if (!active.Add(id) || active.Count > _document.Limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadReferenceNotAllowed, "The NodeSet data type hierarchy is cyclic or too deep.");
        var parent = _parents.TryGetValue(id, out var value) ? value : UaNodeIds.Structure;
        var inherited = Definition(parent, active, cancellationToken);
        var definition = node.Element(UaNodeSet.Namespace + "Definition");
        if (definition == null)
        {
            if (_parents.ContainsKey(id) && parent != UaNodeIds.Structure && parent != UaNodeIds.Union
                && inherited is StructureDefinition)
                definition = new XElement(UaNodeSet.Namespace + "Definition");
            else { active.Remove(id); _definitions[id] = null; return null; }
        }
        var fields = definition.Elements(UaNodeSet.Namespace + "Field").ToArray();
        if (fields.Select(static field => UaNodeSet.Required(field, "Name")).Distinct(StringComparer.Ordinal).Count() != fields.Length)
            throw new UaException(UaStatusCodes.BadDecodingError, "A NodeSet definition contains duplicate field names.");
        IUaEncodable result;
        var enumeration = parent == UaNodeIds.Enumeration || inherited is EnumDefinition || Boolean(definition, "IsOptionSet")
            || parent != UaNodeIds.Structure && parent != UaNodeIds.Union && inherited is not StructureDefinition
                && fields.Any(static field => field.Attribute("Value") != null);
        if (enumeration)
        {
            if (fields.Any(static field => field.Attribute("Value") == null))
                throw new UaException(UaStatusCodes.BadDecodingError, "Every NodeSet enumeration field requires a value.");
            result = new EnumDefinition
            {
                Fields = fields.Select(static field => new EnumField
                {
                    Name = UaNodeSet.Required(field, "Name"),
                    Value = XmlConvert.ToInt64(UaNodeSet.Required(field, "Value")),
                    DisplayName = Text(field, "DisplayName"),
                    Description = Text(field, "Description")
                }).ToArray()
            };
        }
        else
        {
            var inheritedFields = inherited is StructureDefinition structure ? structure.Fields ?? Array.Empty<StructureField>() : Array.Empty<StructureField>();
            var inheritedKind = inherited is StructureDefinition inheritedStructure ? inheritedStructure.StructureType : StructureType.Structure;
            var union = Boolean(definition, "IsUnion") || parent == UaNodeIds.Union
                || inheritedKind is StructureType.Union or StructureType.UnionWithSubtypedValues;
            var optional = inheritedKind == StructureType.StructureWithOptionalFields || fields.Any(static field => Boolean(field, "IsOptional"));
            var subtyped = inheritedKind is StructureType.StructureWithSubtypedValues or StructureType.UnionWithSubtypedValues
                || fields.Any(static field => Boolean(field, "AllowSubTypes"));
            if (optional && (union || subtyped))
                throw new UaException(UaStatusCodes.BadDecodingError, "Optional fields cannot be mixed with Union or subtyped field layouts.");
            var all = new List<StructureField>(inheritedFields);
            foreach (var field in fields)
                all.Add(new StructureField
                {
                    Name = UaNodeSet.Required(field, "Name"),
                    DataType = field.Attribute("DataType") is { } fieldType ? Id(fieldType.Value) : UaNodeIds.BaseDataType,
                    ValueRank = field.Attribute("ValueRank") is { } fieldRank ? XmlConvert.ToInt32(fieldRank.Value) : UaValueRanks.Scalar,
                    ArrayDimensions = Dimensions((string?)field.Attribute("ArrayDimensions")),
                    IsOptional = subtyped ? Boolean(field, "AllowSubTypes") : Boolean(field, "IsOptional"),
                    MaxStringLength = UInt32(field, "MaxStringLength"),
                    Description = Text(field, "Description")
                });
            if (all.Select(static field => field.Name).Distinct(StringComparer.Ordinal).Count() != all.Count)
                throw new UaException(UaStatusCodes.BadDecodingError, "The NodeSet data type contains duplicate inherited fields.");
            var outgoing = _outgoing.TryGetValue(id, out var references) ? references : Enumerable.Empty<UaModelReference>();
            var encoding = outgoing.Where(item => item.ReferenceType == UaNodeIds.HasEncoding
                && _nodes.TryGetValue(item.Target, out var target) && BrowseName(UaNodeSet.Required(target, "BrowseName")).Name == UaXmlNames.DefaultBinary)
                .Select(static item => item.Target).SingleOrDefault();
            result = new StructureDefinition
            {
                BaseDataType = parent,
                DefaultEncodingId = encoding,
                Fields = all.ToArray(),
                StructureType = union ? subtyped ? StructureType.UnionWithSubtypedValues : StructureType.Union
                    : subtyped ? StructureType.StructureWithSubtypedValues : optional
                        ? StructureType.StructureWithOptionalFields : StructureType.Structure
            };
        }
        active.Remove(id);
        _definitions[id] = result;
        return result;
    }

    /// <summary>
    /// Value 由生成 XML codec 按源目录解码，再按真实协议类型绑定独占值，不改写不透明业务 XML。
    /// </summary>
    private UaVariant ReadValue(XElement? source)
    {
        if (source == null || !source.HasElements) return default;
        XNamespace types = UaXmlNames.TypesNamespace;
        var bodies = source.Elements().Take(2).ToArray();
        if (bodies.Length != 1) throw new UaException(UaStatusCodes.BadDecodingError, "A NodeSet Value must contain one typed body.");
        var body = bodies[0];
        var wrapper = new XElement(types + "Variant", new XElement(types + "Value", new XElement(body)));
        var bytes = Encoding.UTF8.GetBytes(wrapper.ToString(SaveOptions.DisableFormatting));
        using var reader = new UaXmlReader(bytes, _sourceContext, _document.Limits);
        var result = reader.ReadVariant("Variant");
        reader.EnsureEnd();
        return _valueMapping.Map(result);
    }

    /// <summary>
    /// 标准名称、源文件别名和四种 NodeId 语法在同一个有界解析入口按 URI 重绑定。
    /// </summary>
    private UaNodeId Id(string text)
    {
        text = ResolveAlias(text);
        if (UaNodeIds.TryGetByName(text, out var standard)) return standard;
        if (UaDataTypeIds.TryGetByName(text, out standard)) return standard;
        var source = _sourceContext.ParseNodeId(text);
        var index = _mapping[source.NamespaceIndex];
        return source.Kind switch
        {
            0 => new UaNodeId(source.NumericIdentifier, index),
            1 => new UaNodeId(source.StringIdentifier!, index),
            2 => new UaNodeId(source.GuidIdentifier, index),
            _ => new UaNodeId(source.OpaqueIdentifier.Span, index)
        };
    }

    /// <summary>
    /// 文件别名可以指向另一别名，但循环和超长链在读取任何节点或引用前明确拒绝。
    /// </summary>
    private string ResolveAlias(string text)
    {
        if (!_aliases.ContainsKey(text)) return text;
        var path = new HashSet<string>(StringComparer.Ordinal);
        while (_aliases.TryGetValue(text, out var alias))
        {
            if (!path.Add(text)) throw new UaException(UaStatusCodes.BadDecodingError, "The NodeSet alias graph is cyclic.");
            text = alias;
        }
        foreach (var name in path) _aliases[name] = text;
        return text;
    }

    /// <summary>
    /// BrowseName 只在首个冒号前解析源索引，名称中的后续冒号按业务文本保留。
    /// </summary>
    private UaQualifiedName BrowseName(string text)
    {
        var separator = text.IndexOf(':');
        var index = separator < 0 ? (ushort)0 : ushort.Parse(text.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture);
        if (index >= _mapping.Length) throw new UaException(UaStatusCodes.BadBrowseNameInvalid, "The NodeSet browse name namespace is missing.");
        return new(_mapping[index], separator < 0 ? text : text[(separator + 1)..]);
    }

    /// <summary>
    /// 本地化字段保留来源文本及语言，缺失元素与显式空文本分开表示。
    /// </summary>
    private static UaLocalizedText Text(XElement source, string name) => source.Element(UaNodeSet.Namespace + name) is { } value
        ? new UaLocalizedText(value.Value, (string?)value.Attribute("Locale")) : default;

    /// <summary>
    /// XML 布尔属性使用标准词法，缺省值由实际属性合同提供。
    /// </summary>
    private static bool Boolean(XElement source, string name, bool fallback = false) => source.Attribute(name) is { } value
        ? XmlConvert.ToBoolean(value.Value) : fallback;

    /// <summary>
    /// 无符号属性的缺省值为零，非法数值在绑定入口统一转为解码失败。
    /// </summary>
    private static uint UInt32(XElement source, string name) => source.Attribute(name) is { } value ? XmlConvert.ToUInt32(value.Value) : 0;

    /// <summary>
    /// 维度按逗号分隔的标准属性读取，空属性表示未指定而非零维矩阵。
    /// </summary>
    private static uint[]? Dimensions(string? text) => string.IsNullOrEmpty(text) ? null
        : text.Split(',').Select(static value => XmlConvert.ToUInt32(value.Trim())).ToArray();
}
