using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;

namespace TOpcUa;

/// <summary>
/// 导出 NodeSet 身份及 BSD 线布局的完整依赖包，宽枚举不受 NodeSet Definition 的 Int32 限制。
/// </summary>
public static class UaBinaryModelExporter
{
    /// <summary>
    /// 存在掩码固定为 UInt32，保留位与业务存在位合计不能改变其线宽。
    /// </summary>
    private const int OptionalMaskBits = sizeof(uint) * 8;

    /// <summary>
    /// 校验闭包后按 URI 写出独立 UTF-8 文件，所有文件累计受同一个消息预算约束，失败不返回部分包。
    /// </summary>
    public static UaBinaryModelPackage Export(IEnumerable<UaTypeDescriptor> descriptors, IReadOnlyList<string> namespaceUris,
        UaEncodingLimits? limits = null, CancellationToken cancellationToken = default)
    {
        var (models, uris) = UaNodeSetExporter.Validate(descriptors, namespaceUris, true, cancellationToken);
        var remaining = (limits ?? UaEncodingLimits.Default).MaxMessageLength;
        var identities = new HashSet<UaNodeId>(models.Select(static type => type.DataTypeId));
        identities.UnionWith(models.Where(static type => !type.BinaryEncodingId.IsNull).Select(static type => type.BinaryEncodingId));
        identities.UnionWith(models.Where(static type => !type.XmlEncodingId.IsNull).Select(static type => type.XmlEncodingId));
        var binary = new Dictionary<UaNodeId, UaNodeId>();
        var names = models.ToDictionary(static type => type.DataTypeId, static type => type.Name);
        foreach (var type in models)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CanWriteBinary(type))
            {
                continue;
            }
            XmlConvert.VerifyNCName(type.Name);
            var propertyId = default(UaNodeId);
            if (type.Kind == UaTypeKind.Enumeration)
            {
                var prefix = type.DataTypeId + ".EnumValues";
                var suffix = 0;
                propertyId = new UaNodeId(prefix, type.DataTypeId.NamespaceIndex);
                while (!identities.Add(propertyId))
                {
                    propertyId = new UaNodeId(prefix + "." + (++suffix).ToString(CultureInfo.InvariantCulture), type.DataTypeId.NamespaceIndex);
                }
            }
            binary.Add(type.DataTypeId, propertyId);
        }
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var type in models)
                if (binary.ContainsKey(type.DataTypeId) && type.Kind != UaTypeKind.Enumeration
                    && type.BaseDataTypeId.NamespaceIndex != 0 && !binary.ContainsKey(type.BaseDataTypeId))
                    changed |= binary.Remove(type.DataTypeId);
        }
        var groups = models.GroupBy(static type => type.DataTypeId.NamespaceIndex).ToArray();
        var nodeSets = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        var dictionaries = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var types = group.ToArray();
            var document = UaNodeSetExporter.WriteDocument(types, uris, remaining, binary, cancellationToken);
            remaining -= document.Length;
            nodeSets.Add(uris[group.Key], document);
            if (types.Any(type => binary.ContainsKey(type.DataTypeId)))
            {
                document = WriteDictionary(types, uris, names, binary, remaining, cancellationToken);
                remaining -= document.Length;
                dictionaries.Add(uris[group.Key], document);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new UaBinaryModelPackage(nodeSets, dictionaries);
    }

    /// <summary>
    /// BSD 只表达一维固定类型字段；位集合、子类型、矩阵及继承可选掩码保留现代 Definition，避免改变线布局。
    /// </summary>
    private static bool CanWriteBinary(UaTypeDescriptor type)
    {
        return !type.IsAbstract && (type.Kind == UaTypeKind.Enumeration || type.Kind is UaTypeKind.Structure or UaTypeKind.OptionalStructure or UaTypeKind.Union
            && (type.Kind != UaTypeKind.Union || type.Fields.Count != 0)
            && (type.InheritedFieldCount == 0 || type.Kind != UaTypeKind.OptionalStructure)
            && !type.Fields.Take(type.InheritedFieldCount).Any(static field => field.IsOptional)
            && type.Fields.All(static field => !field.AllowSubtypes && (!field.IsArray || field.ArrayRank == UaValueRanks.OneDimension)
                && (field.DataTypeId.NamespaceIndex != 0 || field.DataTypeId.Kind == 0
                    && field.DataTypeId.NumericIdentifier <= (uint)UaBuiltInType.DiagnosticInfo)));
    }

    /// <summary>
    /// 字典显式声明所有类型 URI，引用同名业务类型时通过 URI 前缀解析，不使用本地或网络导入路径。
    /// </summary>
    private static byte[] WriteDictionary(UaTypeDescriptor[] types, string[] uris, Dictionary<UaNodeId, string> names,
        Dictionary<UaNodeId, UaNodeId> binary, int maximumLength, CancellationToken cancellationToken)
    {
        using var stream = new UaModelExportStream(maximumLength);
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false, true),
            Indent = true,
            NewLineChars = "\n",
            CloseOutput = false
        }))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("opc", "TypeDictionary", UaBinarySchema.NamespaceUri);
            writer.WriteAttributeString("TargetNamespace", uris[types[0].DataTypeId.NamespaceIndex]);
            writer.WriteAttributeString("DefaultByteOrder", "LittleEndian");
            writer.WriteAttributeString("xmlns", "ua", null, UaBinarySchema.UaNamespaceUri);
            for (var index = 1; index < uris.Length; index++)
            {
                writer.WriteAttributeString("xmlns", "m" + index.ToString(CultureInfo.InvariantCulture), null, uris[index]);
            }
            foreach (var uri in types.Where(type => binary.ContainsKey(type.DataTypeId)).SelectMany(static type => type.Fields)
                .Where(static field => field.DataTypeId.NamespaceIndex != 0)
                .Select(field => uris[field.DataTypeId.NamespaceIndex])
                .Concat(types.Where(type => binary.ContainsKey(type.DataTypeId) && type.BaseDataTypeId.NamespaceIndex != 0)
                    .Select(type => uris[type.BaseDataTypeId.NamespaceIndex])).Distinct(StringComparer.Ordinal))
            {
                writer.WriteStartElement("opc", "Import", UaBinarySchema.NamespaceUri);
                writer.WriteAttributeString("Namespace", uri);
                writer.WriteEndElement();
            }
            foreach (var type in types)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (binary.ContainsKey(type.DataTypeId))
                {
                    WriteType(writer, type, names, cancellationToken);
                }
            }
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }
        return stream.ToArray();
    }

    /// <summary>
    /// 每种结构只写实际字段，长度、选择器及存在位使用不与业务名称冲突的控制名。
    /// </summary>
    private static void WriteType(XmlWriter writer, UaTypeDescriptor type, Dictionary<UaNodeId, string> names,
        CancellationToken cancellationToken)
    {
        var enumeration = type.Kind == UaTypeKind.Enumeration;
        writer.WriteStartElement("opc", enumeration ? "EnumeratedType" : "StructuredType", UaBinarySchema.NamespaceUri);
        writer.WriteAttributeString("Name", type.Name);
        if (enumeration)
        {
            var width = type.EnumStorage switch
            {
                UaBuiltInType.SByte => sizeof(sbyte) * 8,
                UaBuiltInType.Int16 => sizeof(short) * 8,
                UaBuiltInType.Int32 => sizeof(int) * 8,
                _ => sizeof(long) * 8
            };
            writer.WriteAttributeString("LengthInBits", width.ToString(CultureInfo.InvariantCulture));
            writer.WriteStartElement("opc", "EnumeratedValue", UaBinarySchema.NamespaceUri);
            writer.WriteEndElement();
        }
        else
        {
            writer.WriteAttributeString("BaseType", type.BaseDataTypeId.NamespaceIndex == 0 ? "ua:ExtensionObject"
                : "m" + type.BaseDataTypeId.NamespaceIndex.ToString(CultureInfo.InvariantCulture) + ":" + names[type.BaseDataTypeId]);
            var fieldNames = new HashSet<string>(type.Fields.Select(static field => field.Name), StringComparer.Ordinal);
            var optionalCount = type.Fields.Count(static field => field.IsOptional);
            var presence = new string[optionalCount];
            for (var index = 0; index < optionalCount; index++)
            {
                presence[index] = ControlName(fieldNames, "_UaPresent" + index.ToString(CultureInfo.InvariantCulture));
                WriteField(writer, presence[index], "opc:Bit");
                writer.WriteEndElement();
            }
            if (type.Kind == UaTypeKind.OptionalStructure && optionalCount < OptionalMaskBits)
            {
                WriteField(writer, ControlName(fieldNames, "_UaReserved"), "opc:Bit");
                writer.WriteAttributeString("Length", (OptionalMaskBits - optionalCount).ToString(CultureInfo.InvariantCulture));
                writer.WriteEndElement();
            }
            string? unionSelector = null;
            if (type.Kind == UaTypeKind.Union)
            {
                unionSelector = ControlName(fieldNames, "_UaSelector");
                WriteField(writer, unionSelector, "opc:UInt32");
                writer.WriteEndElement();
            }
            var optional = 0;
            for (var index = type.InheritedFieldCount; index < type.Fields.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var field = type.Fields[index];
                var position = index.ToString(CultureInfo.InvariantCulture);
                var selector = field.IsOptional ? presence[optional++] : unionSelector;
                var branch = type.Kind == UaTypeKind.Union ? (index + 1).ToString(CultureInfo.InvariantCulture) : null;
                var length = field.IsArray ? ControlName(fieldNames, "_UaLength" + position) : null;
                if (field.IsArray)
                {
                    WriteField(writer, length!, "opc:Int32");
                    WriteSelector(writer, selector, branch);
                    writer.WriteEndElement();
                }
                var name = field.DataTypeId.NamespaceIndex == 0 ? "ua:" + BuiltInName(field.DataTypeId)
                    : "m" + field.DataTypeId.NamespaceIndex.ToString(CultureInfo.InvariantCulture) + ":" + names[field.DataTypeId];
                WriteField(writer, field.Name, name);
                if (field.IsArray)
                {
                    writer.WriteAttributeString("LengthField", length);
                }
                WriteSelector(writer, selector, branch);
                writer.WriteEndElement();
            }
        }
        writer.WriteEndElement();
    }

    /// <summary>
    /// 控制名通过同一名称集合消除冲突，后缀搜索不随业务字段的公共前缀长度反复扫描全部字段。
    /// </summary>
    private static string ControlName(HashSet<string> names, string stem)
    {
        var candidate = stem;
        var suffix = 0;
        while (!names.Add(candidate))
        {
            candidate = stem + "_" + (++suffix).ToString(CultureInfo.InvariantCulture);
        }
        return candidate;
    }

    /// <summary>
    /// 标准内置声明使用协议 QName，Variant 与 ExtensionObject 的名称不依赖 CLR 枚举的展示形式。
    /// </summary>
    private static string BuiltInName(UaNodeId id)
    {
        if (id == new UaNodeId(Protocol.UaDataTypeIds.Decimal)) return "Decimal";
        if (!UaComplexTypeRegistry.TryBuiltIn(id, out var type))
        {
            throw new UaException(UaStatusCodes.BadDataTypeIdUnknown, "BSD export field has no built-in type mapping.");
        }
        return type.ToString();
    }

    /// <summary>
    /// 字段名称按 XML QName 本地名校验，调用方继续写控制属性后再关闭字段。
    /// </summary>
    private static void WriteField(XmlWriter writer, string name, string typeName)
    {
        XmlConvert.VerifyNCName(name);
        writer.WriteStartElement("opc", "Field", UaBinarySchema.NamespaceUri);
        writer.WriteAttributeString("Name", name);
        writer.WriteAttributeString("TypeName", typeName);
    }

    /// <summary>
    /// 数组长度和正文必须共享同一选择器，可选字段不写 Union 分支值。
    /// </summary>
    private static void WriteSelector(XmlWriter writer, string? selector, string? branch)
    {
        if (selector != null)
        {
            writer.WriteAttributeString("SwitchField", selector);
        }
        if (branch != null)
        {
            writer.WriteAttributeString("SwitchValue", branch);
        }
    }
}
