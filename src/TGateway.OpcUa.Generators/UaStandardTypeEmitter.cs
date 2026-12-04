using System;
using System.Linq;
using System.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>
/// 将标准类型目录生成为地址空间初始化调用，发现元数据与实际 codec 共享字段声明且无需运行时解析 XML。
/// </summary>
internal static class UaStandardTypeEmitter
{
    /// <summary>
    /// 节点先于父链发布；每个地址空间独占自己的元数据，已有基础节点不被重复替换。
    /// </summary>
    internal static string Emit(ProtocolModel model)
    {
        var builder = new StringBuilder("#nullable enable\nusing System;\nusing TGateway.OpcUa.Protocol;\n\nnamespace TGateway.OpcUa;\n\n")
            .Append("/// <summary>\n/// 源生成的标准数据类型节点及独立编码节点，只包含冻结 NodeSet 实际声明的地址空间类型。\n/// </summary>\ninternal static class UaStandardDataTypes\n{\n")
            .Append("    /// <summary>\n    /// 安装当前标准类型及可发现的定义和编码，不扫描程序集或读取外部模型文件。\n    /// </summary>\n")
            .Append("    internal static void Install(UaAddressSpace space)\n    {\n");
        foreach (var item in model.AddressSpaceTypes)
            builder.Append("        Add").Append(item.Key).Append("(space);\n");
        foreach (var item in model.AddressSpaceTypes)
        {
            var parent = model.ParentDataTypeIds[item.Value.DataTypeId];
            if (parent == 0) continue;
            var parentName = model.DataTypeIds.Single(value => value.Value == parent).Key;
            builder.Append("        space.AddReference(new UaNodeId(UaDataTypeIds.").Append(parentName)
                .Append("), UaNodeIds.HasSubtype, new UaNodeId(UaDataTypeIds.").Append(item.Key).Append("));\n");
        }
        builder.Append("    }\n\n");
        foreach (var item in model.AddressSpaceTypes)
        {
            var type = model.Types.SingleOrDefault(type => type.Name == item.Key);
            builder.Append("    /// <summary>\n    /// 发布 ").Append(item.Key).Append(" 的标准声明，已有实例保持其所有权和生命周期。\n    /// </summary>\n")
                .Append("    private static void Add").Append(item.Key).Append("(UaAddressSpace space)\n    {\n")
                .Append("        var id = new UaNodeId(UaDataTypeIds.").Append(item.Key).Append(");\n")
                .Append("        if (!space.TryGetNode(id, out _))\n        {\n")
                .Append("            space.AddNode(new UaNode(id, NodeClass.DataType, new UaQualifiedName(0, \"").Append(item.Key)
                .Append("\"), new UaLocalizedText(\"").Append(item.Key).Append("\"),\n                options: new UaNodeOptions { IsAbstract = ")
                .Append(item.Value.IsAbstract ? "true" : "false").Append(" }");
            if (type != null) AppendStructureDefinition(builder, model, type);
            else if (model.Enums.ContainsKey(item.Key)) AppendEnumDefinition(builder, item.Value);
            builder.Append("));\n        }\n");
            if (type != null)
            {
                AppendEncoding(builder, item.Key, false);
                if (type.XmlId != 0) AppendEncoding(builder, item.Key, true);
            }
            builder.Append("    }\n\n");
        }
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// DataTypeDefinition 使用完整继承字段，与线上读取器展开的正文一致，标量别名保持原始节点身份。
    /// </summary>
    private static void AppendStructureDefinition(StringBuilder builder, ProtocolModel model, ProtocolType type)
    {
        var fields = model.Fields(type);
        var kind = fields.Any(field => field.IsOptional) ? "StructureWithOptionalFields" : type.Name == "Union" ? "Union" : "Structure";
        var parent = model.ParentDataTypeIds[type.DataTypeId];
        var parentName = model.DataTypeIds.Single(item => item.Value == parent).Key;
        builder.Append(",\n                dataTypeDefinition: new StructureDefinition\n                {\n")
            .Append("                    BaseDataType = new UaNodeId(UaDataTypeIds.").Append(parentName).Append("),\n")
            .Append("                    DefaultEncodingId = new UaNodeId(UaBinaryEncodingIds.").Append(type.Name).Append("),\n")
            .Append("                    StructureType = StructureType.").Append(kind).Append(",\n")
            .Append("                    Fields = new StructureField[]\n                    {\n");
        foreach (var field in fields)
        {
            var fieldType = field.Type switch { "Variant" => "BaseDataType", "ExtensionObject" => "Structure", _ => field.Type };
            if (!model.DataTypeIds.ContainsKey(fieldType))
                throw new InvalidOperationException("A standard structure field has no data type identity: " + type.Name + "." + field.Name);
            builder.Append("                        new StructureField { Name = \"").Append(field.Name).Append("\", DataType = new UaNodeId(UaDataTypeIds.")
                .Append(fieldType).Append("), ValueRank = UaValueRanks.").Append(field.IsArray ? "OneDimension" : "Scalar")
                .Append(", IsOptional = ").Append(field.IsOptional ? "true" : "false").Append(" },\n");
        }
        builder.Append("                    }\n                }");
    }

    /// <summary>
    /// 选项集节点的 Value 是位索引，不能把 CLR Flags 的位掩码直接放入 EnumDefinition。
    /// </summary>
    private static void AppendEnumDefinition(StringBuilder builder, ProtocolNode node)
    {
        builder.Append(",\n                dataTypeDefinition: new EnumDefinition { Fields = new EnumField[]\n                {\n");
        foreach (var value in node.Values)
            builder.Append("                    new EnumField { Name = \"").Append(value.Name).Append("\", Value = ").Append(value.Number)
                .Append("L, DisplayName = new UaLocalizedText(\"").Append(value.Name).Append("\") },\n");
        builder.Append("                } }");
    }

    /// <summary>
    /// Binary 和 XML 节点独立创建并通过 HasEncoding 关联，不能通过相邻编号推测。
    /// </summary>
    private static void AppendEncoding(StringBuilder builder, string name, bool xml)
    {
        var variable = xml ? "xml" : "binary";
        builder.Append("        var ").Append(variable).Append(" = ").Append(xml ? "UaXmlEncodingIds." : "new UaNodeId(UaBinaryEncodingIds.")
            .Append(name).Append(xml ? ";\n" : ");\n")
            .Append("        if (!space.TryGetNode(").Append(variable).Append(", out _))\n")
            .Append("            space.AddNode(new UaNode(").Append(variable).Append(", NodeClass.Object, new UaQualifiedName(0, UaXmlNames.")
            .Append(xml ? "DefaultXml" : "DefaultBinary").Append("), new UaLocalizedText(UaXmlNames.").Append(xml ? "DefaultXml" : "DefaultBinary")
            .Append("), typeDefinition: UaNodeIds.DataTypeEncodingType));\n")
            .Append("        space.AddReference(id, UaNodeIds.HasEncoding, ").Append(variable).Append(");\n");
    }
}
