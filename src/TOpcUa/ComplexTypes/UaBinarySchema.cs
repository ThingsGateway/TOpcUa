using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace TOpcUa;

/// <summary>
/// 将旧版 OPC Binary 字典编译为无反射执行计划；导入仅来自调用方提供的内容，不访问外部地址。
/// </summary>
public static class UaBinarySchema
{
    /// <summary>
    /// Binary 字典元素和基础数值类型使用的标准命名空间。
    /// </summary>
    public const string NamespaceUri = "http://opcfoundation.org/BinarySchema/";

    /// <summary>
    /// UA 复合基础类型使用的标准命名空间，与 Binary 字典命名空间分别解析。
    /// </summary>
    public const string UaNamespaceUri = "http://opcfoundation.org/UA/";

    /// <summary>二进制字典导入的标准内置类型命名空间。</summary>
    public const string BuiltInNamespaceUri = "http://opcfoundation.org/UA/BuiltInTypes/";

    /// <summary>
    /// UA 可选字段在线格式中的固定存在位宽。
    /// </summary>
    private const int OptionalMaskBits = sizeof(uint) * 8;

    /// <summary>
    /// 单个类型的字段预算与运行时描述器上限保持一致。
    /// </summary>
    private const int MaximumFieldCount = 10_000;

    /// <summary>
    /// 一次验证全部字典和身份后返回独立只读计划；任何错误均不改变调用方注册表。
    /// </summary>
    public static ReadOnlyCollection<UaTypeDescriptor> Parse(IEnumerable<byte[]> dictionaries,
        IEnumerable<UaBinaryTypeBinding> bindings, UaEncodingLimits? limits = null, int maximumTypes = 10_000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dictionaries);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumTypes, 1);
        limits ??= UaEncodingLimits.Default;
        var definitions = new Dictionary<XName, XElement>();
        var identities = new Dictionary<XName, UaBinaryTypeBinding>();
        var dataTypeIds = new HashSet<UaNodeId>();
        var encodingIds = new HashSet<UaNodeId>();
        var plans = new Dictionary<XName, UaTypeDescriptor>();
        try
        {
            foreach (var binding in bindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(binding);
                XmlConvert.VerifyNCName(binding.Name);
                if (!Uri.TryCreate(binding.NamespaceUri, UriKind.Absolute, out _) || binding.DataTypeId.IsNull
                    || identities.Count >= maximumTypes
                    || !identities.TryAdd(XName.Get(binding.Name, binding.NamespaceUri), binding)
                    || !dataTypeIds.Add(binding.DataTypeId)
                    || !binding.BinaryEncodingId.IsNull && !encodingIds.Add(binding.BinaryEncodingId)
                    || !binding.XmlEncodingId.IsNull && !encodingIds.Add(binding.XmlEncodingId))
                {
                    throw new InvalidOperationException("Invalid or duplicate Binary schema type binding.");
                }
            }
            long bytes = 0;
            var namespaces = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dictionary in dictionaries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(dictionary);
                bytes += dictionary.Length;
                if (dictionary.Length > limits.MaxByteStringLength || bytes > limits.MaxMessageLength)
                {
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "Binary schema document budget exceeded.");
                }
                var root = ReadDocument(dictionary, limits, cancellationToken);
                var target = Required(root, "TargetNamespace");
                if (root.Name != XName.Get("TypeDictionary", NamespaceUri)
                    || !Uri.TryCreate(target, UriKind.Absolute, out _) || !namespaces.Add(target))
                {
                    throw new InvalidOperationException("Invalid or duplicate Binary schema target namespace.");
                }
                CheckByteOrder(root);
                foreach (var item in root.Elements())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.Name == XName.Get("Documentation", NamespaceUri))
                    {
                        continue;
                    }
                    if (item.Name == XName.Get("Import", NamespaceUri))
                    {
                        if (!Uri.TryCreate(Required(item, "Namespace"), UriKind.Absolute, out _))
                        {
                            throw new InvalidOperationException("Invalid Binary schema import namespace.");
                        }
                        continue;
                    }
                    if (item.Name.NamespaceName != NamespaceUri
                        || item.Name.LocalName is not ("StructuredType" or "EnumeratedType"))
                    {
                        throw new UaException(UaStatusCodes.BadNotSupported, "Binary schema declaration is not a UA structure or enumeration.");
                    }
                    var name = Required(item, "Name");
                    XmlConvert.VerifyNCName(name);
                    if (definitions.Count >= maximumTypes || !definitions.TryAdd(XName.Get(name, target), item))
                    {
                        throw new InvalidOperationException("Duplicate Binary schema type or type budget exceeded.");
                    }
                    CheckByteOrder(item);
                    var childName = item.Name.LocalName == "StructuredType" ? "Field" : "EnumeratedValue";
                    if (item.Elements().Any(child => child.Name != XName.Get(childName, NamespaceUri)
                        && child.Name != XName.Get("Documentation", NamespaceUri)))
                    {
                        throw new InvalidOperationException("Unknown Binary schema declaration member.");
                    }
                }
            }
            if (definitions.Count == 0)
            {
                throw new InvalidOperationException("Binary schema contains no type definitions.");
            }
            foreach (var name in definitions.Keys)
            {
                Build(name, definitions, identities, plans, new HashSet<XName>(), limits, cancellationToken);
            }
            return new List<UaTypeDescriptor>(plans.Values).AsReadOnly();
        }
        catch (Exception exception) when (exception is XmlException or ArgumentException or InvalidOperationException
            or FormatException or OverflowException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid Binary type dictionary.", exception);
        }
    }

    /// <summary>
    /// 先限制 XML 深度再构造模型树；禁止 DTD、外部实体及超过预算的字符展开。
    /// </summary>
    internal static XElement ReadDocument(byte[] document, UaEncodingLimits limits, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(document, false);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = limits.MaxByteStringLength,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        };
        using (var reader = XmlReader.Create(stream, settings))
        {
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.Depth >= limits.MaxDepth)
                {
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "Binary schema XML depth exceeded.");
                }
            }
        }
        stream.Position = 0;
        using var modelReader = XmlReader.Create(stream, settings);
        return XElement.Load(modelReader);
    }

    /// <summary>
    /// 沿结构继承展平字段；字段递归只记录身份，继承环则在创建计划前拒绝。
    /// </summary>
    private static UaTypeDescriptor Build(XName name, Dictionary<XName, XElement> definitions,
        Dictionary<XName, UaBinaryTypeBinding> identities, Dictionary<XName, UaTypeDescriptor> plans,
        HashSet<XName> active, UaEncodingLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (plans.TryGetValue(name, out var existing))
        {
            return existing;
        }
        if (!definitions.TryGetValue(name, out var definition) || !identities.TryGetValue(name, out var binding))
        {
            throw new InvalidOperationException("Binary schema type or node binding is missing: " + name);
        }
        if (!active.Add(name) || active.Count > limits.MaxDepth)
        {
            throw new InvalidOperationException("Cyclic or excessively deep Binary schema inheritance.");
        }
        UaTypeDescriptor plan;
        if (definition.Name.LocalName == "EnumeratedType")
        {
            if (definition.Attribute("IsOptionSet") is { } optionSet && XmlConvert.ToBoolean(optionSet.Value))
            {
                throw new UaException(UaStatusCodes.BadNotSupported, "BSD integer OptionSet requires a modern data type definition.");
            }
            var storage = Required(definition, "LengthInBits") switch
            {
                "8" => UaBuiltInType.SByte,
                "16" => UaBuiltInType.Int16,
                "32" => UaBuiltInType.Int32,
                "64" => UaBuiltInType.Int64,
                _ => throw new InvalidOperationException("Binary schema enumeration requires an integer storage width.")
            };
            var members = new List<UaEnumMember>();
            var memberNames = new HashSet<string>(StringComparer.Ordinal);
            var rawMembers = definition.Elements(XName.Get("EnumeratedValue", NamespaceUri)).ToArray();
            if (rawMembers.Length > limits.MaxArrayLength)
            {
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "Binary schema enumeration declaration budget exceeded.");
            }
            foreach (var item in rawMembers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rawMembers.Length == 1 && item.Attribute("Name") == null && item.Attribute("Value") == null)
                {
                    continue;
                }
                var memberName = Required(item, "Name");
                var value = long.Parse(Required(item, "Value"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                if (members.Count >= limits.MaxArrayLength || !memberNames.Add(memberName)
                    || storage == UaBuiltInType.SByte && value is < sbyte.MinValue or > sbyte.MaxValue
                    || storage == UaBuiltInType.Int16 && value is < short.MinValue or > short.MaxValue
                    || storage == UaBuiltInType.Int32 && value is < int.MinValue or > int.MaxValue)
                {
                    throw new InvalidOperationException("Duplicate or out-of-range Binary schema enumeration member.");
                }
                members.Add(new UaEnumMember(memberName, value));
            }
            plan = new UaTypeDescriptor(binding.DataTypeId, default, binding.Name, UaTypeKind.Enumeration,
                enumStorage: storage, enumMembers: members, namespaceUri: binding.NamespaceUri,
                xmlNamespaceUri: binding.XmlNamespaceUri);
        }
        else
        {
            if (binding.BinaryEncodingId.IsNull)
            {
                throw new InvalidOperationException("Binary schema structure has no binary encoding binding.");
            }
            var fields = new List<UaFieldDescriptor>();
            var baseDataTypeId = UaNodeIds.Structure;
            var inheritedFieldCount = 0;
            var baseAttribute = definition.Attribute("BaseType");
            if (baseAttribute != null)
            {
                var baseName = QualifiedName(definition, baseAttribute.Value, name.NamespaceName);
                if (!TryBuiltIn(baseName, out var baseId) || baseId != UaNodeIds.Structure)
                {
                    var parent = Build(baseName, definitions, identities, plans, active, limits, cancellationToken);
                    if (parent.Kind != UaTypeKind.Structure)
                    {
                        throw new UaException(UaStatusCodes.BadNotSupported, "Binary schema inheritance requires an ordinary structure base.");
                    }
                    fields.AddRange(parent.Fields);
                    baseDataTypeId = parent.DataTypeId;
                    inheritedFieldCount = parent.Fields.Count;
                }
            }
            var raw = definition.Elements(XName.Get("Field", NamespaceUri)).ToArray();
            if (raw.Length > limits.MaxArrayLength || raw.Length > MaximumFieldCount)
            {
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "Binary schema field budget exceeded.");
            }
            var kind = ReadFields(name, raw, fields, identities);
            for (var index = 0; index < fields.Count; index++)
                if (fields[index].XmlNamespaceUri == null)
                    fields[index] = fields[index] with { XmlNamespaceUri = binding.XmlNamespaceUri ?? binding.NamespaceUri };
            plan = new UaTypeDescriptor(binding.DataTypeId, binding.BinaryEncodingId, binding.Name,
                kind, fields, namespaceUri: binding.NamespaceUri, xmlEncodingId: binding.XmlEncodingId,
                xmlNamespaceUri: binding.XmlNamespaceUri, baseDataTypeId: baseDataTypeId, inheritedFieldCount: inheritedFieldCount);
        }
        plans.Add(name, plan);
        active.Remove(name);
        return plan;
    }

    /// <summary>
    /// 将紧邻的长度字段、前置存在位或 Union 选择器转换为 UA 的固定字段合同。
    /// </summary>
    private static UaTypeKind ReadFields(XName owner, XElement[] raw, List<UaFieldDescriptor> fields,
        Dictionary<XName, UaBinaryTypeBinding> identities)
    {
        var bitPositions = new Dictionary<string, int>(StringComparer.Ordinal);
        var bitCount = 0;
        var position = 0;
        var fieldNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (!fieldNames.Add(Required(item, "Name")) || item.Attribute("Terminator") != null
                || item.Attribute("LengthInBytes") != null || item.Attribute("SwitchOperand") != null
                || item.Attribute("IsLengthInBytes")?.Value is "true" or "1")
            {
                throw new InvalidOperationException("Duplicate field or unsupported Binary schema field layout.");
            }
            CheckByteOrder(item);
        }
        while (position < raw.Length && IsBit(raw[position], owner.NamespaceName))
        {
            var item = raw[position++];
            var width = item.Attribute("Length") == null ? 1
                : int.Parse(Required(item, "Length"), NumberStyles.None, CultureInfo.InvariantCulture);
            if (fields.Count != 0 || width < 1 || width > OptionalMaskBits - bitCount
                || item.Attribute("SwitchField") != null || item.Attribute("LengthField") != null)
            {
                throw new InvalidOperationException("Invalid Binary schema optional-field mask.");
            }
            if (width == 1)
            {
                bitPositions.Add(Required(item, "Name"), bitCount);
            }
            bitCount += width;
        }
        if (bitCount != 0 && bitCount != OptionalMaskBits)
        {
            throw new InvalidOperationException("Binary schema optional-field mask must contain exactly 32 bits.");
        }
        var union = raw.Any(static item => item.Attribute("SwitchValue") != null);
        string? selector = null;
        if (union)
        {
            if (bitCount != 0 || fields.Count != 0 || position >= raw.Length
                || Resolve(raw[position], owner.NamespaceName, identities) != UaNodeIds.UInt32
                || raw[position].Attribute("SwitchField") != null || raw[position].Attribute("LengthField") != null)
            {
                throw new InvalidOperationException("Binary schema Union requires a leading UInt32 selector.");
            }
            selector = Required(raw[position++], "Name");
        }
        var optional = 0;
        for (; position < raw.Length; position++)
        {
            var item = raw[position];
            var isArray = position + 1 < raw.Length && (string?)raw[position + 1].Attribute("LengthField") == Required(item, "Name");
            if (isArray)
            {
                var array = raw[++position];
                if (Resolve(item, owner.NamespaceName, identities) != UaNodeIds.Int32
                    || item.Attribute("LengthField") != null || item.Attribute("Length") != null
                    || (string?)item.Attribute("SwitchField") != (string?)array.Attribute("SwitchField")
                    || (string?)item.Attribute("SwitchValue") != (string?)array.Attribute("SwitchValue"))
                {
                    throw new InvalidOperationException("Binary schema array requires an adjacent Int32 length with the same selector.");
                }
                item = array;
            }
            else if (item.Attribute("LengthField") != null)
            {
                throw new InvalidOperationException("Binary schema array length field is missing or not adjacent.");
            }
            if (item.Attribute("Length") != null || IsBit(item, owner.NamespaceName))
            {
                throw new UaException(UaStatusCodes.BadNotSupported, "Fixed arrays and inline bits are not UA structure fields.");
            }
            var switchField = (string?)item.Attribute("SwitchField");
            var isOptional = false;
            if (union)
            {
                if (switchField != selector || uint.Parse(Required(item, "SwitchValue"), NumberStyles.None,
                    CultureInfo.InvariantCulture) != checked((uint)fields.Count + 1))
                {
                    throw new InvalidOperationException("Binary schema Union cases must have contiguous one-based selectors.");
                }
            }
            else if (switchField != null)
            {
                if (!bitPositions.TryGetValue(switchField, out var bit) || bit != optional++)
                {
                    throw new InvalidOperationException("Binary schema optional selectors must follow their field order.");
                }
                isOptional = true;
            }
            fields.Add(new UaFieldDescriptor(Required(item, "Name"), Resolve(item, owner.NamespaceName, identities), isArray, isOptional));
        }
        return union ? UaTypeKind.Union : bitCount != 0 ? UaTypeKind.OptionalStructure : UaTypeKind.Structure;
    }

    /// <summary>
    /// 依据 QName 的真实 URI 查询字段身份，不通过前缀文本猜测命名空间。
    /// </summary>
    private static UaNodeId Resolve(XElement field, string target, Dictionary<XName, UaBinaryTypeBinding> identities)
    {
        var name = QualifiedName(field, Required(field, "TypeName"), target);
        if (TryBuiltIn(name, out var builtIn))
        {
            return builtIn;
        }
        return identities.TryGetValue(name, out var binding) ? binding.DataTypeId
            : throw new InvalidOperationException("Unresolved Binary schema field type: " + name);
    }

    /// <summary>
    /// 掩码位仅接受 BinarySchema 的 Bit，不将自定义同名类型作为控制字段。
    /// </summary>
    private static bool IsBit(XElement field, string target)
    {
        return QualifiedName(field, Required(field, "TypeName"), target) == XName.Get("Bit", NamespaceUri);
    }

    /// <summary>
    /// 解析限定名称并拒绝未声明的前缀，未限定名称使用字典的目标命名空间。
    /// </summary>
    private static XName QualifiedName(XElement context, string text, string target)
    {
        var colon = text.IndexOf(':');
        if (colon < 0)
        {
            XmlConvert.VerifyNCName(text);
            return XName.Get(text, target);
        }
        var prefix = text[..colon];
        var local = text[(colon + 1)..];
        XmlConvert.VerifyNCName(prefix);
        XmlConvert.VerifyNCName(local);
        var ns = context.GetNamespaceOfPrefix(prefix)
            ?? throw new InvalidOperationException("Undefined Binary schema namespace prefix: " + prefix);
        return ns + local;
    }

    /// <summary>
    /// 两个标准命名空间分别映射 UA 内置类型，别名字面值不会改变线格式身份。
    /// </summary>
    private static bool TryBuiltIn(XName name, out UaNodeId id)
    {
        id = default;
        if (name.NamespaceName is not (NamespaceUri or UaNamespaceUri or BuiltInNamespaceUri))
        {
            return false;
        }
        id = name.LocalName switch
        {
            "Boolean" => UaNodeIds.Boolean,
            "SByte" => UaNodeIds.SByte,
            "Byte" => UaNodeIds.Byte,
            "Int16" => UaNodeIds.Int16,
            "UInt16" => UaNodeIds.UInt16,
            "Int32" => UaNodeIds.Int32,
            "UInt32" => UaNodeIds.UInt32,
            "Int64" => UaNodeIds.Int64,
            "UInt64" => UaNodeIds.UInt64,
            "Float" => UaNodeIds.Float,
            "Double" => UaNodeIds.Double,
            "String" or "CharArray" => UaNodeIds.String,
            "DateTime" => UaNodeIds.DateTime,
            "Guid" => UaNodeIds.Guid,
            "ByteString" => UaNodeIds.ByteString,
            "XmlElement" => UaNodeIds.XmlElement,
            "NodeId" => UaNodeIds.NodeId,
            "ExpandedNodeId" => UaNodeIds.ExpandedNodeId,
            "StatusCode" => UaNodeIds.StatusCode,
            "QualifiedName" => UaNodeIds.QualifiedName,
            "LocalizedText" => UaNodeIds.LocalizedText,
            "ExtensionObject" or "Structure" => UaNodeIds.Structure,
            "DataValue" => UaNodeIds.DataValue,
            "Variant" or "BaseDataType" => UaNodeIds.BaseDataType,
            "DiagnosticInfo" => UaNodeIds.DiagnosticInfo,
            "Decimal" => new UaNodeId(Protocol.UaDataTypeIds.Decimal),
            _ => default
        };
        return !id.IsNull;
    }

    /// <summary>
    /// 必填属性不能为空，防止缺失身份被解释为默认类型。
    /// </summary>
    private static string Required(XElement element, string attribute)
    {
        return element.Attribute(attribute)?.Value is { Length: > 0 } value ? value
            : throw new InvalidOperationException("Missing Binary schema attribute: " + attribute);
    }

    /// <summary>
    /// UA Binary 固定使用小端字节序，不能静默忽略相反的字典声明。
    /// </summary>
    private static void CheckByteOrder(XElement element)
    {
        var order = (string?)element.Attribute("DefaultByteOrder") ?? (string?)element.Attribute("ByteOrder");
        if (order != null && order != "LittleEndian")
        {
            throw new UaException(UaStatusCodes.BadNotSupported, "Binary schema byte order is not UA little endian.");
        }
    }
}
