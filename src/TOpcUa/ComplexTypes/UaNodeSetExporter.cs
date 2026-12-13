using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Xml;

namespace TOpcUa;

/// <summary>
/// 将一批运行时描述器导出为可重新编译的 NodeSet2 类型模型，保留 URI、编码身份、继承与字段声明层。
/// </summary>
public static class UaNodeSetExporter
{
    /// <summary>
    /// NodeSet2 的标准 XML 元素命名空间。
    /// </summary>
    internal const string NodeSetNamespace = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";

    /// <summary>
    /// EnumValues 正文使用标准 UA XML 类型命名空间，与 NodeSet 元素命名空间区分。
    /// </summary>
    internal const string TypesNamespace = "http://opcfoundation.org/UA/2008/02/Types.xsd";

    /// <summary>
    /// 导出与编译期模型解析使用相同的类型规模上限。
    /// </summary>
    private const int MaximumTypes = 10_000;

    /// <summary>
    /// 先核对完整依赖与身份再生成独立 UTF-8 文档；取消或失败不返回部分模型。
    /// </summary>
    public static byte[] Export(IEnumerable<UaTypeDescriptor> descriptors, IReadOnlyList<string> namespaceUris,
        UaEncodingLimits? limits = null, CancellationToken cancellationToken = default)
    {
        var (models, uris) = Validate(descriptors, namespaceUris, false, cancellationToken);
        return WriteDocument(models, uris, (limits ?? UaEncodingLimits.Default).MaxMessageLength, null, cancellationToken);
    }

    /// <summary>
    /// 两种导出入口共用身份、URI 与依赖闭包校验；仅模型包允许由 BSD 保留非 Int32 枚举。
    /// </summary>
    internal static (List<UaTypeDescriptor> Models, string[] Uris) Validate(IEnumerable<UaTypeDescriptor> descriptors,
        IReadOnlyList<string> namespaceUris, bool binaryPackage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(namespaceUris);
        cancellationToken.ThrowIfCancellationRequested();
        if (namespaceUris.Count == 0 || namespaceUris.Count > ushort.MaxValue + 1
            || namespaceUris[0] != UaBinarySchema.UaNamespaceUri)
        {
            throw new ArgumentException("Export requires the current UA namespace table with the standard URI at index zero.", nameof(namespaceUris));
        }
        var uris = new string[namespaceUris.Count];
        var uniqueUris = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < uris.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = namespaceUris[index];
            if (!Uri.TryCreate(uri, UriKind.Absolute, out _) || !uniqueUris.Add(uri))
            {
                throw new ArgumentException("Export namespace URIs must be absolute and unique.", nameof(namespaceUris));
            }
            uris[index] = uri;
        }
        var models = new List<UaTypeDescriptor>();
        var types = new Dictionary<UaNodeId, UaTypeDescriptor>();
        var encodings = new HashSet<UaNodeId>();
        var names = new HashSet<(ushort Namespace, string Name)>();
        foreach (var descriptor in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(descriptor);
            if (models.Count >= MaximumTypes || !types.TryAdd(descriptor.DataTypeId, descriptor))
            {
                throw new UaException(UaStatusCodes.BadDataTypeIdUnknown, "Export model contains duplicate types or exceeds the type limit.");
            }
            CheckIdentity(descriptor.DataTypeId, uris, true);
            if (!names.Add((descriptor.DataTypeId.NamespaceIndex, descriptor.Name)))
            {
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Export types share a namespace-qualified name.");
            }
            if (descriptor.NamespaceUri.Length != 0 && descriptor.NamespaceUri != uris[descriptor.DataTypeId.NamespaceIndex])
            {
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Export descriptor URI does not match its current namespace index.");
            }
            if (!descriptor.BinaryEncodingId.IsNull)
            {
                CheckIdentity(descriptor.BinaryEncodingId, uris, true);
                if (!encodings.Add(descriptor.BinaryEncodingId))
                {
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "Export types share a Binary encoding identity.");
                }
            }
            else if (!descriptor.IsAbstract && descriptor.Kind is not (UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet))
            {
                throw new UaException(UaStatusCodes.BadDataEncodingUnsupported, "Export concrete structure has no Binary encoding identity.");
            }
            if (!descriptor.XmlEncodingId.IsNull)
            {
                CheckIdentity(descriptor.XmlEncodingId, uris, true);
                if (!encodings.Add(descriptor.XmlEncodingId))
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "Export types share an XML encoding identity.");
            }
            if (descriptor.Kind == UaTypeKind.Enumeration && descriptor.EnumStorage != UaBuiltInType.Int32
                && (!binaryPackage || descriptor.EnumStorage is not (UaBuiltInType.SByte or UaBuiltInType.Int16 or UaBuiltInType.Int64)))
            {
                throw new UaException(UaStatusCodes.BadDataEncodingUnsupported, "NodeSet enumeration export requires Int32 storage.");
            }
            if (descriptor.Kind is not (UaTypeKind.Enumeration or UaTypeKind.OptionSet or UaTypeKind.IntegerOptionSet) && descriptor.EnumMembers.Count != 0)
            {
                throw new UaException(UaStatusCodes.BadDataEncodingUnsupported, "Export enumeration metadata requires an enumeration descriptor.");
            }
            var memberNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in descriptor.EnumMembers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (member == null || string.IsNullOrWhiteSpace(member.Name) || !memberNames.Add(member.Name)
                    || memberNames.Count > MaximumTypes)
                {
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "Export enumeration has invalid or duplicate member names.");
                }
                if (descriptor.Kind == UaTypeKind.Enumeration && (descriptor.EnumStorage == UaBuiltInType.SByte
                    && member.Value is < sbyte.MinValue or > sbyte.MaxValue || descriptor.EnumStorage == UaBuiltInType.Int16
                    && member.Value is < short.MinValue or > short.MaxValue)
                    || (!binaryPackage || descriptor.Kind != UaTypeKind.Enumeration || descriptor.EnumStorage == UaBuiltInType.Int32)
                    && member.Value is < int.MinValue or > int.MaxValue)
                {
                    throw new UaException(UaStatusCodes.BadOutOfRange, "Export enumeration value does not fit the NodeSet Int32 storage.");
                }
            }
            models.Add(descriptor);
        }
        if (models.Count == 0)
        {
            throw new ArgumentException("Export requires at least one custom data type.", nameof(descriptors));
        }
        foreach (var descriptor in models)
        {
            cancellationToken.ThrowIfCancellationRequested();
            descriptor.ValidateInheritance(types);
            if (encodings.Contains(descriptor.DataTypeId))
            {
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Export type and encoding identities overlap.");
            }
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                var field = descriptor.Fields[index];
                cancellationToken.ThrowIfCancellationRequested();
                if (index >= descriptor.InheritedFieldCount && descriptor.Kind != UaTypeKind.OptionSet
                    && field.XmlNamespaceUri != null && field.XmlNamespaceUri != descriptor.XmlNamespaceUri)
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "Export requires the declaring base type for inherited XML field namespaces.");
                CheckIdentity(field.DataTypeId, uris, false);
                if (!field.AllowSubtypes && !UaComplexTypeRegistry.TryBuiltIn(field.DataTypeId, out _) && !types.ContainsKey(field.DataTypeId))
                {
                    throw new UaException(UaStatusCodes.BadDataTypeIdUnknown, "Export model is missing a field type dependency: " + field.Name);
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return (models, uris);
    }

    /// <summary>
    /// 已校验模型按调用方选择的命名空间写出；BSD 类型省略现代定义，避免改变枚举线宽。
    /// </summary>
    internal static byte[] WriteDocument(IReadOnlyList<UaTypeDescriptor> models, string[] uris, int maximumLength,
        IReadOnlyDictionary<UaNodeId, UaNodeId>? binaryTypes, CancellationToken cancellationToken)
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
            writer.WriteStartElement("UANodeSet", NodeSetNamespace);
            writer.WriteStartElement("NamespaceUris", NodeSetNamespace);
            for (var index = 1; index < uris.Length; index++)
            {
                writer.WriteElementString("Uri", NodeSetNamespace, uris[index]);
            }
            writer.WriteEndElement();
            var xmlNamespaces = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var descriptor in models)
            {
                var uri = uris[descriptor.DataTypeId.NamespaceIndex];
                var xmlNamespace = descriptor.XmlNamespaceUri.Length == 0 ? uri : descriptor.XmlNamespaceUri;
                if (xmlNamespaces.TryGetValue(uri, out var existing) && existing != xmlNamespace)
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "Types in one model URI have conflicting XML schema namespaces.");
                xmlNamespaces[uri] = xmlNamespace;
            }
            writer.WriteStartElement("Models", NodeSetNamespace);
            foreach (var entry in xmlNamespaces)
            {
                writer.WriteStartElement("Model", NodeSetNamespace);
                writer.WriteAttributeString("ModelUri", entry.Key);
                writer.WriteAttributeString("XmlSchemaUri", entry.Value);
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
            foreach (var descriptor in models)
            {
                var enumPropertyId = default(UaNodeId);
                var binary = binaryTypes != null && binaryTypes.TryGetValue(descriptor.DataTypeId, out enumPropertyId);
                WriteType(writer, descriptor, binary, enumPropertyId, cancellationToken);
                if (binary && descriptor.Kind == UaTypeKind.Enumeration)
                {
                    WriteEnumValues(writer, descriptor, binaryTypes![descriptor.DataTypeId], cancellationToken);
                }
            }
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }
        return stream.ToArray();
    }

    /// <summary>
    /// 导出身份必须由当前 URI 目录解释，自定义类型和编码不能占用标准命名空间。
    /// </summary>
    private static void CheckIdentity(UaNodeId id, IReadOnlyList<string> uris, bool custom)
    {
        if (id.IsNull || id.NamespaceIndex >= uris.Count || custom && id.NamespaceIndex == 0)
        {
            throw new UaException(UaStatusCodes.BadNodeIdInvalid, "Export identity is null, reserved, or outside the namespace table.");
        }
    }

    /// <summary>
    /// 有父类型元数据时只写自身字段；未声明继承的手工计划仍保留其完整字段列表。
    /// </summary>
    private static void WriteType(XmlWriter writer, UaTypeDescriptor descriptor, bool binary, UaNodeId enumPropertyId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        writer.WriteStartElement("UADataType", NodeSetNamespace);
        writer.WriteAttributeString("NodeId", descriptor.DataTypeId.ToString());
        writer.WriteAttributeString("BrowseName", descriptor.DataTypeId.NamespaceIndex.ToString(CultureInfo.InvariantCulture) + ":" + descriptor.Name);
        if (descriptor.IsAbstract)
            writer.WriteAttributeString("IsAbstract", XmlConvert.ToString(true));
        writer.WriteStartElement("References", NodeSetNamespace);
        var parent = descriptor.Kind switch
        {
            UaTypeKind.Enumeration => UaNodeIds.Enumeration,
            UaTypeKind.ScalarAlias => new UaNodeId((uint)descriptor.EnumStorage),
            UaTypeKind.IntegerOptionSet => new UaNodeId((uint)descriptor.EnumStorage),
            UaTypeKind.OptionSet => UaNodeIds.OptionSet,
            UaTypeKind.Union => UaNodeIds.Union,
            _ => UaNodeIds.Structure
        };
        WriteReference(writer, UaNodeIds.HasSubtype, descriptor.BaseDataTypeId.IsNull ? parent : descriptor.BaseDataTypeId, false);
        if (!descriptor.BinaryEncodingId.IsNull)
        {
            WriteReference(writer, UaNodeIds.HasEncoding, descriptor.BinaryEncodingId, true);
        }
        if (!descriptor.XmlEncodingId.IsNull)
            WriteReference(writer, UaNodeIds.HasEncoding, descriptor.XmlEncodingId, true);
        if (binary && descriptor.Kind == UaTypeKind.Enumeration)
        {
            WriteReference(writer, UaNodeIds.HasProperty, enumPropertyId, true);
        }
        writer.WriteEndElement();
        if (!binary && descriptor.Kind != UaTypeKind.ScalarAlias)
        {
            writer.WriteStartElement("Definition", NodeSetNamespace);
            writer.WriteAttributeString("Name", descriptor.Name);
            if (descriptor.Kind is UaTypeKind.OptionSet or UaTypeKind.IntegerOptionSet)
            {
                writer.WriteAttributeString("IsOptionSet", XmlConvert.ToString(true));
            }
            if (descriptor.Kind == UaTypeKind.Union)
            {
                writer.WriteAttributeString("IsUnion", XmlConvert.ToString(true));
            }
            for (var index = descriptor.InheritedFieldCount; index < descriptor.Fields.Count; index++)
            {
                var field = descriptor.Fields[index];
                if (descriptor.Kind == UaTypeKind.OptionSet)
                {
                    break;
                }
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStartElement("Field", NodeSetNamespace);
                writer.WriteAttributeString("Name", field.Name);
                writer.WriteAttributeString("DataType", field.DataTypeId.ToString());
                if (field.IsArray)
                {
                    writer.WriteAttributeString("ValueRank", field.ArrayRank.ToString(CultureInfo.InvariantCulture));
                }
                if (field.IsOptional)
                {
                    writer.WriteAttributeString("IsOptional", XmlConvert.ToString(true));
                }
                if (field.AllowSubtypes)
                {
                    writer.WriteAttributeString("AllowSubTypes", XmlConvert.ToString(true));
                }
                writer.WriteEndElement();
            }
            foreach (var member in descriptor.EnumMembers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStartElement("Field", NodeSetNamespace);
                writer.WriteAttributeString("Name", member.Name);
                writer.WriteAttributeString("Value", member.Value.ToString(CultureInfo.InvariantCulture));
                WriteText(writer, "DisplayName", member.DisplayName);
                WriteText(writer, "Description", member.Description);
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        if (!descriptor.BinaryEncodingId.IsNull)
        {
            writer.WriteStartElement("UAObject", NodeSetNamespace);
            writer.WriteAttributeString("NodeId", descriptor.BinaryEncodingId.ToString());
            writer.WriteAttributeString("BrowseName", "0:Default Binary");
            writer.WriteEndElement();
        }
        if (!descriptor.XmlEncodingId.IsNull)
        {
            writer.WriteStartElement("UAObject", NodeSetNamespace);
            writer.WriteAttributeString("NodeId", descriptor.XmlEncodingId.ToString());
            writer.WriteAttributeString("BrowseName", "0:Default XML");
            writer.WriteEndElement();
        }
    }

    /// <summary>
    /// 标准 EnumValues 以 Int64 保留成员值及双本地化文本；成员顺序允许不同名称共享数值。
    /// </summary>
    private static void WriteEnumValues(XmlWriter writer, UaTypeDescriptor descriptor, UaNodeId propertyId,
        CancellationToken cancellationToken)
    {
        writer.WriteStartElement("UAVariable", NodeSetNamespace);
        writer.WriteAttributeString("NodeId", propertyId.ToString());
        writer.WriteAttributeString("BrowseName", "0:EnumValues");
        writer.WriteAttributeString("DataType", UaNodeIds.EnumValueType.ToString());
        writer.WriteAttributeString("ValueRank", UaValueRanks.OneDimension.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("ArrayDimensions", descriptor.EnumMembers.Count.ToString(CultureInfo.InvariantCulture));
        writer.WriteStartElement("References", NodeSetNamespace);
        WriteReference(writer, UaNodeIds.HasProperty, descriptor.DataTypeId, false);
        writer.WriteEndElement();
        writer.WriteStartElement("Value", NodeSetNamespace);
        writer.WriteStartElement("ListOfExtensionObject", TypesNamespace);
        foreach (var member in descriptor.EnumMembers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.WriteStartElement("ExtensionObject", TypesNamespace);
            writer.WriteStartElement("TypeId", TypesNamespace);
            writer.WriteElementString("Identifier", TypesNamespace, UaNodeIds.EnumFieldEncodingDefaultXml.ToString());
            writer.WriteEndElement();
            writer.WriteStartElement("Body", TypesNamespace);
            writer.WriteStartElement("EnumField", TypesNamespace);
            writer.WriteElementString("Value", TypesNamespace, member.Value.ToString(CultureInfo.InvariantCulture));
            WriteValueText(writer, "DisplayName", member.DisplayName);
            WriteValueText(writer, "Description", member.Description);
            writer.WriteElementString("Name", TypesNamespace, member.Name);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    /// <summary>
    /// UA XML 本地化文本分别保存 Locale 与 Text 子元素，null 和空字符串不会合并。
    /// </summary>
    private static void WriteValueText(XmlWriter writer, string name, UaLocalizedText text)
    {
        writer.WriteStartElement(name, TypesNamespace);
        if (text.Locale != null)
        {
            writer.WriteElementString("Locale", TypesNamespace, text.Locale);
        }
        if (text.Text != null)
        {
            writer.WriteElementString("Text", TypesNamespace, text.Text);
        }
        writer.WriteEndElement();
    }

    /// <summary>
    /// 标准引用显式保留方向，生成器不需要按对象名称猜测关联关系。
    /// </summary>
    private static void WriteReference(XmlWriter writer, UaNodeId referenceType, UaNodeId target, bool forward)
    {
        writer.WriteStartElement("Reference", NodeSetNamespace);
        writer.WriteAttributeString("ReferenceType", referenceType.ToString());
        writer.WriteAttributeString("IsForward", XmlConvert.ToString(forward));
        writer.WriteString(target.ToString());
        writer.WriteEndElement();
    }

    /// <summary>
    /// 本地化文本的缺失、空文本和语言标记分别保存，XML writer 负责转义业务内容。
    /// </summary>
    private static void WriteText(XmlWriter writer, string name, UaLocalizedText text)
    {
        if (text.Text == null && text.Locale == null)
        {
            return;
        }
        writer.WriteStartElement(name, NodeSetNamespace);
        if (text.Locale != null)
        {
            writer.WriteAttributeString("Locale", text.Locale);
        }
        if (text.Text != null)
        {
            writer.WriteString(text.Text);
        }
        writer.WriteEndElement();
    }
}
