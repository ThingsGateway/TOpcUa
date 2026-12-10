using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>
/// 从 NodeSet2、BSD 和 C# 声明增量生成统一模型，运行时不解析模型 XML 或创建动态 CLR 类型。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaModelGenerator : IIncrementalGenerator
{
    /// <summary>
    /// 模型错误使构建失败，禁止生成少字段、错误编码身份或部分模型。
    /// </summary>
    private static readonly DiagnosticDescriptor InvalidModel = new("TGUA002", "Invalid UA business model",
        "{0}", "Protocol", DiagnosticSeverity.Error, true);

    /// <summary>
    /// NodeSet 文件扩展名决定输入管线，不扫描程序集或运行时目录。
    /// </summary>
    private const string NodeSetSuffix = ".NodeSet2.xml";

    /// <summary>
    /// 同时跟踪输入文本和可见的 MSBuild 元数据，完整验证一批输入后才输出源码。
    /// </summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(NodeSetSuffix, StringComparison.OrdinalIgnoreCase))
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (pair, cancellation) =>
            {
                var options = pair.Right.GetOptions(pair.Left);
                options.TryGetValue("build_metadata.AdditionalFiles.UaModelNamespace", out var ns);
                options.TryGetValue("build_metadata.AdditionalFiles.UaModelName", out var name);
                var fileName = Path.GetFileName(pair.Left.Path);
                var defaultName = fileName.Substring(0, fileName.Length - NodeSetSuffix.Length);
                var identifier = new StringBuilder();
                foreach (var character in defaultName)
                {
                    identifier.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');
                }
                if (identifier.Length == 0 || char.IsDigit(identifier[0]))
                {
                    identifier.Insert(0, '_');
                }
                return new UaModelInput(pair.Left.GetText(cancellation)?.ToString() ?? string.Empty,
                    string.IsNullOrEmpty(ns) ? "TGateway.OpcUa.Models" : ns!,
                    string.IsNullOrEmpty(name) ? identifier + "Model" : name!);
            }).Collect();
        var dictionaries = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".bsd", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, cancellation) => file.GetText(cancellation)?.ToString() ?? string.Empty).Collect();
        var declarations = context.SyntaxProvider.ForAttributeWithMetadataName(UaCSharpModelSchema.DataTypeAttributeName,
            static (node, cancellation) => node is Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax,
            static (attribute, cancellation) => (INamedTypeSymbol)attribute.TargetSymbol).Collect();
        var batches = inputs.Combine(dictionaries).Combine(declarations).Select(static (batch, cancellation) =>
            Prepare(batch.Left.Left, batch.Left.Right, batch.Right, cancellation));
        var documents = batches.SelectMany(static (batch, _) => batch.Inputs)
            .Select(static (input, _) => input.Text)
            .Select(static (text, cancellation) => UaNodeSetModel.ParseDocument(text, cancellation));
        var plans = batches.Combine(documents.Collect()).SelectMany(static (pair, cancellation) =>
            Link(pair.Left, pair.Right, cancellation)).WithComparer(UaModelEmissionComparer.Instance);
        var files = plans.Select(static (plan, cancellation) =>
        {
            if (plan.Error != null) return (Name: string.Empty, Body: string.Empty, Error: plan.Error);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                return (Name: plan.Input.Name + ".g.cs", Body: Emit(plan.Input, plan.Model, plan.Index!, plan.Declarations), Error: (string?)null);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return (Name: string.Empty, Body: string.Empty, Error: exception.Message);
            }
        });
        context.RegisterSourceOutput(files.Collect(), static (output, batch) =>
        {
            foreach (var file in batch)
                if (file.Error != null)
                {
                    output.ReportDiagnostic(Diagnostic.Create(InvalidModel, Location.None, file.Error));
                    return;
                }
            for (var i = 0; i < batch.Length; i++)
                output.AddSource(i.ToString(CultureInfo.InvariantCulture) + "." + batch[i].Name, SourceText.From(batch[i].Body, Encoding.UTF8));
        });
    }

    /// <summary>先计入 BSD 与 C# 声明生成的全部输入，通过整批字符预算后才交给逐文件 XML 解析。</summary>
    private static UaModelBatch Prepare(ImmutableArray<UaModelInput> inputs, ImmutableArray<string> dictionaries,
        ImmutableArray<INamedTypeSymbol> declarations, CancellationToken cancellation)
    {
        try
        {
            var models = inputs.ToList();
            var binary = new List<string>();
            UaCSharpModelSchema.Append(models, binary, declarations, cancellation);
            var schema = new UaBinaryModelSchema(dictionaries, cancellation, binary);
            long characters = schema.CharacterCount;
            foreach (var model in models)
            {
                cancellation.ThrowIfCancellationRequested();
                characters += model.Text.Length;
                if (characters > UaNodeSetModel.MaximumXmlCharacters)
                    throw new InvalidOperationException("Combined NodeSet XML exceeds the model character budget.");
            }
            return new(models.ToImmutableArray(), schema, declarations, null);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            return new(ImmutableArray<UaModelInput>.Empty, null, default, exception.Message);
        }
    }

    /// <summary>使用各文件的只读 XML 和本代专属的链接状态重建跨文件引用，任一诊断撤回整批输出。</summary>
    private static ImmutableArray<UaModelEmission> Link(UaModelBatch batch,
        ImmutableArray<(XElement? Root, string? Error)> parsed, CancellationToken cancellation)
    {
        try
        {
            if (batch.Error != null)
                return ImmutableArray.Create(new UaModelEmission(default, default, null, default, false, batch.Error));
            var models = batch.Inputs;
            var documents = UaNodeSetModel.LinkAll(parsed, batch.Binary!, cancellation);
            if (models.IsEmpty) return ImmutableArray<UaModelEmission>.Empty;
            var index = new UaTypedModelIndex(models, documents);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var result = ImmutableArray.CreateBuilder<UaModelEmission>(models.Length);
            for (var i = 0; i < models.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var input = models[i];
                ValidateName(input.Name);
                foreach (var part in input.Namespace.Split('.')) ValidateName(part);
                if (!names.Add(input.Namespace + "." + input.Name)) throw new InvalidOperationException("Duplicate generated UA model class name.");
                var model = new UaLinkedModel(documents[i].NamespaceUris, documents[i].Types);
                var references = index.ForOutput(model, out var usesAllEncodings);
                result.Add(new(input, model, references, batch.Declarations, usesAllEncodings, null));
            }
            return result.MoveToImmutable();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return ImmutableArray.Create(new UaModelEmission(default, default, null, default, false, exception.Message));
        }
    }

    /// <summary>
    /// 一次绑定当前会话 URI 索引并构造全部描述器；业务编解码复用同一计划，不执行 XML 解析。
    /// </summary>
    private static string Emit(UaModelInput input, UaLinkedModel model,
        UaTypedModelIndex typedIndex, IEnumerable<INamedTypeSymbol> declarations)
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { input.Name, "NamespaceUris", "Descriptors", "_boundNamespaceUris", "ValidateJsonContext", "Equals", "GetHashCode",
            "GetType", "ToString", "MemberwiseClone", "Finalize" };
        foreach (var type in model.Types.Values)
        {
            ValidateName(type.Name);
            foreach (var member in new[] { type.Name, type.Name + "DataTypeId", type.Name + "BinaryEncodingId", type.Name + "XmlEncodingId" })
            {
                if (!names.Add(member))
                {
                    throw new InvalidOperationException("Generated UA model member name collision: " + member);
                }
            }
        }
        var builder = new StringBuilder("#nullable enable\n\nusing System;\nusing System.Buffers;\nusing System.Collections.Generic;\nusing System.Text.Json.Serialization;\n\nusing TGateway.OpcUa;\n\nnamespace ")
            .Append(input.Namespace).Append(";\n\n");
        Documentation(builder, "构建期生成的业务模型；每个实例固定一次会话命名空间映射，不持有原始 NodeSet。", string.Empty);
        builder.Append("public sealed class ").Append(input.Name).Append(" : IUaJsonModelCodec, IUaXmlModelCodec\n{\n");
        Documentation(builder, "模型源索引到 URI 的只读目录，绑定时按 URI 查找当前会话索引。");
        builder.Append("    public static IReadOnlyList<string> NamespaceUris { get; } = Array.AsReadOnly(new string[]\n    {\n");
        foreach (var uri in model.NamespaceUris)
        {
            builder.Append("        ").Append(Literal(uri)).Append(",\n");
        }
        builder.Append("    });\n\n");
        Documentation(builder, "绑定时独占保存完整会话目录，文本codec不能把相同索引解释为另一URI。");
        builder.Append("    private readonly string[] _boundNamespaceUris;\n\n");
        Documentation(builder, "完成全部身份绑定后公开的只读计划集合，可与依赖模型一批注册。");
        builder.Append("    public IReadOnlyList<UaTypeDescriptor> Descriptors { get; }\n\n");
        foreach (var type in model.Types.Values)
        {
            Documentation(builder, "类型 " + type.Name + " 在当前会话内的数据类型身份。");
            builder.Append("    public UaNodeId ").Append(type.Name).Append("DataTypeId { get; }\n\n");
            if (type.EncodingId != null)
            {
                Documentation(builder, "类型 " + type.Name + " 的默认二进制编码身份，与数据类型身份分别保存。");
                builder.Append("    public UaNodeId ").Append(type.Name).Append("BinaryEncodingId { get; }\n\n");
            }
            if (type.XmlEncodingId != null)
            {
                Documentation(builder, "类型 " + type.Name + " 的默认 XML 编码身份，与 Binary 编码及类型节点分别保存。");
                builder.Append("    public UaNodeId ").Append(type.Name).Append("XmlEncodingId { get; }\n\n");
            }
            Documentation(builder, "类型 " + type.Name + " 的静态字段计划，原始 XML 不参与运行时编码。");
            builder.Append("    public UaTypeDescriptor ").Append(type.Name).Append(" { get; }\n\n");
        }
        Documentation(builder, "按 URI 绑定当前会话索引；未知、重复或超范围命名空间明确失败，不复用源索引。");
        builder.Append("    public ").Append(input.Name).Append("(IReadOnlyList<string> namespaceUris)\n    {\n")
            .Append("        ArgumentNullException.ThrowIfNull(namespaceUris);\n")
            .Append("        if (namespaceUris.Count == 0 || namespaceUris[0] != ").Append(Literal(UaNodeSetModel.StandardNamespace)).Append(")\n        {\n")
            .Append("            throw new ArgumentException(\"The UA standard namespace must be at index zero.\", nameof(namespaceUris));\n        }\n")
            .Append("        _boundNamespaceUris = new string[namespaceUris.Count];\n")
            .Append("        for (var index = 0; index < namespaceUris.Count; index++)\n            _boundNamespaceUris[index] = namespaceUris[index];\n")
            .Append("        var indexes = new ushort[NamespaceUris.Count];\n")
            .Append("        for (var source = 0; source < NamespaceUris.Count; source++)\n        {\n")
            .Append("            var found = -1;\n            for (var current = 0; current < namespaceUris.Count; current++)\n            {\n")
            .Append("                if (!string.Equals(NamespaceUris[source], namespaceUris[current], StringComparison.Ordinal))\n                {\n                    continue;\n                }\n")
            .Append("                if (found >= 0)\n                {\n                    throw new ArgumentException(\"Duplicate UA namespace URI.\", nameof(namespaceUris));\n                }\n")
            .Append("                found = current;\n            }\n")
            .Append("            if (found < 0 || found > ushort.MaxValue)\n            {\n                throw new ArgumentException(\"A generated model namespace is missing or out of range.\", nameof(namespaceUris));\n            }\n")
            .Append("            indexes[source] = (ushort)found;\n        }\n");
        foreach (var type in model.Types.Values)
        {
            builder.Append("        ").Append(type.Name).Append("DataTypeId = ").Append(NodeId(type.DataTypeId, model)).Append(";\n");
            if (type.EncodingId != null)
            {
                builder.Append("        ").Append(type.Name).Append("BinaryEncodingId = ").Append(NodeId(type.EncodingId, model)).Append(";\n");
            }
            if (type.XmlEncodingId != null)
                builder.Append("        ").Append(type.Name).Append("XmlEncodingId = ").Append(NodeId(type.XmlEncodingId, model)).Append(";\n");
        }
        foreach (var type in model.Types.Values)
        {
            builder.Append("        ").Append(type.Name).Append(" = new UaTypeDescriptor(").Append(type.Name).Append("DataTypeId, ")
                .Append(type.EncodingId == null ? "default" : type.Name + "BinaryEncodingId").Append(", ").Append(Literal(type.Name))
                .Append(", UaTypeKind.").Append(type.Kind).Append(",\n            fields: new UaFieldDescriptor[]\n            {\n");
            foreach (var field in type.Fields)
            {
                builder.Append("                new(").Append(Literal(field.Name)).Append(", ").Append(NodeId(field.DataType, model))
                    .Append(", IsArray: ").Append(field.Rank >= 1 ? "true" : "false")
                    .Append(", IsOptional: ").Append(field.IsOptional ? "true" : "false")
                    .Append(", AllowSubtypes: ").Append(field.AllowSubtypes ? "true" : "false")
                    .Append(", ArrayRank: ").Append(Math.Max(1, field.Rank).ToString(CultureInfo.InvariantCulture))
                    .Append(", XmlNamespaceUri: ").Append(Literal(field.XmlNamespaceUri)).Append("),\n");
            }
            var storage = type.Kind is "Enumeration" or "ScalarAlias" or "IntegerOptionSet" ? type.Storage switch
            {
                "BaseDataType" => "Variant",
                "Structure" => "ExtensionObject",
                _ => type.Storage
            } : "Int32";
            builder.Append("            }, enumStorage: UaBuiltInType.").Append(storage)
                .Append(", enumMembers: new UaEnumMember[]\n            {\n");
            foreach (var member in type.Members)
            {
                builder.Append("                new(").Append(Literal(member.Name)).Append(", ").Append(member.Value.ToString(CultureInfo.InvariantCulture))
                    .Append("L, new UaLocalizedText(").Append(Literal(member.DisplayName)).Append(", ").Append(Literal(member.DisplayLocale))
                    .Append("), new UaLocalizedText(").Append(Literal(member.Description)).Append(", ").Append(Literal(member.DescriptionLocale)).Append(")),\n");
            }
            builder.Append("            }, namespaceUri: ").Append(Literal(type.DataTypeId.NamespaceUri))
                .Append(", xmlEncodingId: ").Append(type.XmlEncodingId == null ? "default" : type.Name + "XmlEncodingId")
                .Append(", xmlNamespaceUri: ").Append(Literal(type.XmlNamespaceUri))
                .Append(", baseDataTypeId: ").Append(type.BaseDataTypeId == null ? "default" : NodeId(type.BaseDataTypeId, model))
                .Append(", inheritedFieldCount: ").Append(type.InheritedFieldCount.ToString(CultureInfo.InvariantCulture))
                .Append(", isAbstract: ").Append(type.IsAbstract ? "true" : "false").Append(");\n");
        }
        builder.Append("        Descriptors = Array.AsReadOnly(new UaTypeDescriptor[]\n        {\n");
        foreach (var type in model.Types.Values)
        {
            builder.Append("            ").Append(type.Name).Append(",\n");
        }
        builder.Append("        });\n    }\n\n");
        Documentation(builder, "独立JSON入口核对完整绑定目录，允许使用不同服务器目录但禁止会话namespace静默重绑。");
        builder.Append("    private void ValidateJsonContext(UaTextEncodingContext context)\n    {\n")
            .Append("        ArgumentNullException.ThrowIfNull(context);\n")
            .Append("        if (context.NamespaceUris.Count != _boundNamespaceUris.Length)\n")
            .Append("            throw new UaException(UaStatusCodes.BadTypeMismatch, \"JSON context does not match the generated model namespace binding.\");\n")
            .Append("        for (var index = 0; index < _boundNamespaceUris.Length; index++)\n        {\n")
            .Append("            if (!string.Equals(context.NamespaceUris[index], _boundNamespaceUris[index], StringComparison.Ordinal))\n")
            .Append("                throw new UaException(UaStatusCodes.BadTypeMismatch, \"JSON context does not match the generated model namespace binding.\");\n")
            .Append("        }\n    }\n\n");
        UaTypedModelEmitter.Append(builder, model, typedIndex, names);
        UaClassValueBindingEmitter.Append(builder, input, model, declarations, names);
        return builder.Append("}\n").ToString();
    }

    /// <summary>
    /// 四种标识在生成代码中静态构造，URI 映射只在模型绑定时执行一次。
    /// </summary>
    private static string NodeId(UaModelNodeId id, UaLinkedModel model)
    {
        if (id.NamespaceUri == UaNodeSetModel.StandardNamespace && id.Kind == 'i'
            && uint.Parse(id.Value, CultureInfo.InvariantCulture) == UaNodeSetModel.DecimalIdentifier)
            return "new UaNodeId(global::TGateway.OpcUa.Protocol.UaDataTypeIds.Decimal)";
        if (id.NamespaceUri == UaNodeSetModel.StandardNamespace && id.Kind == 'i'
            && UaNodeSetModel.BuiltInName(uint.Parse(id.Value, CultureInfo.InvariantCulture)) is { } builtIn)
        {
            return "UaNodeIds." + builtIn;
        }
        var identifier = id.Kind switch
        {
            'i' => id.Value + "u",
            's' => Literal(id.Value),
            'g' => "new Guid(" + Literal(id.Value) + ")",
            'b' => "Convert.FromBase64String(" + Literal(id.Value) + ")",
            _ => throw new InvalidOperationException("Unknown model NodeId kind.")
        };
        var namespaceIndex = model.NamespaceUris.IndexOf(id.NamespaceUri);
        if (namespaceIndex < 0)
        {
            throw new InvalidOperationException("A generated model identity namespace has not been bound.");
        }
        return "new UaNodeId(" + identifier + ", indexes[" + namespaceIndex.ToString(CultureInfo.InvariantCulture) + "])";
    }

    /// <summary>
    /// C# 字符串由 Roslyn 转义，模型中的引号和换行不能注入生成代码。
    /// </summary>
    private static string Literal(string? value)
    {
        return value == null ? "null" : SymbolDisplay.FormatLiteral(value, true);
    }

    /// <summary>
    /// 将成员摘要按声明所在层级写入生成的 C# 源码。
    /// </summary>
    private static void Documentation(StringBuilder builder, string text, string indent = "    ")
    {
        builder.Append(indent).Append("/// <summary>\n").Append(indent).Append("/// ").Append(text)
            .Append('\n').Append(indent).Append("/// </summary>\n");
    }

    /// <summary>
    /// 不自动更改公开模型名，非法标识明确产生构建诊断。
    /// </summary>
    private static void ValidateName(string name)
    {
        if (!UaModelDeclaration.IsIdentifier(name))
        {
            throw new InvalidOperationException("Invalid generated UA model identifier: " + name);
        }
    }
}

/// <summary>
/// AdditionalFile 的文本与可见构建元数据共同组成增量输入身份。
/// </summary>
internal readonly struct UaModelInput
{
    /// <summary>
    /// 文件内容、CLR 命名空间和模型绑定类名。
    /// </summary>
    internal readonly string Text, Namespace, Name;

    /// <summary>
    /// 保存不可变输入快照，不持有可变文件或配置提供者。
    /// </summary>
    internal UaModelInput(string text, string ns, string name)
    {
        Text = text;
        Namespace = ns;
        Name = name;
    }
}

/// <summary>一代允许解析的完整输入，保持 AdditionalFiles 和显式声明产生的模型顺序。</summary>
internal readonly struct UaModelBatch(ImmutableArray<UaModelInput> inputs, UaBinaryModelSchema? binary,
    ImmutableArray<INamedTypeSymbol> declarations, string? error)
{
    /// <summary>预算或声明无效时为空，避免为已拒绝的一批输入建立 XML 树。</summary>
    internal readonly ImmutableArray<UaModelInput> Inputs = inputs;
    /// <summary>与本批 NodeSet 共同使用的已校验二进制字典。</summary>
    internal readonly UaBinaryModelSchema? Binary = binary;
    /// <summary>本次编译的显式符号由链接及绑定代码生成消费。</summary>
    internal readonly ImmutableArray<INamedTypeSymbol> Declarations = declarations;
    /// <summary>输入准备的首个错误作为原有整批诊断交付。</summary>
    internal readonly string? Error = error;
}
