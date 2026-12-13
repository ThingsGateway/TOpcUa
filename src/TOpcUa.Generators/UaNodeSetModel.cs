using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace TOpcUa.Generators;

/// <summary>
/// 在编译期解析业务 NodeSet 的类型和编码关系；运行时不保留 XML 或节点目录。
/// </summary>
internal sealed class UaNodeSetModel
{
    /// <summary>
    /// NodeSet2 元素的标准 XML 命名空间。
    /// </summary>
    internal const string NodeSetNamespace = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";

    /// <summary>
    /// 零命名空间 URI，不允许由模型输入重新定义。
    /// </summary>
    internal const string StandardNamespace = "http://opcfoundation.org/UA/";

    /// <summary>
    /// 生成输入的字符上限，防止编译器被超大或实体展开输入耗尽内存。
    /// </summary>
    internal const int MaximumXmlCharacters = 64 * 1024 * 1024;

    /// <summary>
    /// XML 和继承递归共用的最大层级。
    /// </summary>
    private const int MaximumDepth = 100;

    /// <summary>
    /// 一份业务模型允许声明的类型和单类型字段上限。
    /// </summary>
    private const int MaximumTypes = 10_000;

    /// <summary>
    /// 节点总量在建立 XML 树之前受限，防止大量非类型节点绕过类型数量预算。
    /// </summary>
    private const int MaximumNodes = 100_000;

    /// <summary>
    /// 标准引用身份由协议定义，不能根据业务节点名称推测引用方向。
    /// </summary>
    private const uint HasSubtypeIdentifier = 45;

    /// <summary>
    /// 标准数据类型与编码对象之间的引用身份。
    /// </summary>
    private const uint HasEncodingIdentifier = 38;

    /// <summary>
    /// 枚举显示元数据通过标准属性引用关联，不根据节点标识的字符串后缀匹配。
    /// </summary>
    private const uint HasPropertyIdentifier = 46;

    /// <summary>
    /// EnumValues 的声明类型与 XML 正文编码身份，分别约束变量合同和 ExtensionObject 内容。
    /// </summary>
    private const uint EnumValueTypeIdentifier = 7594, EnumValueTypeXmlEncodingIdentifier = 7616;

    /// <summary>
    /// 标准 EnumField 是 EnumValueType 的具名子类型，可在不受 BSD 属性数值限制的正文中保留成员符号。
    /// </summary>
    internal const uint EnumFieldXmlEncodingIdentifier = 14801;

    /// <summary>
    /// 属性值中的 UA XML 类型元素使用独立于 NodeSet 的标准命名空间。
    /// </summary>
    internal const string TypesNamespace = "http://opcfoundation.org/UA/2008/02/Types.xsd";

    /// <summary>
    /// 普通结构的内置父类型，同时也是 ExtensionObject 线存储类型。
    /// </summary>
    private const uint StructureIdentifier = 22;

    /// <summary>
    /// 标准枚举使用 Int32 线存储，其元数据成员值仍用 Int64 保存。
    /// </summary>
    private const uint EnumerationIdentifier = 29;

    /// <summary>
    /// 标准 Union 的数据类型身份，选择器不是普通用户字段。
    /// </summary>
    private const uint UnionIdentifier = 12756;

    /// <summary>
    /// 标准结构型位集合的父类型身份，字段定义保存位索引元数据。
    /// </summary>
    private const uint OptionSetIdentifier = 12755;

    /// <summary>
    /// 最后一个具有直接内置线存储的数据类型编号。
    /// </summary>
    private const uint LastBuiltInIdentifier = 25;

    /// <summary>
    /// Decimal 没有结构定义，声明字段使用携带自身类型身份的 ExtensionObject。
    /// </summary>
    internal const uint DecimalIdentifier = 50;

    /// <summary>
    /// 每个可选字段占 UInt32 存在掩码的一位。
    /// </summary>
    private const int OptionalMaskBits = sizeof(uint) * 8;

    /// <summary>
    /// NodeSet 常见标准别名在未显式声明时仍具有固定协议身份。
    /// </summary>
    private static readonly Dictionary<string, uint> StandardIdentifiers = new(StringComparer.Ordinal)
    {
        ["Boolean"] = 1,
        ["SByte"] = 2,
        ["Byte"] = 3,
        ["Int16"] = 4,
        ["UInt16"] = 5,
        ["Int32"] = 6,
        ["UInt32"] = 7,
        ["Int64"] = 8,
        ["UInt64"] = 9,
        ["Float"] = 10,
        ["Double"] = 11,
        ["String"] = 12,
        ["DateTime"] = 13,
        ["Guid"] = 14,
        ["ByteString"] = 15,
        ["XmlElement"] = 16,
        ["NodeId"] = 17,
        ["ExpandedNodeId"] = 18,
        ["StatusCode"] = 19,
        ["QualifiedName"] = 20,
        ["LocalizedText"] = 21,
        ["Structure"] = StructureIdentifier,
        ["DataValue"] = 23,
        ["BaseDataType"] = 24,
        ["DiagnosticInfo"] = LastBuiltInIdentifier,
        ["Enumeration"] = EnumerationIdentifier,
        ["Union"] = UnionIdentifier,
        ["OptionSet"] = OptionSetIdentifier,
        ["Decimal"] = DecimalIdentifier,
        ["HasSubtype"] = HasSubtypeIdentifier,
        ["HasEncoding"] = HasEncodingIdentifier,
        ["HasProperty"] = HasPropertyIdentifier,
        ["EnumValueType"] = EnumValueTypeIdentifier
    };

    /// <summary>
    /// 解析期间的命名空间索引转换为 URI，跨模型和会话比较不依赖源索引。
    /// </summary>
    internal List<string> NamespaceUris { get; } = new() { StandardNamespace };

    /// <summary>
    /// 保留全部节点以核对编码对象及双方向引用，仅在生成器本次执行中存在。
    /// </summary>
    private readonly Dictionary<string, XElement> _nodes = new(StringComparer.Ordinal);

    /// <summary>
    /// 原始 NodeId 值以规范身份为键保存，避免不同前缀写法造成重复。
    /// </summary>
    private readonly Dictionary<string, UaModelNodeId> _nodeIds = new(StringComparer.Ordinal);

    /// <summary>
    /// XML 别名只在编译期展开，循环或重定义必须产生诊断。
    /// </summary>
    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);

    /// <summary>
    /// 数据类型继承必须单亲，重复的同一关系可以由两端共同声明。
    /// </summary>
    private readonly Dictionary<string, UaModelNodeId> _parents = new(StringComparer.Ordinal);

    /// <summary>
    /// 类型编码候选来自正向和反向 HasEncoding，分别选择零命名空间的默认 Binary 和 XML。
    /// </summary>
    private readonly Dictionary<string, HashSet<string>> _encodings = new(StringComparer.Ordinal);

    /// <summary>
    /// 属性关系同时接受类型端正向和属性端反向声明，相同关系只保存一次。
    /// </summary>
    private readonly Dictionary<string, HashSet<string>> _properties = new(StringComparer.Ordinal);

    /// <summary>
    /// 标准 Model.XmlSchemaUri 将节点命名空间映射为 XML 命名空间，不向类型节点添加私有属性。
    /// </summary>
    private readonly Dictionary<string, string> _xmlNamespaces = new(StringComparer.Ordinal);

    /// <summary>
    /// 完成验证后供源生成器输出的业务类型，不包含标准命名空间的重复定义。
    /// </summary>
    internal Dictionary<string, UaModelType> Types { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 本次编译的 BSD 声明只在构建期间保留，所有模型共享同一个经过验证的目录。
    /// </summary>
    private UaBinaryModelSchema? _binarySchema;

    /// <summary>
    /// BSD 的 URI 与类型名称绑定实际 NodeSet 数据类型身份，不从字典顺序自动分配编号。
    /// </summary>
    private Dictionary<XName, UaModelNodeId>? _binaryBindings;

    /// <summary>
    /// 类型字段按继承后的 Binary 顺序发布，不在运行时再次遍历父链。
    /// </summary>
    internal static IReadOnlyList<UaNodeSetModel> LinkAll(IReadOnlyList<(XElement? Root, string? Error)> documents,
        UaBinaryModelSchema binary, CancellationToken cancellationToken)
    {
        var models = new List<UaNodeSetModel>(documents.Count);
        var bindings = new Dictionary<XName, UaModelNodeId>();
        foreach (var (root, error) in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (error != null) throw new InvalidOperationException(error);
            var model = Read(root!, cancellationToken);
            model._binarySchema = binary;
            model._binaryBindings = bindings;
            models.Add(model);
        }
        var owners = new Dictionary<string, UaNodeSetModel>(StringComparer.Ordinal);
        XNamespace ns = NodeSetNamespace;
        foreach (var model in models)
        {
            foreach (var node in model._nodes)
            {
                if (node.Value.Name == ns + "UADataType" && model._nodeIds[node.Key].NamespaceUri != StandardNamespace)
                {
                    if (owners.Count >= MaximumTypes || owners.ContainsKey(node.Key))
                    {
                        throw new InvalidOperationException("Duplicate NodeSet data type identity or combined type budget exceeded.");
                    }
                    owners.Add(node.Key, model);
                    var name = TypeName(node.Value);
                    var qualifiedName = XName.Get(name, model._nodeIds[node.Key].NamespaceUri);
                    if (bindings.ContainsKey(qualifiedName))
                    {
                        throw new InvalidOperationException("Duplicate UA data type name in the same namespace.");
                    }
                    bindings.Add(qualifiedName, model._nodeIds[node.Key]);
                }
            }
        }
        var xmlNamespaces = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var model in models)
            foreach (var declaration in model._xmlNamespaces)
            {
                if (xmlNamespaces.TryGetValue(declaration.Key, out var existing) && existing != declaration.Value)
                    throw new InvalidOperationException("Model inputs declare conflicting XML schema namespaces for one model URI.");
                xmlNamespaces[declaration.Key] = declaration.Value;
            }
        foreach (var model in models)
            foreach (var declaration in xmlNamespaces)
                if (!model._xmlNamespaces.ContainsKey(declaration.Key))
                    model._xmlNamespaces.Add(declaration.Key, declaration.Value);
        binary.ValidateBindings(bindings);
        foreach (var owner in owners)
        {
            owner.Value.BuildType(owner.Value._nodeIds[owner.Key], new HashSet<string>(StringComparer.Ordinal), owners, cancellationToken);
        }
        var encodings = new HashSet<string>(StringComparer.Ordinal);
        var nodeIdentities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in models)
        {
            if (model.Types.Count == 0)
            {
                throw new InvalidOperationException("NodeSet contains no custom data type definitions.");
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in model.Types.Values)
            {
                if (!names.Add(type.Name) || type.EncodingId != null && !encodings.Add(type.EncodingId.Key))
                {
                    throw new InvalidOperationException("Duplicate generated model name or Binary encoding identity.");
                }
                if (type.XmlEncodingId != null && !encodings.Add(type.XmlEncodingId.Key))
                    throw new InvalidOperationException("Duplicate XML encoding identity across generated models.");
                foreach (var field in type.Fields)
                {
                    var builtIn = field.DataType.NamespaceUri == StandardNamespace && field.DataType.Kind == 'i'
                        && BuiltInName(uint.Parse(field.DataType.Value, CultureInfo.InvariantCulture)) != null;
                    if (!field.AllowSubtypes && !builtIn && (!owners.TryGetValue(field.DataType.Key, out var dependency)
                        || !dependency.Types.TryGetValue(field.DataType.Key, out var target) || target.IsAbstract))
                    {
                        throw new InvalidOperationException("NodeSet field dependency is missing or abstract without AllowSubTypes: " + field.Name);
                    }
                    if (!model.NamespaceUris.Contains(field.DataType.NamespaceUri, StringComparer.Ordinal))
                    {
                        model.NamespaceUris.Add(field.DataType.NamespaceUri);
                    }
                }
            }
        }
        foreach (var model in models)
        {
            foreach (var node in model._nodes.Keys)
            {
                if (model._nodeIds[node].NamespaceUri != StandardNamespace && !nodeIdentities.Add(node))
                {
                    throw new InvalidOperationException("Duplicate non-standard NodeSet node identity across model inputs.");
                }
            }
        }
        return models;
    }

    /// <summary>
    /// 逐文件缓存只读解析结果或诊断；取消传播给驱动，下一轮可以重新解析被取消的文件。
    /// </summary>
    internal static (XElement? Root, string? Error) ParseDocument(string text, CancellationToken cancellationToken)
    {
        try { return (ReadDocument(text, cancellationToken), null); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) { return (null, exception.Message); }
    }

    /// <summary>在建立 XML 树前验证全文深度及节点数量，只保留参与后续链接的变量值。</summary>
    private static XElement ReadDocument(string text, CancellationToken cancellationToken)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumXmlCharacters
        };
        using (var input = new StringReader(text))
        using (var preflight = XmlReader.Create(input, settings))
        {
            var nodeCount = 0;
            while (preflight.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (preflight.Depth >= MaximumDepth)
                {
                    throw new InvalidOperationException("NodeSet XML depth exceeds the model budget.");
                }
                if (preflight.NodeType == XmlNodeType.Element && preflight.GetAttribute("NodeId") != null
                    && ++nodeCount > MaximumNodes)
                {
                    throw new InvalidOperationException("NodeSet node count exceeds the model budget.");
                }
            }
        }
        using var source = new StringReader(text);
        using var reader = XmlReader.Create(source, settings);
        var root = XElement.Load(reader);
        XNamespace ns = NodeSetNamespace;
        if (root.Name != ns + "UANodeSet")
        {
            throw new InvalidOperationException("Expected a standard UANodeSet root element.");
        }
        foreach (var variable in root.Elements(ns + "UAVariable"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((string?)variable.Attribute("BrowseName") is not ("EnumValues" or "0:EnumValues")
                && variable.Element(ns + "Value") != null)
                variable.Elements(ns + "Value").Remove();
        }
        return root;
    }

    /// <summary>节点、关系以及跨文件补齐的 URI 目录仅属于本次链接，输入树可供同一驱动的多个版本读取。</summary>
    private static UaNodeSetModel Read(XElement root, CancellationToken cancellationToken)
    {
        XNamespace ns = NodeSetNamespace;
        var model = new UaNodeSetModel();
        foreach (var uri in root.Element(ns + "NamespaceUris")?.Elements(ns + "Uri") ?? Enumerable.Empty<XElement>())
        {
            if (!Uri.TryCreate(uri.Value, UriKind.Absolute, out _) || model.NamespaceUris.Contains(uri.Value, StringComparer.Ordinal)
                || model.NamespaceUris.Count > ushort.MaxValue)
            {
                throw new InvalidOperationException("Invalid or duplicate NodeSet namespace URI.");
            }
            model.NamespaceUris.Add(uri.Value);
        }
        foreach (var alias in root.Element(ns + "Aliases")?.Elements(ns + "Alias") ?? Enumerable.Empty<XElement>())
        {
            model._aliases.Add(Required(alias, "Alias"), alias.Value);
        }
        foreach (var declaration in root.Element(ns + "Models")?.Elements(ns + "Model") ?? Enumerable.Empty<XElement>())
        {
            if (declaration.Attribute("XmlSchemaUri") is not { } xmlNamespace)
                continue;
            var uri = Required(declaration, "ModelUri");
            if (!model.NamespaceUris.Contains(uri, StringComparer.Ordinal)
                || !Uri.TryCreate(xmlNamespace.Value, UriKind.Absolute, out _) || model._xmlNamespaces.ContainsKey(uri))
                throw new InvalidOperationException("Invalid or duplicate NodeSet XML schema namespace.");
            model._xmlNamespaces.Add(uri, xmlNamespace.Value);
        }
        foreach (var node in root.Elements().Where(static element => element.Attribute("NodeId") != null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = model.NodeId(Required(node, "NodeId"));
            if (model._nodes.ContainsKey(id.Key))
            {
                throw new InvalidOperationException("Duplicate NodeSet node identity.");
            }
            model._nodes.Add(id.Key, node);
            model._nodeIds.Add(id.Key, id);
        }
        model.ReadRelations(cancellationToken);
        return model;
    }

    /// <summary>
    /// 将两端声明归一化为父子和类型编码关系，拒绝冲突父类型。
    /// </summary>
    private void ReadRelations(CancellationToken cancellationToken)
    {
        XNamespace ns = NodeSetNamespace;
        foreach (var pair in _nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = _nodeIds[pair.Key];
            foreach (var reference in pair.Value.Element(ns + "References")?.Elements(ns + "Reference") ?? Enumerable.Empty<XElement>())
            {
                var referenceType = NodeId(Required(reference, "ReferenceType"));
                if (referenceType.NamespaceUri != StandardNamespace || referenceType.Kind != 'i')
                {
                    continue;
                }
                var type = uint.Parse(referenceType.Value, CultureInfo.InvariantCulture);
                if (type is not (HasSubtypeIdentifier or HasEncodingIdentifier or HasPropertyIdentifier))
                {
                    continue;
                }
                var target = NodeId(reference.Value);
                var forward = reference.Attribute("IsForward") == null || XmlConvert.ToBoolean(reference.Attribute("IsForward")!.Value);
                var parent = forward ? source : target;
                var child = forward ? target : source;
                if (type == HasSubtypeIdentifier)
                {
                    if (_parents.TryGetValue(child.Key, out var existing) && existing.Key != parent.Key)
                    {
                        throw new InvalidOperationException("NodeSet data type has multiple parent types.");
                    }
                    _parents[child.Key] = parent;
                }
                else
                {
                    var directory = type == HasPropertyIdentifier ? _properties : _encodings;
                    if (!directory.TryGetValue(parent.Key, out var encodings))
                    {
                        encodings = new HashSet<string>(StringComparer.Ordinal);
                        directory.Add(parent.Key, encodings);
                    }
                    encodings.Add(child.Key);
                }
            }
        }
    }

    /// <summary>
    /// 递归父链只在编译期执行，数组和自引用字段通过 NodeId 绑定而不递归构造值。
    /// </summary>
    private UaModelType BuildType(UaModelNodeId id, HashSet<string> active,
        Dictionary<string, UaNodeSetModel> owners, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Types.TryGetValue(id.Key, out var existing))
        {
            return existing;
        }
        if (Types.Count >= MaximumTypes || !active.Add(id.Key) || active.Count > MaximumDepth)
        {
            throw new InvalidOperationException("Cyclic NodeSet inheritance or model type budget exceeded.");
        }
        XNamespace ns = NodeSetNamespace;
        if (!_nodes.TryGetValue(id.Key, out var node) || node.Name != ns + "UADataType")
        {
            throw new InvalidOperationException("NodeSet parent data type definition is missing.");
        }
        var definition = node.Element(ns + "Definition");
        var name = TypeName(node);
        var parentId = _parents.TryGetValue(id.Key, out var declaredParent) ? declaredParent
            : throw new InvalidOperationException("NodeSet data type has no HasSubtype parent: " + name);
        var parent = parentId.NamespaceUri == StandardNamespace ? null
            : owners.TryGetValue(parentId.Key, out var owner) ? owner.BuildType(owner._nodeIds[parentId.Key], active, owners, cancellationToken)
            : throw new InvalidOperationException("NodeSet base model is missing from AdditionalFiles.");
        var parentNumber = parentId.NamespaceUri == StandardNamespace && parentId.Kind == 'i'
            ? uint.Parse(parentId.Value, CultureInfo.InvariantCulture) : 0;
        var fields = new List<UaModelField>();
        var members = new List<UaModelEnumMember>();
        var kind = parent?.Kind == "Enumeration" || parentNumber == EnumerationIdentifier ? "Enumeration"
            : parent?.Kind == "ScalarAlias" || parentNumber == DecimalIdentifier
                || parentNumber is > 0 and <= LastBuiltInIdentifier && parentNumber != StructureIdentifier ? "ScalarAlias"
            : "Structure";
        var storage = parent?.Storage ?? BuiltInName(parentNumber);
        if (parent?.Kind is "Structure" or "OptionalStructure")
        {
            fields.AddRange(parent.Fields);
        }
        var optionSet = parentNumber == OptionSetIdentifier || parent?.Kind is "OptionSet" or "IntegerOptionSet"
            || definition?.Attribute("IsOptionSet")?.Value is "true" or "1";
        if (optionSet)
        {
            if (definition?.Attribute("IsUnion")?.Value is "true" or "1")
            {
                throw new InvalidOperationException("NodeSet OptionSet cannot also be a Union.");
            }
            kind = parentNumber == OptionSetIdentifier || parent?.Kind == "OptionSet" ? "OptionSet" : "IntegerOptionSet";
            if (kind == "IntegerOptionSet" && storage is not ("Byte" or "UInt16" or "UInt32" or "UInt64"))
            {
                throw new InvalidOperationException("Integer NodeSet OptionSet requires unsigned integer storage.");
            }
            if (kind == "OptionSet")
            {
                fields.Clear();
                fields.Add(new UaModelField("Value", NodeId("ByteString"), -1, false, false));
                fields.Add(new UaModelField("ValidBits", NodeId("ByteString"), -1, false, false));
            }
        }
        if (kind is "Enumeration" or "OptionSet" or "IntegerOptionSet")
        {
            if (kind == "Enumeration")
            {
                storage = "Int32";
            }
            var bitIndexes = new HashSet<int>();
            var width = kind == "OptionSet" ? (long)int.MaxValue + 1 : storage switch
            {
                "Byte" => sizeof(byte) * 8,
                "UInt16" => sizeof(ushort) * 8,
                "UInt32" => sizeof(uint) * 8,
                _ => sizeof(ulong) * 8
            };
            foreach (var field in definition?.Elements(ns + "Field") ?? Enumerable.Empty<XElement>())
            {
                if (members.Count >= MaximumTypes)
                {
                    throw new InvalidOperationException("NodeSet enumeration member count exceeds the model budget.");
                }
                var value = int.Parse(Required(field, "Value"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                if (optionSet && (value < 0 || value >= width || !bitIndexes.Add(value)))
                {
                    throw new InvalidOperationException("Invalid or duplicate NodeSet OptionSet bit index.");
                }
                var display = field.Elements(ns + "DisplayName").FirstOrDefault();
                var description = field.Elements(ns + "Description").FirstOrDefault();
                members.Add(new UaModelEnumMember(Required(field, "Name"), value, display?.Value,
                    (string?)display?.Attribute("Locale"), description?.Value, (string?)description?.Attribute("Locale")));
            }
        }
        else if (kind == "ScalarAlias")
        {
            if (definition?.Elements(ns + "Field").Any() == true || storage == null)
            {
                throw new InvalidOperationException("Scalar alias cannot declare structure fields.");
            }
        }
        else
        {
            if (parent == null && parentNumber is not (StructureIdentifier or UnionIdentifier)
                || parent?.Kind == "Union")
            {
                throw new InvalidOperationException("Unknown or unsupported NodeSet structure parent.");
            }
            foreach (var field in definition?.Elements(ns + "Field") ?? Enumerable.Empty<XElement>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rank = field.Attribute("ValueRank") == null ? -1
                    : int.Parse(field.Attribute("ValueRank")!.Value, CultureInfo.InvariantCulture);
                if (rank is not (-1 or >= 1) || rank > OptionalMaskBits || fields.Count >= MaximumTypes)
                {
                    throw new InvalidOperationException("NodeSet structure field requires a fixed scalar or array rank.");
                }
                var optional = field.Attribute("IsOptional") != null && XmlConvert.ToBoolean(field.Attribute("IsOptional")!.Value);
                var subtypes = field.Attribute("AllowSubTypes") != null && XmlConvert.ToBoolean(field.Attribute("AllowSubTypes")!.Value);
                fields.Add(new UaModelField(Required(field, "Name"), NodeId((string?)field.Attribute("DataType") ?? "BaseDataType"),
                    rank, optional, subtypes));
            }
            var union = parentNumber == UnionIdentifier || definition?.Attribute("IsUnion")?.Value is "true" or "1";
            var optionalCount = fields.Count(static field => field.IsOptional);
            if (optionalCount > OptionalMaskBits || union && (optionalCount != 0 || parent?.Fields.Count > 0))
            {
                throw new InvalidOperationException("Invalid NodeSet optional mask or Union inheritance.");
            }
            kind = union ? "Union" : optionalCount > 0 ? "OptionalStructure" : "Structure";
        }
        var binaryDefinition = _binarySchema?.Build(XName.Get(name, id.NamespaceUri), parentId, parent,
            _binaryBindings!, cancellationToken);
        if (binaryDefinition != null)
        {
            if (definition != null)
            {
                binaryDefinition.RequireSame(kind, storage ?? "Int32", fields, members);
            }
            else
            {
                kind = binaryDefinition.Kind;
                storage = binaryDefinition.Storage;
                fields = binaryDefinition.Fields;
                members = binaryDefinition.Members;
            }
        }
        if (kind is "Enumeration" or "IntegerOptionSet" or "OptionSet")
        {
            ReadEnumValues(id, members, kind == "Enumeration" ? storage ?? "Int32" : "Int32", cancellationToken);
        }
        if (fields.Select(static field => field.Name).Distinct(StringComparer.Ordinal).Count() != fields.Count
            || members.Select(static member => member.Name).Distinct(StringComparer.Ordinal).Count() != members.Count)
        {
            throw new InvalidOperationException("Duplicate NodeSet structure field or enumeration name.");
        }
        UaModelNodeId? binary = null, xml = null;
        if (_encodings.TryGetValue(id.Key, out var candidates))
        {
            foreach (var candidate in candidates)
            {
                if (!_nodes.TryGetValue(candidate, out var encoding))
                {
                    throw new InvalidOperationException("NodeSet encoding object definition is missing.");
                }
                if (encoding.Name != ns + "UAObject")
                {
                    throw new InvalidOperationException("NodeSet encoding identity must reference a UAObject.");
                }
                var browseName = Required(encoding, "BrowseName");
                if (browseName is "Default XML" or "0:Default XML")
                {
                    if (xml != null)
                        throw new InvalidOperationException("NodeSet has multiple Default XML encodings.");
                    xml = _nodeIds[candidate];
                    continue;
                }
                if (browseName is not ("Default Binary" or "0:Default Binary"))
                {
                    continue;
                }
                if (binary != null)
                {
                    throw new InvalidOperationException("NodeSet has multiple Default Binary encodings.");
                }
                binary = _nodeIds[candidate];
            }
        }
        var abstractType = node.Attribute("IsAbstract") != null && XmlConvert.ToBoolean(node.Attribute("IsAbstract")!.Value);
        if (kind is not ("Enumeration" or "ScalarAlias" or "IntegerOptionSet") && binary == null && !abstractType)
        {
            throw new InvalidOperationException("Concrete NodeSet structure has no Default Binary encoding: " + name);
        }
        var xmlNamespace = _xmlNamespaces.TryGetValue(id.NamespaceUri, out var declaredXmlNamespace) ? declaredXmlNamespace : id.NamespaceUri;
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            if (field.XmlNamespaceUri == null)
                fields[index] = new UaModelField(field.Name, field.DataType, field.Rank, field.IsOptional, field.AllowSubtypes,
                    kind == "OptionSet" ? TypesNamespace : xmlNamespace);
        }
        var result = new UaModelType(name, id, binary, kind, storage ?? "Int32", fields, members, abstractType, xml, xmlNamespace,
            parentId, parent?.Kind is "Structure" or "OptionalStructure" ? parent.Fields.Count : 0);
        Types.Add(id.Key, result);
        active.Remove(id.Key);
        return result;
    }

    /// <summary>
    /// 按声明顺序合并标准 EnumValues，允许枚举别名共享数值，但不允许属性改变 BSD 或 Definition 的数值布局。
    /// </summary>
    private void ReadEnumValues(UaModelNodeId id, List<UaModelEnumMember> members, string storage, CancellationToken cancellationToken)
    {
        if (!_properties.TryGetValue(id.Key, out var properties))
        {
            return;
        }
        XNamespace ns = NodeSetNamespace;
        XNamespace types = TypesNamespace;
        XElement? property = null;
        foreach (var key in properties)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_nodes.TryGetValue(key, out var candidate)
                || (string?)candidate.Attribute("BrowseName") is not ("EnumValues" or "0:EnumValues"))
            {
                continue;
            }
            if (property != null || candidate.Name != ns + "UAVariable"
                || NodeId(Required(candidate, "DataType")).Key != BinaryBuiltIn("EnumValueType").Key
                || (string?)candidate.Attribute("ValueRank") != "1")
            {
                throw new InvalidOperationException("EnumValues property identity, data type or array rank is invalid.");
            }
            property = candidate;
        }
        if (property == null)
        {
            return;
        }
        var list = property.Element(ns + "Value")?.Element(types + "ListOfExtensionObject")
            ?? throw new InvalidOperationException("EnumValues requires a standard UA XML ExtensionObject array.");
        if (property.Elements(ns + "Value").Count() != 1 || list.Parent!.Elements().Count() != 1)
        {
            throw new InvalidOperationException("EnumValues requires one unambiguous value container.");
        }
        var values = list.Elements().Take(MaximumTypes + 1).ToArray();
        var namedMetadata = members.Count == 0;
        var dimensions = (string?)property.Attribute("ArrayDimensions");
        if (values.Length > MaximumTypes || !namedMetadata && values.Length != members.Count
            || !string.IsNullOrEmpty(dimensions) && (!uint.TryParse(dimensions, NumberStyles.None, CultureInfo.InvariantCulture,
                out var dimension) || dimension != 0 && dimension != values.Length))
        {
            throw new InvalidOperationException("EnumValues count does not match the named enumeration declaration.");
        }
        for (var index = 0; index < values.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = values[index];
            var encodingText = item.Element(types + "TypeId")?.Element(types + "Identifier")?.Value
                ?? throw new InvalidOperationException("EnumValues member has no XML encoding identity.");
            var encoding = NodeId(encodingText);
            var named = encoding.NamespaceUri == StandardNamespace && encoding.Kind == 'i'
                && encoding.Value == EnumFieldXmlEncodingIdentifier.ToString(CultureInfo.InvariantCulture);
            var container = item.Element(types + "Body");
            var body = container?.Element(types + (named ? "EnumField" : "EnumValueType"));
            if (item.Name != types + "ExtensionObject" || encoding.NamespaceUri != StandardNamespace || encoding.Kind != 'i'
                || !named && encoding.Value != EnumValueTypeXmlEncodingIdentifier.ToString(CultureInfo.InvariantCulture) || body == null
                || item.Elements().Count() != 2 || item.Elements(types + "TypeId").Count() != 1
                || item.Element(types + "TypeId")!.Elements().Count() != 1 || container!.Elements().Count() != 1
                || body.Elements().Count() != (named ? 4 : 3) || body.Elements(types + "Value").Count() != 1
                || named && (body.Elements(types + "Name").Count() != 1 || string.IsNullOrWhiteSpace(body.Element(types + "Name")?.Value)))
            {
                throw new InvalidOperationException("EnumValues member XML encoding or body is invalid.");
            }
            var value = long.Parse(body.Element(types + "Value")!.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (storage == "SByte" && value is < sbyte.MinValue or > sbyte.MaxValue
                || storage == "Int16" && value is < short.MinValue or > short.MaxValue
                || storage == "Int32" && value is < int.MinValue or > int.MaxValue || namedMetadata && !named)
            {
                throw new InvalidOperationException("EnumValues member requires a valid name and the declared signed storage width.");
            }
            var member = namedMetadata ? new UaModelEnumMember(body.Element(types + "Name")!.Value, value, null, null, null, null) : members[index];
            if (value != member.Value || named && body.Element(types + "Name")!.Value != member.Name)
            {
                throw new InvalidOperationException("EnumValues member does not match the named enumeration value.");
            }
            var display = ReadValueText(body, "DisplayName");
            var description = ReadValueText(body, "Description");
            if (member.DisplayName != null && member.DisplayName != display.Text
                || member.DisplayLocale != null && member.DisplayLocale != display.Locale
                || member.Description != null && member.Description != description.Text
                || member.DescriptionLocale != null && member.DescriptionLocale != description.Locale)
            {
                throw new InvalidOperationException("EnumValues conflicts with the enumeration display metadata.");
            }
            var merged = new UaModelEnumMember(member.Name, member.Value, display.Text, display.Locale, description.Text, description.Locale);
            if (namedMetadata)
            {
                members.Add(merged);
            }
            else
            {
                members[index] = merged;
            }
        }
    }

    /// <summary>
    /// UA XML 文本的 null、空文本和语言标记分别读取，重复的文本元素不能被静默截断。
    /// </summary>
    private static (string? Text, string? Locale) ReadValueText(XElement body, string name)
    {
        XNamespace ns = TypesNamespace;
        var elements = body.Elements(ns + name).ToArray();
        if (elements.Length != 1 || elements[0].Elements(ns + "Text").Count() > 1 || elements[0].Elements(ns + "Locale").Count() > 1
            || elements[0].Elements().Any(element => element.Name != ns + "Text" && element.Name != ns + "Locale"))
        {
            throw new InvalidOperationException("EnumValues requires one unambiguous localized text element.");
        }
        return (elements[0].Element(ns + "Text")?.Value, elements[0].Element(ns + "Locale")?.Value);
    }

    /// <summary>
    /// 名称解析与 BSD 身份绑定共用同一规则，浏览名前缀不参与 QName 的类型名称。
    /// </summary>
    private static string TypeName(XElement node)
    {
        XNamespace ns = NodeSetNamespace;
        var definition = node.Element(ns + "Definition");
        var name = (string?)definition?.Attribute("SymbolicName") ?? (string?)node.Attribute("SymbolicName")
            ?? (string?)definition?.Attribute("Name") ?? Required(node, "BrowseName");
        var colon = name.IndexOf(':');
        return colon < 0 ? name : name.Substring(colon + 1);
    }

    /// <summary>
    /// BSD 内置 QName 复用标准 NodeId 目录，不能把业务命名空间中的同名类型误判为内置类型。
    /// </summary>
    internal static UaModelNodeId BinaryBuiltIn(string name)
    {
        name = name switch
        {
            "CharArray" => "String",
            "ExtensionObject" => "Structure",
            "Variant" => "BaseDataType",
            _ => name
        };
        if (!StandardIdentifiers.TryGetValue(name, out var identifier))
        {
            throw new InvalidOperationException("Unknown BSD built-in data type: " + name);
        }
        return new UaModelNodeId(StandardNamespace, 'i', identifier.ToString(CultureInfo.InvariantCulture), 0);
    }

    /// <summary>
    /// 将四种 NodeId 的 XML 表达规范化，索引仅用于查找本文件声明的 URI。
    /// </summary>
    private UaModelNodeId NodeId(string text)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        while (_aliases.TryGetValue(text, out var replacement))
        {
            if (!aliases.Add(text) || aliases.Count > MaximumDepth)
            {
                throw new InvalidOperationException("Cyclic NodeSet alias.");
            }
            text = replacement;
        }
        if (StandardIdentifiers.TryGetValue(text, out var standard))
        {
            text = "i=" + standard.ToString(CultureInfo.InvariantCulture);
        }
        var index = 0;
        if (text.StartsWith("ns=", StringComparison.Ordinal))
        {
            var separator = text.IndexOf(';');
            if (separator < 0 || !ushort.TryParse(text.Substring(3, separator - 3), NumberStyles.None,
                CultureInfo.InvariantCulture, out var declaredIndex))
            {
                throw new InvalidOperationException("Invalid NodeSet namespace index.");
            }
            index = declaredIndex;
            text = text.Substring(separator + 1);
        }
        if (index >= NamespaceUris.Count || text.Length < 2 || text[1] != '=')
        {
            throw new InvalidOperationException("Invalid or unmapped NodeSet node identity.");
        }
        var kind = text[0];
        var value = text.Substring(2);
        value = kind switch
        {
            'i' => uint.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            's' => value,
            'g' => Guid.Parse(value).ToString("D", CultureInfo.InvariantCulture),
            'b' => Convert.ToBase64String(Convert.FromBase64String(value)),
            _ => throw new InvalidOperationException("Unknown NodeSet node identity kind.")
        };
        if (index == 0 && (kind == 'i' && value == "0" || kind == 's' && value.Length == 0
            || kind == 'g' && Guid.Parse(value) == Guid.Empty || kind == 'b' && value.Length == 0))
        {
            throw new InvalidOperationException("Null NodeSet node identity is not a type or reference.");
        }
        return new UaModelNodeId(NamespaceUris[index], kind, value, index);
    }

    /// <summary>
    /// 内置基础类型的存储名称只在编译期使用，生成结果引用具名标准常量。
    /// </summary>
    internal static string? BuiltInName(uint identifier)
    {
        if (identifier == DecimalIdentifier) return "ExtensionObject";
        return StandardIdentifiers.FirstOrDefault(pair => pair.Value == identifier && pair.Value <= LastBuiltInIdentifier).Key;
    }

    /// <summary>
    /// 缺失或空的模型身份明确报错，不自动生成空字段。
    /// </summary>
    private static string Required(XElement element, string name)
    {
        return element.Attribute(name)?.Value is { Length: > 0 } value ? value
            : throw new InvalidOperationException("Missing NodeSet attribute: " + name);
    }
}

/// <summary>
/// URI 与规范标识一起形成编译期身份，源 namespace 索引用于输出会话映射位置。
/// </summary>
internal sealed class UaModelNodeId
{
    /// <summary>
    /// 固定身份的 URI、标识形式、规范值与源索引。
    /// </summary>
    internal readonly string NamespaceUri, Value, Key;

    /// <summary>
    /// 标识形式只允许 i、s、g 和 b。
    /// </summary>
    internal readonly char Kind;

    /// <summary>
    /// 绑定时查询当前会话 namespace 索引的位置。
    /// </summary>
    internal readonly int NamespaceIndex;

    /// <summary>
    /// 带长度的 URI 前缀避免用户字符串中的分隔符导致身份碰撞。
    /// </summary>
    internal UaModelNodeId(string namespaceUri, char kind, string value, int namespaceIndex)
    {
        NamespaceUri = namespaceUri;
        Kind = kind;
        Value = value;
        NamespaceIndex = namespaceIndex;
        Key = namespaceUri.Length.ToString(CultureInfo.InvariantCulture) + ":" + namespaceUri + ":" + kind + ":" + value;
    }
}

/// <summary>
/// 已展平且不再依赖 XML 节点的类型声明。
/// </summary>
internal sealed class UaModelType
{
    /// <summary>
    /// 生成成员名、线格式和标量存储名称。
    /// </summary>
    internal readonly string Name, Kind, Storage;

    /// <summary>
    /// 数据类型和二进制编码分别具有独立的规范身份。
    /// </summary>
    internal readonly UaModelNodeId DataTypeId;

    /// <summary>
    /// 枚举、别名和未具化抽象结构可以没有编码对象。
    /// </summary>
    internal readonly UaModelNodeId? EncodingId;

    /// <summary>
    /// XML 编码身份与 XML 展开命名空间分别来自模型声明，不按数值偏移生成。
    /// </summary>
    internal readonly UaModelNodeId? XmlEncodingId;

    /// <summary>
    /// 类型的 XML 根与字段所属命名空间，直接字段调用不依赖前缀。
    /// </summary>
    internal readonly string XmlNamespaceUri;

    /// <summary>
    /// 父类型及其字段前缀长度用于导出时保留声明层级，运行时 codec 不再遍历父链。
    /// </summary>
    internal readonly UaModelNodeId? BaseDataTypeId;

    /// <summary>
    /// 已展平字段中继承自父结构的前缀长度。
    /// </summary>
    internal readonly int InheritedFieldCount;

    /// <summary>
    /// 按 Binary 顺序排列的字段及枚举元数据。
    /// </summary>
    internal readonly List<UaModelField> Fields;

    /// <summary>
    /// 枚举显示元数据不改变线上数值。
    /// </summary>
    internal readonly List<UaModelEnumMember> Members;

    /// <summary>
    /// 不具化的抽象类型不会注册为可写 ExtensionObject 计划。
    /// </summary>
    internal readonly bool IsAbstract;

    /// <summary>
    /// 保存完成验证的编译期声明。
    /// </summary>
    internal UaModelType(string name, UaModelNodeId dataTypeId, UaModelNodeId? encodingId, string kind,
        string storage, List<UaModelField> fields, List<UaModelEnumMember> members, bool isAbstract,
        UaModelNodeId? xmlEncodingId = null, string? xmlNamespaceUri = null,
        UaModelNodeId? baseDataTypeId = null, int inheritedFieldCount = 0)
    {
        Name = name;
        DataTypeId = dataTypeId;
        EncodingId = encodingId;
        XmlEncodingId = xmlEncodingId;
        XmlNamespaceUri = xmlNamespaceUri ?? dataTypeId.NamespaceUri;
        BaseDataTypeId = baseDataTypeId;
        InheritedFieldCount = inheritedFieldCount;
        Kind = kind;
        Storage = storage;
        Fields = fields;
        Members = members;
        IsAbstract = isAbstract;
    }
}

/// <summary>
/// 固定字段类型、秩、可选位与子类型编码合同。
/// </summary>
internal readonly struct UaModelField
{
    /// <summary>
    /// 字段名称和真实数据类型身份。
    /// </summary>
    internal readonly string Name;

    /// <summary>
    /// 自定义字段按 URI 绑定，内置字段保持零命名空间。
    /// </summary>
    internal readonly UaModelNodeId DataType;

    /// <summary>
    /// 标量为负一，数组为固定正秩。
    /// </summary>
    internal readonly int Rank;

    /// <summary>
    /// 存在位与允许派生值是独立合同。
    /// </summary>
    internal readonly bool IsOptional, AllowSubtypes;

    /// <summary>
    /// 展平继承后仍保留字段的声明命名空间，父类字段不能被派生根的默认命名空间改写。
    /// </summary>
    internal readonly string? XmlNamespaceUri;

    /// <summary>
    /// 固定字段声明，不持有编译器语法节点。
    /// </summary>
    internal UaModelField(string name, UaModelNodeId dataType, int rank, bool isOptional, bool allowSubtypes,
        string? xmlNamespaceUri = null)
    {
        Name = name;
        DataType = dataType;
        Rank = rank;
        IsOptional = isOptional;
        AllowSubtypes = allowSubtypes;
        XmlNamespaceUri = xmlNamespaceUri;
    }
}

/// <summary>
/// 枚举显示文本和语言标签在构建时复制为静态数据。
/// </summary>
internal readonly struct UaModelEnumMember
{
    /// <summary>
    /// 成员名、显示文本与说明允许分别缺省。
    /// </summary>
    internal readonly string Name;

    /// <summary>
    /// 文本内容和 Locale 分别保留，不受构建机器文化影响。
    /// </summary>
    internal readonly string? DisplayName, DisplayLocale, Description, DescriptionLocale;

    /// <summary>
    /// 枚举的有符号线值；NodeSet 为三十二位，BSD 另外保留声明的八、十六或六十四位。
    /// </summary>
    internal readonly long Value;

    /// <summary>
    /// 保存完整枚举成员元数据。
    /// </summary>
    internal UaModelEnumMember(string name, long value, string? displayName, string? displayLocale,
        string? description, string? descriptionLocale)
    {
        Name = name;
        Value = value;
        DisplayName = displayName;
        DisplayLocale = displayLocale;
        Description = description;
        DescriptionLocale = descriptionLocale;
    }
}
