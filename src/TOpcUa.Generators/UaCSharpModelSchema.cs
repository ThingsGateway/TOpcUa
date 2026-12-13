using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;

namespace TOpcUa.Generators;

/// <summary>
/// 只读取 Roslyn 声明语义，将 C# 模型归一化到共同的 NodeSet/BSD 图；不执行特性构造函数或消费者代码。
/// </summary>
internal sealed class UaCSharpModelSchema
{
    /// <summary>
    /// 精确元数据名称避免同名用户特性进入生成管线。
    /// </summary>
    internal const string DataTypeAttributeName = "TOpcUa.UaDataTypeAttribute";

    /// <summary>
    /// 字段和枚举文本分别使用独立的显式声明合同。
    /// </summary>
    private const string FieldAttributeName = "TOpcUa.UaFieldAttribute", EnumValueAttributeName = "TOpcUa.UaEnumValueAttribute";

    /// <summary>
    /// C# 输入与文件模型采用相同量级的类型和字段预算。
    /// </summary>
    private const int MaximumDeclarations = 10_000;

    /// <summary>
    /// 当前绑定类的 URI 目录按首次实际使用分配源索引，运行时仍按 URI 重绑定。
    /// </summary>
    private readonly List<string> _uris = new() { UaNodeSetModel.StandardNamespace };

    /// <summary>
    /// 每个 URI 只查询一次源索引，不在字段循环中扫描全部 namespace。
    /// </summary>
    private readonly Dictionary<string, int> _indexes = new(StringComparer.Ordinal) { [UaNodeSetModel.StandardNamespace] = 0 };

    /// <summary>
    /// 所有 C# 声明保留的业务身份与自动属性身份共用集合，避免跨生成类碰撞。
    /// </summary>
    private readonly HashSet<Tuple<string, string>> _reserved;

    /// <summary>
    /// 普通枚举只需 BSD 宽度声明，每个 URI 单独形成字典。
    /// </summary>
    private readonly Dictionary<string, XElement> _dictionaries = new(StringComparer.Ordinal);

    /// <summary>
    /// 归一化节点仅存在于编译器，运行时程序集不保存此目录。
    /// </summary>
    private readonly XElement _root = new(XName.Get("UANodeSet", UaNodeSetModel.NodeSetNamespace));

    /// <summary>
    /// 取消贯穿符号遍历及输入输出，不生成已取消批次的部分源码。
    /// </summary>
    private readonly CancellationToken _cancellation;

    /// <summary>
    /// 每个生成绑定类独立拥有 URI 目录，共享本批预留身份和取消状态。
    /// </summary>
    private UaCSharpModelSchema(HashSet<Tuple<string, string>> reserved, CancellationToken cancellation)
    {
        _reserved = reserved;
        _cancellation = cancellation;
    }

    /// <summary>
    /// 完成所有声明归一化后追加共同输入；任何异常由唯一生成出口报告，不提前 AddSource。
    /// </summary>
    internal static void Append(List<UaModelInput> models, List<string> dictionaries,
        IEnumerable<INamedTypeSymbol> declarations, CancellationToken cancellationToken)
    {
        var types = declarations.OrderBy(static type => type.ToDisplayString(), StringComparer.Ordinal).Take(MaximumDeclarations + 1).ToArray();
        if (types.Length > MaximumDeclarations)
        {
            throw new InvalidOperationException("C# UA model declaration budget exceeded.");
        }
        var reserved = new HashSet<Tuple<string, string>>();
        foreach (var type in types)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attribute = DataAttribute(type);
            var uri = ConstructorText(attribute, 0);
            var identity = NormalizeId(ConstructorText(attribute, 1));
            if (!reserved.Add(Tuple.Create(uri, identity)))
            {
                throw new InvalidOperationException("Duplicate C# UA data type identity.");
            }
        }
        foreach (var type in types)
        {
            var attribute = DataAttribute(type);
            if (Text(attribute, "BinaryEncodingId") is { } encoding
                && !reserved.Add(Tuple.Create(ConstructorText(attribute, 0), NormalizeId(encoding))))
            {
                throw new InvalidOperationException("C# UA Binary encoding identity overlaps another node.");
            }
            if (Text(attribute, "XmlEncodingId") is { } xmlEncoding
                && !reserved.Add(Tuple.Create(ConstructorText(attribute, 0), NormalizeId(xmlEncoding))))
                throw new InvalidOperationException("C# UA XML encoding identity overlaps another node.");
        }
        foreach (var group in types.GroupBy(ModelIdentity).OrderBy(static group => group.Key.Item1, StringComparer.Ordinal)
            .ThenBy(static group => group.Key.Item2, StringComparer.Ordinal))
        {
            var builder = new UaCSharpModelSchema(reserved, cancellationToken);
            foreach (var type in group)
            {
                builder.Add(type);
            }
            XNamespace ns = UaNodeSetModel.NodeSetNamespace;
            builder._root.AddFirst(new XElement(ns + "NamespaceUris", builder._uris.Skip(1).Select(uri => new XElement(ns + "Uri", uri))));
            models.Add(new UaModelInput(builder._root.ToString(SaveOptions.DisableFormatting), group.Key.Item1, group.Key.Item2));
            dictionaries.AddRange(builder._dictionaries.Values.Select(static document => document.ToString(SaveOptions.DisableFormatting)));
        }
    }

    /// <summary>
    /// 分组由显式绑定名称决定，源文件移动和 partial 拆分不改变公开 API。
    /// </summary>
    private static Tuple<string, string> ModelIdentity(INamedTypeSymbol type)
    {
        var attribute = DataAttribute(type);
        var defaultNamespace = type.ContainingNamespace.IsGlobalNamespace ? "TOpcUa.Models" : type.ContainingNamespace.ToDisplayString();
        var modelNamespace = Text(attribute, "ModelNamespace") ?? defaultNamespace;
        var modelName = Text(attribute, "ModelName") ?? "UaGeneratedModel";
        return Tuple.Create(modelNamespace, modelName);
    }

    /// <summary>
    /// 类型只提供声明，不推断编码编号或会话索引；类继承和枚举布局交给共同模型图复核。
    /// </summary>
    private void Add(INamedTypeSymbol type)
    {
        _cancellation.ThrowIfCancellationRequested();
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Enum) || type.IsGenericType || type.IsStatic)
        {
            throw new InvalidOperationException("A C# UA declaration must be a non-generic class or enum.");
        }
        var attribute = DataAttribute(type);
        var uri = ConstructorText(attribute, 0);
        if (!Uri.TryCreate(uri, UriKind.Absolute, out _) || uri == UaNodeSetModel.StandardNamespace)
        {
            throw new InvalidOperationException("A C# UA declaration requires a non-standard absolute namespace URI.");
        }
        var localId = NormalizeId(ConstructorText(attribute, 1));
        var id = NodeId(uri, localId);
        var name = Text(attribute, "Name") ?? type.Name;
        var kind = EnumName(attribute, "Kind") ?? (type.TypeKind == TypeKind.Enum ? "Enumeration" : "Structure");
        if (kind is not ("Structure" or "OptionalStructure" or "Union" or "Enumeration" or "ScalarAlias" or "OptionSet" or "IntegerOptionSet"))
        {
            throw new InvalidOperationException("Unknown C# UA model layout kind.");
        }
        var explicitBase = Text(attribute, "BaseDataTypeId");
        var baseUri = Text(attribute, "BaseNamespaceUri");
        if (baseUri != null && explicitBase == null || explicitBase != null && (type.TypeKind == TypeKind.Enum
            || kind == "ScalarAlias" || type.BaseType?.SpecialType != SpecialType.System_Object))
        {
            throw new InvalidOperationException("An explicit C# UA base identity requires a structure without custom CLR inheritance.");
        }
        XNamespace ns = UaNodeSetModel.NodeSetNamespace;
        var node = new XElement(ns + "UADataType", new XAttribute("NodeId", id),
            new XAttribute("BrowseName", Index(uri).ToString(CultureInfo.InvariantCulture) + ":" + name),
            new XAttribute("IsAbstract", XmlConvert.ToString(type.IsAbstract)));
        var references = new XElement(ns + "References");
        var definition = new XElement(ns + "Definition", new XAttribute("Name", name));
        string parent;
        if (type.TypeKind == TypeKind.Enum)
        {
            if (kind is not ("Enumeration" or "IntegerOptionSet" or "OptionSet") || TypeValue(attribute, "StorageType") != null
                || FindAttribute(type, "System.FlagsAttribute") != null)
            {
                throw new InvalidOperationException("C# UA enum declarations require signed enumeration or explicit OptionSet bit-index semantics without Flags.");
            }
            var storage = NativeType(type.EnumUnderlyingType!)!;
            if (kind == "Enumeration" && storage is not ("SByte" or "Int16" or "Int32" or "Int64")
                || kind == "IntegerOptionSet" && storage is not ("Byte" or "UInt16" or "UInt32" or "UInt64")
                || kind == "OptionSet" && storage != "Int32")
            {
                throw new InvalidOperationException("C# UA enumeration storage does not match its declared layout.");
            }
            parent = kind == "Enumeration" ? "Enumeration" : kind == "OptionSet" ? "OptionSet" : storage;
            AddEnum(type, uri, localId, name, kind, storage, node, references, definition);
        }
        else
        {
            if (kind is "Enumeration" or "IntegerOptionSet" or "OptionSet")
            {
                throw new InvalidOperationException("C# UA enumeration and OptionSet declarations require enum members.");
            }
            if (kind == "ScalarAlias")
            {
                parent = NativeType(TypeValue(attribute, "StorageType")
                    ?? throw new InvalidOperationException("A C# UA scalar alias requires StorageType."))
                    ?? throw new InvalidOperationException("A C# UA scalar alias requires built-in storage.");
                if (type.BaseType?.SpecialType != SpecialType.System_Object || DataMembers(type).Any())
                {
                    throw new InvalidOperationException("A C# UA scalar alias cannot declare fields or custom inheritance.");
                }
            }
            else
            {
                if (TypeValue(attribute, "StorageType") != null)
                {
                    throw new InvalidOperationException("StorageType only applies to C# UA scalar aliases.");
                }
                parent = explicitBase != null ? NodeId(baseUri ?? uri, explicitBase)
                    : type.BaseType is { SpecialType: not SpecialType.System_Object } baseType
                        ? DeclaredNodeId(baseType) : kind == "Union" ? "Union" : "Structure";
                var fields = DataMembers(type).Select(static member => (Member: member,
                    Attribute: FindAttribute(member, FieldAttributeName) ?? throw new InvalidOperationException("A public C# UA data member requires UaField: " + member.Name)))
                    .Select(static pair => (pair.Member, pair.Attribute, Order: ConstructorOrder(pair.Attribute)))
                    .OrderBy(static pair => pair.Order).Take(MaximumDeclarations + 1).ToArray();
                if (fields.Length > MaximumDeclarations)
                {
                    throw new InvalidOperationException("C# UA field budget exceeded.");
                }
                for (var index = 0; index < fields.Length; index++)
                {
                    if (fields[index].Order != index)
                    {
                        throw new InvalidOperationException("C# UA field orders must be unique and contiguous from zero within each declaration.");
                    }
                    definition.Add(Field(fields[index].Member, fields[index].Attribute));
                }
                if (kind == "Union")
                {
                    definition.SetAttributeValue("IsUnion", true);
                }
                if (kind == "OptionalStructure" && !fields.Any(static field => Boolean(field.Attribute, "IsOptional")))
                {
                    throw new InvalidOperationException("An explicit C# OptionalStructure requires an optional field.");
                }
            }
            node.Add(definition);
        }
        references.AddFirst(new XElement(ns + "Reference", new XAttribute("ReferenceType", "HasSubtype"),
            new XAttribute("IsForward", false), parent));
        if (Text(attribute, "BinaryEncodingId") is { } rawEncoding)
        {
            if (kind is "Enumeration" or "ScalarAlias" or "IntegerOptionSet")
            {
                throw new InvalidOperationException("A C# UA scalar declaration cannot have a Binary encoding object.");
            }
            var encoding = NodeId(uri, rawEncoding);
            references.Add(new XElement(ns + "Reference", new XAttribute("ReferenceType", "HasEncoding"), encoding));
            _root.Add(new XElement(ns + "UAObject", new XAttribute("NodeId", encoding), new XAttribute("BrowseName", "Default Binary")));
        }
        if (Text(attribute, "XmlEncodingId") is { } rawXmlEncoding)
        {
            if (kind is "Enumeration" or "ScalarAlias" or "IntegerOptionSet")
                throw new InvalidOperationException("A C# UA scalar declaration cannot have an XML encoding object.");
            var encoding = NodeId(uri, rawXmlEncoding);
            references.Add(new XElement(ns + "Reference", new XAttribute("ReferenceType", "HasEncoding"), encoding));
            _root.Add(new XElement(ns + "UAObject", new XAttribute("NodeId", encoding), new XAttribute("BrowseName", "Default XML")));
        }
        if (Text(attribute, "XmlNamespaceUri") is { } xmlNamespace)
        {
            var models = _root.Element(ns + "Models");
            if (models == null)
            {
                models = new XElement(ns + "Models");
                _root.AddFirst(models);
            }
            var declaration = models.Elements(ns + "Model").FirstOrDefault(model => model.Attribute("ModelUri")?.Value == uri);
            if (declaration != null && declaration.Attribute("XmlSchemaUri")?.Value != xmlNamespace)
                throw new InvalidOperationException("C# declarations in one model URI must share their XML schema namespace.");
            if (declaration == null)
                models.Add(new XElement(ns + "Model", new XAttribute("ModelUri", uri), new XAttribute("XmlSchemaUri", xmlNamespace)));
        }
        node.AddFirst(references);
        _root.Add(node);
    }

    /// <summary>
    /// 普通枚举通过 BSD 保存 signed 宽度并用 EnumField 保存完整文本；位集合保留标准的位索引 Definition。
    /// </summary>
    private void AddEnum(INamedTypeSymbol type, string uri, string localId, string name, string kind, string storage,
        XElement node, XElement references, XElement definition)
    {
        XNamespace ns = UaNodeSetModel.NodeSetNamespace;
        XNamespace types = UaNodeSetModel.TypesNamespace;
        var members = type.GetMembers().OfType<IFieldSymbol>().Where(static field => field.HasConstantValue).Take(MaximumDeclarations + 1).ToArray();
        if (members.Length > MaximumDeclarations)
        {
            throw new InvalidOperationException("C# UA enumeration member budget exceeded.");
        }
        var values = new XElement(types + "ListOfExtensionObject");
        foreach (var member in members)
        {
            _cancellation.ThrowIfCancellationRequested();
            var metadata = FindAttribute(member, EnumValueAttributeName);
            var memberName = Text(metadata, "Name") ?? member.Name;
            var number = Convert.ToInt64(member.ConstantValue, CultureInfo.InvariantCulture);
            if (kind != "Enumeration")
            {
                definition.Add(new XElement(ns + "Field", new XAttribute("Name", memberName), new XAttribute("Value", number)));
            }
            values.Add(new XElement(types + "ExtensionObject",
                new XElement(types + "TypeId", new XElement(types + "Identifier", "i=" + UaNodeSetModel.EnumFieldXmlEncodingIdentifier.ToString(CultureInfo.InvariantCulture))),
                new XElement(types + "Body", new XElement(types + "EnumField", new XElement(types + "Value", number),
                    ValueText("DisplayName", Text(metadata, "DisplayName"), Text(metadata, "DisplayLocale")),
                    ValueText("Description", Text(metadata, "Description"), Text(metadata, "DescriptionLocale")), new XElement(types + "Name", memberName)))));
        }
        if (kind != "Enumeration")
        {
            definition.SetAttributeValue("IsOptionSet", true);
            node.Add(definition);
        }
        else
        {
            XNamespace binary = UaBinaryModelSchema.BinaryNamespace;
            if (!_dictionaries.TryGetValue(uri, out var dictionary))
            {
                dictionary = new XElement(binary + "TypeDictionary", new XAttribute(XNamespace.Xmlns + "opc", binary.NamespaceName), new XAttribute("TargetNamespace", uri));
                _dictionaries.Add(uri, dictionary);
            }
            var width = storage switch { "SByte" => sizeof(sbyte) * 8, "Int16" => sizeof(short) * 8, "Int32" => sizeof(int) * 8, _ => sizeof(long) * 8 };
            dictionary.Add(new XElement(binary + "EnumeratedType", new XAttribute("Name", name), new XAttribute("LengthInBits", width), new XElement(binary + "EnumeratedValue")));
        }
        var propertyId = "s=" + localId + ".EnumValues";
        var suffix = 0;
        while (!_reserved.Add(Tuple.Create(uri, propertyId)))
        {
            propertyId = "s=" + localId + ".EnumValues." + (++suffix).ToString(CultureInfo.InvariantCulture);
        }
        var property = NodeId(uri, propertyId);
        references.Add(new XElement(ns + "Reference", new XAttribute("ReferenceType", "HasProperty"), property));
        _root.Add(new XElement(ns + "UAVariable", new XAttribute("NodeId", property), new XAttribute("BrowseName", "EnumValues"),
            new XAttribute("DataType", "EnumValueType"), new XAttribute("ValueRank", 1), new XAttribute("ArrayDimensions", members.Length), new XElement(ns + "Value", values)));
    }

    /// <summary>
    /// 公共实例数据必须显式标注；错误标注在静态、私有或索引成员上不能被悄悄忽略。
    /// </summary>
    private static IEnumerable<ISymbol> DataMembers(INamedTypeSymbol type)
    {
        var controls = new HashSet<string>(StringComparer.Ordinal);
        if (Text(DataAttribute(type), "UnionSelectorMember") is { } selector) controls.Add(selector);
        foreach (var field in type.GetMembers())
            if (Text(FindAttribute(field, FieldAttributeName), "PresenceMember") is { } presence) controls.Add(presence);
        foreach (var member in type.GetMembers())
        {
            if (member is not (IFieldSymbol or IPropertySymbol))
            {
                continue;
            }
            var attribute = FindAttribute(member, FieldAttributeName);
            if (controls.Contains(member.Name))
            {
                if (attribute != null) throw new InvalidOperationException("A class binding control member cannot also be a UA data field.");
                continue;
            }
            if (member.IsImplicitlyDeclared)
            {
                if (attribute != null)
                {
                    throw new InvalidOperationException("UaField must annotate the declared property instead of its compiler-generated storage.");
                }
                continue;
            }
            var visible = member.DeclaredAccessibility == Accessibility.Public && !member.IsStatic;
            if (attribute != null && (!visible || member is IPropertySymbol { IsIndexer: true }))
            {
                throw new InvalidOperationException("UaField requires a public instance field or non-indexed property.");
            }
            if (visible)
            {
                yield return member;
            }
        }
    }

    /// <summary>
    /// CLR 声明只决定固定存储形状；ByteString、矩阵、协议别名和派生编码的歧义必须显式消除。
    /// </summary>
    private XElement Field(ISymbol member, AttributeData attribute)
    {
        _cancellation.ThrowIfCancellationRequested();
        var type = member is IFieldSymbol field ? field.Type : ((IPropertySymbol)member).Type;
        var optional = Boolean(attribute, "IsOptional");
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            if (!optional)
            {
                throw new InvalidOperationException("A nullable CLR value declaration requires an explicit optional UA field.");
            }
            type = nullable.TypeArguments[0];
        }
        var declaredType = TypeValue(attribute, "DataType");
        var declaredBuiltIn = EnumName(attribute, "BuiltInType");
        var declaredId = Text(attribute, "DataTypeId");
        var declaredUri = Text(attribute, "NamespaceUri");
        if ((declaredType != null ? 1 : 0) + (declaredBuiltIn != null ? 1 : 0) + (declaredId != null ? 1 : 0) > 1
            || declaredUri != null && declaredId == null)
        {
            throw new InvalidOperationException("A C# UA field requires one unambiguous explicit type contract.");
        }
        var explicitRank = Named(attribute, "ValueRank")?.Value as int?;
        var matrix = FullName(type) == "TOpcUa.UaMatrix";
        var rank = -1;
        var element = type;
        var byteString = type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte }
            && declaredType == null && declaredBuiltIn is null or "ByteString" && explicitRank is null or -1;
        if (matrix)
        {
            if (explicitRank is not >= 2 || declaredType == null && declaredBuiltIn == null && declaredId == null)
            {
                throw new InvalidOperationException("A UaMatrix schema field requires an explicit element type and ValueRank of at least two.");
            }
            rank = explicitRank.Value;
        }
        else if (type is IArrayTypeSymbol array && !byteString)
        {
            rank = array.Rank;
            element = array.ElementType;
        }
        if (explicitRank != null && explicitRank != rank || rank > sizeof(uint) * 8)
        {
            throw new InvalidOperationException("C# UA ValueRank must match the fixed CLR array shape.");
        }
        var subtypes = Boolean(attribute, "AllowSubtypes");
        var native = byteString ? "ByteString" : NativeType(element);
        var target = declaredType ?? element;
        var storage = declaredBuiltIn switch { "ExtensionObject" => "Structure", "Variant" => "BaseDataType", _ => declaredBuiltIn };
        if (storage != null)
        {
            var representation = storage switch { "StatusCode" => "UInt32", "XmlElement" => "String", _ => storage };
            if (!matrix && representation != native || !UaProtocolGenerator.BuiltIns.ContainsKey(storage switch
            { "Structure" => "ExtensionObject", "BaseDataType" => "Variant", _ => storage }))
            {
                throw new InvalidOperationException("The C# field storage does not match its explicit UA built-in type.");
            }
        }
        else if (declaredType != null && !matrix && !SymbolEqualityComparer.Default.Equals(target, element)
            && !(subtypes && native == "Structure"))
        {
            throw new InvalidOperationException("An explicit C# UA DataType must match its declaration or use a matrix/subtype wrapper.");
        }
        var dataType = declaredId != null ? NodeId(declaredUri ?? ConstructorText(DataAttribute(member.ContainingType), 0), declaredId)
            : storage ?? (byteString ? "ByteString" : NativeType(target))
            ?? (target is INamedTypeSymbol custom ? DeclaredNodeId(custom)
                : throw new InvalidOperationException("Unsupported C# UA field type: " + target.ToDisplayString()));
        XNamespace ns = UaNodeSetModel.NodeSetNamespace;
        return new XElement(ns + "Field", new XAttribute("Name", Text(attribute, "Name") ?? member.Name),
            new XAttribute("DataType", dataType), new XAttribute("ValueRank", rank),
            new XAttribute("IsOptional", optional), new XAttribute("AllowSubTypes", subtypes));
    }

    /// <summary>
    /// 自定义字段和父类必须拥有显式协议身份，不能借 CLR 名称推测 NodeId。
    /// </summary>
    private string DeclaredNodeId(INamedTypeSymbol type)
    {
        var attribute = DataAttribute(type);
        return NodeId(ConstructorText(attribute, 0), ConstructorText(attribute, 1));
    }

    /// <summary>
    /// 内置 CLR 存储仅在构建时识别，运行时调用仍由共同发射器直接生成。
    /// </summary>
    private static string? NativeType(ITypeSymbol type)
    {
        return type.SpecialType switch
        {
            SpecialType.System_Boolean => "Boolean",
            SpecialType.System_SByte => "SByte",
            SpecialType.System_Byte => "Byte",
            SpecialType.System_Int16 => "Int16",
            SpecialType.System_UInt16 => "UInt16",
            SpecialType.System_Int32 => "Int32",
            SpecialType.System_UInt32 => "UInt32",
            SpecialType.System_Int64 => "Int64",
            SpecialType.System_UInt64 => "UInt64",
            SpecialType.System_Single => "Float",
            SpecialType.System_Double => "Double",
            SpecialType.System_String => "String",
            SpecialType.System_Object => "BaseDataType",
            _ => type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte } ? "ByteString" : FullName(type) switch
            {
                "System.DateTime" => "DateTime",
                "System.Guid" => "Guid",
                "TOpcUa.UaNodeId" => "NodeId",
                "TOpcUa.UaExpandedNodeId" => "ExpandedNodeId",
                "TOpcUa.UaQualifiedName" => "QualifiedName",
                "TOpcUa.UaLocalizedText" => "LocalizedText",
                "TOpcUa.UaExtensionObject" => "Structure",
                "TOpcUa.UaDataValue" => "DataValue",
                "TOpcUa.UaVariant" => "BaseDataType",
                "TOpcUa.UaDiagnosticInfo" => "DiagnosticInfo",
                _ => null
            }
        };
    }

    /// <summary>
    /// 可空注解不参与协议身份；不通过运行时 Type 或反射读取声明。
    /// </summary>
    private static string FullName(ITypeSymbol type) => type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString();

    /// <summary>
    /// 本地身份先规范化，再写入本批 URI 的源索引；从不接受固定 ns 前缀。
    /// </summary>
    private string NodeId(string uri, string local) => "ns=" + Index(uri).ToString(CultureInfo.InvariantCulture) + ";" + NormalizeId(local);

    /// <summary>
    /// namespace 数量受协议 UInt16 上限约束，标准 URI 固定为零。
    /// </summary>
    private int Index(string uri)
    {
        if (_indexes.TryGetValue(uri, out var index))
        {
            return index;
        }
        if (!Uri.TryCreate(uri, UriKind.Absolute, out _) || _uris.Count > ushort.MaxValue)
        {
            throw new InvalidOperationException("Invalid C# UA namespace URI or namespace count.");
        }
        index = _uris.Count;
        _uris.Add(uri);
        _indexes.Add(uri, index);
        return index;
    }

    /// <summary>
    /// 四种本地 NodeId 都拒绝索引前缀；非标准 URI 中的零或空标识仍是有效业务身份。
    /// </summary>
    private static string NormalizeId(string text)
    {
        if (text.Length < 2 || text[1] != '=')
        {
            throw new InvalidOperationException("A C# UA identifier requires a local i, s, g or b NodeId.");
        }
        var value = text.Substring(2);
        value = text[0] switch
        {
            'i' when uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number.ToString(CultureInfo.InvariantCulture),
            's' => value,
            'g' when Guid.TryParse(value, out var guid) => guid.ToString("D", CultureInfo.InvariantCulture),
            'b' => Convert.ToBase64String(Convert.FromBase64String(value)),
            _ => throw new InvalidOperationException("Invalid local C# UA node identity.")
        };
        return text[0] + "=" + value;
    }

    /// <summary>
    /// 未标注的自定义 CLR 类型不具备协议合同，引用它必须明确失败。
    /// </summary>
    private static AttributeData DataAttribute(INamedTypeSymbol type) => FindAttribute(type, DataTypeAttributeName)
        ?? throw new InvalidOperationException("A custom C# UA type requires UaDataType: " + type.ToDisplayString());

    /// <summary>
    /// 读取的是编译器属性语义，别名和 fully-qualified 写法都按同一元数据名称匹配。
    /// </summary>
    private static AttributeData? FindAttribute(ISymbol symbol, string name) => symbol.GetAttributes()
        .SingleOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() == name);

    /// <summary>
    /// 未绑定或错误的构造参数不能退化为空身份。
    /// </summary>
    private static string ConstructorText(AttributeData attribute, int position) => attribute.ConstructorArguments.Length > position
        && attribute.ConstructorArguments[position].Value is string value ? value
        : throw new InvalidOperationException("C# UA declaration requires constant string constructor arguments.");

    /// <summary>
    /// 线顺序只接受编译器已求值的整数常量，重复和缺口在统一排序后拒绝。
    /// </summary>
    private static int ConstructorOrder(AttributeData attribute) => attribute.ConstructorArguments.Length == 1
        && attribute.ConstructorArguments[0].Value is int value ? value
        : throw new InvalidOperationException("UaField requires one constant integer order.");

    /// <summary>
    /// 缺省命名参数与显式 null 分别保留，调用方按各自协议含义处理。
    /// </summary>
    private static TypedConstant? Named(AttributeData? attribute, string name)
    {
        if (attribute != null)
        {
            foreach (var pair in attribute.NamedArguments)
            {
                if (pair.Key == name)
                {
                    return pair.Value;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 文本的 null 和空字符串保持区别，公共名称的空值由共同模型验证器拒绝。
    /// </summary>
    private static string? Text(AttributeData? attribute, string name) => Named(attribute, name)?.Value as string;

    /// <summary>
    /// 布尔合同只在显式 true 时启用，不从 CLR 可空注解猜测字段存在位。
    /// </summary>
    private static bool Boolean(AttributeData attribute, string name) => Named(attribute, name)?.Value is true;

    /// <summary>
    /// typeof 参数仍是编译器类型符号，不加载消费者程序集。
    /// </summary>
    private static ITypeSymbol? TypeValue(AttributeData attribute, string name) => Named(attribute, name)?.Value as ITypeSymbol;

    /// <summary>
    /// 按已绑定枚举的具名成员解析布局选项，不在生成器里重复协议数字表。
    /// </summary>
    private static string? EnumName(AttributeData attribute, string name)
    {
        var value = Named(attribute, name);
        if (value == null)
        {
            return null;
        }
        return value.Value.Type?.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, value.Value.Value))?.Name
            ?? throw new InvalidOperationException("Unknown C# UA enum option: " + name);
    }

    /// <summary>
    /// EnumField 的 UA XML 正文使用独立 Locale/Text 子元素，无文本时不伪造空文本。
    /// </summary>
    private static XElement ValueText(string name, string? text, string? locale)
    {
        XNamespace ns = UaNodeSetModel.TypesNamespace;
        return new XElement(ns + name, locale == null ? null : new XElement(ns + "Locale", locale), text == null ? null : new XElement(ns + "Text", text));
    }
}
