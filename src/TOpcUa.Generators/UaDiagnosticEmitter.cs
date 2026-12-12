using System;
using System.Linq;
using System.Text;

namespace TOpcUa.Generators;

/// <summary>从协议字段生成诊断投影与服务槽位，运行时不反射属性，也不按魔法数字识别请求。</summary>
internal static class UaDiagnosticEmitter
{
    /// <summary>投影和服务计数使用同一协议输入，新增标准服务字段会同时进入快照与请求分派。</summary>
    internal static string Emit(ProtocolModel model)
    {
        var text = new StringBuilder("#nullable enable\nusing System;\nusing TOpcUa.Protocol;\nnamespace TOpcUa;\n\n/// <summary>诊断结构字段的静态投影，只编码本次读取拥有的正文。</summary>\ninternal static class UaDiagnosticProjection\n{\n    /// <summary>字段名来自编译期模型目录，不接受反射成员或动态执行表达式。</summary>\n    internal static UaVariant Read(IUaEncodable value, string field) => (value, field) switch\n    {\n");
        foreach (var name in new[] { "ServerDiagnosticsSummaryDataType", "SessionDiagnosticsDataType", "SessionSecurityDiagnosticsDataType", "SubscriptionDiagnosticsDataType" })
        {
            var type = model.Types.Single(item => item.Name == name);
            foreach (var field in type.Fields)
            {
                var resolved = UaProtocolGenerator.Resolve(model, field.Type);
                var expression = "data." + field.Name;
                string builtIn;
                if (model.Enums.ContainsKey(resolved)) { builtIn = "Int32"; expression = "(int)" + expression; }
                else if (!UaProtocolGenerator.BuiltIns.ContainsKey(resolved))
                {
                    if (field.IsArray) throw new InvalidOperationException("Diagnostic structure arrays require an explicit projection.");
                    builtIn = "ExtensionObject";
                    expression = "UaMessageEncoding.EncodeExtension(" + expression + ")";
                }
                else builtIn = resolved;
                if (field.IsArray || resolved == "ByteString") expression += "?.AsSpan().ToArray()";
                text.Append("        (").Append(name).Append(" data, \"").Append(field.Name).Append("\") => ");
                if (!field.IsArray && UaProtocolGenerator.IsInlineScalar(builtIn))
                    text.Append("UaVariant.From").Append(builtIn).Append('(').Append(expression).Append("),\n");
                else
                    text.Append("new UaVariant(UaBuiltInType.").Append(builtIn).Append(", ").Append(expression)
                        .Append(field.IsArray ? ", true" : string.Empty).Append("),\n");
            }
        }
        text.Append("        _ => throw new UaException(UaStatusCodes.BadAttributeIdInvalid, \"Unknown diagnostic field.\")\n    };\n    /// <summary>订阅诊断字段数来自协议声明，实例建模可一次分配完整节点清单。</summary>\n    internal const int SubscriptionFieldCount = ")
            .Append(model.Types.Single(static type => type.Name == "SubscriptionDiagnosticsDataType").Fields.Length)
            .Append(";\n    /// <summary>订阅诊断仅包含标量，复制字段后不共享可变协议对象。</summary>\n    internal static SubscriptionDiagnosticsDataType Copy(SubscriptionDiagnosticsDataType value) => new()\n    {\n");
        foreach (var field in model.Types.Single(static type => type.Name == "SubscriptionDiagnosticsDataType").Fields)
            text.Append("        ").Append(field.Name).Append(" = value.").Append(field.Name).Append(",\n");
        text.Append("    };\n}\n\n/// <summary>服务计数槽位和请求分派均在编译期确定，不进行运行时类型注册。</summary>\ninternal static class UaDiagnosticServices\n{\n");
        var services = model.Types.Single(static type => type.Name == "SessionDiagnosticsDataType").Fields
            .Where(static field => field.Type == "ServiceCounterDataType" && field.Name != "TotalRequestCount").ToArray();
        for (var index = 0; index < services.Length; index++)
        {
            var service = services[index].Name.Substring(0, services[index].Name.Length - "Count".Length);
            if (!model.Services.Contains(service)) throw new InvalidOperationException("A diagnostic service counter has no protocol service.");
            text.Append("    /// <summary>").Append(service).Append("服务的有界计数槽位。</summary>\n    internal const int ")
                .Append(service).Append(" = ").Append(index).Append(";\n");
        }
        text.Append("    /// <summary>每个会话独占的标准服务槽位数量。</summary>\n    internal const int Count = ").Append(services.Length)
            .Append(";\n    /// <summary>非会话业务服务不占用诊断槽位。</summary>\n    internal static int Index(IUaServiceRequest request) => request switch\n    {\n");
        foreach (var field in services)
        {
            var service = field.Name.Substring(0, field.Name.Length - "Count".Length);
            text.Append("        ").Append(service).Append("Request => ").Append(service).Append(",\n");
        }
        text.Append("        _ => -1\n    };\n    /// <summary>单字段读取复用与请求相同的静态槽位，不创建其它服务的计数结构。</summary>\n    internal static int Index(string field) => field switch\n    {\n");
        foreach (var field in services)
        {
            var service = field.Name.Substring(0, field.Name.Length - "Count".Length);
            text.Append("        nameof(SessionDiagnosticsDataType.").Append(field.Name).Append(") => ").Append(service).Append(",\n");
        }
        text.Append("        _ => -1\n    };\n    /// <summary>快照为每个计数分配独立结构，调用者无法修改活动会话的累计值。</summary>\n    internal static void Fill(SessionDiagnosticsDataType value, ReadOnlySpan<uint> counts, ReadOnlySpan<uint> errors)\n    {\n");
        foreach (var field in services)
        {
            var service = field.Name.Substring(0, field.Name.Length - "Count".Length);
            text.Append("        value.").Append(field.Name).Append(" = new ServiceCounterDataType { TotalCount = counts[")
                .Append(service).Append("], ErrorCount = errors[").Append(service).Append("] };\n");
        }
        text.Append("    }\n}\n");
        AppendServerStatus(text, model);
        return text.ToString();
    }

    /// <summary>服务器状态实例与协议结构共用字段输入，标量直接投影，避免读取State也构造完整状态和构建信息。</summary>
    private static void AppendServerStatus(StringBuilder text, ProtocolModel model)
    {
        var status = model.Types.Single(static type => type.Name == "ServerStatusDataType");
        var build = model.Types.Single(static type => type.Name == "BuildInfo");
        text.Append("\n/// <summary>标准状态实例的具名身份和直接字段投影，运行时不扫描反射或解析模型。</summary>\ninternal static class UaServerStatusLayout\n{\n")
            .Append("    /// <summary>实例字段具有各自标准身份，父结构与构建信息子字段不共用声明NodeId。</summary>\n")
            .Append("    internal static readonly (UaNodeId Id, UaNodeId Parent, string Name, UaNodeId DataType, UaNodeId Type, string Path)[] Fields =\n    {\n");
        foreach (var field in status.Fields)
        {
            text.Append("        (UaNodeIds.ServerStatus").Append(field.Name).Append(", UaNodeIds.ServerStatus, \"").Append(field.Name)
                .Append("\", UaNodeIds.").Append(field.Type).Append(", UaNodeIds.")
                .Append(field.Name == "BuildInfo" ? "BuildInfoType" : "BaseDataVariableType").Append(", \"").Append(field.Name).Append("\"),\n");
            if (field.Name != "BuildInfo") continue;
            foreach (var member in build.Fields)
                text.Append("        (UaNodeIds.ServerStatusBuildInfo").Append(member.Name).Append(", UaNodeIds.ServerStatusBuildInfo, \"").Append(member.Name)
                    .Append("\", UaNodeIds.").Append(member.Type).Append(", UaNodeIds.BaseDataVariableType, \"BuildInfo/").Append(member.Name).Append("\"),\n");
        }
        text.Append("    };\n    /// <summary>标量读取只生成最终Variant，完整构建信息才编码独占结构。</summary>\n")
            .Append("    internal static UaVariant Read(UaServerStatus value, string path) => path switch\n    {\n");
        foreach (var field in status.Fields)
        {
            var resolved = UaProtocolGenerator.Resolve(model, field.Type);
            var type = model.Enums.ContainsKey(resolved) ? "Int32" : resolved == "BuildInfo" ? "ExtensionObject" : resolved;
            var expression = model.Enums.ContainsKey(resolved) ? "(int)value." + field.Name
                : resolved == "BuildInfo" ? "UaMessageEncoding.EncodeExtension(value.BuildInfo)" : "value." + field.Name;
            text.Append("        \"").Append(field.Name).Append("\" => ")
                .Append(UaProtocolGenerator.IsInlineScalar(type) ? "UaVariant.From" + type + "(" : "new UaVariant(UaBuiltInType." + type + ", ")
                .Append(expression).Append("),\n");
        }
        foreach (var field in build.Fields)
        {
            var type = UaProtocolGenerator.Resolve(model, field.Type);
            text.Append("        \"BuildInfo/").Append(field.Name).Append("\" => ")
                .Append(UaProtocolGenerator.IsInlineScalar(type) ? "UaVariant.From" + type + "(" : "new UaVariant(UaBuiltInType." + type + ", ")
                .Append("value.Information.").Append(field.Name).Append("),\n");
        }
        text.Append("        _ => throw new UaException(UaStatusCodes.BadAttributeIdInvalid, \"Unknown server status field.\")\n    };\n}\n");
    }
}
