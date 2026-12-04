using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis.CSharp;

namespace TGateway.OpcUa.Generators;

/// <summary>
/// 将已验证的业务语义图输出为直接字段访问的 CLR 值及 Binary、JSON、XML codec，不经过运行时字段注册表。
/// </summary>
internal sealed class UaTypedModelEmitter
{
    /// <summary>
    /// 本次单个模型的输出，只有整批模型全部成功后才交给 Roslyn。
    /// </summary>
    private readonly StringBuilder _output;

    /// <summary>
    /// URI 稳定身份到类型声明及所属 CLR 绑定类的完整索引，跨文件引用不依赖源 namespace 索引。
    /// </summary>
    private readonly Dictionary<string, UaModelType> _types = new(StringComparer.Ordinal);

    /// <summary>
    /// 跨模型代码引用使用完整类型名，避免调用方 using 和同名类型改变解析结果。
    /// </summary>
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);

    /// <summary>编译期计算含子类型字段的传递闭包，运行时只遍历这些分支，不保存额外模型目录。</summary>
    private readonly HashSet<string> _subtypedTypes = new(StringComparer.Ordinal);

    /// <summary>
    /// 建立编译期类型索引，不在生成结果中保留字典、XML 或反射信息。
    /// </summary>
    private UaTypedModelEmitter(StringBuilder output, IReadOnlyList<UaModelInput> inputs,
        IReadOnlyList<UaNodeSetModel> models)
    {
        _output = output;
        for (var index = 0; index < models.Count; index++)
        {
            foreach (var type in models[index].Types.Values)
            {
                _types.Add(type.DataTypeId.Key, type);
                _owners.Add(type.DataTypeId.Key, "global::" + inputs[index].Namespace + "." + inputs[index].Name);
            }
        }
        bool changed;
        do
        {
            changed = false;
            foreach (var type in _types.Values)
            {
                if (type.Fields.Any(field => field.AllowSubtypes || _subtypedTypes.Contains(field.DataType.Key)))
                    changed |= _subtypedTypes.Add(type.DataTypeId.Key);
            }
        } while (changed);
    }

    /// <summary>
    /// 在模型绑定类中追加值类型和专用 codec；成员冲突在输出任何源码之前报告。
    /// </summary>
    internal static void Append(StringBuilder output, UaModelInput input, UaNodeSetModel model,
        IReadOnlyList<UaModelInput> inputs, IReadOnlyList<UaNodeSetModel> models, HashSet<string> names)
    {
        var emitter = new UaTypedModelEmitter(output, inputs, models);
        foreach (var type in model.Types.Values.Where(type => !type.IsAbstract && type.Kind != "ScalarAlias"))
        {
            var hasOptional = type.Fields.Any(field => field.IsOptional);
            foreach (var field in type.Fields)
            {
                if (field.Name is "UaTypeId" or "UaEncoding" or "UaBody" || type.Kind == "Union" && field.Name == "SwitchField"
                    || hasOptional && field.Name == "EncodingMask")
                    throw new InvalidOperationException("Generated UA field conflicts with a reserved JSON encoding artifact: " + field.Name);
            }
            var members = new List<string> { type.Name + "Value" };
            if (type.Kind == "Enumeration")
            {
                members.Add("Read" + type.Name + "JsonValue");
                members.Add("Write" + type.Name + "JsonValue");
                members.Add("Read" + type.Name + "XmlValue");
                members.Add("Write" + type.Name + "XmlValue");
            }
            if (type.Kind is not ("Enumeration" or "IntegerOptionSet"))
            {
                members.AddRange(new[] { "Write" + type.Name + "Body", "Read" + type.Name + "Body",
                    "Encode" + type.Name, "Decode" + type.Name, "Clone" + type.Name + "Value", "Equal" + type.Name + "Value",
                    "Encode" + type.Name + "Json", "Decode" + type.Name + "Json", "Write" + type.Name + "JsonBody", "Read" + type.Name + "JsonBody",
                    "Encode" + type.Name + "Xml", "Decode" + type.Name + "Xml", "Write" + type.Name + "XmlBody", "Read" + type.Name + "XmlBody" });
            }
            if (type.Kind == "Union")
            {
                members.Add(type.Name + "Selection");
            }
            if (type.Kind == "OptionSet")
            {
                members.Add(type.Name + "Bit");
            }
            if (emitter._subtypedTypes.Contains(type.DataTypeId.Key))
            {
                members.Add("Validate" + type.Name + "Subtypes");
                members.AddRange(type.Fields.Where(field => field.AllowSubtypes)
                    .Select(field => SubtypeMethodName(type, field)).Distinct());
            }
            foreach (var member in members)
            {
                if (!names.Add(member))
                {
                    throw new InvalidOperationException("Generated UA codec member name collision: " + member);
                }
            }
            emitter.EmitValue(type);
            if (type.Kind == "Enumeration")
            {
                emitter.EmitJsonEnumeration(type);
                emitter.EmitXmlEnumeration(type);
            }
            if (type.Kind is not ("Enumeration" or "IntegerOptionSet"))
            {
                emitter.EmitCodec(type);
                emitter.EmitJsonCodec(type);
                emitter.EmitXmlCodec(type);
                emitter.EmitValueOperation(type, false);
                emitter.EmitValueOperation(type, true);
                if (emitter._subtypedTypes.Contains(type.DataTypeId.Key)) emitter.EmitSubtypeValidator(type);
            }
        }
        emitter.EmitJsonModelCodec(model);
        emitter.EmitXmlModelCodec(model);
    }

    /// <summary>
    /// XML 扩展对象使用显式同代描述器和准确编码身份，Binary 转换仍调用直接生成字段。
    /// </summary>
    private void EmitXmlModelCodec(UaNodeSetModel model)
    {
        var structures = model.Types.Values.Where(type => !type.IsAbstract && type.XmlEncodingId != null
            && type.Kind is not ("Enumeration" or "ScalarAlias" or "IntegerOptionSet")).ToArray();
        Doc(1, "XML 与 JSON 共享完整的固定命名空间绑定，拒绝跨会话目录混用。");
        Line(1, "void IUaXmlModelCodec.ValidateContext(UaTextEncodingContext context) => ValidateJsonContext(context);");
        Line(0, string.Empty);
        Doc(1, "按准确 Binary 身份直接读取并输出业务 XML 根，不扫描字段或创建动态 CLR 类型。");
        Line(1, "void IUaXmlModelCodec.WriteExtensionObject(UaXmlWriter writer, UaTypeDescriptor descriptor, UaExtensionObject value)");
        Line(1, "{");
        Line(2, "ValidateJsonContext(writer.Context);");
        Line(2, "if (value.Encoding != UaExtensionObjectEncodings.Binary || value.Body == null)");
        Line(3, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The XML extension requires a complete Binary body.\");");
        foreach (var type in structures)
        {
            Line(2, "if (ReferenceEquals(descriptor, " + type.Name + ") && value.EncodingId == " + type.Name + "BinaryEncodingId)");
            Line(2, "{");
            Line(3, "var reader = new UaBinaryReader(value.Body, writer.Limits);");
            Line(3, "var decoded = Read" + type.Name + "Body(ref reader);");
            Line(3, "reader.EnsureEnd();");
            EmitSubtypeValidation(type, "decoded", "writer.Limits", 3);
            Line(3, "Write" + type.Name + "XmlBody(writer, \"" + type.Name + "\", decoded);");
            Line(3, "return;");
            Line(2, "}");
        }
        Line(2, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The XML extension descriptor or encoding is not registered by this model.\");");
        Line(1, "}");
        Line(0, string.Empty);
        Doc(1, "业务 XML 及反向 Binary 输出沿用外层读取预算，按注册时的同一描述器分派。");
        Line(1, "void IUaXmlModelCodec.ReadExtensionObject(UaXmlReader reader, UaTypeDescriptor descriptor, ref UaBinaryWriter writer)");
        Line(1, "{");
        Line(2, "ValidateJsonContext(reader.Context);");
        foreach (var type in structures)
        {
            Line(2, "if (ReferenceEquals(descriptor, " + type.Name + "))");
            Line(2, "{");
            Line(3, "var decoded = Read" + type.Name + "XmlBody(reader, \"" + type.Name + "\")");
            Line(4, "?? throw new UaException(UaStatusCodes.BadDecodingError, \"An XML extension body cannot be null.\");");
            EmitSubtypeValidation(type, "decoded", "reader.Limits", 3);
            Line(3, "Write" + type.Name + "Body(ref writer, decoded);");
            Line(3, "return;");
            Line(2, "}");
        }
        Line(2, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The XML extension descriptor does not belong to this model.\");");
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 枚举 XML 符号由静态 switch 输出，最后的完整数字始终按准确整数宽度解析。
    /// </summary>
    private void EmitXmlEnumeration(UaModelType type)
    {
        var storage = UaProtocolGenerator.BuiltIns[type.Storage].ClrType;
        var xmlNamespace = SymbolDisplay.FormatLiteral(type.XmlNamespaceUri, true);
        Doc(1, "写入 " + type.Name + " 的符号和完整整数，未知值仍按原宽度保留。");
        Line(1, "public static void Write" + type.Name + "XmlValue(UaXmlWriter writer, string name, " + type.Name + "Value value, string namespaceUri = " + xmlNamespace + ")");
        Line(1, "{");
        Line(2, "writer.WriteEnumeration(name, ((" + storage + ")value).ToString(global::System.Globalization.CultureInfo.InvariantCulture), value switch");
        Line(2, "{");
        foreach (var member in type.Members.GroupBy(member => member.Value).Select(group => group.First()))
            Line(3, type.Name + "Value." + member.Name + " => \"" + member.Name + "\",");
        Line(3, "_ => null");
        Line(2, "}, namespaceUri);");
        Line(1, "}");
        Line(0, string.Empty);
        Doc(1, "读取 " + type.Name + " 的全宽数值，符号提示不能改变线值或屏蔽溢出。");
        Line(1, "public static " + type.Name + "Value Read" + type.Name + "XmlValue(UaXmlReader reader, string name, string namespaceUri = " + xmlNamespace + ")");
        Line(1, "{");
        Line(2, "try { return (" + type.Name + "Value)global::System.Xml.XmlConvert.To" + type.Storage + "(reader.ReadEnumeration(name, namespaceUri)); }");
        Line(2, "catch (Exception exception) when (exception is FormatException or OverflowException)");
        Line(2, "{ throw new UaException(UaStatusCodes.BadDecodingError, \"The XML enumeration value exceeds its declared storage.\", exception); }");
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 为具体业务结构生成独立 XML 入口与直接字段读写，正文不经过 JSON 或 Binary 中间表示。
    /// </summary>
    private void EmitXmlCodec(UaModelType type)
    {
        Doc(1, "将 " + type.Name + " 按准确 XML 根编码为独占 UTF-8 正文，模型 URI 固定于当前绑定。");
        Line(1, "public byte[] Encode" + type.Name + "Xml(" + type.Name + "Value value, UaTextEncodingContext context, UaEncodingLimits? limits = null)");
        Line(1, "{");
        Line(2, "ArgumentNullException.ThrowIfNull(value);");
        Line(2, "ValidateJsonContext(context);");
        EmitSubtypeValidation(type, "value", "limits", 2);
        Line(2, "using var writer = new UaXmlWriter(context, limits);");
        Line(2, "Write" + type.Name + "XmlBody(writer, \"" + type.Name + "\", value);");
        Line(2, "return writer.GetEncodedBytes();");
        Line(1, "}");
        Line(0, string.Empty);
        Doc(1, "按完整 XML 名称读取 " + type.Name + "，尾随正文和空根不能伪造完整业务值。");
        Line(1, "public " + type.Name + "Value Decode" + type.Name + "Xml(ReadOnlyMemory<byte> input, UaTextEncodingContext context, UaEncodingLimits? limits = null)");
        Line(1, "{");
        Line(2, "ValidateJsonContext(context);");
        Line(2, "using var reader = new UaXmlReader(input, context, limits);");
        Line(2, "var value = Read" + type.Name + "XmlBody(reader, \"" + type.Name + "\")");
        Line(3, "?? throw new UaException(UaStatusCodes.BadDecodingError, \"An XML model root cannot be null.\");");
        Line(2, "reader.EnsureEnd();");
        EmitSubtypeValidation(type, "value", "limits", 2);
        Line(2, "return value;");
        Line(1, "}");
        Line(0, string.Empty);
        EmitXmlBody(type, false);
        EmitXmlBody(type, true);
    }

    /// <summary>
    /// 按完整字段名分派 XML，可选存在位与 Union 分支显式校验，已知字段重复不能覆盖旧值。
    /// </summary>
    private void EmitXmlBody(UaModelType type, bool read)
    {
        var xmlNamespace = SymbolDisplay.FormatLiteral(type.XmlNamespaceUri, true);
        var union = type.Kind == "Union";
        var optional = type.Fields.Where(field => field.IsOptional).ToArray();
        var control = union || optional.Length != 0;
        Doc(1, (read ? "直接读取 " : "直接写入 ") + type.Name + " 的 XML 字段，嵌套正文共用真实深度、配额和 URI 目录。");
        Line(1, read ? "public static " + type.Name + "Value? Read" + type.Name + "XmlBody(UaXmlReader reader, string name, string namespaceUri = " + xmlNamespace + ")"
            : "public static void Write" + type.Name + "XmlBody(UaXmlWriter writer, string name, " + type.Name + "Value? value, string namespaceUri = " + xmlNamespace + ")");
        Line(1, "{");
        if (read)
        {
            Line(2, "if (!reader.StartElement(name, namespaceUri)) { reader.EndElement(); return null; }");
            Line(2, "reader.ClaimAllocation(" + (32L + type.Fields.Count * 16L).ToString(CultureInfo.InvariantCulture) + "L);");
            Line(2, "var value = new " + type.Name + "Value();");
            for (var index = 0; index < (type.Fields.Count + (control ? 1 : 0) + 63) / 64; index++)
                Line(2, "ulong seen" + index.ToString(CultureInfo.InvariantCulture) + " = 0;");
            if (control) Line(2, "uint control = 0;");
            Line(2, "while (reader.HasElement)");
            Line(2, "{");
            if (control)
            {
                var index = type.Fields.Count;
                var artifact = union ? "SwitchField" : "EncodingMask";
                Line(3, "if (reader.HasName(\"" + artifact + "\", " + xmlNamespace + "))");
                Line(3, "{");
                Line(4, "UaXmlReader.MarkField(ref seen" + (index / 64).ToString(CultureInfo.InvariantCulture) + ", " + (index % 64).ToString(CultureInfo.InvariantCulture) + ");");
                Line(4, "control = reader.ReadUInt32(\"" + artifact + "\", " + xmlNamespace + ");");
                Line(3, "}");
            }
            for (var index = 0; index < type.Fields.Count; index++)
            {
                var field = type.Fields[index];
                var fieldNamespace = SymbolDisplay.FormatLiteral(field.XmlNamespaceUri ?? type.XmlNamespaceUri, true);
                Line(3, (index == 0 && !control ? "if" : "else if") + " (reader.HasName(\"" + field.Name + "\", " + fieldNamespace + "))");
                Line(3, "{");
                Line(4, "UaXmlReader.MarkField(ref seen" + (index / 64).ToString(CultureInfo.InvariantCulture) + ", " + (index % 64).ToString(CultureInfo.InvariantCulture) + ");");
                if (union)
                {
                    Line(4, "if (value.Selection != " + type.Name + "Selection.None)");
                    Line(5, "throw new UaException(UaStatusCodes.BadDecodingError, \"An XML Union contains multiple branches.\");");
                    Line(4, "value.Selection = " + type.Name + "Selection." + field.Name + ";");
                }
                else if (field.IsOptional) Line(4, "value.Has" + field.Name + " = true;");
                EmitXmlField(field, true, 4, fieldNamespace);
                Line(3, "}");
            }
            Line(3, (control || type.Fields.Count != 0 ? "else " : string.Empty) + "reader.SkipElement();");
            Line(2, "}");
            Line(2, "reader.EndElement();");
            if (union)
            {
                Line(2, "if (control > " + type.Fields.Count.ToString(CultureInfo.InvariantCulture) + "u || (uint)value.Selection != control)");
                Line(3, "throw new UaException(UaStatusCodes.BadDecodingError, \"The XML Union selector conflicts with its fields.\");");
            }
            else if (optional.Length != 0)
            {
                if (optional.Length < 32)
                    Line(2, "if ((control >> " + optional.Length.ToString(CultureInfo.InvariantCulture) + ") != 0) throw new UaException(UaStatusCodes.BadDecodingError, \"The XML optional mask contains unknown bits.\");");
                for (var index = 0; index < optional.Length; index++)
                {
                    Line(2, "if (value.Has" + optional[index].Name + " != ((control & (1u << " + index.ToString(CultureInfo.InvariantCulture) + ")) != 0))");
                    Line(3, "throw new UaException(UaStatusCodes.BadDecodingError, \"The XML optional mask conflicts with its fields.\");");
                }
            }
            Line(2, "return value;");
        }
        else
        {
            Line(2, "writer.StartElement(name, namespaceUri);");
            Line(2, "if (value == null) { writer.WriteNull(); writer.EndElement(); return; }");
            if (union)
            {
                Line(2, "writer.WriteUInt32(\"SwitchField\", (uint)value.Selection, " + xmlNamespace + ");");
                Line(2, "switch (value.Selection)");
                Line(2, "{");
                Line(3, "case " + type.Name + "Selection.None: break;");
                foreach (var field in type.Fields)
                {
                    Line(3, "case " + type.Name + "Selection." + field.Name + ":");
                    EmitXmlField(field, false, 4, SymbolDisplay.FormatLiteral(field.XmlNamespaceUri ?? type.XmlNamespaceUri, true));
                    Line(4, "break;");
                }
                Line(3, "default: throw new UaException(UaStatusCodes.BadEncodingError, \"The XML Union selector is invalid.\");");
                Line(2, "}");
            }
            else
            {
                if (optional.Length != 0)
                {
                    Line(2, "uint mask = 0;");
                    for (var index = 0; index < optional.Length; index++)
                        Line(2, "if (value.Has" + optional[index].Name + ") mask |= 1u << " + index.ToString(CultureInfo.InvariantCulture) + ";");
                    Line(2, "writer.WriteUInt32(\"EncodingMask\", mask, " + xmlNamespace + ");");
                }
                foreach (var field in type.Fields)
                {
                    if (field.IsOptional) { Line(2, "if (value.Has" + field.Name + ")"); Line(2, "{"); }
                    EmitXmlField(field, false, field.IsOptional ? 3 : 2,
                        SymbolDisplay.FormatLiteral(field.XmlNamespaceUri ?? type.XmlNamespaceUri, true));
                    if (field.IsOptional) Line(2, "}");
                }
            }
            Line(2, "writer.EndElement();");
        }
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 标量、数组与固定秩矩阵均生成准确元素调用，数组委托为静态且不捕获会话绑定。
    /// </summary>
    private void EmitXmlField(UaModelField field, bool read, int indent, string xmlNamespace)
    {
        var mapping = Resolve(field);
        var name = SymbolDisplay.FormatLiteral(field.Name, true);
        var target = "value." + field.Name;
        if (field.Rank < 1)
        {
            Line(indent, read ? target + " = " + ReadXml(mapping, name, xmlNamespace) + ";" : WriteXml(mapping, name, target, xmlNamespace) + ";");
            return;
        }
        var elementName = SymbolDisplay.FormatLiteral(mapping.StructureName ?? mapping.EnumerationName ?? mapping.JsonSuffix, true);
        var elementNamespace = mapping.StructureName != null || mapping.EnumerationName != null ? null : "UaXmlNames.TypesNamespace";
        var method = field.Rank > 1 ? "Matrix" : "Array";
        var rank = field.Rank > 1 ? ", " + field.Rank.ToString(CultureInfo.InvariantCulture) : string.Empty;
        Line(indent, read ? target + " = reader.Read" + method + "<" + mapping.ClrType + ">(" + name + rank
            + ", static reader => " + ReadXml(mapping, elementName, elementNamespace) + (mapping.StructureName != null ? "!" : string.Empty) + ", " + xmlNamespace + ");"
            : "writer.Write" + method + "<" + mapping.ClrType + ">(" + name + ", " + target + rank
                + ", static (writer, item) => " + WriteXml(mapping, elementName, "item", elementNamespace) + ", " + xmlNamespace + ");");
    }

    /// <summary>
    /// 业务结构和枚举使用所属绑定类的静态方法，内置 XML 方法始终使用真实类型后缀。
    /// </summary>
    private static string ReadXml(UaModelValueMapping mapping, string name, string? xmlNamespace)
    {
        var suffix = xmlNamespace == null ? string.Empty : ", " + xmlNamespace;
        var expression = mapping.StructureName != null ? mapping.Owner + ".Read" + mapping.StructureName + "XmlBody(reader, " + name + suffix + ")"
            : mapping.EnumerationName != null ? mapping.Owner + ".Read" + mapping.EnumerationName + "XmlValue(reader, " + name + suffix + ")"
            : (mapping.Enumeration ? "(" + mapping.ClrType + ")" : string.Empty) + "reader.Read" + mapping.JsonSuffix + "(" + name + suffix + ")";
        return mapping.IsDecimal ? "UaDecimal.ValidateExtension(" + expression + ")" : expression;
    }

    /// <summary>
    /// 写入表达式保留枚举底层宽度和子结构 XML 命名空间，不将 Binary 后缀套用于文本字段。
    /// </summary>
    private static string WriteXml(UaModelValueMapping mapping, string name, string value, string? xmlNamespace)
    {
        var suffix = xmlNamespace == null ? string.Empty : ", " + xmlNamespace;
        if (mapping.IsDecimal) value = "UaDecimal.ValidateExtension(" + value + ")";
        return mapping.StructureName != null ? mapping.Owner + ".Write" + mapping.StructureName + "XmlBody(writer, " + name + ", " + value + suffix + ")"
            : mapping.EnumerationName != null ? mapping.Owner + ".Write" + mapping.EnumerationName + "XmlValue(writer, " + name + ", " + value + suffix + ")"
            : "writer.Write" + mapping.JsonSuffix + "(" + name + ", " + (mapping.Enumeration ? "(" + mapping.StorageType + ")" : string.Empty) + value + suffix + ")";
    }

    /// <summary>
    /// 注册入口按固定描述器实例静态分派到业务字段 codec，ExtensionObject 的 Binary 正文只解码一次。
    /// </summary>
    private void EmitJsonModelCodec(UaNodeSetModel model)
    {
        var structures = model.Types.Values.Where(type => !type.IsAbstract
            && type.Kind is not ("Enumeration" or "ScalarAlias" or "IntegerOptionSet")).ToArray();
        Doc(1, "显式注册时验证完整会话 namespace 绑定，不扫描程序集或追加未知 URI。");
        Line(1, "void IUaJsonModelCodec.ValidateContext(UaTextEncodingContext context) => ValidateJsonContext(context);");
        Line(0, string.Empty);
        Doc(1, "按注册描述器直接解码 Binary 并写入业务 JSON，错误身份及未消费正文均拒绝。");
        Line(1, "void IUaJsonModelCodec.WriteExtensionObject(UaJsonWriter writer, UaTypeDescriptor descriptor, UaExtensionObject value)");
        Line(1, "{");
        Line(2, "ArgumentNullException.ThrowIfNull(writer);");
        Line(2, "ValidateJsonContext(writer.Context);");
        Line(2, "if (value.Encoding != UaExtensionObjectEncodings.Binary || value.Body == null)");
        Line(3, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"A registered JSON model requires a Binary extension body.\");");
        foreach (var type in structures)
        {
            Line(2, "if (ReferenceEquals(descriptor, " + type.Name + ") && value.EncodingId == " + type.Name + "BinaryEncodingId)");
            Line(2, "{");
            Line(3, "var reader = new UaBinaryReader(value.Body, writer.Limits);");
            Line(3, "var decoded = Read" + type.Name + "Body(ref reader);");
            Line(3, "reader.EnsureEnd();");
            EmitSubtypeValidation(type, "decoded", "writer.Limits", 3);
            Line(3, "Write" + type.Name + "JsonBody(writer, decoded, " + type.Name + "DataTypeId);");
            Line(3, "return;");
            Line(2, "}");
        }
        Line(2, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The JSON extension descriptor does not match this generated model.\");");
        Line(1, "}");
        Line(0, string.Empty);
        Doc(1, "按注册描述器直接读取业务 JSON，字段及 Binary 输出均沿用调用方的配额和正文所有权。");
        Line(1, "void IUaJsonModelCodec.ReadExtensionObject(ref UaJsonReader reader, UaTypeDescriptor descriptor, ref UaBinaryWriter writer)");
        Line(1, "{");
        Line(2, "ValidateJsonContext(reader.Context);");
        foreach (var type in structures)
        {
            Line(2, "if (ReferenceEquals(descriptor, " + type.Name + "))");
            Line(2, "{");
            Line(3, "var value = Read" + type.Name + "JsonBody(ref reader, " + type.Name + "DataTypeId)");
            Line(4, "?? throw new UaException(UaStatusCodes.BadDecodingError, \"A registered JSON extension body cannot be null.\");");
            EmitSubtypeValidation(type, "value", "reader.Limits", 3);
            Line(3, "Write" + type.Name + "Body(ref writer, value);");
            Line(3, "return;");
            Line(2, "}");
        }
        Line(2, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The JSON extension descriptor does not match this generated model.\");");
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 枚举保留声明宽度的未知数值；结构的存在标记独立于字段值，Union 分支使用具名枚举。
    /// </summary>
    private void EmitValue(UaModelType type)
    {
        if (type.Kind is "Enumeration" or "IntegerOptionSet" or "OptionSet")
        {
            var enumName = type.Name + (type.Kind == "OptionSet" ? "Bit" : "Value");
            var integerSet = type.Kind == "IntegerOptionSet";
            var storage = type.Kind == "OptionSet" ? "int" : UaProtocolGenerator.BuiltIns[type.Storage].ClrType;
            Doc(1, "业务枚举或位集合 " + type.Name + " 的具名元数据，未声明的线上数值仍可无损读写。");
            if (integerSet)
            {
                Line(1, "[Flags]");
            }
            Line(1, "[JsonConverter(typeof(JsonStringEnumConverter<" + enumName + ">))]");
            Line(1, "public enum " + enumName + " : " + storage);
            Line(1, "{");
            foreach (var member in type.Members)
            {
                ValidateMember(member.Name);
                if (member.Name == enumName)
                {
                    throw new InvalidOperationException("Generated UA enumeration member matches its containing type.");
                }
                Doc(2, "模型声明的枚举成员 " + member.Name + "，显示文本与 Locale 由描述器保留。");
                Line(2, member.Name + " = " + (integerSet ? "(" + storage + ")(1UL << " + member.Value.ToString(CultureInfo.InvariantCulture) + ")"
                    : member.Value.ToString(CultureInfo.InvariantCulture) + (storage == "long" ? "L" : string.Empty)) + ",");
            }
            Line(1, "}");
            Line(0, string.Empty);
            if (type.Kind != "OptionSet")
            {
                return;
            }
        }
        var members = new HashSet<string>(StringComparer.Ordinal) { type.Name + "Value", "Equals", "GetHashCode", "GetType", "ToString",
            "MemberwiseClone", "Finalize", "DeepClone", "ContentEquals" };
        if (type.Kind == "Union")
        {
            members.Add("Selection");
            Doc(1, "联合 " + type.Name + " 的分支选择器，None 不携带字段正文。");
            Line(1, "[JsonConverter(typeof(JsonStringEnumConverter<" + type.Name + "Selection>))]");
            Line(1, "public enum " + type.Name + "Selection : uint");
            Line(1, "{");
            Doc(2, "没有被选中的分支，只编码零选择器。");
            Line(2, "None = 0,");
            for (var index = 0; index < type.Fields.Count; index++)
            {
                var field = type.Fields[index];
                if (field.Name is "None" || field.Name == type.Name + "Selection")
                {
                    throw new InvalidOperationException("Generated UA Union selection member name collision.");
                }
                ValidateMember(field.Name);
                Doc(2, "只编码字段 " + field.Name + "，其余分支不出现在 Binary 正文中。");
                Line(2, field.Name + " = " + (index + 1).ToString(CultureInfo.InvariantCulture) + ",");
            }
            Line(1, "}");
            Line(0, string.Empty);
        }
        Doc(1, "业务结构 " + type.Name + " 的类型化字段，继承字段按 Binary 顺序展平。");
        Line(1, "public sealed class " + type.Name + "Value");
        Line(1, "{");
        if (type.Kind == "Union")
        {
            Doc(2, "当前有效分支；非法选择器在编码和解码时均被拒绝。");
            Line(2, "public " + type.Name + "Selection Selection { get; set; }");
            Line(0, string.Empty);
        }
        if (type.Kind == "OptionSet")
        {
            members.UnionWith(new[] { "GetBit", "SetBit" });
            Doc(2, "读取已声明或显式位索引，有效位缺失返回 null，不修改两个字节串。");
            Line(2, "public bool? GetBit(" + type.Name + "Bit bit) => UaOptionSetBits.GetBit(Value, ValidBits, (int)bit);");
            Line(0, string.Empty);
            Doc(2, "设置值与有效位，null 只清有效位，增长前使用调用方指定的字节串配额。");
            Line(2, "public void SetBit(" + type.Name + "Bit bit, bool? state, UaEncodingLimits? limits = null)");
            Line(2, "{");
            Line(3, "var bytes = Value;");
            Line(3, "var validity = ValidBits;");
            Line(3, "UaOptionSetBits.SetBit(ref bytes, ref validity, (int)bit, state, limits);");
            Line(3, "Value = bytes;");
            Line(3, "ValidBits = validity;");
            Line(2, "}");
            Line(0, string.Empty);
        }
        foreach (var field in type.Fields)
        {
            ValidateMember(field.Name);
            if (!members.Add(field.Name) || field.IsOptional && !members.Add("Has" + field.Name))
            {
                throw new InvalidOperationException("Generated UA field or presence member name collision: " + field.Name);
            }
            if (field.IsOptional)
            {
                Doc(2, "字段 " + field.Name + " 的存在位，true 时即使值为 null 也必须编码。");
                Line(2, "public bool Has" + field.Name + " { get; set; }");
                Line(0, string.Empty);
            }
            var mapping = Resolve(field);
            var clr = field.Rank > 1 ? "UaMatrix?" : field.Rank == 1 ? mapping.ClrType + "[]?"
                : mapping.StructureName != null ? mapping.ClrType + "?" : mapping.ClrType;
            Doc(2, "模型字段 " + field.Name + "，数组存储由当前值持有，null 与空数组保持区别。");
            Line(2, "public " + clr + " " + field.Name + " { get; set; }");
            Line(0, string.Empty);
        }
        Doc(2, "深复制参与协议的字段，数组与可变正文独立持有，未选中分支和缺失字段保持省略。");
        Line(2, "public " + type.Name + "Value DeepClone(UaEncodingLimits? limits = null)");
        Line(2, "{");
        Line(3, "var context = new UaValueOperationContext(limits);");
        Line(3, "return Clone" + type.Name + "Value(ref context, this)!;");
        Line(2, "}");
        Line(0, string.Empty);
        Doc(2, "按协议字段、存在位、分支和数组内容比较，浮点按数值 Equals 规则处理 NaN 与正负零。");
        Line(2, "public bool ContentEquals(" + type.Name + "Value? other, UaEncodingLimits? limits = null)");
        Line(2, "{");
        Line(3, "var context = new UaValueOperationContext(limits);");
        Line(3, "return Equal" + type.Name + "Value(ref context, this, other);");
        Line(2, "}");
        Line(0, string.Empty);
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 业务值操作静态展开到字段，与跨模型依赖和内置包装共享一个上下文，不经过 Binary 往返。
    /// </summary>
    private void EmitValueOperation(UaModelType type, bool compare)
    {
        Doc(1, compare ? "按 " + type.Name + " 的有效字段比较内容，递归和扫描成本共用外层操作预算。"
            : "复制 " + type.Name + " 的有效字段，独立数组及正文的分配在创建前计入共享预算。");
        Line(1, compare ? "public static bool Equal" + type.Name + "Value(ref UaValueOperationContext context, " + type.Name + "Value? left, " + type.Name + "Value? right)"
            : "public static " + type.Name + "Value? Clone" + type.Name + "Value(ref UaValueOperationContext context, " + type.Name + "Value? value)");
        Line(1, "{");
        Line(2, compare ? "if (left == null || right == null)" : "if (value == null)");
        Line(2, "{");
        Line(3, compare ? "return ReferenceEquals(left, right);" : "return null;");
        Line(2, "}");
        Line(2, "context.EnterStructure();");
        Line(2, "try");
        Line(2, "{");
        Line(3, "context.Claim(" + (32L + type.Fields.Count * 16L).ToString(CultureInfo.InvariantCulture) + "L);");
        if (!compare)
        {
            Line(3, "var copy = new " + type.Name + "Value();");
        }
        if (type.Kind == "Union")
        {
            if (compare)
            {
                Line(3, "if (left.Selection != right.Selection)");
                Line(3, "{");
                Line(4, "return false;");
                Line(3, "}");
            }
            else
            {
                Line(3, "copy.Selection = value.Selection;");
            }
            Line(3, "switch (" + (compare ? "left" : "value") + ".Selection)");
            Line(3, "{");
            Line(4, "case " + type.Name + "Selection.None: break;");
            foreach (var field in type.Fields)
            {
                Line(4, "case " + type.Name + "Selection." + field.Name + ":");
                EmitOperationField(field, compare, 5);
                Line(5, "break;");
            }
            Line(4, "default: throw new UaException(UaStatusCodes.BadTypeMismatch, \"Value operation encountered an invalid Union selection.\");");
            Line(3, "}");
        }
        else
        {
            foreach (var field in type.Fields)
            {
                if (field.IsOptional)
                {
                    if (compare)
                    {
                        Line(3, "if (left.Has" + field.Name + " != right.Has" + field.Name + ")");
                        Line(3, "{");
                        Line(4, "return false;");
                        Line(3, "}");
                    }
                    else
                    {
                        Line(3, "copy.Has" + field.Name + " = value.Has" + field.Name + ";");
                    }
                    Line(3, "if (" + (compare ? "left" : "value") + ".Has" + field.Name + ")");
                    Line(3, "{");
                    EmitOperationField(field, compare, 4);
                    Line(3, "}");
                }
                else
                {
                    EmitOperationField(field, compare, 3);
                }
            }
        }
        Line(3, compare ? "return true;" : "return copy;");
        Line(2, "}");
        Line(2, "finally");
        Line(2, "{");
        Line(3, "context.ExitStructure();");
        Line(2, "}");
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 一维数组、矩阵和标量分别使用静态 CLR 存储，只有可变元素才逐项递归处理。
    /// </summary>
    private void EmitOperationField(UaModelField field, bool compare, int indent)
    {
        var mapping = Resolve(field);
        if (field.Rank < 1)
        {
            Line(indent, compare ? "if (!(" + EqualExpression(mapping, "left." + field.Name, "right." + field.Name) + ")) return false;"
                : "copy." + field.Name + " = " + CloneExpression(mapping, "value." + field.Name) + ";");
            return;
        }
        Line(indent, "{");
        if (compare)
        {
            Line(indent + 1, "var firstValue = left." + field.Name + ";");
            Line(indent + 1, "var secondValue = right." + field.Name + ";");
            Line(indent + 1, "if (firstValue == null || secondValue == null)");
            Line(indent + 1, "{");
            Line(indent + 2, "if (!ReferenceEquals(firstValue, secondValue)) return false;");
            Line(indent + 1, "}");
            Line(indent + 1, "else");
            Line(indent + 1, "{");
            if (field.Rank > 1)
            {
                Line(indent + 2, "context.CheckMatrix(firstValue, " + field.Rank.ToString(CultureInfo.InvariantCulture) + ");");
                Line(indent + 2, "context.CheckMatrix(secondValue, " + field.Rank.ToString(CultureInfo.InvariantCulture) + ");");
                Line(indent + 2, "if (firstValue.Values is not " + mapping.ClrType + "[] first || secondValue.Values is not " + mapping.ClrType + "[] second)");
                Line(indent + 2, "{");
                Line(indent + 3, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"Value operation matrix element type does not match its field.\");");
                Line(indent + 2, "}");
                Line(indent + 2, "if (!firstValue.Dimensions.SequenceEqual(secondValue.Dimensions)) return false;");
            }
            else
            {
                Line(indent + 2, "var first = firstValue;");
                Line(indent + 2, "var second = secondValue;");
            }
            Line(indent + 2, "if (first.Length != second.Length) return false;");
            Line(indent + 2, "context.CheckArray(first.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<" + mapping.ClrType + ">());");
            Line(indent + 2, "context.CheckArray(second.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<" + mapping.ClrType + ">());");
            if (Mutable(mapping))
            {
                Line(indent + 2, "for (var index = 0; index < first.Length; index++)");
                Line(indent + 2, "{");
                Line(indent + 3, "if (!(" + EqualExpression(mapping, "first[index]", "second[index]") + ")) return false;");
                Line(indent + 2, "}");
            }
            else
            {
                Line(indent + 2, "if (!first.AsSpan().SequenceEqual(second.AsSpan(), global::System.Collections.Generic.EqualityComparer<" + mapping.ClrType + ">.Default)) return false;");
            }
            Line(indent + 1, "}");
        }
        else
        {
            Line(indent + 1, "var original = value." + field.Name + ";");
            Line(indent + 1, "if (original != null)");
            Line(indent + 1, "{");
            if (field.Rank > 1)
            {
                Line(indent + 2, "context.CheckMatrix(original, " + field.Rank.ToString(CultureInfo.InvariantCulture) + ");");
                Line(indent + 2, "if (original.Values is not " + mapping.ClrType + "[] source)");
                Line(indent + 2, "{");
                Line(indent + 3, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"Value operation matrix element type does not match its field.\");");
                Line(indent + 2, "}");
            }
            else
            {
                Line(indent + 2, "var source = original;");
            }
            Line(indent + 2, "context.CheckArray(source.Length, global::System.Runtime.CompilerServices.Unsafe.SizeOf<" + mapping.ClrType + ">());");
            if (Mutable(mapping))
            {
                Line(indent + 2, mapping.ClrType + "[] items = " + ArrayCreation(mapping.ClrType, "source.Length") + ";");
                Line(indent + 2, "for (var index = 0; index < source.Length; index++)");
                Line(indent + 2, "{");
                Line(indent + 3, "items[index] = " + CloneExpression(mapping, "source[index]") + (mapping.StructureName != null ? "!" : string.Empty) + ";");
                Line(indent + 2, "}");
            }
            else
            {
                Line(indent + 2, "var items = source.AsSpan().ToArray();");
            }
            Line(indent + 2, "copy." + field.Name + " = " + (field.Rank > 1 ? "new UaMatrix(items, original.Dimensions)" : "items") + ";");
            Line(indent + 1, "}");
        }
        Line(indent, "}");
    }

    /// <summary>
    /// 不可变标量直接复用，结构与五类可变包装进入其静态已知的操作实现。
    /// </summary>
    private static bool Mutable(UaModelValueMapping mapping) => mapping.StructureName != null
        || mapping.Suffix is "ByteString" or "ExtensionObject" or "DiagnosticInfo" or "DataValue" or "Variant";

    /// <summary>
    /// 嵌套结构按所属模型直接调用，其余可变包装复用共享上下文的内置操作重载。
    /// </summary>
    private static string CloneExpression(UaModelValueMapping mapping, string value)
    {
        return mapping.StructureName != null ? mapping.Owner + ".Clone" + mapping.StructureName + "Value(ref context, " + value + ")"
            : Mutable(mapping) ? "UaValueOperations.Clone(ref context, " + value + ")" : value;
    }

    /// <summary>
    /// 比较语义在编译时确定，不通过 object 装箱或反射读取业务属性。
    /// </summary>
    private static string EqualExpression(UaModelValueMapping mapping, string left, string right)
    {
        return mapping.StructureName != null ? mapping.Owner + ".Equal" + mapping.StructureName + "Value(ref context, " + left + ", " + right + ")"
            : Mutable(mapping) ? "UaValueOperations.ContentEquals(ref context, " + left + ", " + right + ")"
            : "global::System.Collections.Generic.EqualityComparer<" + mapping.ClrType + ">.Default.Equals(" + left + ", " + right + ")";
    }

    /// <summary>只有绑定入口具有真实命名空间目录，正文及静态值操作的公开签名不额外引入会话状态。</summary>
    private void EmitSubtypeValidation(UaModelType type, string value, string limits, int indent)
    {
        if (!_subtypedTypes.Contains(type.DataTypeId.Key)) return;
        Line(indent, "var subtypeContext = new UaValueOperationContext(" + limits + ");");
        Line(indent, "Validate" + type.Name + "Subtypes(ref subtypeContext, " + value + ", _boundNamespaceUris);");
    }

    /// <summary>为含约束字段的分支生成有界遍历，只按字段或容器的最低字节数计量，避免收紧合法线预算。</summary>
    private void EmitSubtypeValidator(UaModelType type)
    {
        Doc(1, "按绑定命名空间检查 " + type.Name + " 中的已知子类型，遍历共享深度和元素预算。");
        Line(1, "internal static void Validate" + type.Name + "Subtypes(ref UaValueOperationContext context, " + type.Name
            + "Value? value, IReadOnlyList<string> namespaceUris)");
        Line(1, "{");
        Line(2, "if (value == null) return;");
        Line(2, "context.EnterStructure();");
        Line(2, "try");
        Line(2, "{");
        if (type.Kind == "Union" || type.Fields.Any(field => field.IsOptional)) Line(3, "context.Claim(1);");
        for (var index = 0; index < type.Fields.Count; index++)
        {
            var field = type.Fields[index];
            if (!field.AllowSubtypes && !_subtypedTypes.Contains(field.DataType.Key)) continue;
            var guarded = type.Kind == "Union" || field.IsOptional;
            if (guarded)
            {
                Line(3, type.Kind == "Union" ? "if (value.Selection == " + type.Name + "Selection." + field.Name + ")"
                    : "if (value.Has" + field.Name + ")");
                Line(3, "{");
            }
            var indent = guarded ? 4 : 3;
            var mapping = Resolve(field);
            var method = field.AllowSubtypes ? SubtypeMethodName(type, field) + "("
                : mapping.Owner + ".Validate" + mapping.StructureName + "Subtypes(ref context, ";
            var expression = "value." + field.Name;
            if (field.Rank < 1)
            {
                if (field.AllowSubtypes) Line(indent, "context.Claim(1);");
                Line(indent, method + expression + ", namespaceUris);");
            }
            else
            {
                var source = "items" + index.ToString(CultureInfo.InvariantCulture);
                Line(indent, "if (" + expression + " != null)");
                Line(indent, "{");
                if (field.Rank > 1)
                {
                    Line(indent + 1, "if (" + expression + ".Dimensions.Length != " + field.Rank.ToString(CultureInfo.InvariantCulture) + ")");
                    Line(indent + 2, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The subtyped matrix rank does not match its field.\");");
                    Line(indent + 1, "if (" + expression + ".Values is not " + mapping.ClrType + "[] " + source + ")");
                    Line(indent + 2, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The subtyped matrix has an incompatible element storage.\");");
                }
                else Line(indent + 1, "var " + source + " = " + expression + ";");
                Line(indent + 1, "if (" + source + ".Length > context.Limits.MaxArrayLength)");
                Line(indent + 2, "throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, \"The subtyped array exceeds its element limit.\");");
                Line(indent + 1, "context.Claim(1L + " + source + ".Length);");
                Line(indent + 1, "foreach (var element in " + source + ") " + method + "element, namespaceUris);");
                Line(indent, "}");
            }
            if (guarded) Line(3, "}");
        }
        Line(2, "}");
        Line(2, "finally { context.ExitStructure(); }");
        Line(1, "}");
        Line(0, string.Empty);
        foreach (var field in type.Fields.Where(field => field.AllowSubtypes).GroupBy(field => field.DataType.Key).Select(group => group.First()))
            EmitSubtypeIdentityValidator(type, field);
    }

    /// <summary>同一结构中相同父声明共用一个身份分派，数组和矩阵不各自复制整份编码目录。</summary>
    private static string SubtypeMethodName(UaModelType type, UaModelField field)
        => "Validate" + type.Name + type.Fields.First(candidate => candidate.AllowSubtypes && candidate.DataType.Key == field.DataType.Key).Name + "Subtype";

    /// <summary>具体编码的继承关系在编译期折叠，运行时按真实 URI 与本地标识静态分派，未知正文仍可转发。</summary>
    private void EmitSubtypeIdentityValidator(UaModelType owner, UaModelField field)
    {
        Doc(1, "字段 " + field.Name + " 只接受声明父链内的已知编码，未知或空扩展保留原有转发语义。");
        Line(1, "private static void " + SubtypeMethodName(owner, field) + "(UaExtensionObject value, IReadOnlyList<string> namespaceUris)");
        Line(1, "{");
        Line(2, "var id = value.EncodingId;");
        Line(2, "if (id.IsNull) return;");
        var encodings = _types.Values.Where(type => !type.IsAbstract && type.Kind is not ("Enumeration" or "ScalarAlias" or "IntegerOptionSet"))
            .SelectMany(type => new[] { type.EncodingId, type.XmlEncodingId }.Where(id => id != null).Select(id => (Type: type, Id: id!))).ToArray();
        Line(2, "if (id.NamespaceIndex < namespaceUris.Count)");
        Line(2, "{");
        Line(3, "switch (namespaceUris[id.NamespaceIndex])");
        Line(3, "{");
        foreach (var uri in encodings.GroupBy(item => item.Id.NamespaceUri))
        {
            Line(4, "case " + SymbolDisplay.FormatLiteral(uri.Key, true) + ":");
            foreach (var kind in uri.GroupBy(item => item.Id.Kind))
            {
                var discriminator = kind.Key switch { 'i' => 0, 's' => 1, 'g' => 2, _ => 3 };
                Line(5, "if (id.Kind == " + discriminator.ToString(CultureInfo.InvariantCulture) + ")");
                Line(5, "{");
                if (kind.Key is 'i' or 's')
                {
                    Line(6, "switch (id." + (kind.Key == 'i' ? "NumericIdentifier" : "StringIdentifier") + ")");
                    Line(6, "{");
                    foreach (var item in kind)
                    {
                        Line(7, "case " + (kind.Key == 'i' ? item.Id.Value + "u" : SymbolDisplay.FormatLiteral(item.Id.Value, true)) + ":");
                        Line(8, IsSubtype(item.Type, field.DataType) ? "return;"
                            : "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The known extension is not a subtype of the declared field.\");");
                    }
                    Line(6, "}");
                }
                else
                {
                    foreach (var item in kind)
                    {
                        var match = kind.Key == 'g' ? "id.GuidIdentifier == new Guid(" + SymbolDisplay.FormatLiteral(item.Id.Value, true) + ")"
                            : "id.OpaqueIdentifier.Span.SequenceEqual((ReadOnlySpan<byte>)[" + string.Join(", ", Convert.FromBase64String(item.Id.Value)
                                .Select(value => value.ToString(CultureInfo.InvariantCulture))) + "])";
                        Line(6, "if (" + match + ")");
                        Line(7, IsSubtype(item.Type, field.DataType) ? "return;"
                            : "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The known extension is not a subtype of the declared field.\");");
                    }
                }
                Line(5, "}");
            }
            Line(5, "break;");
        }
        Line(3, "}");
        Line(2, "}");
        Line(2, "if (id.NamespaceIndex != 0 || id.Kind != 0) return;");
        Line(2, "var actual = global::TGateway.OpcUa.Protocol.UaProtocolCodec.DataTypeForEncoding(id.NumericIdentifier);");
        Line(2, "if (actual == 0) actual = global::TGateway.OpcUa.Protocol.UaXmlProtocolCodec.DataTypeForXmlEncoding(id.NumericIdentifier);");
        Line(2, "if (actual == 0) return;");
        if (field.DataType.NamespaceUri == UaNodeSetModel.StandardNamespace && field.DataType.Kind == 'i')
        {
            Line(2, "const uint expectedDataTypeId = " + field.DataType.Value + "u;");
            Line(2, "while (actual != 0)");
            Line(2, "{");
            Line(3, "if (actual == expectedDataTypeId) return;");
            Line(3, "var parent = global::TGateway.OpcUa.Protocol.UaProtocolCodec.ParentDataType(actual);");
            Line(3, "actual = parent == 0 && actual == global::TGateway.OpcUa.Protocol.UaDataTypeIds.Structure"
                + " ? global::TGateway.OpcUa.Protocol.UaDataTypeIds.BaseDataType : parent;");
            Line(2, "}");
        }
        Line(2, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The known standard extension is not a subtype of the declared field.\");");
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>沿已验证的业务父链折叠关系，结构、Union 和 OptionSet 继续保留标准父声明的共同祖先。</summary>
    private bool IsSubtype(UaModelType type, UaModelNodeId expected)
    {
        var current = type.DataTypeId;
        for (var depth = 0; depth <= _types.Count + 2; depth++)
        {
            if (current.Key == expected.Key) return true;
            if (_types.TryGetValue(current.Key, out var descriptor))
                current = descriptor.BaseDataTypeId ?? UaNodeSetModel.BinaryBuiltIn(descriptor.Kind is "Union" or "OptionSet" ? descriptor.Kind : "Structure");
            else if (current.Key == UaNodeSetModel.BinaryBuiltIn("Union").Key || current.Key == UaNodeSetModel.BinaryBuiltIn("OptionSet").Key)
                current = UaNodeSetModel.BinaryBuiltIn("Structure");
            else if (current.Key == UaNodeSetModel.BinaryBuiltIn("Structure").Key)
                current = UaNodeSetModel.BinaryBuiltIn("BaseDataType");
            else break;
        }
        return false;
    }

    /// <summary>
    /// 独立扩展对象入口检查编码身份和完整正文；正文 API 可直接写入调用方的缓冲。
    /// </summary>
    private void EmitCodec(UaModelType type)
    {
        Doc(1, "将 " + type.Name + " 编码为当前会话的独立 Binary ExtensionObject，返回值拥有其正文数组。");
        Line(1, "public UaExtensionObject Encode" + type.Name + "(" + type.Name + "Value value, UaEncodingLimits? limits = null)");
        Line(1, "{");
        EmitSubtypeValidation(type, "value", "limits", 2);
        Line(2, "var buffer = new ArrayBufferWriter<byte>();");
        Line(2, "var writer = new UaBinaryWriter(buffer, limits);");
        Line(2, "Write" + type.Name + "Body(ref writer, value);");
        Line(2, "return new UaExtensionObject(" + type.Name + "BinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, buffer.WrittenSpan.ToArray());");
        Line(1, "}");
        Line(0, string.Empty);
        Doc(1, "解码 " + type.Name + " 的完整 Binary 正文，错误编码身份、截断和未知尾部均明确失败。");
        Line(1, "public " + type.Name + "Value Decode" + type.Name + "(UaExtensionObject extension, UaEncodingLimits? limits = null)");
        Line(1, "{");
        Line(2, "if (extension.EncodingId != " + type.Name + "BinaryEncodingId || extension.Encoding != (byte)UaExtensionObjectEncodings.Binary)");
        Line(2, "{");
        Line(3, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"ExtensionObject does not match the generated Binary encoding.\");");
        Line(2, "}");
        Line(2, "if (extension.Body == null)");
        Line(2, "{");
        Line(3, "throw new UaException(UaStatusCodes.BadDecodingError, \"Generated structure requires a Binary body.\");");
        Line(2, "}");
        Line(2, "var reader = new UaBinaryReader(extension.Body, limits);");
        Line(2, "var result = Read" + type.Name + "Body(ref reader);");
        Line(2, "reader.EnsureEnd();");
        EmitSubtypeValidation(type, "result", "limits", 2);
        Line(2, "return result;");
        Line(1, "}");
        Line(0, string.Empty);
        EmitBody(type, false);
        EmitBody(type, true);
    }

    /// <summary>
    /// 枚举读取名称提示后的完整数值并校验声明宽度，无符号最高位不借用Int64中间存储。
    /// </summary>
    private void EmitJsonEnumeration(UaModelType type)
    {
        var clr = UaProtocolGenerator.BuiltIns[type.Storage].ClrType;
        var unsigned = type.Storage is "Byte" or "UInt16" or "UInt32" or "UInt64";
        Doc(1, "读取枚举 " + type.Name + " 的声明宽度，名称提示不改变未知数值。");
        Line(1, "public static " + type.Name + "Value Read" + type.Name + "JsonValue(ref UaJsonReader reader)");
        Line(1, "{");
        Line(2, "var number = reader.Read" + (unsigned ? "UnsignedEnumeration" : "Enumeration") + "();");
        if (type.Storage is not ("Int64" or "UInt64"))
        {
            Line(2, "if (number < " + clr + ".MinValue || number > " + clr + ".MaxValue)");
            Line(3, "throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON enumeration exceeds its declared width.\");");
        }
        Line(2, "return (" + type.Name + "Value)number;");
        Line(1, "}");
        Line(0, string.Empty);
        Doc(1, "直接写出枚举 " + type.Name + " 的符号提示与完整数值，未知成员不猜测名称。");
        Line(1, "public static void Write" + type.Name + "JsonValue(UaJsonWriter writer, " + type.Name + "Value value)");
        Line(1, "{");
        Line(2, "writer.Write" + (unsigned ? "UnsignedEnumeration" : "Enumeration") + "((" + (unsigned ? "ulong" : "long")
            + ")value, writer.Options.EnumerationAsNumber ? null : value switch");
        Line(2, "{");
        foreach (var member in type.Members.GroupBy(member => member.Value).Select(group => group.First()))
            Line(3, type.Name + "Value." + member.Name + " => " + SymbolDisplay.FormatLiteral(member.Name, true) + ",");
        Line(3, "_ => null");
        Line(2, "}, " + (type.Storage is "Int64" or "UInt64" ? "true" : "false") + ");");
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 独立JSON入口固定模型URI绑定及数据类型身份，字段正文直接读写业务属性。
    /// </summary>
    private void EmitJsonCodec(UaModelType type)
    {
        Doc(1, "将 " + type.Name + " 直接编码为独占JSON，RawData具体根可省略类型身份。");
        Line(1, "public byte[] Encode" + type.Name + "Json(" + type.Name + "Value value, UaTextEncodingContext context, UaEncodingLimits? limits = null, UaJsonEncodingOptions? options = null)");
        Line(1, "{");
        Line(2, "ArgumentNullException.ThrowIfNull(value);");
        Line(2, "ValidateJsonContext(context);");
        EmitSubtypeValidation(type, "value", "limits", 2);
        Line(2, "using var writer = new UaJsonWriter(context, limits, options);");
        Line(2, "Write" + type.Name + "JsonBody(writer, value, writer.Options.SuppressArtifacts ? null : " + type.Name + "DataTypeId);");
        Line(2, "return writer.GetEncodedBytes();");
        Line(1, "}");
        Line(0, string.Empty);
        Doc(1, "读取 " + type.Name + " 并始终校验已有身份；只有调用方明确提供元数据时允许省略根身份。");
        Line(1, "public " + type.Name + "Value Decode" + type.Name + "Json(ReadOnlySpan<byte> input, UaTextEncodingContext context, UaEncodingLimits? limits = null, bool requireTypeId = true)");
        Line(1, "{");
        Line(2, "ValidateJsonContext(context);");
        Line(2, "var reader = new UaJsonReader(input, context, limits);");
        Line(2, "var value = Read" + type.Name + "JsonBody(ref reader, " + type.Name + "DataTypeId, requireTypeId)");
        Line(3, "?? throw new UaException(UaStatusCodes.BadDecodingError, \"A JSON model root cannot be null.\");");
        Line(2, "reader.EnsureEnd();");
        EmitSubtypeValidation(type, "value", "limits", 2);
        Line(2, "return value;");
        Line(1, "}");
        Line(0, string.Empty);
        EmitJsonBody(type, false);
        EmitJsonBody(type, true);
    }

    /// <summary>
    /// JSON结构保留显式可选存在位和互斥Union分支，读取不要求字段顺序且不物化DOM。
    /// </summary>
    private void EmitJsonBody(UaModelType type, bool read)
    {
        var optional = type.Fields.Where(field => field.IsOptional).ToArray();
        var union = type.Kind == "Union";
        Doc(1, read ? "直接读取 " + type.Name + " 的JSON字段，共用外层深度、分配及URI目录。"
            : "直接写入 " + type.Name + " 的JSON字段，可选null和选中分支不被默认省略吞掉。");
        Line(1, read ? "public static " + type.Name + "Value? Read" + type.Name + "JsonBody(ref UaJsonReader reader, UaNodeId? expectedTypeId = null, bool requireTypeId = true)"
            : "public static void Write" + type.Name + "JsonBody(UaJsonWriter writer, " + type.Name + "Value? value, UaNodeId? dataTypeId = null)");
        Line(1, "{");
        Line(2, read ? "if (reader.TryReadNull()) return null;" : "if (value == null) { writer.WriteNull(); return; }");
        if (read)
        {
            Line(2, "reader.ClaimAllocation(" + (32L + type.Fields.Count * 16L).ToString(CultureInfo.InvariantCulture) + "L);");
            Line(2, "var value = new " + type.Name + "Value();");
            Line(2, "reader.StartObject();");
            Line(2, "ulong headerSeen = 0;");
            if (union || optional.Length > 0)
                Line(2, "uint? control = null;");
            Line(2, "while (reader.HasProperty)");
            Line(2, "{");
            Line(3, "if (reader.PropertyEquals(\"UaTypeId\"u8))");
            Line(3, "{");
            Line(4, "UaJsonReader.MarkField(ref headerSeen, 0);");
            Line(4, "reader.ReadPropertyValue();");
            Line(4, "var typeId = reader.ReadNodeId();");
            Line(4, "if (expectedTypeId.HasValue ? typeId != expectedTypeId.Value : " + JsonIdentityMismatch(type) + ")");
            Line(5, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The JSON data type does not match its generated model.\");");
            Line(3, "}");
            if (union || optional.Length > 0)
            {
                Line(3, "else if (reader.PropertyEquals(\"" + (union ? "SwitchField" : "EncodingMask") + "\"u8))");
                Line(3, "{");
                Line(4, "reader.ReadPropertyValue();");
                Line(4, "control = reader.ReadUInt32();");
                Line(3, "}");
            }
            foreach (var field in type.Fields)
            {
                Line(3, "else if (reader.PropertyEquals(\"" + field.Name + "\"u8))");
                Line(3, "{");
                if (union)
                {
                    Line(4, "if (value.Selection != " + type.Name + "Selection.None)");
                    Line(5, "throw new UaException(UaStatusCodes.BadDecodingError, \"A JSON Union contains multiple branches.\");");
                    Line(4, "value.Selection = " + type.Name + "Selection." + field.Name + ";");
                }
                else if (field.IsOptional)
                    Line(4, "value.Has" + field.Name + " = true;");
                Line(4, "reader.ReadPropertyValue();");
                EmitJsonField(field, true, 4);
                Line(3, "}");
            }
            Line(3, "else reader.SkipProperty();");
            Line(2, "}");
            Line(2, "reader.EndObject();");
            Line(2, "if (requireTypeId && expectedTypeId.HasValue && (headerSeen & 1UL) == 0)");
            Line(3, "throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON model root requires UaTypeId.\");");
            if (union)
            {
                Line(2, "if (control.HasValue)");
                Line(2, "{");
                Line(3, "if (control.Value > " + type.Fields.Count.ToString(CultureInfo.InvariantCulture)
                    + "u || value.Selection != " + type.Name + "Selection.None && (uint)value.Selection != control.Value)");
                Line(4, "throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON Union selector conflicts with its fields.\");");
                Line(3, "value.Selection = (" + type.Name + "Selection)control.Value;");
                Line(2, "}");
            }
            else if (optional.Length > 0)
            {
                Line(2, "if (control.HasValue)");
                Line(2, "{");
                if (optional.Length < sizeof(uint) * 8)
                {
                    Line(3, "if ((control.Value >> " + optional.Length.ToString(CultureInfo.InvariantCulture) + ") != 0)");
                    Line(4, "throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON optional mask contains unknown bits.\");");
                }
                for (var index = 0; index < optional.Length; index++)
                {
                    var name = "value.Has" + optional[index].Name;
                    var bit = "(control.Value & (1u << " + index.ToString(CultureInfo.InvariantCulture) + ")) != 0";
                    Line(3, "if (" + name + " && !(" + bit + "))");
                    Line(4, "throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON optional field conflicts with its encoding mask.\");");
                    Line(3, name + " = " + bit + ";");
                }
                Line(2, "}");
            }
            Line(2, "return value;");
        }
        else
        {
            Line(2, "writer.StartObject();");
            Line(2, "if (dataTypeId.HasValue)");
            Line(2, "{");
            Line(3, "writer.WriteProperty(\"UaTypeId\");");
            Line(3, "writer.WriteNodeId(dataTypeId.Value);");
            Line(2, "}");
            if (union)
            {
                Line(2, "if (!writer.Options.IgnoreUnionSwitchField && !writer.Options.SuppressArtifacts)");
                Line(2, "{");
                Line(3, "writer.WriteProperty(\"SwitchField\");");
                Line(3, "writer.WriteUInt32((uint)value.Selection);");
                Line(2, "}");
                Line(2, "switch (value.Selection)");
                Line(2, "{");
                Line(3, "case " + type.Name + "Selection.None: break;");
                foreach (var field in type.Fields)
                {
                    Line(3, "case " + type.Name + "Selection." + field.Name + ":");
                    EmitJsonField(field, false, 4);
                    Line(4, "break;");
                }
                Line(3, "default: throw new UaException(UaStatusCodes.BadEncodingError, \"The JSON Union selector is invalid.\");");
                Line(2, "}");
            }
            else
            {
                if (optional.Length > 0)
                {
                    Line(2, "uint presence = 0;");
                    for (var index = 0; index < optional.Length; index++)
                        Line(2, "if (value.Has" + optional[index].Name + ") presence |= 1u << " + index.ToString(CultureInfo.InvariantCulture) + ";");
                    Line(2, "if (!writer.Options.IgnoreOptionalFieldEncodingMask && !writer.Options.SuppressArtifacts && (presence != 0 || !writer.Options.IgnoreDefaultValues))");
                    Line(2, "{ writer.WriteProperty(\"EncodingMask\"); writer.WriteUInt32(presence); }");
                }
                foreach (var field in type.Fields)
                {
                    var mapping = Resolve(field);
                    var value = "value." + field.Name;
                    var condition = field.IsOptional ? "value.Has" + field.Name
                        : UaJsonProtocolEmitter.WriteCondition(field.Rank > 1 || mapping.StructureName != null ? "Structure"
                            : mapping.Enumeration ? "Int32" : mapping.JsonSuffix, value, field.Rank == 1);
                    Line(2, "if (" + condition + ")");
                    Line(2, "{");
                    EmitJsonField(field, false, 3);
                    Line(2, "}");
                }
            }
            Line(2, "writer.EndObject();");
        }
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 数组与结构矩阵使用准确CLR元素存储，矩阵切片继承共享预算而不经过Binary转换。
    /// </summary>
    private void EmitJsonField(UaModelField field, bool read, int indent)
    {
        var mapping = Resolve(field);
        var target = "value." + field.Name;
        if (!read)
            Line(indent, "writer.WriteProperty(\"" + field.Name + "\");");
        if (field.Rank < 1)
        {
            Line(indent, read ? target + " = " + ReadJson(mapping, "reader") + ";" : WriteJson(mapping, target));
            return;
        }
        Line(indent, "{");
        if (read)
        {
            if (field.Rank > 1)
            {
                Line(indent + 1, "if (!reader.TryReadNull())");
                Line(indent + 1, "{");
                Line(indent + 2, "var elements = reader.ReadMatrixArray(" + field.Rank.ToString(CultureInfo.InvariantCulture) + ", out var dimensions, out var expectedCount);");
            }
            var inner = field.Rank > 1 ? indent + 2 : indent + 1;
            var reader = field.Rank > 1 ? "elements" : "reader";
            Line(inner, "var count = " + reader + ".ReadArrayLength(global::System.Runtime.CompilerServices.Unsafe.SizeOf<" + mapping.ClrType + ">());");
            if (field.Rank > 1)
            {
                Line(inner, "if (count != expectedCount)");
                Line(inner + 1, "throw new UaException(UaStatusCodes.BadDecodingError, \"The JSON matrix element count does not match its dimensions.\");");
            }
            Line(inner, "if (count >= 0)");
            Line(inner, "{");
            Line(inner + 1, mapping.ClrType + "[] items = " + ArrayCreation(mapping.ClrType, "count") + ";");
            Line(inner + 1, "for (var index = 0; index < count; index++)");
            Line(inner + 2, "items[index] = " + ReadJson(mapping, reader) + (mapping.StructureName != null ? "!" : string.Empty) + ";");
            Line(inner + 1, reader + ".EndArray();");
            if (field.Rank > 1)
                Line(inner + 1, "elements.EnsureEnd();");
            Line(inner + 1, target + " = " + (field.Rank > 1 ? "new UaMatrix(items, dimensions)" : "items") + ";");
            Line(inner, "}");
            if (field.Rank > 1)
                Line(indent + 1, "}");
        }
        else
        {
            Line(indent + 1, "var source = " + target + ";");
            Line(indent + 1, "if (source == null) writer.WriteNull();");
            Line(indent + 1, "else");
            Line(indent + 1, "{");
            if (field.Rank > 1)
            {
                Line(indent + 2, "if (source.Values is not " + mapping.ClrType + "[] items)");
                Line(indent + 3, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"The JSON matrix storage does not match its field.\");");
                Line(indent + 2, "writer.StartMatrix(source, " + field.Rank.ToString(CultureInfo.InvariantCulture) + ");");
            }
            else
                Line(indent + 2, "var items = source;");
            Line(indent + 2, "writer.StartArray(items.Length);");
            Line(indent + 2, "foreach (var item in items)");
            Line(indent + 3, WriteJson(mapping, "item"));
            Line(indent + 2, "writer.EndArray();");
            if (field.Rank > 1)
                Line(indent + 2, "writer.EndObject();");
            Line(indent + 1, "}");
        }
        Line(indent, "}");
    }

    /// <summary>
    /// JSON使用真实内置语义，StatusCode和XmlElement不能套用Binary别名方法。
    /// </summary>
    private static string WriteJson(UaModelValueMapping mapping, string value)
    {
        if (mapping.IsDecimal) value = "UaDecimal.ValidateExtension(" + value + ")";
        return mapping.StructureName != null ? mapping.Owner + ".Write" + mapping.StructureName + "JsonBody(writer, " + value + ");"
            : mapping.EnumerationName != null ? mapping.Owner + ".Write" + mapping.EnumerationName + "JsonValue(writer, " + value + ");"
            : "writer.Write" + mapping.JsonSuffix + "(" + (mapping.Enumeration ? "(" + mapping.StorageType + ")" : string.Empty) + value + ");";
    }

    /// <summary>
    /// 直接字段读取保留枚举宽度与跨模型调用目标，不使用object属性访问或反射。
    /// </summary>
    private static string ReadJson(UaModelValueMapping mapping, string reader)
    {
        var expression = mapping.StructureName != null ? mapping.Owner + ".Read" + mapping.StructureName + "JsonBody(ref " + reader + ")"
            : mapping.EnumerationName != null ? mapping.Owner + ".Read" + mapping.EnumerationName + "JsonValue(ref " + reader + ")"
            : (mapping.Enumeration ? "(" + mapping.ClrType + ")" : string.Empty) + reader + ".Read" + mapping.JsonSuffix + "()";
        return mapping.IsDecimal ? "UaDecimal.ValidateExtension(" + expression + ")" : expression;
    }

    /// <summary>
    /// 内联结构若显式携带身份也必须匹配声明URI与本地标识，比较时不复用模型源namespace索引。
    /// </summary>
    private static string JsonIdentityMismatch(UaModelType type)
    {
        var id = type.DataTypeId;
        var identifier = id.Kind switch
        {
            'i' => id.Value + "u",
            's' => SymbolDisplay.FormatLiteral(id.Value, true),
            'g' => "new Guid(" + SymbolDisplay.FormatLiteral(id.Value, true) + ")",
            'b' => "Convert.FromBase64String(" + SymbolDisplay.FormatLiteral(id.Value, true) + ")",
            _ => throw new InvalidOperationException("Unknown JSON model NodeId kind.")
        };
        return "reader.Context.NamespaceUris[typeId.NamespaceIndex] != " + SymbolDisplay.FormatLiteral(id.NamespaceUri, true)
            + " || typeId != new UaNodeId(" + identifier + ", typeId.NamespaceIndex)";
    }

    /// <summary>
    /// 结构的掩码、选择器和字段均静态展开，嵌套调用贯穿同一个读取器或写入器。
    /// </summary>
    private void EmitBody(UaModelType type, bool read)
    {
        Doc(1, read ? "直接构造 " + type.Name + " 的类型化字段，容器分配和递归深度共用外层消息预算。"
            : "直接写入 " + type.Name + " 的字段正文，不创建字段容器、Variant 或临时注册表。");
        Line(1, read ? "public static " + type.Name + "Value Read" + type.Name + "Body(ref UaBinaryReader reader)"
            : "public static void Write" + type.Name + "Body(ref UaBinaryWriter writer, " + type.Name + "Value? value)");
        Line(1, "{");
        var codec = read ? "reader" : "writer";
        Line(2, codec + ".EnterStructure();");
        Line(2, "try");
        Line(2, "{");
        if (!read)
        {
            Line(3, "if (value == null)");
            Line(3, "{");
            if (type.Kind == "Union" || type.Fields.Any(field => field.IsOptional))
                Line(4, "writer.WriteUInt32(0);");
            if (type.Kind != "Union")
            {
                foreach (var field in type.Fields.Where(field => !field.IsOptional))
                {
                    var mapping = Resolve(field);
                    var clr = field.Rank > 1 ? "UaMatrix?" : field.Rank == 1 ? mapping.ClrType + "[]?" : mapping.ClrType;
                    EmitField(field, false, 4, "default(" + clr + ")");
                }
            }
            Line(4, "return;");
            Line(3, "}");
        }
        if (read)
        {
            Line(3, "reader.ClaimAllocation(" + (32L + type.Fields.Count * 16L).ToString(CultureInfo.InvariantCulture) + "L);");
            Line(3, "var value = new " + type.Name + "Value();");
        }
        if (type.Kind == "Union")
        {
            if (read)
            {
                Line(3, "value.Selection = (" + type.Name + "Selection)reader.ReadUInt32();");
            }
            else
            {
                Line(3, "writer.WriteUInt32((uint)value.Selection);");
            }
            Line(3, "switch (value.Selection)");
            Line(3, "{");
            Line(4, "case " + type.Name + "Selection.None:");
            Line(5, "break;");
            foreach (var field in type.Fields)
            {
                Line(4, "case " + type.Name + "Selection." + field.Name + ":");
                Line(4, "{");
                EmitField(field, read, 5);
                Line(5, "break;");
                Line(4, "}");
            }
            Line(4, "default:");
            Line(5, "throw new UaException(UaStatusCodes." + (read ? "BadDecodingError" : "BadEncodingError")
                + ", \"Invalid generated Union selector.\");");
            Line(3, "}");
        }
        else
        {
            var optional = type.Fields.Where(field => field.IsOptional).ToArray();
            if (optional.Length > 0)
            {
                Line(3, read ? "var presence = reader.ReadUInt32();" : "uint presence = 0;");
                for (var index = 0; index < optional.Length; index++)
                {
                    var field = optional[index];
                    var mask = "(1u << " + index.ToString(CultureInfo.InvariantCulture) + ")";
                    if (read)
                    {
                        Line(3, "value.Has" + field.Name + " = (presence & " + mask + ") != 0;");
                    }
                    else
                    {
                        Line(3, "if (value.Has" + field.Name + ")");
                        Line(3, "{");
                        Line(4, "presence |= " + mask + ";");
                        Line(3, "}");
                    }
                }
                if (read && optional.Length < sizeof(uint) * 8)
                {
                    Line(3, "if ((presence >> " + optional.Length.ToString(CultureInfo.InvariantCulture) + ") != 0)");
                    Line(3, "{");
                    Line(4, "throw new UaException(UaStatusCodes.BadDecodingError, \"Unknown generated optional field presence bit.\");");
                    Line(3, "}");
                }
                if (!read)
                {
                    Line(3, "writer.WriteUInt32(presence);");
                }
            }
            foreach (var field in type.Fields)
            {
                if (field.IsOptional)
                {
                    Line(3, "if (value.Has" + field.Name + ")");
                    Line(3, "{");
                }
                EmitField(field, read, field.IsOptional ? 4 : 3);
                if (field.IsOptional)
                {
                    Line(3, "}");
                }
            }
        }
        if (read)
        {
            Line(3, "return value;");
        }
        Line(2, "}");
        Line(2, "finally");
        Line(2, "{");
        Line(3, codec + ".ExitStructure();");
        Line(2, "}");
        Line(1, "}");
        Line(0, string.Empty);
    }

    /// <summary>
    /// 固定宽度数组直接批量复制，其余元素按编译期已知方法循环，不逐项装箱。
    /// </summary>
    private void EmitField(UaModelField field, bool read, int indent, string? defaultValue = null)
    {
        var mapping = Resolve(field);
        var target = defaultValue ?? "value." + field.Name;
        if (field.Rank > 1)
        {
            EmitMatrix(field, mapping, read, indent, target);
            return;
        }
        if (field.Rank < 1)
        {
            Line(indent, read ? target + " = " + Read(mapping) + ";" : Write(mapping, target));
            return;
        }
        if (mapping.IsBulk)
        {
            Line(indent, read ? target + " = reader.ReadUnmanagedArray<" + mapping.ClrType + ">();"
                : "writer.WriteUnmanagedArray(" + target + ");");
            return;
        }
        Line(indent, "{");
        if (read)
        {
            Line(indent + 1, "var count = reader.ReadArrayLength(" + mapping.MinimumSize.ToString(CultureInfo.InvariantCulture) + ");");
            Line(indent + 1, "if (count >= 0)");
            Line(indent + 1, "{");
            Line(indent + 2, mapping.ClrType + "[] items = " + ArrayCreation(mapping.ClrType, "count") + ";");
            Line(indent + 2, "for (var index = 0; index < items.Length; index++)");
            Line(indent + 2, "{");
            Line(indent + 3, "items[index] = " + Read(mapping) + ";");
            Line(indent + 2, "}");
            Line(indent + 2, target + " = items;");
            Line(indent + 1, "}");
        }
        else
        {
            Line(indent + 1, "var items = " + target + ";");
            Line(indent + 1, "writer.WriteArrayLength(items?.Length ?? -1);");
            Line(indent + 1, "if (items != null)");
            Line(indent + 1, "{");
            Line(indent + 2, "foreach (var item in items)");
            Line(indent + 2, "{");
            Line(indent + 3, Write(mapping, "item"));
            Line(indent + 2, "}");
            Line(indent + 1, "}");
        }
        Line(indent, "}");
    }

    /// <summary>
    /// 结构矩阵按前置维度和无长度元素正文读写，形状乘积、秩和分配使用消息级预算。
    /// </summary>
    private void EmitMatrix(UaModelField field, UaModelValueMapping mapping, bool read, int indent, string target)
    {
        Line(indent, "{");
        if (read)
        {
            Line(indent + 1, "var rank = reader.ReadArrayLength(sizeof(int));");
            Line(indent + 1, "if (rank != -1)");
            Line(indent + 1, "{");
            Line(indent + 2, "if (rank != " + field.Rank.ToString(CultureInfo.InvariantCulture) + ")");
            Line(indent + 2, "{");
            Line(indent + 3, "throw new UaException(UaStatusCodes.BadDecodingError, \"Generated matrix rank does not match the field.\");");
            Line(indent + 2, "}");
            Line(indent + 2, "var dimensions = new int[rank];");
            Line(indent + 2, "var count = 1;");
            Line(indent + 2, "var empty = false;");
            Line(indent + 2, "for (var dimension = 0; dimension < rank; dimension++)");
            Line(indent + 2, "{");
            Line(indent + 3, "var length = reader.ReadInt32();");
            Line(indent + 3, "if (length <= 0)");
            Line(indent + 3, "{");
            Line(indent + 4, "dimensions[dimension] = 0;");
            Line(indent + 4, "empty = true;");
            Line(indent + 4, "continue;");
            Line(indent + 3, "}");
            Line(indent + 3, "if (count > int.MaxValue / length)");
            Line(indent + 3, "{");
            Line(indent + 4, "throw new UaException(UaStatusCodes.BadDecodingError, \"Generated matrix dimension product overflows.\");");
            Line(indent + 3, "}");
            Line(indent + 3, "count *= length;");
            Line(indent + 3, "dimensions[dimension] = length;");
            Line(indent + 2, "}");
            Line(indent + 2, "reader.CheckArrayCount(count);");
            Line(indent + 2, "count = empty ? 0 : count;");
            if (mapping.MinimumSize > 0)
            {
                Line(indent + 2, "if (count > reader.Remaining / " + mapping.MinimumSize.ToString(CultureInfo.InvariantCulture) + ")");
                Line(indent + 2, "{");
                Line(indent + 3, "throw new UaException(UaStatusCodes.BadDecodingError, \"Truncated generated matrix elements.\");");
                Line(indent + 2, "}");
            }
            Line(indent + 2, "reader.ClaimAllocation((long)count * " + Math.Max(8, mapping.MinimumSize).ToString(CultureInfo.InvariantCulture) + ");");
            Line(indent + 2, "reader.ClaimAllocation((long)rank * sizeof(int) + 32L);");
            Line(indent + 2, mapping.ClrType + "[] items = " + ArrayCreation(mapping.ClrType, "count") + ";");
            Line(indent + 2, "for (var index = 0; index < count; index++)");
            Line(indent + 2, "{");
            Line(indent + 3, "items[index] = " + Read(mapping) + ";");
            Line(indent + 2, "}");
            Line(indent + 2, target + " = new UaMatrix(items, dimensions);");
            Line(indent + 1, "}");
        }
        else
        {
            Line(indent + 1, "var matrix = " + target + ";");
            Line(indent + 1, "if (matrix == null)");
            Line(indent + 1, "{");
            Line(indent + 2, "writer.WriteArrayLength(-1);");
            Line(indent + 1, "}");
            Line(indent + 1, "else");
            Line(indent + 1, "{");
            Line(indent + 2, "if (matrix.Dimensions.Length != " + field.Rank.ToString(CultureInfo.InvariantCulture)
                + " || matrix.Values is not " + mapping.ClrType + "[] items)");
            Line(indent + 2, "{");
            Line(indent + 3, "throw new UaException(UaStatusCodes.BadTypeMismatch, \"Generated matrix shape or element type does not match the field.\");");
            Line(indent + 2, "}");
            Line(indent + 2, "var shape = 1;");
            Line(indent + 2, "foreach (var dimension in matrix.Dimensions)");
            Line(indent + 2, "{");
            Line(indent + 3, "if (dimension > 0)");
            Line(indent + 3, "{");
            Line(indent + 4, "shape = checked(shape * dimension);");
            Line(indent + 3, "}");
            Line(indent + 2, "}");
            Line(indent + 2, "writer.CheckArrayCount(shape);");
            Line(indent + 2, "writer.WriteArrayLength(matrix.Dimensions.Length);");
            Line(indent + 2, "foreach (var dimension in matrix.Dimensions)");
            Line(indent + 2, "{");
            Line(indent + 3, "writer.WriteInt32(dimension);");
            Line(indent + 2, "}");
            Line(indent + 2, "foreach (var item in items)");
            Line(indent + 2, "{");
            Line(indent + 3, Write(mapping, "item"));
            Line(indent + 2, "}");
            Line(indent + 1, "}");
        }
        Line(indent, "}");
    }

    /// <summary>
    /// 别名归约到内置存储，枚举保留专用 CLR 身份，结构使用所属模型的直接 codec。
    /// </summary>
    private UaModelValueMapping Resolve(UaModelField field)
    {
        string? builtIn;
        UaModelType? target = null;
        if (field.AllowSubtypes)
        {
            builtIn = "ExtensionObject";
        }
        else if (field.DataType.NamespaceUri == UaNodeSetModel.StandardNamespace && field.DataType.Kind == 'i')
        {
            builtIn = UaNodeSetModel.BuiltInName(uint.Parse(field.DataType.Value, CultureInfo.InvariantCulture));
        }
        else
        {
            target = _types[field.DataType.Key];
            builtIn = target.Kind is "Enumeration" or "ScalarAlias" or "IntegerOptionSet" ? target.Storage : null;
        }
        builtIn = builtIn switch { "Structure" => "ExtensionObject", "BaseDataType" => "Variant", _ => builtIn };
        if (target != null && target.Kind is not ("Enumeration" or "ScalarAlias" or "IntegerOptionSet"))
        {
            return new UaModelValueMapping(_owners[target.DataTypeId.Key] + "." + target.Name + "Value",
                string.Empty, 0, false, _owners[target.DataTypeId.Key], target.Name, false);
        }
        if (builtIn == null || !UaProtocolGenerator.BuiltIns.TryGetValue(builtIn, out var primitive))
        {
            throw new InvalidOperationException("Unsupported generated UA field storage: " + field.Name);
        }
        var enumeration = target?.Kind is "Enumeration" or "IntegerOptionSet";
        return new UaModelValueMapping(enumeration ? _owners[target!.DataTypeId.Key] + "." + target.Name + "Value" : primitive.ClrType,
            primitive.Suffix, primitive.MinimumSize, builtIn is "SByte" or "Byte" or "Int16" or "UInt16" or "Int32"
                or "UInt32" or "Int64" or "UInt64" or "Float" or "Double" or "StatusCode",
            enumeration ? _owners[target!.DataTypeId.Key] : null, null, enumeration, primitive.ClrType,
            builtIn, target?.Kind == "Enumeration" ? target.Name : null, !field.AllowSubtypes && IsDecimal(field.DataType));
    }

    /// <summary>
    /// 编译期沿别名父链保留 Decimal 的身份约束，不能因 CLR 存储同为 ExtensionObject 丢失声明语义。
    /// </summary>
    private bool IsDecimal(UaModelNodeId id)
    {
        for (var depth = 0; depth <= _types.Count; depth++)
        {
            if (id.NamespaceUri == UaNodeSetModel.StandardNamespace)
                return id.Kind == 'i' && uint.Parse(id.Value, CultureInfo.InvariantCulture) == UaNodeSetModel.DecimalIdentifier;
            if (!_types.TryGetValue(id.Key, out var type) || type.BaseDataTypeId == null) return false;
            id = type.BaseDataTypeId;
        }
        throw new InvalidOperationException("A generated Decimal alias has cyclic inheritance.");
    }

    /// <summary>
    /// 输出标量直接调用表达式，枚举线上始终使用 Int32，不能被 CLR 名称或未知数值改变宽度。
    /// </summary>
    private static string Write(UaModelValueMapping mapping, string value)
    {
        if (mapping.IsDecimal) value = "UaDecimal.ValidateExtension(" + value + ")";
        return mapping.StructureName != null ? mapping.Owner + ".Write" + mapping.StructureName + "Body(ref writer, " + value + ");"
            : "writer.Write" + mapping.Suffix + "(" + (mapping.Enumeration ? "(" + mapping.StorageType + ")" : string.Empty) + value + ");";
    }

    /// <summary>
    /// 嵌套结构和枚举在编译时固定调用目标，不通过 object 或运行时字典分派。
    /// </summary>
    private static string Read(UaModelValueMapping mapping)
    {
        var expression = mapping.StructureName != null ? mapping.Owner + ".Read" + mapping.StructureName + "Body(ref reader)"
            : (mapping.Enumeration ? "(" + mapping.ClrType + ")" : string.Empty) + "reader.Read" + mapping.Suffix + "()";
        return mapping.IsDecimal ? "UaDecimal.ValidateExtension(" + expression + ")" : expression;
    }

    /// <summary>
    /// 将字节串元素的外层数组长度放在最左侧，保留可空元素声明且不生成非法交错数组语法。
    /// </summary>
    private static string ArrayCreation(string clr, string count)
    {
        return clr == "byte[]?" ? "new byte[" + count + "][]" : "new " + clr + "[" + count + "]";
    }

    /// <summary>
    /// 字段和枚举公开名称必须能直接由 C# 消费，冲突或关键字不能静默改名。
    /// </summary>
    private static void ValidateMember(string name)
    {
        if (!SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || name[0] == '@')
        {
            throw new InvalidOperationException("Invalid generated UA field or enumeration identifier: " + name);
        }
    }

    /// <summary>
    /// 生成代码采用多行中文 XML 文档，模型名称只作为文字内容且需要 XML 转义。
    /// </summary>
    private void Doc(int indent, string text)
    {
        Line(indent, "/// <summary>");
        Line(indent, "/// " + text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"));
        Line(indent, "/// </summary>");
    }

    /// <summary>
    /// 缩进和换行由唯一出口写入，空行不携带尾随空格。
    /// </summary>
    private void Line(int indent, string text)
    {
        if (text.Length > 0)
        {
            _output.Append(' ', indent * 4).Append(text);
        }
        _output.Append('\n');
    }
}

/// <summary>
/// 单个字段的编译期调用计划，不进入运行时程序。
/// </summary>
internal sealed class UaModelValueMapping
{
    /// <summary>
    /// 生成字段类型与内置读写方法后缀。
    /// </summary>
    internal readonly string ClrType, Suffix;

    /// <summary>
    /// 数组的最小线宽用于分配前检查截断。
    /// </summary>
    internal readonly int MinimumSize;

    /// <summary>
    /// 可批量复制的固定宽度数值与具有专用 CLR 枚举身份的字段分别标记。
    /// </summary>
    internal readonly bool IsBulk, Enumeration;

    /// <summary>
    /// 仅内联结构需要跨模型直接 codec 的目标类与结构名称。
    /// </summary>
    internal readonly string? Owner, StructureName;

    /// <summary>
    /// 强类型枚举和整数位集合转换为实际宽度的线存储，不统一截断为 Int32。
    /// </summary>
    internal readonly string StorageType;

    /// <summary>
    /// JSON保留真实内置类型，普通枚举另绑定完整宽度读取器，整数位集合仍使用其基础类型。
    /// </summary>
    internal readonly string JsonSuffix;

    /// <summary>
    /// 普通枚举的所属声明名称，允许名称提示而不把整数位集合误当成枚举词法。
    /// </summary>
    internal readonly string? EnumerationName;

    /// <summary>
    /// Decimal 扩展字段及其标量别名需要校验自身数据类型身份，不能接受任意普通结构。
    /// </summary>
    internal readonly bool IsDecimal;

    /// <summary>
    /// 保存不可变编译期字段计划，所有运行时分派都已在生成时确定。
    /// </summary>
    internal UaModelValueMapping(string clrType, string suffix, int minimumSize, bool isBulk,
        string? owner, string? structureName, bool enumeration, string storageType = "int", string jsonSuffix = "", string? enumerationName = null,
        bool isDecimal = false)
    {
        ClrType = clrType;
        Suffix = suffix;
        MinimumSize = minimumSize;
        IsBulk = isBulk;
        Owner = owner;
        StructureName = structureName;
        Enumeration = enumeration;
        StorageType = storageType;
        JsonSuffix = jsonSuffix;
        EnumerationName = enumerationName;
        IsDecimal = isDecimal;
    }
}
