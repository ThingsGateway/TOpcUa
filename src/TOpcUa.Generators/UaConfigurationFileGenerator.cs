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

/// <summary>编译配置文件的标准身份与完整签名，四级模型不需要运行时XML或反射。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaConfigurationFileGenerator : IIncrementalGenerator
{
    /// <summary>任何声明错误都撤销整份输出，不留下可被误用的半份模型。</summary>
    private static readonly DiagnosticDescriptor InvalidSchema = new("TOPCUA071", "Invalid UA configuration file schema", "{0}", "Protocol", DiagnosticSeverity.Error, true);
    /// <summary>参数顺序、别名及数组秩均为固定线合同，不能被声明文本悄然改写。</summary>
    private static readonly string[] Contracts = { "Open|Mode.Byte|FileHandle.UInt32", "Close|FileHandle.UInt32|", "Read|FileHandle.UInt32,Length.Int32|Data.ByteString",
        "Write|FileHandle.UInt32,Data.ByteString|", "GetPosition|FileHandle.UInt32|Position.UInt64", "SetPosition|FileHandle.UInt32,Position.UInt64|",
        "CloseAndUpdate|FileHandle.UInt32,VersionToUpdate.VersionTime,Targets.ConfigurationUpdateTargetType[],RevertAfterTime.Duration,RestartDelayTime.Duration|UpdateResults.StatusCode[],NewVersion.VersionTime,UpdateId.Guid", "ConfirmUpdate|UpdateId.Guid|" };
    /// <summary>类型只增加自身声明，实例和声明保留完整继承属性且使用各自标准身份。</summary>
    private static readonly string[] PropertyContracts = { "LastUpdateTime.UtcTime,CurrentVersion.VersionTime,ActivityTimeout.Duration,SupportedDataType.NodeId",
        "AvailableNetworks.String[],AvailablePorts.NumericRange,MaxEndpoints.UInt16,MaxCertificateGroups.UInt16,SecurityPolicyUris.UriString[],UserTokenTypes.UserTokenPolicy[],CertificateTypes.NodeId[],CertificateGroupPurposes.NodeId[]" };

    /// <summary>同名输入必须唯一，删除或重复输入不会沿用上次成功的生成结果。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider.Where(static file => string.Equals(Path.GetFileName(file.Path), "ConfigurationFile.xml", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, token) => file.GetText(token)?.ToString() ?? string.Empty).Collect();
        context.RegisterSourceOutput(files, static (output, values) =>
        {
            if (values.IsEmpty) return;
            try
            {
                if (values.Length != 1) throw new InvalidOperationException("Exactly one configuration file declaration is required.");
                Generate(output, values[0]);
            }
            catch (Exception error) when (error is XmlException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
            { output.ReportDiagnostic(Diagnostic.Create(InvalidSchema, Location.None, error.Message)); }
        });
    }

    /// <summary>先检查全部布局和参数，最后一次发布具名身份与静态目录。</summary>
    private static void Generate(SourceProductionContext output, string source)
    {
        using var text = new StringReader(source);
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XElement.Load(reader); Check(root, "ConfigurationFile");
        var methods = root.Elements("Method").ToArray(); var layouts = root.Elements("Layout").ToArray();
        if (methods.Length != Contracts.Length || layouts.Length != 4 || root.Elements("MethodTypes").Count() != 1 || root.Elements().Count() != methods.Length + layouts.Length + 1)
            throw new InvalidOperationException("The configuration file declaration is incomplete.");
        for (var index = 0; index < methods.Length; index++)
        {
            var method = methods[index]; Check(method, "Method", "Name", "Inputs", "Outputs");
            if (method.HasElements || method.Attribute("Name")!.Value + "|" + method.Attribute("Inputs")!.Value + "|" + method.Attribute("Outputs")!.Value != Contracts[index])
                throw new InvalidOperationException("A configuration file method violates its standard contract.");
        }
        const string prefix = "#nullable enable\nusing TOpcUa.Protocol;\nnamespace TOpcUa;\n\n";
        var ids = new StringBuilder(prefix + "/// <summary>配置文件各级声明及实例的标准具名身份。</summary>\npublic static class UaConfigurationFileIds\n{\n");
        var table = new StringBuilder(prefix + "/// <summary>编译期生成的配置文件模型，只读消费完整静态签名。</summary>\ninternal static class UaConfigurationFileDeclarations\n{\n    /// <summary>四级模型共享协议合同并持有各自身份。</summary>\n    internal static readonly UaConfigurationFileLayout[] Layouts = new UaConfigurationFileLayout[]\n    {\n");
        var occupied = new HashSet<uint>(); var names = new[] { "Type", "ApplicationType", "Declaration", "Instance" };
        for (var index = 0; index < layouts.Length; index++)
        {
            var layout = layouts[index]; Check(layout, "Layout", "Name", "Id", "Properties", "Methods"); var name = names[index];
            if (layout.HasElements || layout.Attribute("Name")!.Value != name) throw new InvalidOperationException("The configuration file layout order is invalid.");
            Constant(ids, name, layout.Attribute("Id")!.Value, occupied);
            var properties = layout.Attribute("Properties")!.Value.Split(',').Select(static value => value.Split(':')).ToArray();
            var expected = index < 2 ? PropertyContracts[index] : "Size.UInt64,Writable.Boolean,UserWritable.Boolean,OpenCount.UInt16,MimeType.String,MaxByteStringLength.UInt32,LastModifiedTime.DateTime," + PropertyContracts[0] + "," + PropertyContracts[1];
            if (properties.Any(static value => value.Length != 3) || string.Join(",", properties.Select(static value => value[0] + "." + value[2])) != expected)
                throw new InvalidOperationException("The configuration file properties violate their standard contract.");
            table.Append("        new(\"").Append(name).Append("\", UaConfigurationFileIds.").Append(name).Append(", new UaConfigurationFileProperty[] { ");
            foreach (var property in properties)
            {
                Constant(ids, name + property[0], property[1], occupied); var array = property[2].EndsWith("[]", StringComparison.Ordinal);
                var type = array ? property[2].Substring(0, property[2].Length - 2) : property[2];
                table.Append("new(\"").Append(property[0]).Append("\", UaConfigurationFileIds.").Append(name).Append(property[0]).Append(", ")
                    .Append(DataType(type)).Append(", UaValueRanks.").Append(array ? "OneDimension" : "Scalar").Append("), ");
            }
            table.Append("}, new UaConfigurationFileMethod[] { ");
            var selected = index == 0 ? methods.Skip(6).ToArray() : index == 1 ? Array.Empty<XElement>() : methods;
            AppendMethods(table, ids, name, layout.Attribute("Methods")!.Value, selected, occupied);
            table.Append("}),\n");
        }
        var types = root.Element("MethodTypes")!; Check(types, "MethodTypes", "Identities");
        if (types.HasElements) throw new InvalidOperationException("Configuration method types cannot contain child elements.");
        table.Append("    };\n    /// <summary>两种配置专用方法类型具有完整标准签名。</summary>\n    internal static readonly UaConfigurationFileMethod[] MethodTypes = new UaConfigurationFileMethod[] { ");
        AppendMethods(table, ids, "MethodType", types.Attribute("Identities")!.Value, methods.Skip(6).ToArray(), occupied);
        table.Append("};\n}\n"); ids.Append("}\n");
        output.AddSource("UaConfigurationFileIds.g.cs", SourceText.From(ids.ToString(), Encoding.UTF8));
        output.AddSource("UaConfigurationFileDeclarations.g.cs", SourceText.From(table.ToString(), Encoding.UTF8));
    }

    /// <summary>布局中方法不得遗漏或重排，void方法不能伪造输出参数节点。</summary>
    private static void AppendMethods(StringBuilder table, StringBuilder ids, string prefix, string raw, XElement[] selected, HashSet<uint> occupied)
    {
        var entries = raw.Length == 0 ? Array.Empty<string[]>() : raw.Split(',').Select(static value => value.Split(':')).ToArray();
        if (entries.Any(static value => value.Length != 4) || !entries.Select(static value => value[0]).SequenceEqual(selected.Select(static value => value.Attribute("Name")!.Value)))
            throw new InvalidOperationException("The configuration file methods are incomplete or out of order.");
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index]; var method = selected[index]; var name = prefix + entry[0]; var hasOutput = method.Attribute("Outputs")!.Value.Length != 0;
            Constant(ids, name, entry[1], occupied); Constant(ids, name + "Input", entry[2], occupied);
            if (hasOutput) Constant(ids, name + "Output", entry[3], occupied);
            else if (entry[3] != "0") throw new InvalidOperationException("A void configuration method has an output identity.");
            table.Append("new(\"").Append(entry[0]).Append("\", UaConfigurationFileIds.").Append(name).Append(", UaConfigurationFileIds.").Append(name).Append("Input, ")
                .Append(hasOutput ? "UaConfigurationFileIds." + name + "Output" : "default").Append(", ").Append(Arguments(method.Attribute("Inputs")!.Value))
                .Append(", ").Append(Arguments(method.Attribute("Outputs")!.Value)).Append("), ");
        }
    }

    /// <summary>数据类型别名保留准确标准身份，传输层仍使用对应内建值。</summary>
    private static string DataType(string type) => type is "UtcTime" or "VersionTime" or "Duration" or "NumericRange" or "UriString" or "UserTokenPolicy" or "ConfigurationUpdateTargetType"
        ? "new UaNodeId(UaDataTypeIds." + type + ")" : "UaNodeIds." + type;
    /// <summary>封闭标准参数文本生成静态Argument，不运行时重建数组秩。</summary>
    private static string Arguments(string raw) => "new Argument[] { " + (raw.Length == 0 ? string.Empty : string.Join(", ", raw.Split(',').Select(static value =>
    {
        var pair = value.Split('.'); var array = pair[1].EndsWith("[]", StringComparison.Ordinal); var type = array ? pair[1].Substring(0, pair[1].Length - 2) : pair[1];
        return "new Argument { Name = \"" + pair[0] + "\", DataType = " + DataType(type) + ", ValueRank = UaValueRanks." + (array ? "OneDimension" : "Scalar") + " }";
    }))) + " }";
    /// <summary>所有非零身份在文件内唯一，溢出和重复以声明诊断报告。</summary>
    private static void Constant(StringBuilder output, string name, string raw, HashSet<uint> occupied)
    {
        var value = uint.Parse(raw, CultureInfo.InvariantCulture);
        if (value == 0 || !occupied.Add(value)) throw new InvalidOperationException("Configuration file identifiers must be unique and nonzero.");
        output.Append("    /// <summary>标准").Append(name).Append("身份。</summary>\n    public static readonly UaNodeId ").Append(name).Append(" = new(").Append(value).Append("u);\n");
    }
    /// <summary>不接受未知属性、命名空间和混合文本，禁止扩展片段注入生成代码。</summary>
    private static void Check(XElement element, string name, params string[] attributes)
    {
        if (element.Name != name || element.Attributes().Count() != attributes.Length || attributes.Any(value => element.Attribute(value) == null)
            || element.Nodes().OfType<XText>().Any(static value => !string.IsNullOrWhiteSpace(value.Value)))
            throw new InvalidOperationException("The configuration file declaration contains an unexpected element or attribute.");
    }
}
