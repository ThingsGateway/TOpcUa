using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis.CSharp;

namespace TOpcUa.Generators;

/// <summary>
/// 从同一冻结语义图生成 XML 字段、枚举和 Variant 分派，运行时不扫描 CLR 类型或推测编码编号。
/// </summary>
internal static class UaXmlProtocolEmitter
{
    /// <summary>
    /// 标准名称由现有声明图直接生成字符匹配，外来名称仍交给每条消息的词法目录。
    /// </summary>
    internal static string EmitKnownNames(ProtocolModel model)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal)
        {
            string.Empty, "xml", "xmlns", "xsi", "nil", "type", "Body", "Code", "Identifier",
            "NamespaceIndex", "Name", "Locale", "Text", "Matrix", "Dimensions", "Elements", "Value", "TypeId",
            "SourceTimestamp", "ServerTimestamp", "SourcePicoseconds", "ServerPicoseconds", "EncodingMask", "SwitchField",
            "SymbolicId", "NamespaceUri", "AdditionalInfo", "InnerStatusCode", "InnerDiagnosticInfo"
        };
        foreach (var name in UaProtocolGenerator.BuiltIns.Keys)
        {
            names.Add(name);
            names.Add("ListOf" + name);
        }
        if (model.DataTypeIds.ContainsKey("Decimal")) names.Add("Decimal");
        foreach (var type in model.Types)
        {
            names.Add(type.Name);
            foreach (var field in model.Fields(type)) names.Add(field.Name);
        }
        var builder = new StringBuilder("#nullable enable\nusing System;\n\nnamespace TOpcUa;\n\n")
            .Append("/// <summary>\n/// 当前协议声明的固定 XML 名称，不驻留消息中的未知内容。\n/// </summary>\n")
            .Append("internal static class UaXmlKnownNames\n{\n")
            .Append("    /// <summary>\n    /// 直接匹配词法器字符片段，返回标准文本的共享只读身份。\n    /// </summary>\n")
            .Append("    internal static string? Get(ReadOnlySpan<char> name) => name switch\n    {\n")
            .Append("        UaXmlNames.TypesNamespace => UaXmlNames.TypesNamespace,\n")
            .Append("        UaXmlNames.SchemaInstanceNamespace => UaXmlNames.SchemaInstanceNamespace,\n")
            .Append("        \"http://www.w3.org/XML/1998/namespace\" => \"http://www.w3.org/XML/1998/namespace\",\n")
            .Append("        \"http://www.w3.org/2000/xmlns/\" => \"http://www.w3.org/2000/xmlns/\",\n");
        foreach (var name in names)
        {
            var literal = SymbolDisplay.FormatLiteral(name, true);
            builder.Append("        ").Append(literal).Append(" => ").Append(literal).Append(",\n");
        }
        return builder.Append("        _ => null\n    };\n}\n").ToString();
    }

    /// <summary>
    /// 默认 XML 编码节点以具名常量发布，业务调用不需要在代码中填写标准编号。
    /// </summary>
    internal static string EmitEncodingIds(ProtocolModel model)
    {
        var builder = new StringBuilder("#nullable enable\nnamespace TOpcUa.Protocol;\n\n/// <summary>\n/// 冻结标准声明中的默认 XML 编码身份，不从 Binary 编号推测。\n/// </summary>\npublic static class UaXmlEncodingIds\n{\n");
        foreach (var type in model.Types.Where(static type => type.XmlId != 0))
            builder.Append("    /// <summary>\n    /// ").Append(type.Name).Append("的默认 XML 编码节点。\n    /// </summary>\n")
                .Append("    public static readonly UaNodeId ").Append(type.Name).Append(" = new(").Append(type.XmlId).Append("u);\n\n");
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 继承字段在编译期展开，根身份与字段命名空间均写入准确的静态调用。
    /// </summary>
    internal static string EmitProtocol(ProtocolModel model)
    {
        var builder = new StringBuilder("#nullable enable\nusing System;\nusing System.Globalization;\n\nnamespace TOpcUa.Protocol;\n\n/// <summary>\n/// 标准 XML 结构与消息的直接字段编码，不使用反射序列化。\n/// </summary>\npublic static class UaXmlProtocolCodec\n{\n");
        foreach (var type in model.Types)
        {
            var fields = model.Fields(type);
            var optional = fields.Where(static field => field.IsOptional).ToArray();
            var controlField = type.Kind == "Union" ? "SwitchField" : optional.Length != 0 ? "EncodingMask" : null;
            builder.Append("    /// <summary>\n    /// 编码").Append(type.Name).Append("，包装名称由声明字段决定，null 与空结构分别保留。\n    /// </summary>\n")
                .Append("    public static void Write").Append(type.Name).Append("(UaXmlWriter writer, string name, ").Append(type.Name)
                .Append(type.ValueRecord ? "? optional" : "? value")
                .Append(", string namespaceUri = UaXmlNames.TypesNamespace)\n    {\n        writer.StartElement(name, namespaceUri);\n        if (")
                .Append(type.ValueRecord ? "optional is not { } value" : "value == null").Append(") writer.WriteNull();\n        else\n        {\n");
            if (type.Kind == "Union") builder.Append("            writer.WriteUInt32(\"SwitchField\", 0);\n");
            if (optional.Length != 0)
                builder.Append("            writer.WriteUInt32(\"EncodingMask\", ").Append(UaProtocolGenerator.OptionalMaskExpression(fields)).Append(");\n");
            foreach (var field in fields)
            {
                var resolved = UaProtocolGenerator.Resolve(model, field.Type);
                var target = "value." + field.Name;
                if (field.IsOptional) builder.Append("            if (value.Has").Append(field.Name).Append(")\n            {\n");
                builder.Append("            ");
                if (field.IsArray)
                    builder.Append(field.UsesPublicPage ? "writer.WriteList(\"" : "writer.WriteArray(\"").Append(field.Name).Append("\", ").Append(target)
                        .Append(", static (writer, item) => ").Append(WriteExpression(model, resolved, resolved, "item")).Append(");\n");
                else
                    builder.Append(WriteExpression(model, resolved, field.Name, target)).Append(";\n");
                if (field.IsOptional) builder.Append("            }\n");
            }
            builder.Append("        }\n        writer.EndElement();\n    }\n\n")
                .Append("    /// <summary>\n    /// 解码").Append(type.Name).Append("，未知字段有界跳过，已知字段不能重复覆盖。\n    /// </summary>\n")
                .Append("    public static ").Append(type.Name).Append(" Read").Append(type.Name)
                .Append("(UaXmlReader reader, string name, string namespaceUri = UaXmlNames.TypesNamespace)\n    {\n")
                .Append("        reader.ClaimAllocation(").Append(24 + fields.Count * 8).Append(");\n        var value = new ").Append(type.Name)
                .Append("();\n        var present = reader.StartElement(name, namespaceUri);\n");
            for (var group = 0; group * 64 < fields.Count + (controlField == null ? 0 : 1); group++) builder.Append("        ulong seen").Append(group).Append(" = 0;\n");
            if (controlField != null) builder.Append("        uint control = 0;\n");
            builder.Append("        while (present && reader.HasElement)\n        {\n");
            if (controlField != null)
                builder.Append("            if (reader.HasName(\"").Append(controlField).Append("\"))\n            {\n                UaXmlReader.MarkField(ref seen")
                    .Append(fields.Count / 64).Append(", ").Append(fields.Count % 64).Append(");\n")
                    .Append("                control = reader.ReadUInt32(\"").Append(controlField).Append("\");\n            }\n");
            for (var index = 0; index < fields.Count; index++)
            {
                var field = fields[index];
                var resolved = UaProtocolGenerator.Resolve(model, field.Type);
                builder.Append(index == 0 && controlField == null ? "            if" : "            else if").Append(" (reader.HasName(\"").Append(field.Name).Append("\"))\n            {\n")
                    .Append("                UaXmlReader.MarkField(ref seen").Append(index / 64).Append(", ").Append(index % 64).Append(");\n                value.").Append(field.Name).Append(" = ");
                if (field.IsArray)
                    builder.Append("reader.ReadArray(\"").Append(field.Name).Append("\", static reader => ")
                        .Append(ReadExpression(model, resolved, resolved)).Append(");\n");
                else builder.Append(ReadExpression(model, resolved, field.Name)).Append(";\n");
                if (field.IsOptional) builder.Append("                value.Has").Append(field.Name).Append(" = true;\n");
                builder.Append("            }\n");
            }
            if (fields.Count != 0 || controlField != null) builder.Append("            else ");
            else builder.Append("            ");
            builder.Append("reader.SkipElement();\n        }\n        reader.EndElement();\n");
            if (type.Kind == "Union") builder.Append("        if (control != 0)\n            throw new UaException(UaStatusCodes.BadDecodingError, \"The standard Union root has no selectable branch.\");\n");
            if (optional.Length != 0)
            {
                if (optional.Length < sizeof(uint) * 8)
                    builder.Append("        if ((control >> ").Append(optional.Length).Append(") != 0)\n")
                        .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The XML optional mask contains unknown bits.\");\n");
                for (var index = 0; index < optional.Length; index++)
                    builder.Append("        if (value.Has").Append(optional[index].Name).Append(" != ((control & (1u << ").Append(index).Append(")) != 0))\n")
                        .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The XML optional mask conflicts with its fields.\");\n");
            }
            builder.Append("        return value;\n    }\n\n");
        }
        builder.Append("    /// <summary>\n    /// 根类型由准确模型和 Binary 身份同时确认，不接受伪造或未知消息。\n    /// </summary>\n")
            .Append("    public static void WriteMessage(UaXmlWriter writer, IUaEncodable value)\n    {\n        ArgumentNullException.ThrowIfNull(value);\n        switch (value.BinaryEncodingId)\n        {\n");
        foreach (var type in model.Types)
            builder.Append("            case ").Append(type.BinaryId).Append("u when value is ").Append(type.Name).Append(" typed").Append(type.Name)
                .Append(": Write").Append(type.Name).Append("(writer, \"").Append(type.Name).Append("\", typed").Append(type.Name).Append("); return;\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("            case UaDataTypeIds.Decimal when value is UaDecimal number: UaDecimalCodec.WriteXml(writer, number); return;\n");
        builder.Append("            default: throw new UaException(UaStatusCodes.BadEncodingError, \"The XML message type is not registered.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 根的完整 XML 名称决定唯一标准模型，未知名称与错误命名空间不能冒充服务成功。\n    /// </summary>\n")
            .Append("    public static IUaEncodable ReadMessage(UaXmlReader reader)\n    {\n        if (reader.NamespaceUri != UaXmlNames.TypesNamespace)\n")
            .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The XML message namespace is not registered.\");\n        return reader.ElementName switch\n        {\n");
        foreach (var type in model.Types)
            builder.Append("            \"").Append(type.Name).Append("\" => Read").Append(type.Name).Append("(reader, \"").Append(type.Name).Append("\"),\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("            \"Decimal\" => UaDecimalCodec.ReadXml(reader),\n");
        builder.Append("            _ => throw new UaException(UaStatusCodes.BadDecodingError, \"The XML message type is not registered.\")\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// XML 编码节点来自冻结声明，不假设与 Binary 编号相邻。\n    /// </summary>\n")
            .Append("    internal static uint XmlEncodingForBinary(uint binaryId) => binaryId switch\n    {\n");
        foreach (var type in model.Types.Where(static type => type.XmlId != 0))
            builder.Append("        ").Append(type.BinaryId).Append("u => ").Append(type.XmlId).Append("u,\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("        UaDataTypeIds.Decimal => UaDataTypeIds.Decimal,\n");
        builder.Append("        _ => 0\n    };\n\n")
            .Append("    /// <summary>\n    /// XML 编码节点独立映射到数据类型，地址空间声明校验不能误用 Binary 编号表。\n    /// </summary>\n")
            .Append("    public static uint DataTypeForXmlEncoding(uint xmlId) => xmlId switch\n    {\n");
        foreach (var type in model.Types.Where(static type => type.XmlId != 0))
            builder.Append("        ").Append(type.XmlId).Append("u => ").Append(type.DataTypeId).Append("u,\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("        UaDataTypeIds.Decimal => UaDataTypeIds.Decimal,\n");
        builder.Append("        _ => 0\n    };\n\n")
            .Append("    /// <summary>\n    /// 已知 XML 扩展正文使用准确根名称解码，未知节点交给外层保留原文。\n    /// </summary>\n")
            .Append("    internal static IUaEncodable? ReadExtensionBody(UaXmlReader reader, uint xmlId) => xmlId switch\n    {\n");
        foreach (var type in model.Types.Where(static type => type.XmlId != 0))
            builder.Append("        ").Append(type.XmlId).Append("u => Read").Append(type.Name).Append("(reader, \"").Append(type.Name).Append("\"),\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("        UaDataTypeIds.Decimal => UaDecimalCodec.ReadXml(reader),\n");
        builder.Append("        _ => null\n    };\n");
        foreach (var enumeration in model.Enums.Values)
        {
            var clr = UaProtocolGenerator.BuiltIns[enumeration.Storage].ClrType;
            builder.Append("\n    /// <summary>\n    /// 枚举").Append(enumeration.Name).Append("使用声明符号和完整整数宽度，未知值只写数值。\n    /// </summary>\n")
                .Append("    private static void WriteEnum").Append(enumeration.Name).Append("(UaXmlWriter writer, string name, ").Append(enumeration.Name).Append(" value)\n    {\n")
                .Append("        writer.WriteEnumeration(name, ((").Append(clr).Append(")value).ToString(CultureInfo.InvariantCulture), value switch\n        {\n");
            foreach (var member in enumeration.Values.GroupBy(static value => value.Number).Select(static group => group.First()))
                builder.Append("            ").Append(enumeration.Name).Append('.').Append(member.Name).Append(" => \"").Append(member.Name).Append("\",\n");
            builder.Append("            _ => null\n        });\n    }\n\n")
                .Append("    /// <summary>\n    /// 枚举").Append(enumeration.Name).Append("先去掉符号提示，再按准确整数宽度拒绝溢出。\n    /// </summary>\n")
                .Append("    private static ").Append(enumeration.Name).Append(" ReadEnum").Append(enumeration.Name).Append("(UaXmlReader reader, string name)\n    {\n        try\n        {\n")
                .Append("            return (").Append(enumeration.Name).Append(')').Append(clr).Append(".Parse(reader.ReadEnumeration(name), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);\n")
                .Append("        }\n        catch (Exception exception) when (exception is FormatException or OverflowException)\n        {\n")
                .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The XML enumeration is invalid or exceeds its declared width.\", exception);\n        }\n    }\n");
        }
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 内置值的标量、数组与 Matrix.Elements 从同一表静态分派，数组委托均不捕获上下文。
    /// </summary>
    internal static string EmitVariants()
    {
        var builder = new StringBuilder("#nullable enable\nusing System;\nusing System.Globalization;\n\nnamespace TOpcUa;\n\n/// <summary>\n/// XML Variant 的准确存储及字段分派由标准内置表生成。\n/// </summary>\ninternal static class UaXmlVariantCodec\n{\n")
            .Append("    /// <summary>\n    /// 编码前验证存储和矩阵形状，维度与展平数组共同保留。\n    /// </summary>\n")
            .Append("    internal static void Write(UaXmlWriter writer, UaVariant value)\n    {\n")
            .Append("        if (!UaVariantCodec.HasValidStorage(value) || value.Type == UaBuiltInType.DiagnosticInfo || value.Type == UaBuiltInType.Variant && !value.IsArray)\n")
            .Append("            throw new UaException(UaStatusCodes.BadEncodingError, \"The value is not a valid XML Variant.\");\n")
            .Append("        if (value.Dimensions != null)\n        {\n            try { UaBinaryWriter.ValidateDimensions(value); }\n")
            .Append("            catch (UaException exception) { throw new UaException(UaStatusCodes.BadEncodingError, \"The XML matrix dimensions are invalid.\", exception); }\n")
            .Append("            writer.StartElement(\"Matrix\");\n            writer.WriteArray(\"Dimensions\", value.Dimensions, static (writer, item) => writer.WriteInt32(\"Int32\", item));\n")
            .Append("            WriteBody(writer, value, \"Elements\");\n            writer.EndElement();\n        }\n        else WriteBody(writer, value);\n    }\n\n")
            .Append("    /// <summary>\n    /// 静态标量使用无装箱访问器，数组元素不会使用运行时 CLR 枚举。\n    /// </summary>\n")
            .Append("    private static void WriteBody(UaXmlWriter writer, UaVariant value, string? arrayName = null)\n    {\n        switch (value.Type)\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n                if (value.IsArray) writer.WriteArray(arrayName ?? \"ListOf").Append(item.Key)
                .Append("\", (").Append(item.Value.ClrType).Append("[]?)value.Value, static (writer, item) => writer.Write").Append(item.Key)
                .Append("(\"").Append(item.Key).Append("\", item));\n                else writer.Write").Append(item.Key).Append("(\"").Append(item.Key).Append("\", ")
                .Append(UaProtocolGenerator.IsInlineScalar(item.Key) || item.Key == "NodeId" ? "value.Get" + item.Key + "()" : "(" + item.Value.ClrType + ")value.Value!")
                .Append(");\n                return;\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadEncodingError, \"The XML Variant type is invalid.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// Value 的具体元素同时决定内置类型和数组形状，不能用文本内容猜测类型。\n    /// </summary>\n")
            .Append("    internal static UaVariant Read(UaXmlReader reader)\n    {\n        if (reader.NamespaceUri != UaXmlNames.TypesNamespace)\n")
            .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The XML Variant type namespace is invalid.\");\n        return reader.ElementName switch\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            if (item.Key is "DiagnosticInfo" or "Variant") continue;
            builder.Append("            \"").Append(item.Key).Append("\" => ")
                .Append(UaProtocolGenerator.IsInlineScalar(item.Key) ? "UaVariant.From" + item.Key + "(" : "new UaVariant(UaBuiltInType." + item.Key + ", ")
                .Append("reader.Read").Append(item.Key).Append("(\"").Append(item.Key).Append("\")),\n");
        }
        foreach (var item in UaProtocolGenerator.BuiltIns.Where(static item => item.Key != "DiagnosticInfo"))
            builder.Append("            \"ListOf").Append(item.Key).Append("\" => new UaVariant(UaBuiltInType.").Append(item.Key)
                .Append(", reader.ReadArray(\"ListOf").Append(item.Key).Append("\", static reader => reader.Read").Append(item.Key).Append("(\"").Append(item.Key).Append("\")), true),\n");
        builder.Append("            _ => throw new UaException(UaStatusCodes.BadDecodingError, \"The XML Variant type is invalid.\")\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// Matrix.Elements 已进入包装，首元素确定静态数组读取器，后续每项仍校验同一完整名称。\n    /// </summary>\n")
            .Append("    internal static UaVariant ReadArrayContents(UaXmlReader reader, string elementName)\n    {\n        if (reader.NamespaceUri != UaXmlNames.TypesNamespace)\n")
            .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The XML matrix element namespace is invalid.\");\n        return elementName switch\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns.Where(static item => item.Key != "DiagnosticInfo"))
            builder.Append("            \"").Append(item.Key).Append("\" => new UaVariant(UaBuiltInType.").Append(item.Key)
                .Append(", reader.ReadArrayContents(static reader => reader.Read").Append(item.Key).Append("(\"").Append(item.Key).Append("\")), true),\n");
        builder.Append("            _ => throw new UaException(UaStatusCodes.BadDecodingError, \"The XML matrix element type is invalid.\")\n        };\n    }\n");
        AppendFields(builder);
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 动态目录也使用编译期生成的准确内置字段分派，数组和矩阵保留真实 CLR 元素存储。
    /// </summary>
    private static void AppendFields(StringBuilder builder)
    {
        builder.Append("\n    /// <summary>\n    /// 根据声明存储直接写入命名业务字段，枚举符号来自固定描述器。\n    /// </summary>\n")
            .Append("    internal static void WriteField(UaXmlWriter writer, string name, object? value, UaBuiltInType storage, bool isArray, int rank, string namespaceUri, UaTypeDescriptor? enumeration = null)\n    {\n")
            .Append("        if (rank > 1 || isArray)\n        {\n            var elementName = enumeration?.Name ?? storage.ToString();\n            var elementNamespace = enumeration?.XmlNamespaceUri ?? UaXmlNames.TypesNamespace;\n            var elementType = enumeration;\n")
            .Append("            switch (storage)\n            {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            var key = item.Key;
            var clr = item.Value.ClrType;
            builder.Append("                case UaBuiltInType.").Append(key).Append(":\n")
                .Append("                    if (rank > 1) writer.WriteMatrix<").Append(clr).Append(">(name, (UaMatrix?)value, rank, (writer, item) => WriteField")
                .Append(key).Append("(writer, elementName, item, elementNamespace, elementType), namespaceUri);\n")
                .Append("                    else writer.WriteArray(name, (").Append(clr).Append("[]?)value, (writer, item) => WriteField")
                .Append(key).Append("(writer, elementName, item, elementNamespace, elementType), namespaceUri);\n                    return;\n");
        }
        builder.Append("                default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"The XML field storage is invalid.\");\n            }\n        }\n        switch (storage)\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(": WriteField").Append(item.Key)
                .Append("(writer, name, (").Append(item.Value.ClrType).Append(")value!, namespaceUri, enumeration); return;\n");
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"The XML field storage is invalid.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 声明类型决定数组和矩阵元素，不从首元素文本推测 CLR 类型。\n    /// </summary>\n")
            .Append("    internal static object? ReadField(UaXmlReader reader, string name, UaBuiltInType storage, bool isArray, int rank, string namespaceUri, UaTypeDescriptor? enumeration = null)\n    {\n")
            .Append("        if (rank > 1 || isArray)\n        {\n            var elementName = enumeration?.Name ?? storage.ToString();\n            var elementNamespace = enumeration?.XmlNamespaceUri ?? UaXmlNames.TypesNamespace;\n            var elementType = enumeration;\n")
            .Append("            return storage switch\n            {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            builder.Append("                UaBuiltInType.").Append(item.Key).Append(" => rank > 1 ? reader.ReadMatrix<").Append(item.Value.ClrType)
                .Append(">(name, rank, reader => ReadField").Append(item.Key).Append("(reader, elementName, elementNamespace, elementType), namespaceUri)\n")
                .Append("                    : reader.ReadArray(name, reader => ReadField").Append(item.Key)
                .Append("(reader, elementName, elementNamespace, elementType), namespaceUri),\n");
        }
        builder.Append("                _ => throw new UaException(UaStatusCodes.BadTypeMismatch, \"The XML field storage is invalid.\")\n            };\n        }\n        return storage switch\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
            builder.Append("            UaBuiltInType.").Append(item.Key).Append(" => (object?)ReadField").Append(item.Key)
                .Append("(reader, name, namespaceUri, enumeration),\n");
        builder.Append("            _ => throw new UaException(UaStatusCodes.BadTypeMismatch, \"The XML field storage is invalid.\")\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 全宽整数以 decimal 精确比较枚举元数据，不把 UInt64 最高位截断为有符号值。\n    /// </summary>\n")
            .Append("    private static string? EnumSymbol(UaTypeDescriptor descriptor, decimal value)\n    {\n")
            .Append("        foreach (var member in descriptor.EnumMembers) if (member.Value == value) return member.Name;\n        return null;\n    }\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            var numeric = item.Key is "SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64";
            builder.Append("\n    /// <summary>\n    /// ").Append(item.Key).Append(" 字段使用准确内置 XML 方法，整数枚举保留符号提示。\n    /// </summary>\n")
                .Append("    private static void WriteField").Append(item.Key).Append("(UaXmlWriter writer, string name, ").Append(item.Value.ClrType)
                .Append(" value, string namespaceUri, UaTypeDescriptor? enumeration)\n    {\n");
            if (numeric)
                builder.Append("        if (enumeration != null) { writer.WriteEnumeration(name, value.ToString(CultureInfo.InvariantCulture), EnumSymbol(enumeration, value), namespaceUri); return; }\n");
            builder.Append("        writer.Write").Append(item.Key).Append("(name, value, namespaceUri);\n    }\n\n")
                .Append("    /// <summary>\n    /// ").Append(item.Key).Append(" 字段及枚举数字按完整存储宽度读取，非法词法不能成为默认值。\n    /// </summary>\n")
                .Append("    private static ").Append(item.Value.ClrType).Append(" ReadField").Append(item.Key)
                .Append("(UaXmlReader reader, string name, string namespaceUri, UaTypeDescriptor? enumeration)\n    {\n");
            if (numeric)
                builder.Append("        if (enumeration != null)\n        {\n            try { return global::System.Xml.XmlConvert.To").Append(item.Key)
                    .Append("(reader.ReadEnumeration(name, namespaceUri)); }\n            catch (Exception exception) when (exception is FormatException or OverflowException)\n")
                    .Append("            { throw new UaException(UaStatusCodes.BadDecodingError, \"The XML enumeration exceeds its declared storage.\", exception); }\n        }\n");
            builder.Append("        return reader.Read").Append(item.Key).Append("(name, namespaceUri);\n    }\n");
        }
    }

    /// <summary>
    /// 内置、枚举及结构分别生成直接调用，XML 不复用 Binary 的别名后缀。
    /// </summary>
    private static string WriteExpression(ProtocolModel model, string type, string name, string value) =>
        UaProtocolGenerator.BuiltIns.ContainsKey(type) ? "writer.Write" + type + "(\"" + name + "\", " + value + ")"
        : model.Enums.ContainsKey(type) ? "WriteEnum" + type + "(writer, \"" + name + "\", " + value + ")"
        : "Write" + type + "(writer, \"" + name + "\", " + value + ")";

    /// <summary>
    /// 字段名称与声明类型一起固定，结构数组元素保持其声明根名称。
    /// </summary>
    private static string ReadExpression(ProtocolModel model, string type, string name) =>
        UaProtocolGenerator.BuiltIns.ContainsKey(type) ? "reader.Read" + type + "(\"" + name + "\")"
        : model.Enums.ContainsKey(type) ? "ReadEnum" + type + "(reader, \"" + name + "\")"
        : "Read" + type + "(reader, \"" + name + "\")";
}
