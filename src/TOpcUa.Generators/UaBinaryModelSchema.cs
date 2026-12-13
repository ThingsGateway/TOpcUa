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
/// 在编译期将 BSD 的显式线布局绑定到 NodeSet 身份，生成结果不保留 XML、控制字段或动态类型构造。
/// </summary>
internal sealed class UaBinaryModelSchema
{
    /// <summary>
    /// Binary 字典及其基础类型的标准命名空间，前缀名称本身不参与类型匹配。
    /// </summary>
    internal const string BinaryNamespace = "http://opcfoundation.org/BinarySchema/";

    /// <summary>
    /// 所有模型输入共用的字符预算，在构造 XML 树前先检查累计规模。
    /// </summary>
    private const int MaximumCharacters = 64 * 1024 * 1024;

    /// <summary>
    /// 限制 XML 层级和声明数量，不能通过仅提供 BSD 绕过模型预算。
    /// </summary>
    private const int MaximumDepth = 100, MaximumDeclarations = 10_000;

    /// <summary>
    /// UA 可选结构的存在位固定占四字节，未使用的尾位只能作为保留位。
    /// </summary>
    private const int OptionalMaskBits = sizeof(uint) * 8;

    /// <summary>
    /// URI 与类型名组成唯一声明身份，禁止跨文件同名覆盖。
    /// </summary>
    private readonly Dictionary<XName, XElement> _definitions = new();

    /// <summary>
    /// 输入根的命名空间目录用于验证导入闭包，Location 不作为本地或网络读取入口。
    /// </summary>
    private readonly HashSet<string> _namespaces = new(StringComparer.Ordinal);

    /// <summary>
    /// NodeSet 与 BSD 累计同一字符预算，不能各自独立消耗整份上限。
    /// </summary>
    internal long CharacterCount { get; }

    /// <summary>
    /// 显式读取本次 AdditionalFiles；禁止 DTD 和外部实体，任何无效文件使整批生成失败。
    /// </summary>
    internal UaBinaryModelSchema(IEnumerable<string> texts, CancellationToken cancellationToken, IEnumerable<string>? generatedTexts = null)
    {
        var roots = new List<XElement>();
        long characters = 0;
        var inputs = texts.Select(static text => new KeyValuePair<string, bool>(text, false))
            .Concat((generatedTexts ?? Enumerable.Empty<string>()).Select(static text => new KeyValuePair<string, bool>(text, true)));
        foreach (var inputText in inputs)
        {
            var text = inputText.Key;
            cancellationToken.ThrowIfCancellationRequested();
            characters += text.Length;
            if (characters > MaximumCharacters)
            {
                throw new InvalidOperationException("Combined BSD XML exceeds the model character budget.");
            }
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumCharacters
            };
            using (var input = new StringReader(text))
            using (var preflight = XmlReader.Create(input, settings))
            {
                var elements = 0;
                while (preflight.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (preflight.Depth >= MaximumDepth || preflight.NodeType == XmlNodeType.Element
                        && ++elements > MaximumDeclarations * MaximumDepth)
                    {
                        throw new InvalidOperationException("BSD XML depth or element budget exceeded.");
                    }
                }
            }
            using var source = new StringReader(text);
            using var reader = XmlReader.Create(source, settings);
            var root = XElement.Load(reader);
            var target = Required(root, "TargetNamespace");
            if (root.Name != XName.Get("TypeDictionary", BinaryNamespace)
                || !Uri.TryCreate(target, UriKind.Absolute, out _) || !_namespaces.Add(target) && !inputText.Value)
            {
                throw new InvalidOperationException("Invalid or duplicate BSD target namespace.");
            }
            CheckByteOrder(root);
            foreach (var element in root.Elements())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (element.Name == XName.Get("Import", BinaryNamespace) || element.Name == XName.Get("Documentation", BinaryNamespace))
                {
                    continue;
                }
                var name = Required(element, "Name");
                XmlConvert.VerifyNCName(name);
                if (element.Name.NamespaceName != BinaryNamespace || element.Name.LocalName is not ("StructuredType" or "EnumeratedType")
                    || _definitions.Count >= MaximumDeclarations || _definitions.ContainsKey(XName.Get(name, target)))
                {
                    throw new InvalidOperationException("Invalid, duplicate or excessive BSD type declaration.");
                }
                CheckByteOrder(element);
                var childName = element.Name.LocalName == "StructuredType" ? "Field" : "EnumeratedValue";
                if (element.Elements().Any(child => child.Name != XName.Get(childName, BinaryNamespace)
                    && child.Name != XName.Get("Documentation", BinaryNamespace)))
                {
                    throw new InvalidOperationException("Unknown BSD declaration member.");
                }
                _definitions.Add(XName.Get(name, target), element);
            }
            roots.Add(root);
        }
        foreach (var root in roots)
        {
            foreach (var import in root.Elements(XName.Get("Import", BinaryNamespace)))
            {
                var uri = Required(import, "Namespace");
                if (!Uri.TryCreate(uri, UriKind.Absolute, out _)
                    || uri is not (BinaryNamespace or UaNodeSetModel.StandardNamespace) && !_namespaces.Contains(uri))
                {
                    throw new InvalidOperationException("Imported BSD namespace is missing from AdditionalFiles.");
                }
            }
        }
        if (roots.Count != 0 && _definitions.Count == 0)
        {
            throw new InvalidOperationException("BSD contains no data type declarations.");
        }
        CharacterCount = characters;
    }

    /// <summary>
    /// 每个 BSD 声明必须有实际模型身份，禁止静默忽略字典类型或从类型顺序推导节点编号。
    /// </summary>
    internal void ValidateBindings(Dictionary<XName, UaModelNodeId> bindings)
    {
        foreach (var name in _definitions.Keys)
        {
            if (!bindings.ContainsKey(name))
            {
                throw new InvalidOperationException("BSD data type has no NodeSet identity binding: " + name);
            }
        }
    }

    /// <summary>
    /// 将控制字段折叠为可选存在位、Union 或一维数组，继承字段只从经过验证的父计划取得。
    /// </summary>
    internal UaBinaryModelDefinition? Build(XName name, UaModelNodeId parentId, UaModelType? parent,
        Dictionary<XName, UaModelNodeId> bindings, CancellationToken cancellationToken)
    {
        if (!_definitions.TryGetValue(name, out var definition))
        {
            return null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var fields = new List<UaModelField>();
        var members = new List<UaModelEnumMember>();
        if (definition.Name.LocalName == "EnumeratedType")
        {
            if (definition.Attribute("IsOptionSet") is { } optionSet && XmlConvert.ToBoolean(optionSet.Value))
            {
                throw new InvalidOperationException("BSD integer OptionSet requires a modern NodeSet Definition.");
            }
            if (parentId.Key != UaNodeSetModel.BinaryBuiltIn("Enumeration").Key && parent?.Kind != "Enumeration")
            {
                throw new InvalidOperationException("BSD enumeration does not match its NodeSet parent.");
            }
            var storage = Required(definition, "LengthInBits") switch
            {
                "8" => "SByte",
                "16" => "Int16",
                "32" => "Int32",
                "64" => "Int64",
                _ => throw new InvalidOperationException("BSD enumeration requires a signed integer storage width.")
            };
            var rawMembers = definition.Elements(XName.Get("EnumeratedValue", BinaryNamespace)).ToArray();
            if (rawMembers.Length > MaximumDeclarations)
            {
                throw new InvalidOperationException("BSD enumeration declaration budget exceeded.");
            }
            foreach (var element in rawMembers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rawMembers.Length == 1 && element.Attribute("Name") == null && element.Attribute("Value") == null)
                {
                    continue;
                }
                var value = long.Parse(Required(element, "Value"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                if (members.Count >= MaximumDeclarations || storage == "SByte" && value is < sbyte.MinValue or > sbyte.MaxValue
                    || storage == "Int16" && value is < short.MinValue or > short.MaxValue
                    || storage == "Int32" && value is < int.MinValue or > int.MaxValue)
                {
                    throw new InvalidOperationException("BSD enumeration member exceeds its storage or member budget.");
                }
                members.Add(new UaModelEnumMember(Required(element, "Name"), value, null, null, null, null));
            }
            return new UaBinaryModelDefinition("Enumeration", storage, fields, members);
        }
        if (parent != null)
        {
            if (parent.Kind != "Structure")
            {
                throw new InvalidOperationException("BSD inheritance requires an ordinary structure base.");
            }
            fields.AddRange(parent.Fields);
        }
        if (definition.Attribute("BaseType") is { } baseType)
        {
            var declared = Resolve(definition, baseType.Value, name.NamespaceName, bindings);
            if (declared.Key != parentId.Key && !(declared.Key == UaNodeSetModel.BinaryBuiltIn("Structure").Key
                && parentId.Key == UaNodeSetModel.BinaryBuiltIn("Union").Key))
            {
                throw new InvalidOperationException("BSD and NodeSet declare different base data types.");
            }
        }
        else if (parent != null || parentId.Key != UaNodeSetModel.BinaryBuiltIn("Structure").Key
            && parentId.Key != UaNodeSetModel.BinaryBuiltIn("Union").Key)
        {
            throw new InvalidOperationException("BSD structure base is missing or incompatible with NodeSet.");
        }
        var raw = definition.Elements(XName.Get("Field", BinaryNamespace)).ToArray();
        if (raw.Length > MaximumDeclarations)
        {
            throw new InvalidOperationException("BSD structure field budget exceeded.");
        }
        var bitPositions = new Dictionary<string, int>(StringComparer.Ordinal);
        var fieldNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (!fieldNames.Add(Required(item, "Name")) || item.Attribute("Terminator") != null
                || item.Attribute("LengthInBytes") != null || item.Attribute("SwitchOperand") != null
                || item.Attribute("IsLengthInBytes")?.Value is "true" or "1")
            {
                throw new InvalidOperationException("Duplicate field or unsupported BSD field layout.");
            }
            CheckByteOrder(item);
        }
        var bitCount = 0;
        var position = 0;
        while (position < raw.Length && IsBit(raw[position], name.NamespaceName))
        {
            var item = raw[position++];
            var width = item.Attribute("Length") == null ? 1
                : int.Parse(Required(item, "Length"), NumberStyles.None, CultureInfo.InvariantCulture);
            if (fields.Count != 0 || width < 1 || width > OptionalMaskBits - bitCount
                || item.Attribute("SwitchField") != null || item.Attribute("LengthField") != null)
            {
                throw new InvalidOperationException("Invalid BSD optional-field mask.");
            }
            if (width == 1)
            {
                bitPositions.Add(Required(item, "Name"), bitCount);
            }
            bitCount += width;
        }
        if (bitCount != 0 && bitCount != OptionalMaskBits)
        {
            throw new InvalidOperationException("BSD optional-field mask must contain exactly 32 bits.");
        }
        var union = raw.Any(static item => item.Attribute("SwitchValue") != null);
        string? selector = null;
        if (union)
        {
            if (bitCount != 0 || fields.Count != 0 || position >= raw.Length
                || ResolveField(raw[position], name.NamespaceName, bindings).Key != UaNodeSetModel.BinaryBuiltIn("UInt32").Key
                || raw[position].Attribute("SwitchField") != null || raw[position].Attribute("LengthField") != null
                || raw[position].Attribute("Length") != null)
            {
                throw new InvalidOperationException("BSD Union requires a leading UInt32 selector.");
            }
            selector = Required(raw[position++], "Name");
        }
        var optional = 0;
        for (; position < raw.Length; position++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = raw[position];
            var array = position + 1 < raw.Length && (string?)raw[position + 1].Attribute("LengthField") == Required(item, "Name");
            if (array)
            {
                var element = raw[++position];
                if (ResolveField(item, name.NamespaceName, bindings).Key != UaNodeSetModel.BinaryBuiltIn("Int32").Key
                    || item.Attribute("LengthField") != null || item.Attribute("Length") != null
                    || (string?)item.Attribute("SwitchField") != (string?)element.Attribute("SwitchField")
                    || (string?)item.Attribute("SwitchValue") != (string?)element.Attribute("SwitchValue"))
                {
                    throw new InvalidOperationException("BSD array requires an adjacent Int32 length with the same selector.");
                }
                item = element;
            }
            else if (item.Attribute("LengthField") != null)
            {
                throw new InvalidOperationException("BSD array length is missing or not adjacent.");
            }
            if (item.Attribute("Length") != null || IsBit(item, name.NamespaceName))
            {
                throw new InvalidOperationException("Fixed arrays and inline bits are not UA structure fields.");
            }
            var switchField = (string?)item.Attribute("SwitchField");
            if (union)
            {
                if (switchField != selector || uint.Parse(Required(item, "SwitchValue"), NumberStyles.None,
                    CultureInfo.InvariantCulture) != checked((uint)fields.Count + 1))
                {
                    throw new InvalidOperationException("BSD Union cases require contiguous one-based selectors.");
                }
            }
            else if (switchField != null && (!bitPositions.TryGetValue(switchField, out var bit) || bit != optional++))
            {
                throw new InvalidOperationException("BSD optional selectors must follow their field order.");
            }
            fields.Add(new UaModelField(Required(item, "Name"), ResolveField(item, name.NamespaceName, bindings),
                array ? 1 : -1, !union && switchField != null, false));
        }
        if (fields.Count > MaximumDeclarations || parentId.Key == UaNodeSetModel.BinaryBuiltIn("Union").Key && !union)
        {
            throw new InvalidOperationException("BSD field budget or NodeSet Union contract is invalid.");
        }
        return new UaBinaryModelDefinition(union ? "Union" : bitCount != 0 ? "OptionalStructure" : "Structure", "Int32", fields, members);
    }

    /// <summary>
    /// 字段类型与结构父类型共用 URI 绑定，未声明的业务依赖不能退化为 ExtensionObject。
    /// </summary>
    private static UaModelNodeId ResolveField(XElement field, string target, Dictionary<XName, UaModelNodeId> bindings)
    {
        return Resolve(field, Required(field, "TypeName"), target, bindings);
    }

    /// <summary>
    /// 两个标准命名空间映射内置声明，业务命名空间始终按实际绑定查找。
    /// </summary>
    private static UaModelNodeId Resolve(XElement context, string text, string target, Dictionary<XName, UaModelNodeId> bindings)
    {
        var name = QualifiedName(context, text, target);
        if (name.NamespaceName is BinaryNamespace or UaNodeSetModel.StandardNamespace)
        {
            return UaNodeSetModel.BinaryBuiltIn(name.LocalName);
        }
        return bindings.TryGetValue(name, out var value) ? value
            : throw new InvalidOperationException("Unresolved BSD data type binding: " + name);
    }

    /// <summary>
    /// 只有标准 Bit 声明才能控制可选掩码，业务同名类型不被当作控制字段。
    /// </summary>
    private static bool IsBit(XElement field, string target)
    {
        return QualifiedName(field, Required(field, "TypeName"), target) == XName.Get("Bit", BinaryNamespace);
    }

    /// <summary>
    /// QName 使用实际前缀声明，未限定名称属于字典目标 URI。
    /// </summary>
    private static XName QualifiedName(XElement context, string text, string target)
    {
        var colon = text.IndexOf(':');
        if (colon < 0)
        {
            XmlConvert.VerifyNCName(text);
            return XName.Get(text, target);
        }
        var prefix = text.Substring(0, colon);
        var local = text.Substring(colon + 1);
        XmlConvert.VerifyNCName(prefix);
        XmlConvert.VerifyNCName(local);
        return (context.GetNamespaceOfPrefix(prefix) ?? throw new InvalidOperationException("Undefined BSD namespace prefix: " + prefix)) + local;
    }

    /// <summary>
    /// 缺失身份或布局信息立即使构建失败，不用默认空字符串产生半模型。
    /// </summary>
    private static string Required(XElement element, string attribute)
    {
        return element.Attribute(attribute)?.Value is { Length: > 0 } value ? value
            : throw new InvalidOperationException("Missing BSD attribute: " + attribute);
    }

    /// <summary>
    /// UA Binary 使用小端，字典中任何相反的根、类型或字段声明均不能忽略。
    /// </summary>
    private static void CheckByteOrder(XElement element)
    {
        var order = (string?)element.Attribute("ByteOrder");
        var defaultOrder = (string?)element.Attribute("DefaultByteOrder");
        if (order != null && order != "LittleEndian" || defaultOrder != null && defaultOrder != "LittleEndian")
        {
            throw new InvalidOperationException("BSD byte order is not UA little endian.");
        }
    }
}
