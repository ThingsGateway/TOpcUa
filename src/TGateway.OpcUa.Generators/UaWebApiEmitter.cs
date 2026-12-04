using System;
using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis.CSharp;

namespace TGateway.OpcUa.Generators;

/// <summary>按Part6 G.3的服务子集从已验证协议模型生成路由、准确类型身份及OpenAPI文档。</summary>
internal static class UaWebApiEmitter
{
    /// <summary>路由和编解码共享标准声明，生成端固定映射差异，运行时不依赖程序集扫描或JSON反射。</summary>
    internal static string Emit(ProtocolModel model)
    {
        var services = model.Services.Where(IsMapped).ToArray();
        var sessionless = services.Where(IsSessionless).ToArray();
        var source = new StringBuilder("#nullable enable\nusing System;\nusing System.Collections.Frozen;\nusing System.Collections.Generic;\nusing TGateway.OpcUa.Protocol;\nnamespace TGateway.OpcUa;\n\n")
            .Append("/// <summary>源生成的Part6 G.3服务路由，路径和正文类型来自同一编译期协议模型。</summary>\npublic static class UaWebApiCatalog\n{\n")
            .Append("    /// <summary>标准HTTPS OpenAPI传输Profile，与UA JSON消息端点区分。</summary>\n    public const string ProfileUri = \"http://opcfoundation.org/UA-Profile/Transport/https-uajson-openapi\";\n")
            .Append("    /// <summary>无信封JSON正文的媒体类型，编码参数可另外选择。</summary>\n    public const string ContentType = \"application/json\";\n")
            .Append("    /// <summary>路由只提供根类型，嵌套抽象边界继续使用完整Compact类型身份。</summary>\n    public static UaJsonEncodingOptions JsonOptions => UaJsonEncodingOptions.Compact;\n")
            .Append("    /// <summary>显式Verbose响应保留默认字段、嵌套类型和枚举名称。</summary>\n    public static UaJsonEncodingOptions VerboseOptions => UaJsonEncodingOptions.Verbose;\n")
            .Append("    /// <summary>生成后固定的全部标准路由，外部只能借用只读视图。</summary>\n    private static readonly UaWebApiRoute[] Entries =\n    [\n");
        foreach (var service in services)
        {
            source.Append("        new(").Append(SymbolDisplay.FormatLiteral(Path(service), true)).Append(", ")
                .Append(SymbolDisplay.FormatLiteral(service, true)).Append(", ")
                .Append("UaDataTypeIds.").Append(service).Append("Request, UaBinaryEncodingIds.").Append(service)
                .Append("Request, UaDataTypeIds.").Append(service).Append("Response),\n");
        }
        source.Append("    ];\n\n    /// <summary>HTTP路径大小写不敏感，固定目录只在类型初始化时构造。</summary>\n")
            .Append("    private static readonly FrozenDictionary<string, UaWebApiRoute> ByPath = CreatePaths();\n")
            .Append("    /// <summary>只读跨度不暴露可修改的数组，消费方不能替换路由身份。</summary>\n    public static ReadOnlySpan<UaWebApiRoute> Routes => Entries;\n")
            .Append("    /// <summary>生成的标准路由使用统一比较器，不按Host、查询或请求正文自行选择另一入口。</summary>\n")
            .Append("    private static FrozenDictionary<string, UaWebApiRoute> CreatePaths()\n    {\n        var paths = new Dictionary<string, UaWebApiRoute>(Entries.Length, StringComparer.OrdinalIgnoreCase);\n        foreach (var route in Entries) paths.Add(route.Path, route);\n        return paths.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);\n    }\n")
            .Append("    /// <summary>未知路径明确失败，调用方须先剥离已经固定且验证的基路径。</summary>\n    public static bool TryGetRoute(string path, out UaWebApiRoute route) => ByPath.TryGetValue(path, out route);\n")
            .Append("    /// <summary>请求类型决定唯一路由，不支持的服务不能自动回落到消息端点。</summary>\n    public static UaWebApiRoute GetRoute(uint requestEncoding) => requestEncoding switch\n    {\n");
        for (var index = 0; index < services.Length; index++)
        {
            source.Append("        UaBinaryEncodingIds.").Append(services[index]).Append("Request => Entries[").Append(index).Append("],\n");
        }
        source.Append("        _ => throw new UaException(UaStatusCodes.BadServiceUnsupported, \"The UA service has no standard WebApi route.\")\n    };\n")
            .Append("    /// <summary>标准无会话路由只接受编译期存在的八项业务，不能因其它服务也允许无会话而扩充HTTP合同。</summary>\n")
            .Append("    public static bool IsSessionlessService(uint requestDataType) => requestDataType switch\n    {\n");
        foreach (var service in sessionless)
            source.Append("        UaDataTypeIds.").Append(service).Append("Request => true,\n");
        source.Append("        _ => false\n    };\n")
            .Append("    /// <summary>文档在编译期生成，服务根相对文档目录解析，完整正文保存在编译器只读UTF8数据中。</summary>\n")
            .Append("    public static ReadOnlySpan<byte> OpenApiDocument => ")
            .Append(SymbolDisplay.FormatLiteral(Document(services), true)).Append("u8;\n")
            .Append("    /// <summary>完整标准结构、枚举和Compact内置形状均在编译期固定，运行时不执行schema生成。</summary>\n")
            .Append("    public static ReadOnlySpan<byte> OpenApiDocumentWithSchemas => ")
            .Append(SymbolDisplay.FormatLiteral(Document(services, UaOpenApiSchemaEmitter.Emit(model, services)), true)).Append("u8;\n")
            .Append("    /// <summary>八项无会话路由的最小文档，服务选择不在运行时裁剪或重建JSON。</summary>\n")
            .Append("    public static ReadOnlySpan<byte> SessionlessOpenApiDocument => ")
            .Append(SymbolDisplay.FormatLiteral(Document(sessionless), true)).Append("u8;\n")
            .Append("    /// <summary>八项无会话路由及其标准结构的详细文档，与实际路由共享编译期子集。</summary>\n")
            .Append("    public static ReadOnlySpan<byte> SessionlessOpenApiDocumentWithSchemas => ")
            .Append(SymbolDisplay.FormatLiteral(Document(sessionless, UaOpenApiSchemaEmitter.Emit(model, sessionless)), true)).Append("u8;\n}\n");
        return source.ToString();
    }

    /// <summary>只映射规范allservices明确列出的28项，新增内部服务不能自动成为公开WebApi入口。</summary>
    private static bool IsMapped(string name) => name is "Read" or "Write" or "HistoryRead" or "HistoryUpdate" or "Call"
        or "Browse" or "BrowseNext" or "TranslateBrowsePathsToNodeIds" or "RegisterNodes" or "UnregisterNodes"
        or "FindServers" or "GetEndpoints" or "CreateSession" or "ActivateSession" or "CloseSession" or "Cancel"
        or "CreateMonitoredItems" or "ModifyMonitoredItems" or "SetMonitoringMode" or "SetTriggering" or "DeleteMonitoredItems"
        or "CreateSubscription" or "ModifySubscription" or "SetPublishingMode" or "Publish" or "Republish" or "TransferSubscriptions" or "DeleteSubscriptions";

    /// <summary>规范sessionless文档的八项路径，在完整模型经过验证后筛选，不引入手写类型编号。</summary>
    private static bool IsSessionless(string name) => name is "Read" or "Write" or "HistoryRead" or "HistoryUpdate" or "Call"
        or "Browse" or "BrowseNext" or "TranslateBrowsePathsToNodeIds";

    /// <summary>Translate在标准OpenAPI使用短路径，其余路径为不受本地文化影响的小写操作名称。</summary>
    private static string Path(string service) => service == "TranslateBrowsePathsToNodeIds" ? "/translate" : "/" + service.ToLowerInvariant();

    /// <summary>最小正文与详细组件共用标准路径，部署地址始终相对文档位置，不从请求Host推测。</summary>
    private static string Document(string[] services, string? schemas = null)
    {
        var document = new StringBuilder("{\"openapi\":\"3.0.3\",\"info\":{\"title\":\"OPC UA WebApi\",\"version\":\"1.0\"},\"servers\":[{\"url\":\".\"}],\"paths\":{");
        for (var index = 0; index < services.Length; index++)
        {
            if (index != 0) document.Append(',');
            document.Append('"').Append(Path(services[index])).Append("\":{\"post\":{\"operationId\":\"").Append(services[index])
                .Append("\",\"requestBody\":{\"required\":true,\"content\":{\"application/json\":{\"schema\":")
                .Append(schemas == null ? "{\"type\":\"object\"}" : "{\"$ref\":\"#/components/schemas/" + services[index] + "Request\"}")
                .Append("}}},\"responses\":{\"200\":{\"description\":\"UA service response including ResponseHeader.ServiceResult\",\"content\":{\"application/json\":{\"schema\":")
                .Append(schemas == null ? "{\"type\":\"object\"}" : "{\"$ref\":\"#/components/schemas/" + services[index] + "Response\"}")
                .Append("}}}}}}");
        }
        document.Append('}');
        if (schemas != null) document.Append(",\"components\":{\"schemas\":").Append(schemas).Append('}');
        return document.Append('}').ToString();
    }
}
