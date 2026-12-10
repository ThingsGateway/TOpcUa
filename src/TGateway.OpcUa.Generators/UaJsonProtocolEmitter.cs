using System;
using System.Linq;
using System.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>
/// 从同一标准声明发射现代JSON结构、服务和内置Variant分派，不从运行时类型反射创建codec。
/// </summary>
internal static class UaJsonProtocolEmitter
{
    /// <summary>
    /// 所有声明和父链已经通过协议图验证，字段名与DataType身份直接固定到生成代码。
    /// </summary>
    internal static string EmitProtocol(ProtocolModel model)
    {
        var builder = new StringBuilder("#nullable enable\nusing System;\nusing TGateway.OpcUa;\nnamespace TGateway.OpcUa.Protocol;\n\n")
            .Append("/// <summary>\n/// 标准结构的源生成UA JSON编解码与数据类型分派，模式由同一写入器传递。\n/// </summary>\npublic static class UaJsonProtocolCodec\n{\n");
        foreach (var type in model.Types)
        {
            var fields = model.Fields(type);
            var optional = fields.Where(field => field.IsOptional).ToArray();
            builder.Append("    /// <summary>\n    /// 编码").Append(type.Name).Append("，普通默认字段使用写入器选项，抽象边界可强制保留身份。\n    /// </summary>\n")
                .Append("    public static void Write").Append(type.Name).Append("(UaJsonWriter writer, ").Append(type.Name)
                .Append(type.ValueRecord ? "? optional" : "? value").Append(", bool includeTypeId = false").Append(type.Kind == "Request" ? ", RequestHeader? requestHeader = null" : string.Empty)
                .Append(")\n    {\n        if (").Append(type.ValueRecord ? "optional is not { } value" : "value == null")
                .Append(")\n        {\n            writer.WriteNull();\n            return;\n        }\n")
                .Append("        writer.StartObject();\n        if (includeTypeId)\n        {\n            writer.WriteProperty(\"UaTypeId\");\n            writer.WriteNodeId(new UaNodeId(")
                .Append(type.DataTypeId).Append("u));\n        }\n");
            if (type.Kind == "Union")
                builder.Append("        if (!writer.Options.IgnoreUnionSwitchField && !writer.Options.SuppressArtifacts)\n")
                    .Append("        {\n            writer.WriteProperty(\"SwitchField\");\n            writer.WriteUInt32(0);\n        }\n");
            if (optional.Length != 0)
                builder.Append("        var presence = ").Append(UaProtocolGenerator.OptionalMaskExpression(fields)).Append(";\n")
                    .Append("        if (!writer.Options.IgnoreOptionalFieldEncodingMask && !writer.Options.SuppressArtifacts && (presence != 0 || !writer.Options.IgnoreDefaultValues))\n")
                    .Append("        {\n            writer.WriteProperty(\"EncodingMask\");\n            writer.WriteUInt32(presence);\n        }\n");
            for (var index = 0; index < fields.Count; index++)
            {
                var field = fields[index];
                var resolved = UaProtocolGenerator.Resolve(model, field.Type);
                var expression = type.Kind == "Request" && field.Name == "RequestHeader" ? "(requestHeader ?? value.RequestHeader)" : "value." + field.Name;
                if (field.IsArray)
                {
                    builder.Append("        if (").Append(field.IsOptional ? "value.Has" + field.Name : WriteCondition(resolved, expression, true)).Append(")\n        {\n")
                        .Append("            writer.WriteProperty(\"").Append(field.Name).Append("\");\n            if (").Append(expression)
                        .Append(" is { } array").Append(index).Append(")\n            {\n                writer.StartArray(array").Append(index).Append(".Length);\n")
                        .Append("                foreach (var element in array").Append(index).Append(")\n                {\n                    ")
                        .Append(WriteExpression(model, resolved, "element")).Append("\n                }\n                writer.EndArray();\n            }\n            else writer.WriteNull();\n        }\n");
                }
                else
                {
                    builder.Append("        if (").Append(field.IsOptional ? "value.Has" + field.Name : WriteCondition(model.Enums.ContainsKey(resolved) ? "Int32" : resolved, expression)).Append(")\n        {\n")
                        .Append("            writer.WriteProperty(\"").Append(field.Name).Append("\");\n            ")
                        .Append(WriteExpression(model, resolved, expression)).Append("\n        }\n");
                }
            }
            builder.Append("        writer.EndObject();\n    }\n\n")
                .Append("    /// <summary>\n    /// 解码").Append(type.Name).Append("，任意字段顺序、未知字段跳过与已知字段唯一性均由静态路径处理。\n    /// </summary>\n")
                .Append("    public static ").Append(type.Name).Append(" Read").Append(type.Name).Append("(ref UaJsonReader reader)\n    {\n")
                .Append("        reader.ClaimAllocation(").Append(16 + fields.Count * 8).Append(");\n        var value = new ").Append(type.Name)
                .Append("();\n        if (reader.TryReadNull())\n            return value;\n        reader.StartObject();\n");
            for (var group = 0; group * 64 < fields.Count; group++)
                builder.Append("        ulong seen").Append(group).Append(" = 0;\n");
            builder.Append("        ulong headerSeen = 0;\n");
            if (optional.Length != 0) builder.Append("        uint? control = null;\n");
            builder.Append("        while (reader.HasProperty)\n        {\n            if (reader.PropertyEquals(\"UaTypeId\"u8))\n            {\n                UaJsonReader.MarkField(ref headerSeen, 0);\n                reader.ReadPropertyValue();\n                if (reader.ReadNodeId() != new UaNodeId(")
                .Append(type.DataTypeId).Append("u))\n                    throw new UaException(UaStatusCodes.BadTypeMismatch, \"The JSON data type does not match its standard model.\");\n            }\n");
            if (optional.Length != 0)
                builder.Append("            else if (reader.PropertyEquals(\"EncodingMask\"u8))\n            {\n")
                    .Append("                UaJsonReader.MarkField(ref headerSeen, 1);\n                reader.ReadPropertyValue();\n                control = reader.ReadUInt32();\n            }\n");
            if (type.Kind == "Union")
                builder.Append("            else if (reader.PropertyEquals(\"SwitchField\"u8))\n            {\n")
                    .Append("                UaJsonReader.MarkField(ref headerSeen, 1);\n                reader.ReadPropertyValue();\n")
                    .Append("                if (reader.ReadUInt32() != 0)\n                    throw new UaException(UaStatusCodes.BadDecodingError, \"The standard Union root has no selectable branch.\");\n            }\n");
            for (var index = 0; index < fields.Count; index++)
            {
                var field = fields[index];
                var resolved = UaProtocolGenerator.Resolve(model, field.Type);
                builder.Append("            else if (").Append("reader.PropertyEquals(\"").Append(field.Name)
                    .Append("\"u8))\n            {\n                UaJsonReader.MarkField(ref seen").Append(index / 64).Append(", ").Append(index % 64)
                    .Append(");\n                reader.ReadPropertyValue();\n");
                if (field.IsOptional) builder.Append("                value.Has").Append(field.Name).Append(" = true;\n");
                if (field.IsArray)
                {
                    var clr = UaProtocolGenerator.ClrType(model, resolved);
                    builder.Append("                var length = reader.ReadArrayLength(global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(clr)
                        .Append(">());\n                if (length >= 0)\n                {\n                    ").Append(clr).Append("[] array = ")
                        .Append(UaProtocolGenerator.ArrayCreation(clr, "length")).Append(";\n                    for (var index = 0; index < length; index++)\n                        array[index] = ")
                        .Append(ReadExpression(model, resolved)).Append(";\n                    reader.EndArray();\n                    value.").Append(field.Name)
                        .Append(" = array;\n                }\n");
                }
                else
                    builder.Append("                value.").Append(field.Name).Append(" = ").Append(ReadExpression(model, resolved)).Append(";\n");
                builder.Append("            }\n");
            }
            builder.Append("            else\n                reader.SkipProperty();\n")
                .Append("        }\n        reader.EndObject();\n");
            if (optional.Length != 0)
            {
                builder.Append("        if (control.HasValue)\n        {\n");
                if (optional.Length < sizeof(uint) * 8)
                    builder.Append("            if ((control.Value >> ").Append(optional.Length).Append(") != 0)\n")
                        .Append("                throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON optional mask contains unknown bits.\");\n");
                for (var index = 0; index < optional.Length; index++)
                {
                    var has = "value.Has" + optional[index].Name;
                    var bit = "(control.Value & (1u << " + index + ")) != 0";
                    builder.Append("            if (").Append(has).Append(" && !(").Append(bit).Append("))\n")
                        .Append("                throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON optional mask conflicts with its fields.\");\n")
                        .Append("            ").Append(has).Append(" = ").Append(bit).Append(";\n");
                }
                builder.Append("        }\n");
            }
            builder.Append("        return value;\n    }\n\n");
        }
        builder.Append("    /// <summary>\n    /// 消息类型与实际模型必须同时匹配；类型身份与正文位于同一个JSON对象。\n    /// </summary>\n")
            .Append("    public static void WriteMessage(UaJsonWriter writer, IUaEncodable value, bool? includeTypeId = null)\n    {\n        ArgumentNullException.ThrowIfNull(value);\n        switch (value.BinaryEncodingId)\n        {\n");
        foreach (var type in model.Types)
            builder.Append("            case ").Append(type.BinaryId).Append("u when value is ").Append(type.Name).Append(" typed").Append(type.Name)
                .Append(": Write").Append(type.Name).Append("(writer, typed").Append(type.Name).Append(", includeTypeId ?? !writer.Options.SuppressArtifacts); return;\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("            case UaDataTypeIds.Decimal when value is UaDecimal number: UaDecimalCodec.WriteJson(writer, number, includeTypeId ?? !writer.Options.SuppressArtifacts); return;\n");
        builder.Append("            default: throw new UaException(UaStatusCodes.BadEncodingError, \"The JSON message type is not registered.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 使用独占认证和关联头输出服务请求，不能回写调用方共享模型。\n    /// </summary>\n")
            .Append("    public static void WriteRequest(UaJsonWriter writer, IUaServiceRequest request, RequestHeader requestHeader, bool includeTypeId = true)\n    {\n")
            .Append("        ArgumentNullException.ThrowIfNull(request);\n        ArgumentNullException.ThrowIfNull(requestHeader);\n        switch (request.BinaryEncodingId)\n        {\n");
        foreach (var type in model.Types.Where(type => type.Kind == "Request"))
            builder.Append("            case ").Append(type.BinaryId).Append("u when request is ").Append(type.Name).Append(" typed").Append(type.Name)
                .Append(": Write").Append(type.Name).Append("(writer, typed").Append(type.Name).Append(", includeTypeId, requestHeader); return;\n");
        builder.Append("            default: throw new UaException(UaStatusCodes.BadEncodingError, \"The JSON service request type is not registered.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 数据类型身份决定唯一静态模型，未知类型返回null供外层保留正文。\n    /// </summary>\n")
            .Append("    public static IUaEncodable? ReadBody(ref UaJsonReader reader, uint dataTypeId)\n    {\n        return dataTypeId switch\n        {\n");
        foreach (var type in model.Types)
            builder.Append("            ").Append(type.DataTypeId).Append("u => Read").Append(type.Name).Append("(ref reader),\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("            UaDataTypeIds.Decimal => UaDecimalCodec.ReadJson(ref reader),\n");
        builder.Append("            _ => null\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 将已知JSON数据类型恢复为Binary编码身份，未知厂商身份不改写。\n    /// </summary>\n")
            .Append("    internal static uint BinaryEncodingForDataType(uint dataTypeId) => dataTypeId switch\n    {\n");
        foreach (var type in model.Types)
            builder.Append("        ").Append(type.DataTypeId).Append("u => ").Append(type.BinaryId).Append("u,\n");
        if (model.DataTypeIds.ContainsKey("Decimal"))
            builder.Append("        UaDataTypeIds.Decimal => UaDataTypeIds.Decimal,\n");
        builder.Append("        _ => 0\n    };\n");
        foreach (var enumeration in model.Enums.Values)
        {
            var storage = enumeration.Storage;
            var clr = UaProtocolGenerator.BuiltIns[storage].ClrType;
            var unsigned = storage is "Byte" or "UInt16" or "UInt32" or "UInt64";
            builder.Append("\n    /// <summary>\n    /// 枚举").Append(enumeration.Name).Append("读取完整线宽，未知成员数值仍保留。\n    /// </summary>\n")
                .Append("    private static ").Append(enumeration.Name).Append(" ReadEnum").Append(enumeration.Name).Append("(ref UaJsonReader reader)\n    {\n")
                .Append("        var number = reader.Read").Append(unsigned ? "UnsignedEnumeration" : "Enumeration").Append("();\n");
            if (storage is not ("Int64" or "UInt64"))
                builder.Append("        if (number < ").Append(clr).Append(".MinValue || number > ")
                    .Append(clr).Append(".MaxValue)\n            throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON enumeration exceeds its declared width.\");\n");
            builder.Append("        return (").Append(enumeration.Name).Append(")number;\n    }\n");
            builder.Append("\n    /// <summary>\n    /// 枚举").Append(enumeration.Name).Append("的符号直接来自声明，未知组合仅保留数值。\n    /// </summary>\n")
                .Append("    private static void WriteEnum").Append(enumeration.Name).Append("(UaJsonWriter writer, ").Append(enumeration.Name)
                .Append(" value)\n    {\n        writer.Write").Append(unsigned ? "UnsignedEnumeration((ulong)" : "Enumeration((long)")
                .Append("value, writer.Options.EnumerationAsNumber ? null : value switch\n        {\n");
            foreach (var member in enumeration.Values.GroupBy(value => value.Number).Select(group => group.First()))
                builder.Append("            ").Append(enumeration.Name).Append('.').Append(member.Name).Append(" => \"").Append(member.Name).Append("\",\n");
            builder.Append("            _ => null\n        }, ").Append(storage is "Int64" or "UInt64" ? "true" : "false").Append(");\n    }\n");
        }
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 从同一内置表生成标量与数组JSON路径；数值使用无装箱工厂，数组使用准确CLR元素类型。
    /// </summary>
    internal static string EmitVariants()
    {
        var builder = new StringBuilder("#nullable enable\nusing System;\nnamespace TGateway.OpcUa;\n\n")
            .Append("/// <summary>\n/// JSON Variant的静态内置类型分派，不调用Array.GetValue或反射序列化。\n/// </summary>\ninternal static class UaJsonVariantCodec\n{\n")
            .Append("    /// <summary>\n    /// 写入已校验类型的标量或数组正文，数组null归一为空数组。\n    /// </summary>\n")
            .Append("    internal static void WriteBody(UaJsonWriter writer, UaVariant value)\n    {\n        switch (value.Type)\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n                if (value.IsArray)\n                {\n")
                .Append("                    var array = (").Append(item.Value.ClrType).Append("[]?)value.Value;\n                    writer.StartArray(array?.Length ?? 0);\n")
                .Append("                    if (array != null)\n                        foreach (var element in array)\n                            writer.Write")
                .Append(item.Key).Append("(element);\n                    writer.EndArray();\n                }\n                else\n                {\n");
            builder.Append("                    writer.Write").Append(item.Key).Append('(')
                    .Append(UaProtocolGenerator.IsInlineScalar(item.Key) || item.Key == "NodeId" ? "value.Get" + item.Key + "()" : "(" + item.Value.ClrType + ")value.Value!")
                    .Append(");\n");
            builder.Append("                }\n                return;\n            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadEncodingError, \"The JSON variant type is invalid.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 按UaType读取独占标量或准确元素数组，所有分配沿用调用方共享预算。\n    /// </summary>\n")
            .Append("    internal static UaVariant ReadBody(ref UaJsonReader reader, UaBuiltInType type, bool? isArray = null)\n    {\n        switch (type)\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            builder.Append("            case UaBuiltInType.").Append(item.Key).Append(":\n            {\n                if (!(isArray ?? reader.IsArray))\n                    return ")
                .Append(UaProtocolGenerator.IsInlineScalar(item.Key) ? "UaVariant.From" + item.Key + "(" : "new UaVariant(type, ")
                .Append("reader.Read").Append(item.Key).Append("());\n")
                .Append("                var length = reader.ReadArrayLength(global::System.Runtime.CompilerServices.Unsafe.SizeOf<").Append(item.Value.ClrType).Append(">());\n")
                .Append("                if (length < 0) return new UaVariant(type, null, true);\n")
                .Append("                ").Append(item.Value.ClrType).Append("[] array = ").Append(UaProtocolGenerator.ArrayCreation(item.Value.ClrType, "length")).Append(";\n")
                .Append("                for (var index = 0; index < length; index++)\n                    array[index] = reader.Read").Append(item.Key)
                .Append("();\n                reader.EndArray();\n                return new UaVariant(type, array, true);\n            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON variant type is invalid.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 动态业务结构的缺省标量保留准确CLR存储，数组和引用字段以null恢复省略值。\n    /// </summary>\n")
            .Append("    internal static object? DefaultValue(UaBuiltInType type, bool isArray)\n    {\n        if (isArray) return null;\n        return type switch\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
            builder.Append("            UaBuiltInType.").Append(item.Key).Append(" => default(").Append(item.Value.ClrType).Append("),\n");
        builder.Append("            _ => null\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 动态字段与静态字段使用相同Compact省略条件，不改变可选字段的存在位。\n    /// </summary>\n")
            .Append("    internal static bool IsDefault(UaBuiltInType type, object? value, bool isArray)\n    {\n        if (value == null) return true;\n")
            .Append("        if (isArray) return false;\n        return type switch\n        {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            var clr = item.Value.ClrType.TrimEnd('?');
            builder.Append("            UaBuiltInType.").Append(item.Key).Append(" when value is ").Append(clr)
                .Append(" typed => !(").Append(NonDefault(item.Key, "typed")).Append("),\n");
        }
        builder.Append("            _ => false\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 空引用与协议空身份使用同一null省略规则，数值零只由默认值选项控制。\n    /// </summary>\n")
            .Append("    internal static bool IsNull(UaBuiltInType type, object? value, bool isArray)\n    {\n        if (value == null) return true;\n        if (isArray) return false;\n        return type switch\n        {\n");
        foreach (var type in new[] { "NodeId", "ExpandedNodeId", "QualifiedName", "LocalizedText", "ExtensionObject", "Variant", "DataValue" })
        {
            var clr = UaProtocolGenerator.BuiltIns[type].ClrType;
            builder.Append("            UaBuiltInType.").Append(type).Append(" when value is ").Append(clr)
                .Append(" typed => !(").Append(NonDefault(type, "typed")).Append("),\n");
        }
        builder.Append("            _ => false\n        };\n    }\n\n")
            .Append("    /// <summary>\n    /// 动态枚举按准确线存储直接分派，符号查找只在需要名称提示时执行。\n    /// </summary>\n")
            .Append("    internal static void WriteEnumerationBody(UaJsonWriter writer, UaVariant value, UaTypeDescriptor descriptor)\n    {\n")
            .Append("        if (writer.Options.EnumerationAsNumber) { WriteBody(writer, value); return; }\n        switch (value.Type)\n        {\n");
        foreach (var type in new[] { "SByte", "Byte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64" })
        {
            var clr = UaProtocolGenerator.BuiltIns[type].ClrType;
            var unsigned = type is "Byte" or "UInt16" or "UInt32" or "UInt64";
            var suffix = unsigned ? "UnsignedEnumeration" : "Enumeration";
            var wide = type is "Int64" or "UInt64" ? "true" : "false";
            var symbol = type == "UInt64" ? "number <= long.MaxValue ? FindEnumerationSymbol(descriptor, (long)number) : null"
                : "FindEnumerationSymbol(descriptor, (long)number)";
            builder.Append("            case UaBuiltInType.").Append(type).Append(":\n            {\n                if (!value.IsArray)\n                {\n")
                .Append("                    var number = value.Get").Append(type).Append("();\n                    writer.Write").Append(suffix)
                .Append("(number, ").Append(symbol).Append(", ").Append(wide).Append(");\n                    return;\n                }\n")
                .Append("                var values = (").Append(clr).Append("[]?)value.Value;\n                if (values == null) { writer.WriteNull(); return; }\n")
                .Append("                writer.StartArray(values.Length);\n                foreach (var number in values)\n                    writer.Write")
                .Append(suffix).Append("(number, ").Append(symbol).Append(", ").Append(wide)
                .Append(");\n                writer.EndArray();\n                return;\n            }\n");
        }
        builder.Append("            default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"The JSON enumeration storage is invalid.\");\n        }\n    }\n\n")
            .Append("    /// <summary>\n    /// 枚举元数据按声明顺序选择首个名称，未知值及无精确名称的位组合不推测符号。\n    /// </summary>\n")
            .Append("    private static string? FindEnumerationSymbol(UaTypeDescriptor descriptor, long value)\n    {\n")
            .Append("        for (var index = 0; index < descriptor.EnumMembers.Count; index++)\n            if (descriptor.EnumMembers[index].Value == value)\n                return descriptor.EnumMembers[index].Name;\n        return null;\n    }\n\n")
            .Append("    /// <summary>\n    /// 动态枚举与枚举数组读取完整声明宽度，名称提示、未知值和无符号最高位均保留。\n    /// </summary>\n")
            .Append("    internal static UaVariant ReadEnumerationBody(ref UaJsonReader reader, UaBuiltInType type, bool isArray)\n    {\n        try\n        {\n            switch (type)\n            {\n");
        foreach (var type in new[] { "SByte", "Byte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64" })
        {
            var clr = UaProtocolGenerator.BuiltIns[type].ClrType;
            var unsigned = type is "Byte" or "UInt16" or "UInt32" or "UInt64";
            var read = "checked((" + clr + ")reader.Read" + (unsigned ? "UnsignedEnumeration" : "Enumeration") + "())";
            builder.Append("                case UaBuiltInType.").Append(type).Append(":\n                {\n")
                .Append("                    if (!isArray) return UaVariant.From").Append(type).Append('(').Append(read).Append(");\n")
                .Append("                    var length = reader.ReadArrayLength(sizeof(").Append(clr).Append("));\n")
                .Append("                    if (length < 0) return new UaVariant(type, null, true);\n")
                .Append("                    var values = new ").Append(clr).Append("[length];\n")
                .Append("                    for (var index = 0; index < length; index++) values[index] = ").Append(read).Append(";\n")
                .Append("                    reader.EndArray();\n                    return new UaVariant(type, values, true);\n                }\n");
        }
        return builder.Append("                default: throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON enumeration storage is invalid.\");\n")
            .Append("            }\n        }\n        catch (OverflowException exception)\n        {\n")
            .Append("            throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON enumeration exceeds its declared width.\", exception);\n        }\n    }\n}\n").ToString();
    }

    /// <summary>
    /// 字段类型已在编译期解析，JSON品质与XML元素不能误用Binary的别名后缀。
    /// </summary>
    private static string WriteExpression(ProtocolModel model, string type, string expression)
    {
        if (UaProtocolGenerator.BuiltIns.ContainsKey(type))
            return "writer.Write" + type + "(" + expression + ");";
        if (model.Enums.ContainsKey(type))
            return "WriteEnum" + type + "(writer, " + expression + ");";
        return "Write" + type + "(writer, " + expression + ");";
    }

    /// <summary>
    /// 枚举在声明宽度内静态转换，结构直接调用其专用读取器。
    /// </summary>
    private static string ReadExpression(ProtocolModel model, string type) => UaProtocolGenerator.BuiltIns.ContainsKey(type)
        ? "reader.Read" + type + "()" : model.Enums.ContainsKey(type) ? "ReadEnum" + type + "(ref reader)" : "Read" + type + "(ref reader)";

    /// <summary>
    /// 只省略标准默认值，空字符串与业务namespace空标识不能被当作缺失丢弃。
    /// </summary>
    internal static string WriteCondition(string type, string value, bool isArray = false)
    {
        if (isArray)
            return value + " != null || !writer.Options.IgnoreNullValues && !writer.Options.IgnoreDefaultValues";
        var nullable = type is not ("Boolean" or "SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32"
            or "Int64" or "UInt64" or "Float" or "Double" or "DateTime" or "Guid" or "StatusCode");
        return "(!writer.Options.IgnoreDefaultValues" + (nullable ? " && !writer.Options.IgnoreNullValues" : string.Empty)
            + ") || (" + NonDefault(type, value) + ")";
    }

    /// <summary>
    /// 标准与业务源生成共用内置类型默认值，避免JSON省略规则随输入来源分叉。
    /// </summary>
    internal static string NonDefault(string type, string value)
    {
        return type switch
        {
            "Boolean" => value,
            "SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Float" or "Double" => value + " != 0",
            "String" or "ByteString" or "XmlElement" or "DiagnosticInfo" => value + " != null",
            "DateTime" => value + " != default",
            "Guid" => value + " != Guid.Empty",
            "NodeId" => "!" + value + ".IsNull",
            "ExpandedNodeId" => "!" + value + ".NodeId.IsNull || " + value + ".NamespaceUri != null || " + value + ".ServerIndex != 0",
            "QualifiedName" => value + ".NamespaceIndex != 0 || " + value + ".Name != null",
            "LocalizedText" => "!string.IsNullOrEmpty(" + value + ".Text) || !string.IsNullOrEmpty(" + value + ".Locale)",
            "StatusCode" => value + " != UaStatusCodes.Good",
            "ExtensionObject" => "!" + value + ".EncodingId.IsNull || " + value + ".Encoding != UaExtensionObjectEncodings.None || " + value + ".Body != null",
            "Variant" => value + ".Type != UaBuiltInType.Null || " + value + ".IsArray || " + value + ".Dimensions != null || " + value + ".Value != null",
            "DataValue" => "!" + value + ".Equals(default(UaDataValue))",
            _ => value + " != null"
        };
    }
}
