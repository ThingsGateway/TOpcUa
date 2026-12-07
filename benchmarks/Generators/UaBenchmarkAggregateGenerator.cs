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
using Microsoft.CodeAnalysis.Text;

namespace TGateway.OpcUa.Generators;

/// <summary>仅为显式提供聚合基准输入的宿主生成具名标准标识与预期，产品运行时不加载基准目录。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaBenchmarkAggregateGenerator : IIncrementalGenerator
{
    /// <summary>错误预期、重复函数和未知类型均阻止宿主构建，避免漏项静默成为性能结论。</summary>
    private static readonly DiagnosticDescriptor InvalidInput = new("TGUA901", "Invalid aggregate benchmark input", "{0}",
        "Benchmark", DiagnosticSeverity.Error, true);

    /// <summary>只有 AggregateBenchmarks.xml 和宿主类别改变时重新生成，计算不依赖运行时反射。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider
            .Where(static file => Path.GetFileName(file.Path).Equals("AggregateBenchmarks.xml", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, cancellationToken) => file.GetText(cancellationToken)?.ToString() ?? string.Empty);
        var reference = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName == "ReferenceTransportHost");
        context.RegisterSourceOutput(files.Combine(reference), static (output, input) => Generate(output, input.Left, input.Right));
    }

    /// <summary>以同一手算向量为两套宿主分别绑定其原生 NodeId、类型和品质常量。</summary>
    private static void Generate(SourceProductionContext output, string text, bool official)
    {
        try
        {
            using var input = new StringReader(text);
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != "AggregateBenchmarks" || root.HasAttributes)
                throw new InvalidOperationException("Expected AggregateBenchmarks root without attributes.");
            var prefix = official ? "global::Opc.Ua." : "global::TGateway.OpcUa.";
            var nodeType = prefix + (official ? "NodeId" : "UaNodeId");
            var valueType = prefix + (official ? "BuiltInType" : "UaBuiltInType");
            var statusType = official ? prefix + "StatusCode" : "uint";
            var record = Header();
            record.Append("/// <summary>一个聚合的具名协议身份及独立手算预期，数据在两个宿主中分别静态绑定。</summary>\n")
                .Append("internal sealed record AggregateInput(").Append(nodeType).Append(" Function, ").Append(valueType)
                .Append(" Type, double Value, int Milliseconds, ").Append(statusType).Append(" Status);\n");
            var catalog = Header();
            catalog.Append("/// <summary>按显式名称选择全部聚合，未知函数不回退到默认计算。</summary>\ninternal static class AggregateInputs\n{\n");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in root.Elements())
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                var name = Required(item, "Name");
                var type = Required(item, "Type");
                var quality = Required(item, "Status");
                if (item.Name != "Case" || item.HasElements || !SyntaxFacts.IsValidIdentifier(name) || !names.Add(name)
                    || type is not ("Int32" or "Double" or "StatusCode") || quality is not ("Good" or "Calculated" or "Interpolated" or "Multiple")
                    || item.Attributes().Any(static attribute => attribute.Name.LocalName is not ("Name" or "Type" or "Value" or "Milliseconds" or "Status")))
                    throw new InvalidOperationException("Invalid or duplicate aggregate benchmark case: " + name);
                var value = double.Parse(Required(item, "Value"), CultureInfo.InvariantCulture);
                var milliseconds = int.Parse(Required(item, "Milliseconds"), CultureInfo.InvariantCulture);
                if (double.IsNaN(value) || double.IsInfinity(value) || milliseconds < 0 || milliseconds > 10000)
                    throw new InvalidOperationException("Invalid aggregate benchmark expected value: " + name);
                catalog.Append("    /// <summary>函数 ").Append(name).Append(" 的完整手算结果，实例只在宿主初始化时创建一次。</summary>\n")
                    .Append("    private static readonly AggregateInput ").Append(name).Append(" = new(")
                    .Append(prefix).Append(official ? "ObjectIds.AggregateFunction_" : "UaNodeIds.AggregateFunction").Append(name).Append(", ")
                    .Append(valueType).Append('.').Append(type).Append(", ").Append(value.ToString("R", CultureInfo.InvariantCulture)).Append("d, ")
                    .Append(milliseconds.ToString(CultureInfo.InvariantCulture)).Append(", ").Append(Status(prefix, official, quality)).Append(");\n\n");
            }
            if (names.Count != 37) throw new InvalidOperationException("The aggregate benchmark inventory must contain every 37 standard functions.");
            catalog.Append("    /// <summary>名称与标准常量在编译期关联，不使用反射或从数字猜测聚合类型。</summary>\n")
                .Append("    internal static AggregateInput Get(string name) => name switch\n    {\n");
            foreach (var name in names.OrderBy(static item => item, StringComparer.Ordinal))
                catalog.Append("        ").Append(SymbolDisplay.FormatLiteral(name, true)).Append(" => ").Append(name).Append(",\n");
            catalog.Append("        _ => throw new global::System.ArgumentException(\"Unknown aggregate benchmark.\", nameof(name))\n    };\n}\n");
            output.AddSource("AggregateInput.g.cs", SourceText.From(record.ToString(), Encoding.UTF8));
            output.AddSource("AggregateInputs.g.cs", SourceText.From(catalog.ToString(), Encoding.UTF8));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidInput, Location.None, exception.Message));
        }
    }

    /// <summary>生成文件独立声明命名空间和可空上下文，不借用消费项目隐式 using。</summary>
    private static StringBuilder Header() => new("#nullable enable\nnamespace TGateway.OpcUa.TransportBenchmarks;\n\n");

    /// <summary>每项属性必须显式存在，默认值不能掩盖缺失的结果预期。</summary>
    private static string Required(XElement item, string name)
        => item.Attribute(name)?.Value ?? throw new InvalidOperationException("Missing aggregate benchmark attribute: " + name);

    /// <summary>品质由双方原生具名常量组成，避免原始数字状态码失去协议含义。</summary>
    private static string Status(string prefix, bool official, string quality)
    {
        if (official)
            return quality == "Good" ? prefix + "StatusCodes.Good" : prefix + "StatusCodes.Good.WithAggregateBits(" + prefix
                + "AggregateBits." + (quality == "Multiple" ? "Calculated | " + prefix + "AggregateBits.MultipleValues" : quality) + ")";
        return quality switch
        {
            "Good" => prefix + "UaStatusCodes.Good",
            "Interpolated" => prefix + "UaStatusCodeMasks.DataValueInfoType | " + prefix + "UaStatusCodeMasks.HistorianInterpolated",
            "Multiple" => prefix + "UaStatusCodeMasks.DataValueInfoType | " + prefix + "UaStatusCodeMasks.HistorianCalculated | " + prefix + "UaStatusCodeMasks.HistorianMultipleValues",
            _ => prefix + "UaStatusCodeMasks.DataValueInfoType | " + prefix + "UaStatusCodeMasks.HistorianCalculated"
        };
    }
}
