using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace TOpcUa.Generators;

/// <summary>信任目录的完整签名、类型及各级声明身份由编译期声明生成，不运行时解析XML。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaTrustListGenerator : IIncrementalGenerator
{
    /// <summary>坏输入不发布部分目录，诊断与其它生成器保持独立。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TOPCUA070", "Invalid UA trust list schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);
    /// <summary>完整线合同用于拒绝删除、重排或改变标准参数，数值身份仍来自声明文件。</summary>
    private static readonly string[] Contracts = { "Open|Mode.Byte|FileHandle.UInt32", "Close|FileHandle.UInt32|", "Read|FileHandle.UInt32,Length.Int32|Data.ByteString",
        "Write|FileHandle.UInt32,Data.ByteString|", "GetPosition|FileHandle.UInt32|Position.UInt64", "SetPosition|FileHandle.UInt32,Position.UInt64|",
        "OpenWithMasks|Masks.UInt32|FileHandle.UInt32", "CloseAndUpdate|FileHandle.UInt32|ApplyChangesRequired.Boolean",
        "AddCertificate|Certificate.ByteString,IsTrustedCertificate.Boolean|", "RemoveCertificate|Thumbprint.String,IsTrustedCertificate.Boolean|" };

    /// <summary>收集后判断唯一来源，重复文件和删除均不能复用陈旧输出。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider.Where(static file => string.Equals(Path.GetFileName(file.Path), "TrustList.xml", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, token) => file.GetText(token)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(files, static (output, files) =>
        {
            if (files.IsEmpty) return;
            try
            {
                if (files.Length != 1) throw new InvalidOperationException("Exactly one trust list declaration is required.");
                Generate(output, files[0]);
            }
            catch (Exception error) when (error is XmlException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
            { output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, error.Message)); }
        });
    }

    /// <summary>先严格验证全部身份与参数，再一次输出目录，所有下游共享相同静态Argument。</summary>
    private static void Generate(SourceProductionContext output, string source)
    {
        using var text = new StringReader(source);
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XElement.Load(reader); Check(root, "TrustList");
        var methods = root.Elements("Method").ToArray(); var layouts = root.Elements("Layout").ToArray();
        if (methods.Length != Contracts.Length || layouts.Length != 11 || root.Elements("MethodTypes").Count() != 1 || root.Elements().Count() != methods.Length + layouts.Length + 1)
            throw new InvalidOperationException("The trust list declaration is incomplete.");
        foreach (var pair in methods.Select(static (method, index) => (method, index)))
        {
            Check(pair.method, "Method", "Name", "Inputs", "Outputs");
            if (pair.method.HasElements || pair.method.Attribute("Name")!.Value + "|" + pair.method.Attribute("Inputs")!.Value + "|" + pair.method.Attribute("Outputs")!.Value != Contracts[pair.index])
                throw new InvalidOperationException("A trust list method does not match its standard contract.");
        }
        const string prefix = "#nullable enable\nusing TOpcUa.Protocol;\nnamespace TOpcUa;\n\n";
        var ids = new StringBuilder(prefix + "/// <summary>信任目录的标准具名节点身份。</summary>\npublic static class UaTrustListIds\n{\n");
        var table = new StringBuilder(prefix + "/// <summary>类型和各级声明共享的完整静态信任目录。</summary>\ninternal static class UaTrustListDeclarations\n{\n    /// <summary>数组仅供安装器和客户端读取，方法参数不会由反射重建。</summary>\n    internal static readonly UaTrustListLayout[] Layouts = new UaTrustListLayout[]\n    {\n");
        var occupied = new HashSet<uint>(); var names = new[] { "Type", "Group", "Folder", "Declaration", "Instance", "UserFolder", "UserDeclaration", "UserInstance", "HttpsFolder", "HttpsDeclaration", "HttpsInstance" };
        for (var index = 0; index < layouts.Length; index++)
        {
            var layout = layouts[index]; Check(layout, "Layout", "Name", "Id", "Properties", "Methods"); var name = names[index];
            if (layout.HasElements || layout.Attribute("Name")!.Value != name) throw new InvalidOperationException("The trust list layout order is invalid.");
            Constant(ids, name, layout.Attribute("Id")!.Value, occupied);
            var properties = layout.Attribute("Properties")!.Value.Split(',').Select(static value => value.Split(':')).ToArray();
            var expected = index == 0 ? new[] { "LastUpdateTime" } : new[] { "Size", "Writable", "UserWritable", "OpenCount", "LastUpdateTime" };
            if (!properties.Select(static value => value[0]).SequenceEqual(expected) || properties.Any(static value => value.Length != 2))
                throw new InvalidOperationException("The trust list properties are incomplete.");
            table.Append("        new(\"").Append(name).Append("\", UaTrustListIds.").Append(name).Append(", new UaTrustListProperty[] { ");
            foreach (var property in properties)
            {
                Constant(ids, name + property[0], property[1], occupied);
                var type = property[0] switch { "Size" => "UInt64", "OpenCount" => "UInt16", "LastUpdateTime" => "DateTime", _ => "Boolean" };
                table.Append("new(\"").Append(property[0]).Append("\", UaTrustListIds.").Append(name).Append(property[0]).Append(", UaNodeIds.").Append(type).Append("), ");
            }
            table.Append("}, new UaTrustListMethod[] { ");
            var entries = layout.Attribute("Methods")!.Value.Split(',').Select(static value => value.Split(':')).ToArray();
            var selected = index == 0 ? methods.Skip(6).ToArray() : methods;
            if (!entries.Select(static value => value[0]).SequenceEqual(selected.Select(static method => method.Attribute("Name")!.Value)) || entries.Any(static value => value.Length != 4))
                throw new InvalidOperationException("The trust list methods are incomplete.");
            for (var methodIndex = 0; methodIndex < entries.Length; methodIndex++)
            {
                var entry = entries[methodIndex]; var signature = selected[methodIndex];
                var methodName = name + entry[0]; Constant(ids, methodName, entry[1], occupied); Constant(ids, methodName + "Input", entry[2], occupied);
                var hasOutput = signature.Attribute("Outputs")!.Value.Length != 0;
                if (hasOutput) Constant(ids, methodName + "Output", entry[3], occupied);
                else if (entry[3] != "0") throw new InvalidOperationException("A void method has an unexpected output identity.");
                table.Append("new(\"").Append(entry[0]).Append("\", UaTrustListIds.").Append(methodName).Append(", UaTrustListIds.").Append(methodName).Append("Input, ")
                    .Append(hasOutput ? "UaTrustListIds." + methodName + "Output" : "default").Append(", ").Append(Arguments(signature.Attribute("Inputs")!.Value))
                    .Append(", ").Append(Arguments(signature.Attribute("Outputs")!.Value)).Append("), ");
            }
            table.Append("}),\n");
        }
        table.Append("    };\n    /// <summary>四个独立标准方法类型保留完整静态参数。</summary>\n    internal static readonly UaTrustListMethod[] MethodTypes = new UaTrustListMethod[]\n    {\n");
        var methodTypes = root.Element("MethodTypes")!; Check(methodTypes, "MethodTypes", "Identities");
        if (methodTypes.HasElements) throw new InvalidOperationException("Trust list method types cannot contain child elements.");
        var typeEntries = methodTypes.Attribute("Identities")!.Value.Split(',').Select(static value => value.Split(':')).ToArray();
        if (typeEntries.Any(static entry => entry.Length != 4) || !typeEntries.Select(static entry => entry[0]).SequenceEqual(methods.Skip(6).Select(static method => method.Attribute("Name")!.Value)))
            throw new InvalidOperationException("The trust list method types are incomplete.");
        for (var index = 0; index < typeEntries.Length; index++)
        {
            var entry = typeEntries[index]; var name = entry[0] + "MethodType"; var signature = methods[index + 6];
            Constant(ids, name, entry[1], occupied); Constant(ids, name + "Input", entry[2], occupied);
            var hasOutput = signature.Attribute("Outputs")!.Value.Length != 0;
            if (hasOutput) Constant(ids, name + "Output", entry[3], occupied);
            else if (entry[3] != "0") throw new InvalidOperationException("A void trust list method type has output arguments.");
            table.Append("        new(\"").Append(entry[0]).Append("\", UaTrustListIds.").Append(name).Append(", UaTrustListIds.").Append(name).Append("Input, ")
                .Append(hasOutput ? "UaTrustListIds." + name + "Output" : "default").Append(", ").Append(Arguments(signature.Attribute("Inputs")!.Value))
                .Append(", ").Append(Arguments(signature.Attribute("Outputs")!.Value)).Append("),\n");
        }
        ids.Append("}\n"); table.Append("    };\n}\n");
        output.AddSource("UaTrustListIds.g.cs", SourceText.From(ids.ToString(), Encoding.UTF8));
        output.AddSource("UaTrustListDeclarations.g.cs", SourceText.From(table.ToString(), Encoding.UTF8));
    }

    /// <summary>每个非零标准身份在所有布局中唯一，坏数字不能逃逸为生成器崩溃。</summary>
    private static void Constant(StringBuilder output, string name, string raw, HashSet<uint> occupied)
    {
        var value = uint.Parse(raw, CultureInfo.InvariantCulture);
        if (value == 0 || !occupied.Add(value)) throw new InvalidOperationException("Trust list identifiers must be unique and nonzero.");
        output.Append("    /// <summary>标准").Append(name).Append("身份。</summary>\n    public static readonly UaNodeId ").Append(name).Append(" = new(").Append(value).Append("u);\n");
    }
    /// <summary>参数名称和类型已匹配封闭标准合同，所有参数均为标量。</summary>
    private static string Arguments(string contract) => "new Argument[] { " + (contract.Length == 0 ? string.Empty : string.Join(", ", contract.Split(',').Select(static value =>
        { var pair = value.Split('.'); return "new Argument { Name = \"" + pair[0] + "\", DataType = UaNodeIds." + pair[1] + ", ValueRank = UaValueRanks.Scalar }"; }))) + " }";
    /// <summary>不接受未知属性、命名空间或非空文本，固定合同不能混入扩展片段。</summary>
    private static void Check(XElement value, string name, params string[] attributes)
    {
        if (value.Name != name || value.Attributes().Count() != attributes.Length || attributes.Any(attribute => value.Attribute(attribute) == null)
            || value.Nodes().OfType<XText>().Any(static text => !string.IsNullOrWhiteSpace(text.Value)))
            throw new InvalidOperationException("The trust list declaration contains an unexpected element or attribute.");
    }
}
