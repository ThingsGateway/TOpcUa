using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TOpcUa.Generators;

/// <summary>从同一协议声明生成Compact JSON的OpenAPI组件，标准扩展结构也在编译期描述，不执行运行时类型发现。</summary>
internal static class UaOpenApiSchemaEmitter
{
    /// <summary>内置结构独立于协议类存在，先固定其真实JSON形状，再解析声明字段对它们的引用。</summary>
    private static readonly string[] BuiltInComponents = { "StatusCode", "LocalizedText", "DiagnosticInfo", "ExtensionObject", "Variant", "DataValue" };

    /// <summary>只描述映射服务的消息，普通标准结构与枚举全部保留，以覆盖ExtensionObject可能承载的具体模型。</summary>
    internal static string Emit(ProtocolModel model, string[] services)
    {
        var schemas = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in BuiltInComponents) schemas.Add(name, BuiltIn(name));
        foreach (var enumeration in model.Enums.Values) schemas.Add(enumeration.Name, Enumeration(enumeration));
        var messages = new HashSet<string>(services.SelectMany(static service => new[] { service + "Request", service + "Response" }), StringComparer.Ordinal);
        foreach (var type in model.Types)
            if (type.Kind is not ("Request" or "Response") || messages.Contains(type.Name))
                schemas.Add(type.Name, Structure(model, type));
        var document = new StringBuilder("{");
        foreach (var schema in schemas)
        {
            if (document.Length != 1) document.Append(',');
            document.Append('"').Append(schema.Key).Append("\":").Append(schema.Value);
        }
        return document.Append('}').ToString();
    }

    /// <summary>继承字段按实际codec展开；默认与可选字段均可能省略，掩码和Union选择器保留标准含义。</summary>
    private static string Structure(ProtocolModel model, ProtocolType type)
    {
        var fields = model.Fields(type);
        var schema = new StringBuilder("{\"type\":\"object\",\"properties\":{");
        var first = true;
        if (type.Kind is not ("Request" or "Response"))
            AddProperty(schema, ref first, "UaTypeId", Scalar("NodeId"));
        if (fields.Any(static field => field.IsOptional)) AddProperty(schema, ref first, "EncodingMask", Scalar("UInt32"));
        if (type.Kind == "Union") AddProperty(schema, ref first, "SwitchField", Scalar("UInt32"));
        foreach (var field in fields)
        {
            var name = UaProtocolGenerator.Resolve(model, field.Type);
            var element = UaProtocolGenerator.BuiltIns.ContainsKey(name) ? Scalar(name) : Reference(name);
            var nullable = CanBeNull(model, name);
            if (field.IsArray)
            {
                if (nullable) element = Nullable(element);
                element = "{\"type\":\"array\",\"nullable\":true,\"items\":" + element + "}";
            }
            else if (nullable) element = Nullable(element);
            AddProperty(schema, ref first, field.Name, element);
        }
        return schema.Append("}}").ToString();
    }

    /// <summary>枚举存储宽度与codec一致，已知成员作为扩展元数据保留，未知合法数值与Flags组合不被错误封闭。</summary>
    private static string Enumeration(ProtocolEnum value)
    {
        var storage = Scalar(value.Storage);
        var schema = new StringBuilder(storage.Substring(0, storage.Length - 1)).Append(",\"x-enum-varnames\":[");
        for (var index = 0; index < value.Values.Length; index++)
        {
            if (index != 0) schema.Append(',');
            schema.Append('"').Append(value.Values[index].Name).Append('"');
        }
        schema.Append("],\"x-enum-values\":[");
        for (var index = 0; index < value.Values.Length; index++)
        {
            if (index != 0) schema.Append(',');
            if (value.Storage is "Int64" or "UInt64") schema.Append('"');
            schema.Append(value.Values[index].Number);
            if (value.Storage is "Int64" or "UInt64") schema.Append('"');
        }
        return schema.Append("],\"x-ua-flags\":").Append(value.Flags ? "true" : "false").Append('}').ToString();
    }

    /// <summary>直接字段与数组元素的null合同来自实际writer，整数、布尔、时标、Guid和品质不借用可空表示。</summary>
    private static bool CanBeNull(ProtocolModel model, string name) => !model.Enums.ContainsKey(name)
        && name is not ("Boolean" or "SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64"
            or "Float" or "Double" or "DateTime" or "Guid" or "StatusCode" or "DataValue");

    /// <summary>OpenAPI3.0的引用节点不能附带nullable，使用allOf包装；内联节点直接添加可空标记。</summary>
    private static string Nullable(string schema) => schema.StartsWith("{\"$ref\":", StringComparison.Ordinal)
        ? "{\"nullable\":true,\"allOf\":[" + schema + "]}" : schema.Substring(0, schema.Length - 1) + ",\"nullable\":true}";

    /// <summary>组件名称经过协议标识符校验，固定JSON指针不进行运行时URI或类型解析。</summary>
    private static string Reference(string name) => "{\"$ref\":\"#/components/schemas/" + name + "\"}";

    /// <summary>64位整数是十进制字符串，浮点特殊值是字符串分支；内置结构使用同一组件目录。</summary>
    private static string Scalar(string name) => name switch
    {
        "Boolean" => "{\"type\":\"boolean\"}",
        "SByte" => Integer("int32", "-128", "127"),
        "Byte" => Integer("int32", "0", "255"),
        "Int16" => Integer("int32", "-32768", "32767"),
        "UInt16" => Integer("int32", "0", "65535"),
        "Int32" => Integer("int32", "-2147483648", "2147483647"),
        "UInt32" => Integer("int64", "0", "4294967295"),
        "Int64" => "{\"type\":\"string\",\"format\":\"int64\",\"pattern\":\"^-?[0-9]+$\"}",
        "UInt64" => "{\"type\":\"string\",\"format\":\"uint64\",\"pattern\":\"^[0-9]+$\"}",
        "Float" or "Double" => "{\"oneOf\":[{\"type\":\"number\",\"format\":\"" + (name == "Float" ? "float" : "double")
            + "\"},{\"type\":\"string\",\"enum\":[\"NaN\",\"Infinity\",\"-Infinity\"]}]}",
        "String" or "XmlElement" => "{\"type\":\"string\"}",
        "DateTime" => "{\"type\":\"string\",\"format\":\"date-time\"}",
        "Guid" => "{\"type\":\"string\",\"format\":\"uuid\"}",
        "ByteString" => "{\"type\":\"string\",\"format\":\"byte\"}",
        "NodeId" or "ExpandedNodeId" or "QualifiedName" => "{\"type\":\"string\",\"format\":\"Ua" + name + "\"}",
        "StatusCode" or "LocalizedText" or "DiagnosticInfo" or "ExtensionObject" or "Variant" or "DataValue" => Reference(name),
        _ => throw new InvalidOperationException("The JSON built-in type has no OpenAPI schema: " + name)
    };

    /// <summary>JSON数值边界固定来自协议存储宽度，不将UInt32错误收紧为有符号Int32。</summary>
    private static string Integer(string format, string minimum, string maximum)
        => "{\"type\":\"integer\",\"format\":\"" + format + "\",\"minimum\":" + minimum + ",\"maximum\":" + maximum + "}";

    /// <summary>字段名来自已校验协议模型，集中维护属性分隔符，避免空结构或首个控制字段产生非法JSON。</summary>
    private static void AddProperty(StringBuilder schema, ref bool first, string name, string value)
    {
        if (!first) schema.Append(',');
        first = false;
        schema.Append('"').Append(name).Append("\":").Append(value);
    }

    /// <summary>内置对象严格按现代Compact字段命名，Variant正文为开放schema，扩展对象允许其已生成或未知业务字段。</summary>
    private static string BuiltIn(string name)
    {
        var schema = new StringBuilder("{\"type\":\"object\",\"properties\":{");
        var first = true;
        switch (name)
        {
            case "StatusCode":
                AddProperty(schema, ref first, "Code", Scalar("UInt32"));
                AddProperty(schema, ref first, "Symbol", Scalar("String"));
                break;
            case "LocalizedText":
                AddProperty(schema, ref first, "Locale", Scalar("String"));
                AddProperty(schema, ref first, "Text", Scalar("String"));
                break;
            case "DiagnosticInfo":
                foreach (var field in new[] { "SymbolicId", "NamespaceUri", "Locale", "LocalizedText" }) AddProperty(schema, ref first, field, Scalar("Int32"));
                AddProperty(schema, ref first, "AdditionalInfo", Nullable(Scalar("String")));
                AddProperty(schema, ref first, "InnerStatusCode", Reference("StatusCode"));
                AddProperty(schema, ref first, "InnerDiagnosticInfo", Nullable(Reference("DiagnosticInfo")));
                break;
            case "ExtensionObject":
                AddProperty(schema, ref first, "UaTypeId", Scalar("NodeId"));
                AddProperty(schema, ref first, "UaEncoding", Scalar("Byte"));
                AddProperty(schema, ref first, "UaBody", "{}");
                break;
            case "Variant":
            case "DataValue":
                AddProperty(schema, ref first, "UaType", Scalar("Byte"));
                AddProperty(schema, ref first, "Value", "{}");
                AddProperty(schema, ref first, "Dimensions", "{\"type\":\"array\",\"items\":" + Integer("int32", "1", "2147483647") + "}");
                if (name == "DataValue")
                {
                    AddProperty(schema, ref first, "Status", Reference("StatusCode"));
                    AddProperty(schema, ref first, "SourceTimestamp", Scalar("DateTime"));
                    AddProperty(schema, ref first, "ServerTimestamp", Scalar("DateTime"));
                    AddProperty(schema, ref first, "SourcePicoseconds", Integer("int32", "0", "9999"));
                    AddProperty(schema, ref first, "ServerPicoseconds", Integer("int32", "0", "9999"));
                }
                break;
            default: throw new InvalidOperationException("The JSON structured built-in type has no OpenAPI schema.");
        }
        schema.Append('}');
        if (name == "Variant") schema.Append(",\"required\":[\"UaType\",\"Value\"]");
        return schema.Append('}').ToString();
    }
}
