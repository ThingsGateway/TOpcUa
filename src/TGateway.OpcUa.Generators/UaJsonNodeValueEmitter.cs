using System;
using System.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>从唯一内置目录生成JSON DOM的准确CLR标量和数组分派，禁止Array.CreateInstance及反射转换。</summary>
internal static class UaJsonNodeValueEmitter
{
    /// <summary>普通数值直接从DOM取值，标准包装使用已有静态JSON reader，不把结构存成String变量。</summary>
    internal static string Emit()
    {
        var output = new StringBuilder("#nullable enable\nusing System;\nusing System.Text.Json.Nodes;\nnamespace TGateway.OpcUa;\n\n/// <summary>JSON DOM与UA内置存储的编译期分派，数组元素保持准确CLR类型。</summary>\ninternal static partial class UaJsonNodeValueCodec\n{\n    /// <summary>只对准确内置类型构造值，未知类型明确失败，不猜测String或Double。</summary>\n    internal static object? Read(UaBuiltInType type, JsonNode? value, bool array, UaTextEncodingContext context, UaEncodingLimits limits, ref UaValueOperationContext budget) => type switch\n    {\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
            output.Append("        UaBuiltInType.").Append(item.Key).Append(" => array ? ReadArray<").Append(item.Value.ClrType)
                .Append(">(value, context, limits, ref budget, Read").Append(item.Key).Append(") : Read").Append(item.Key)
                .Append("(value, context, limits, ref budget),\n");
        output.Append("        _ => throw Invalid()\n    };\n\n");
        foreach (var item in UaProtocolGenerator.BuiltIns)
        {
            var name = item.Key; var clr = item.Value.ClrType;
            output.Append("    /// <summary>读取").Append(name).Append("的准确值，数值宽度、null与错误类型不做有损强制转换。</summary>\n    private static ")
                .Append(clr).Append(" Read").Append(name).Append("(JsonNode? value, UaTextEncodingContext context, UaEncodingLimits limits, ref UaValueOperationContext budget)\n    {\n");
            if (name == "Boolean") output.Append("        return Scalar<bool>(value);\n");
            else if (name is "SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Float" or "Double")
                output.Append("        return Number<").Append(clr).Append(">(value, ref budget);\n");
            else if (name is "String" or "XmlElement") output.Append("        return Text(value, ref budget);\n");
            else if (name is "Int64" or "UInt64")
                output.Append("        return Wide<").Append(clr).Append(">(value, ref budget);\n");
            else
            {
                output.Append("        var bytes = ProtocolJson(value, context, limits, ref budget);\n        var reader = new UaJsonReader(bytes, context, limits);\n        var result = reader.Read")
                    .Append(name is "ByteString" ? "ByteString" : name).Append("();\n        reader.EnsureEnd();\n        return result;\n");
            }
            output.Append("    }\n\n");
        }
        return output.Append("}\n").ToString();
    }
}
