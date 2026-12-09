using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>从原始基准声明生成本库负载和固定进程目录，编译启动器时只读取源码，不加载对照宿主。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaPerformanceLauncherGenerator : IIncrementalGenerator
{
    /// <summary>无法生成的参数或操作必须阻止编译，避免目录静默遗漏真实负载。</summary>
    private static readonly DiagnosticDescriptor InvalidInput = new("TGUA902", "Invalid profiling workload", "{0}",
        "Benchmark", DiagnosticSeverity.Error, true);

    /// <summary>生成的负载保留原方法需要的 BCL 名称，协议类型从父命名空间解析。</summary>
    private const string Header = "#nullable enable\nusing System;\nusing System.Buffers;\nusing System.Buffers.Binary;\nusing System.Collections.Generic;\nusing System.Globalization;\nusing System.IO;\nusing System.Linq;\nusing System.Security.Cryptography;\nusing System.Security.Cryptography.X509Certificates;\nusing System.Text;\nusing System.Text.Json;\nusing System.Threading.Tasks;\nusing System.Xml;\nnamespace TGateway.OpcUa.PerformanceLauncher;\n";

    /// <summary>基准源码和传输目录共同作为增量输入，其他宿主不生成启动器代码。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith("Benchmarks.cs", StringComparison.Ordinal)
                || Path.GetFileName(file.Path) is "TransportBenchmarks.xml" or "AggregateBenchmarks.xml" or "HighAllocationProfiles.xml")
            .Select(static (file, token) => new KeyValuePair<string, string>(Path.GetFileName(file.Path), file.GetText(token)?.ToString() ?? string.Empty))
            .Collect();
        var host = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName);
        context.RegisterSourceOutput(host.Combine(files), static (output, input) =>
        {
            if (input.Left is not ("TGateway.OpcUa.PerformanceLauncher" or "TGateway.OpcUa.AllocationLauncher")) return;
            try
            {
                var files = input.Right.ToDictionary(static item => item.Key, static item => item.Value);
                if (input.Left == "TGateway.OpcUa.AllocationLauncher") GenerateAllocationCatalog(output, files);
                else Generate(output, files);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                output.ReportDiagnostic(Diagnostic.Create(InvalidInput, Location.None, exception.Message));
            }
        });
    }

    /// <summary>按原类型及操作名排序，参数顺序保持源声明顺序，使目录编号在两种宿主间稳定。</summary>
    private static void Generate(SourceProductionContext output, Dictionary<string, string> inputs)
    {
        var types = inputs.Where(static item => item.Key.EndsWith("Benchmarks.cs", StringComparison.Ordinal))
            .SelectMany(static item => CSharpSyntaxTree.ParseText(item.Value).GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Where(static type => type.Members.OfType<MethodDeclarationSyntax>().Any(static method => Attribute(method, "Benchmark") != null))
            .OrderBy(static type => type.Identifier.ValueText, StringComparer.Ordinal).ToArray();
        if (types.Length == 0) throw new InvalidOperationException("No benchmark source workloads were found.");
        var catalog = new StringBuilder(Header);
        catalog.Append("/// <summary>原基准声明和网络目录的完整本库负载，参数与方法不另行登记。</summary>\ninternal static class ProfileCatalog\n{\n")
            .Append("    /// <summary>全量目录允许选择全部已支持的通道保护方式。</summary>\n    internal static string[] SecurityNames => TransportWorkload.SecurityNames;\n")
            .Append("    /// <summary>目录仅保存身份和工厂，选中后才准备大数组、证书和连接。</summary>\n    internal static List<ProfileCase> Create()\n    {\n        var cases = new List<ProfileCase>();\n");
        foreach (var type in types) catalog.Append("        Add").Append(type.Identifier.ValueText).Append("(cases);\n");
        catalog.Append("        AddTransport(cases);\n        return cases;\n    }\n");
        foreach (var type in types)
        {
            output.CancellationToken.ThrowIfCancellationRequested();
            AppendType(catalog, type);
            ProjectWorkload(output, type);
        }
        AppendTransport(catalog, inputs);
        catalog.Append("}\n");
        output.AddSource("ProfileCatalog.g.cs", SourceText.From(catalog.ToString(), Encoding.UTF8));
    }

    /// <summary>只识别原负载声明上的基准标记，标记本身不会进入启动器的运行程序集。</summary>
    private static AttributeSyntax? Attribute(MemberDeclarationSyntax member, string name)
        => member.AttributeLists.SelectMany(static list => list.Attributes)
            .FirstOrDefault(item => item.Name.ToString() == name || item.Name.ToString() == name + "Attribute");

    /// <summary>目录从原参数值展开，ParamsSource 的大输入由序号在实际选中时重新构造。</summary>
    private static void AppendType(StringBuilder text, ClassDeclarationSyntax type)
    {
        var name = type.Identifier.ValueText;
        var properties = type.Members.OfType<PropertyDeclarationSyntax>()
            .Where(static property => Attribute(property, "Params") != null || Attribute(property, "ParamsSource") != null).ToArray();
        var methods = type.Members.OfType<MethodDeclarationSyntax>()
            .Where(static method => Attribute(method, "Benchmark") != null && method.Identifier.ValueText.StartsWith("Foundation", StringComparison.Ordinal))
            .OrderBy(static method => method.Identifier.ValueText, StringComparer.Ordinal).ToArray();
        if (methods.Length == 0) throw new InvalidOperationException("No candidate operations: " + name);
        text.Append("    /// <summary>展开 ").Append(name).Append(" 的原始参数和本库操作。</summary>\n    private static void Add")
            .Append(name).Append("(List<ProfileCase> cases)\n    {\n");
        for (var index = 0; index < properties.Length; index++)
        {
            var property = properties[index];
            var source = Attribute(property, "ParamsSource");
            if (source != null)
            {
                var member = SourceMember(source);
                text.Append("        var index").Append(index).Append(" = 0;\n        foreach (var p").Append(index).Append(" in new ")
                    .Append(name).Append("().").Append(member).Append(")\n        {\n        var selected").Append(index).Append(" = index")
                    .Append(index).Append("++;\n");
            }
            else
            {
                var arguments = Attribute(property, "Params")!.ArgumentList?.Arguments;
                if (arguments == null || arguments.Value.Count == 0) throw new InvalidOperationException("Empty Params: " + name);
                text.Append("        foreach (var p").Append(index).Append(" in new ").Append(property.Type.ToString()).Append("[] { ")
                    .Append(string.Join(", ", arguments.Value.Select(static argument => argument.Expression.ToString()))).Append(" })\n        {\n");
            }
        }
        text.Append("        var parameters = ").Append(properties.Length == 0 ? "string.Empty" : string.Join(" + \", \" + ", properties.Select((property, index) =>
            "nameof(" + name + "." + property.Identifier.ValueText + ") + \"=\" + Convert.ToString(p" + index + ", CultureInfo.InvariantCulture)"))).Append(";\n");
        foreach (var method in methods)
        {
            var operation = method.Identifier.ValueText.Substring("Foundation".Length);
            foreach (var parameter in properties.Select((value, index) => new { Value = value, Index = index })
                .Where(static item => Attribute(item.Value, "ParamsSource") != null && item.Value.Type.ToString() == "TextEncodingInput"))
                text.Append("        if (p").Append(parameter.Index).Append(" is not TextEncodingInput { RequiresMetadata: true } || !")
                    .Append(SymbolDisplay.FormatLiteral(operation, true)).Append(".EndsWith(\"Decode\", StringComparison.Ordinal))\n");
            text.Append("        cases.Add(new ProfileCase(").Append(SymbolDisplay.FormatLiteral(name, true)).Append(", ")
                .Append(SymbolDisplay.FormatLiteral(operation, true)).Append(", parameters, false, (security, directory) =>\n        {\n            var value = new ")
                .Append(name).Append("();\n");
            for (var index = 0; index < properties.Length; index++)
            {
                text.Append("            value.").Append(properties[index].Identifier.ValueText).Append(" = ");
                var source = Attribute(properties[index], "ParamsSource");
                text.Append(source == null ? "p" + index : "value." + SourceMember(source) + ".ElementAt(selected" + index + ")").Append(";\n");
            }
            if (method.ParameterList.Parameters.Count != 0 || method.ReturnType.ToString() == "void"
                || method.Modifiers.Any(SyntaxKind.AsyncKeyword)
                || method.ReturnType is GenericNameSyntax { Identifier.ValueText: "Task" or "ValueTask" })
                throw new InvalidOperationException("Unsupported candidate signature: " + name + "." + method.Identifier.ValueText);
            text.Append("            return new SyncMicroWorkload<").Append(name).Append(", ").Append(method.ReturnType.ToString())
                .Append(">(value, static value => { value.Prepare(); return ValueTask.CompletedTask; }, ");
            var cleanup = type.Members.OfType<MethodDeclarationSyntax>().Any(static item => Attribute(item, "GlobalCleanup") != null);
            text.Append(cleanup ? "static value => { value.Cleanup(); return ValueTask.CompletedTask; }" : "static value => ValueTask.CompletedTask")
                .Append(", static value => value.").Append(method.Identifier.ValueText).Append("());\n        }));\n");
        }
        for (var index = 0; index < properties.Length; index++) text.Append("        }\n");
        text.Append("    }\n");
    }

    /// <summary>参数源必须直接指向当前负载的属性，成员改名由 nameof 与实际声明共同约束。</summary>
    private static string SourceMember(AttributeSyntax attribute)
    {
        var argument = attribute.ArgumentList!.Arguments.Single().Expression;
        if (argument is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } invocation)
            return invocation.ArgumentList.Arguments.Single().Expression.ToString();
        throw new InvalidOperationException("ParamsSource must use nameof: " + attribute);
    }

    /// <summary>只复制原本库操作及其字段和帮助方法闭包；独立准备逻辑在启动器的同名 partial 类型内维护。</summary>
    private static void ProjectWorkload(SourceProductionContext output, ClassDeclarationSyntax type, IEnumerable<string>? operationNames = null)
    {
        var members = type.Members.Where(static member => !member.ToString().Contains("Opc.Ua.")
            && !MemberName(member).StartsWith("Official", StringComparison.Ordinal)).ToDictionary(MemberName, StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(operationNames ?? type.Members.OfType<MethodDeclarationSyntax>()
            .Where(static method => Attribute(method, "Benchmark") != null && method.Identifier.ValueText.StartsWith("Foundation", StringComparison.Ordinal))
            .Select(static method => method.Identifier.ValueText));
        foreach (var property in type.Members.OfType<PropertyDeclarationSyntax>())
            if (Attribute(property, "Params") != null || Attribute(property, "ParamsSource") != null) pending.Enqueue(property.Identifier.ValueText);
        foreach (var field in type.Members.OfType<FieldDeclarationSyntax>())
            if (field.Modifiers.Any(SyntaxKind.ConstKeyword)) pending.Enqueue(MemberName(field));
        foreach (var method in members.Values.OfType<MethodDeclarationSyntax>())
            if (method.Modifiers.Any(SyntaxKind.PrivateKeyword)) pending.Enqueue(MemberName(method));
        while (pending.Count != 0)
        {
            var name = pending.Dequeue();
            if (!selected.Add(name)) continue;
            if (!members.TryGetValue(name, out var member)) throw new InvalidOperationException("Candidate member depends on official code: " + name);
            foreach (var identifier in member.DescendantNodes().OfType<IdentifierNameSyntax>())
                if (members.ContainsKey(identifier.Identifier.ValueText)) pending.Enqueue(identifier.Identifier.ValueText);
        }
        var text = new StringBuilder(Header);
        text.Append("/// <summary>直接复用 ").Append(type.Identifier.ValueText).Append(" 的本库操作与参数，准备阶段由当前宿主负责。</summary>\ninternal sealed partial class ")
            .Append(type.Identifier.ValueText).Append("\n{\n");
        foreach (var member in members.Values.Where(member => selected.Contains(MemberName(member))))
            text.Append(member.WithAttributeLists(default).WithLeadingTrivia(member.GetLeadingTrivia()).NormalizeWhitespace().ToFullString()).Append('\n');
        text.Append("}\n");
        output.AddSource(type.Identifier.ValueText + ".g.cs", SourceText.From(text.ToString(), Encoding.UTF8));
    }

    /// <summary>显式白名单决定诊断目录，成员和参数仍从真实负载声明核对，未知条目阻止编译。</summary>
    private static void GenerateAllocationCatalog(SourceProductionContext output, Dictionary<string, string> inputs)
    {
        var types = inputs.Where(static item => item.Key.EndsWith("Benchmarks.cs", StringComparison.Ordinal))
            .SelectMany(static item => CSharpSyntaxTree.ParseText(item.Value).GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .ToDictionary(static type => type.Identifier.ValueText, StringComparer.Ordinal);
        var selected = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var text = new StringBuilder(Header);
        text.Append("/// <summary>仅提供白名单中的高分配负载，条目在编译时核对原方法和参数。</summary>\ninternal static class ProfileCatalog\n{\n")
            .Append("    /// <summary>当前白名单的网络负载使用未加密匿名通道。</summary>\n    internal static string[] SecurityNames { get; } = { \"None\" };\n")
            .Append("    /// <summary>所有工厂延后到用户选中时创建，枚举目录不准备大输入或连接。</summary>\n    internal static List<ProfileCase> Create()\n    {\n        var cases = new List<ProfileCase>();\n");
        foreach (var item in Parse(inputs["HighAllocationProfiles.xml"]).Elements())
        {
            var id = (string?)item.Attribute("Id") ?? throw new InvalidOperationException("A high-allocation profile has no identity.");
            if (!identifiers.Add(id)) throw new InvalidOperationException("Duplicate high-allocation profile: " + id);
            if (item.Name == "Transport")
            {
                var workload = (string?)item.Attribute("Workload");
                var declaration = Parse(inputs["TransportBenchmarks.xml"]).Elements()
                    .SingleOrDefault(row => (string?)row.Attribute("Name") == workload)
                    ?? throw new InvalidOperationException("Unknown transport profile: " + id);
                var batch = int.Parse((string?)item.Attribute("Batch") ?? string.Empty, CultureInfo.InvariantCulture);
                var batched = bool.Parse((string?)declaration.Attribute("Batch") ?? string.Empty);
                if (batch != 1 && (!batched || batch is not (100 or 1000)))
                    throw new InvalidOperationException("Invalid transport batch: " + id);
                text.Append("        cases.Add(new ProfileCase(").Append(SymbolDisplay.FormatLiteral(id, true))
                    .Append(", \"TCP\", \"Batch=").Append(batch.ToString(CultureInfo.InvariantCulture))
                    .Append("\", true, static (_, directory) => new TransportWorkload(")
                    .Append(SymbolDisplay.FormatLiteral(workload!, true)).Append(", ").Append(batch.ToString(CultureInfo.InvariantCulture))
                    .Append(", 1, directory)));\n");
                continue;
            }
            if (item.Name != "Micro") throw new InvalidOperationException("Unknown high-allocation profile kind: " + id);
            var name = (string?)item.Attribute("Type") ?? string.Empty;
            if (!types.TryGetValue(name, out var type)) throw new InvalidOperationException("Unknown benchmark type: " + id);
            var methodName = (string?)item.Attribute("Method") ?? string.Empty;
            var method = type.Members.OfType<MethodDeclarationSyntax>().SingleOrDefault(member => member.Identifier.ValueText == methodName);
            if (method == null || !methodName.StartsWith("Foundation", StringComparison.Ordinal) || method.ParameterList.Parameters.Count != 0
                || method.ReturnType.ToString() == "void" || method.Modifiers.Any(SyntaxKind.AsyncKeyword))
                throw new InvalidOperationException("Invalid benchmark method: " + id);
            var properties = type.Members.OfType<PropertyDeclarationSyntax>().Where(static property => Attribute(property, "Params") != null).ToArray();
            if (item.Attributes().Count() != properties.Length + 3) throw new InvalidOperationException("Unexpected profile parameters: " + id);
            var assignments = new List<string>();
            var descriptions = new List<string>();
            foreach (var property in properties)
            {
                var value = (string?)item.Attribute(property.Identifier.ValueText)
                    ?? throw new InvalidOperationException("Missing profile parameter: " + id + "." + property.Identifier.ValueText);
                var expression = property.Type.ToString() switch
                {
                    "string" => SymbolDisplay.FormatLiteral(value, true),
                    "int" => int.Parse(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                    _ => throw new InvalidOperationException("Unsupported profile parameter type: " + id)
                };
                if (!Attribute(property, "Params")!.ArgumentList!.Arguments.Any(argument => argument.Expression.ToString() == expression))
                    throw new InvalidOperationException("The profile parameter is not declared by the benchmark: " + id);
                assignments.Add(property.Identifier.ValueText + " = " + expression);
                descriptions.Add(property.Identifier.ValueText + "=" + value);
            }
            if (!selected.TryGetValue(name, out var operations)) selected.Add(name, operations = new List<string>());
            if (!operations.Contains(methodName)) operations.Add(methodName);
            text.Append("        cases.Add(new ProfileCase(").Append(SymbolDisplay.FormatLiteral(id, true)).Append(", ")
                .Append(SymbolDisplay.FormatLiteral(methodName.Substring("Foundation".Length), true)).Append(", ")
                .Append(SymbolDisplay.FormatLiteral(string.Join(", ", descriptions), true)).Append(", false, static (_, _) =>\n        {\n            var value = new ")
                .Append(name).Append(" { ").Append(string.Join(", ", assignments)).Append(" };\n            return new SyncMicroWorkload<")
                .Append(name).Append(", ").Append(method.ReturnType.ToString())
                .Append(">(value, static value => { value.Prepare(); return ValueTask.CompletedTask; }, static _ => ValueTask.CompletedTask, static value => value.")
                .Append(methodName).Append("());\n        }));\n");
        }
        if (identifiers.Count == 0) throw new InvalidOperationException("The high-allocation profile catalog is empty.");
        text.Append("        return cases;\n    }\n}\n");
        foreach (var pair in selected)
        {
            var declared = types[pair.Key].Members.OfType<MethodDeclarationSyntax>()
                .Where(static method => Attribute(method, "Benchmark") != null && method.Identifier.ValueText.StartsWith("Foundation", StringComparison.Ordinal))
                .Select(static method => method.Identifier.ValueText);
            ProjectWorkload(output, types[pair.Key], pair.Value.Concat(declared).Distinct(StringComparer.Ordinal));
        }
        output.AddSource("ProfileCatalog.g.cs", SourceText.From(text.ToString(), Encoding.UTF8));
    }

    /// <summary>字段、属性和方法的源名称作为闭包键，遇到重载等不支持的声明时由生成诊断拒绝。</summary>
    private static string MemberName(MemberDeclarationSyntax member) => member switch
    {
        FieldDeclarationSyntax field => field.Declaration.Variables.Single().Identifier.ValueText,
        PropertyDeclarationSyntax property => property.Identifier.ValueText,
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        _ => throw new InvalidOperationException("Unsupported benchmark member: " + member.Kind())
    };

    /// <summary>传输目录与自动基准共用同一 XML，批次数量和聚合名称在编译时展开。</summary>
    private static void AppendTransport(StringBuilder text, Dictionary<string, string> inputs)
    {
        text.Append("    /// <summary>每个网络条目在启动时选择本库通道保护。</summary>\n    private static void AddTransport(List<ProfileCase> cases)\n    {\n");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Parse(inputs["TransportBenchmarks.xml"]).Elements())
        {
            var name = (string?)item.Attribute("Name") ?? throw new InvalidOperationException("A transport workload name is missing.");
            if (item.Name != "Workload" || !names.Add(name)) throw new InvalidOperationException("Invalid transport workload: " + name);
            foreach (var size in bool.Parse((string?)item.Attribute("Batch") ?? string.Empty) ? new[] { 1, 100, 1000 } : new[] { 1 })
                AppendTransportCase(text, name, size);
        }
        foreach (var item in Parse(inputs["AggregateBenchmarks.xml"]).Elements())
        {
            var name = "Aggregate." + (string?)item.Attribute("Name");
            if (!names.Add(name)) throw new InvalidOperationException("Duplicate aggregate workload: " + name);
            AppendTransportCase(text, name, 1);
        }
        text.Append("    }\n");
    }

    /// <summary>目录 XML 仅在编译时读取，禁止 DTD 与外部实体。</summary>
    private static XElement Parse(string input)
    {
        using var source = new StringReader(input);
        using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XElement.Load(reader);
    }

    /// <summary>网络工厂只在选中后创建本库连接，目录枚举不打开端口。</summary>
    private static void AppendTransportCase(StringBuilder text, string name, int batch)
        => text.Append("        cases.Add(new ProfileCase(\"TCP\", ").Append(SymbolDisplay.FormatLiteral(name, true))
            .Append(", \"Batch=").Append(batch.ToString(CultureInfo.InvariantCulture))
            .Append("\", true, static (security, directory) => new TransportWorkload(")
            .Append(SymbolDisplay.FormatLiteral(name, true)).Append(", ").Append(batch.ToString(CultureInfo.InvariantCulture)).Append(", security, directory)));\n");
}
