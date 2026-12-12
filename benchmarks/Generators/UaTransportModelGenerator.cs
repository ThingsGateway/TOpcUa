using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace TOpcUa.Generators;

/// <summary>将共同模型字段生成各自原生的强类型编解码器和固定身份工厂。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class UaTransportModelGenerator : IIncrementalGenerator
{
    /// <summary>输入缺失字段或身份范围错误时阻止生成不完整的静态模型。</summary>
    private static readonly DiagnosticDescriptor InvalidInput = new("TOPCUA903", "Invalid static transport model", "{0}",
        "Benchmark", DiagnosticSeverity.Error, true);

    /// <summary>仅消费显式模型输入，官方与候选分别绑定自己的原生编解码 API。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var inputs = context.AdditionalTextsProvider
            .Where(static file => Path.GetFileName(file.Path).Equals("StaticTransportModels.xml", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, token) => file.GetText(token)?.ToString() ?? string.Empty);
        var official = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName == "ReferenceTransportHost");
        context.RegisterSourceOutput(inputs.Combine(official), static (output, pair) => Generate(output, pair.Left, pair.Right));
    }

    /// <summary>每个模型身份生成不同 CLR 类型，正文序列化由共同字段声明直接展开。</summary>
    private static void Generate(SourceProductionContext output, string input, bool official)
    {
        try
        {
            using var text = new StringReader(input);
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            var fields = root.Element("Record")?.Elements("Field").ToArray() ?? Array.Empty<XElement>();
            var special = root.Elements("Special").Select(static item => (string?)item.Attribute("Name") + ":"
                + (string?)item.Attribute("Id") + ":" + (string?)item.Attribute("Kind")).ToArray();
            if (root.Name != "StaticTransportModels" || (string?)root.Attribute("NamespaceUri") != "urn:topcua:transport:runtime-model"
                || (string?)root.Attribute("MaximumTypes") != "1000" || fields.Length != 3
                || (string?)fields[0].Attribute("Name") != "Number" || (string?)fields[0].Attribute("Type") != "Int32"
                || (string?)fields[1].Attribute("Name") != "Label" || (string?)fields[1].Attribute("Type") != "String"
                || (string?)fields[2].Attribute("Name") != "Samples" || (string?)fields[2].Attribute("Type") != "DoubleArray"
                || !special.SequenceEqual(new[] { "OptionalRecord:1002:OptionalStructure", "Container:1003:SubtypedStructure",
                    "State:1004:Enumeration", "Flags:1005:OptionSet" }))
                throw new InvalidOperationException("The static transport model schema does not match the wire contract.");
            var source = new StringBuilder("#nullable enable\nusing System;\nusing System.Linq;\n");
            source.Append(official ? "using Opc.Ua;\n" : "using TOpcUa;\nusing System.Buffers;\n");
            source.Append("namespace TOpcUa.TransportBenchmarks;\n");
            source.Append("""
                /// <summary>静态模型中的完整枚举声明，线值与共同模型一致。</summary>
                [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<StaticModelState>))]
                internal enum StaticModelState
                {
                    /// <summary>停止状态的标准业务值。</summary>
                    Stopped = 0,
                    /// <summary>运行状态的标准业务值。</summary>
                    Running = 4,
                    /// <summary>故障状态的标准业务值。</summary>
                    Faulted = 9
                }
                """);
            source.AppendLine();
            EmitRecord(source, official);
            source.AppendLine();
            EmitSpecialRecords(source, official);
            source.AppendLine();
            for (var index = 1; index <= 1000; index++)
            {
                if (index is 2 or 3 or 4 or 5) continue;
                output.CancellationToken.ThrowIfCancellationRequested();
                source.Append("/// <summary>独立模型身份对应的强类型记录，字段由编译期共同声明定义。</summary>\n")
                    .Append("internal sealed class StaticRecord").Append(index).Append(" : StaticModelRecord\n{\n")
                    .Append("    /// <summary>将类型身份绑定到当前会话命名空间。</summary>\n    internal StaticRecord")
                    .Append(index).Append("(ushort ns) : base(ns) { }\n")
                    .Append("    /// <summary>固定的业务类型编号。</summary>\n    internal override uint TypeNumber => ")
                    .Append((1000 + index).ToString(CultureInfo.InvariantCulture)).Append("u;\n}\n");
            }
            EmitCatalog(source, official);
            if (official)
            {
                EmitFactory(source);
                EmitEnumeration(source);
            }
            output.AddSource("StaticTransportModels.g.cs", SourceText.From(source.ToString(), Encoding.UTF8));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            output.ReportDiagnostic(Diagnostic.Create(InvalidInput, Location.None, error.Message));
        }
    }

    /// <summary>字段直接调用原生标量和数组编码器，值复制保持独立数组所有权。</summary>
    private static void EmitRecord(StringBuilder source, bool official)
    {
        source.Append("""
            /// <summary>静态模型共享字段正文，派生 CLR 类型各自保留独立协议身份。</summary>
            internal abstract class StaticModelRecord
            """);
        if (official) source.Append(" : EncodeableObject");
        source.Append("""

            {
                /// <summary>当前会话的模型命名空间。</summary>
                protected readonly ushort NamespaceIndex;
                /// <summary>构造时固定当前会话绑定。</summary>
                protected StaticModelRecord(ushort ns) { NamespaceIndex = ns; }
                /// <summary>派生类型的固定数据类型编号。</summary>
                internal abstract uint TypeNumber { get; }
                /// <summary>业务整数随完整操作序号变化。</summary>
                internal int Number { get; set; }
                /// <summary>包含非 ASCII 字符的完整业务文本。</summary>
                internal string? Label { get; set; }
                /// <summary>独占的样本数组参与全部元素校验。</summary>
                internal double[]? Samples { get; set; }
                /// <summary>静态类型身份与全部字段共同参与比较。</summary>
                internal virtual bool ContentEquals(StaticModelRecord? other) => other != null && GetType() == other.GetType()
                    && NamespaceIndex == other.NamespaceIndex && Number == other.Number && Label == other.Label
                    && (Samples == null ? other.Samples == null : other.Samples != null && Samples.AsSpan().SequenceEqual(other.Samples));
            """);
        if (official)
            source.Append("""

                /// <summary>类型身份使用当前会话的数值命名空间。</summary>
                public override ExpandedNodeId TypeId => new(TypeNumber, NamespaceIndex);
                /// <summary>二进制编码身份与共享模型一致。</summary>
                public override ExpandedNodeId BinaryEncodingId => new(TypeNumber + 1000, NamespaceIndex);
                /// <summary>XML 编码身份与共享模型一致。</summary>
                public override ExpandedNodeId XmlEncodingId => new(TypeNumber + 2000, NamespaceIndex);
                /// <summary>直接使用官方原生编码器序列化强类型字段。</summary>
                public override void Encode(IEncoder encoder)
                {
                    encoder.WriteInt32(nameof(Number), Number);
                    encoder.WriteString(nameof(Label), Label);
                    encoder.WriteDoubleArray(nameof(Samples), Samples == null ? default : (ArrayOf<double>)Samples);
                }
                /// <summary>直接从官方原生解码器恢复强类型字段。</summary>
                public override void Decode(IDecoder decoder)
                {
                    Number = decoder.ReadInt32(nameof(Number));
                    Label = decoder.ReadString(nameof(Label));
                    var samples = decoder.ReadDoubleArray(nameof(Samples));
                    Samples = samples.IsNull ? null : samples.ToArray();
                }
                /// <summary>官方值比较仍核对不同 CLR 模型身份。</summary>
                public override bool IsEqual(IEncodeable? other) => other is StaticModelRecord value && ContentEquals(value);
                /// <summary>复制数组，避免模型的写入与读取共享可变正文。</summary>
                public override object Clone()
                {
                    var copy = StaticModelCatalog.Create(checked((int)TypeNumber - 1000), NamespaceIndex);
                    copy.Number = Number;
                    copy.Label = Label;
                    copy.Samples = Samples == null ? null : (double[])Samples.Clone();
                    return copy;
                }
            }
            """);
        else
            source.Append("""

                /// <summary>直接使用产品二进制编码器写入固定字段。</summary>
                internal virtual UaExtensionObject Encode()
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    var writer = new UaBinaryWriter(buffer);
                    writer.WriteInt32(Number);
                    writer.WriteString(Label);
                    writer.WriteUnmanagedArray(Samples);
                    return new UaExtensionObject(new UaNodeId(TypeNumber + 1000, NamespaceIndex), 1, buffer.WrittenSpan.ToArray());
                }
                /// <summary>调用产品解码器恢复固定字段，拒绝尾部未消费字节。</summary>
                internal virtual void Decode(UaExtensionObject extension)
                {
                    if (extension.Encoding != 1 || extension.EncodingId != new UaNodeId(TypeNumber + 1000, NamespaceIndex) || extension.Body == null)
                        throw new InvalidOperationException("The static model encoding identity is incorrect.");
                    var reader = new UaBinaryReader(extension.Body);
                    Number = reader.ReadInt32();
                    Label = reader.ReadString();
                    Samples = reader.ReadUnmanagedArray<double>();
                    reader.EnsureEnd();
                }
            }
            """);
    }

    /// <summary>为可选字段、扩展子类型和位集生成各自线布局，全部特殊类型均参与静态往返。</summary>
    private static void EmitSpecialRecords(StringBuilder source, bool official)
    {
        source.Append("""

            /// <summary>可选字段使用显式存在位区分省略与空值。</summary>
            internal sealed class StaticRecord2 : StaticModelRecord
            {
                /// <summary>绑定当前命名空间的可选记录。</summary>
                internal StaticRecord2(ushort ns) : base(ns) { }
                /// <summary>可选记录的数据类型编号。</summary>
                internal override uint TypeNumber => 1002;
                /// <summary>文本是否参与当前线值。</summary>
                internal bool HasLabel { get; set; }
                /// <summary>样本数组是否参与当前线值。</summary>
                internal bool HasSamples { get; set; }
                /// <summary>字段存在位和实际字段内容必须同时一致。</summary>
                internal override bool ContentEquals(StaticModelRecord? other) => other is StaticRecord2 value
                    && HasLabel == value.HasLabel && HasSamples == value.HasSamples && base.ContentEquals(other);
            """);
        if (official)
            source.Append("""

                /// <summary>存在掩码与可选正文由官方原生编码器顺序写出。</summary>
                public override void Encode(IEncoder encoder)
                {
                    encoder.WriteUInt32("EncodingMask", (HasLabel ? 1u : 0u) | (HasSamples ? 2u : 0u));
                    encoder.WriteInt32(nameof(Number), Number);
                    if (HasLabel) encoder.WriteString(nameof(Label), Label);
                    if (HasSamples) encoder.WriteDoubleArray(nameof(Samples), Samples == null ? default : (ArrayOf<double>)Samples);
                }
                /// <summary>解码显式存在位，省略字段恢复为默认值。</summary>
                public override void Decode(IDecoder decoder)
                {
                    var mask = decoder.ReadUInt32("EncodingMask");
                    if (mask > 3) throw new InvalidOperationException("The optional model mask is invalid.");
                    HasLabel = (mask & 1) != 0;
                    HasSamples = (mask & 2) != 0;
                    Number = decoder.ReadInt32(nameof(Number));
                    Label = HasLabel ? decoder.ReadString(nameof(Label)) : null;
                    var samples = HasSamples ? decoder.ReadDoubleArray(nameof(Samples)) : default;
                    Samples = samples.IsNull ? null : samples.ToArray();
                }
                /// <summary>复制独立数组与可选字段存在位。</summary>
                public override object Clone()
                {
                    var copy = (StaticRecord2)base.Clone();
                    copy.HasLabel = HasLabel;
                    copy.HasSamples = HasSamples;
                    return copy;
                }
            }
            """);
        else
            source.Append("""

                /// <summary>存在掩码及实际字段直接写入产品编码器。</summary>
                internal override UaExtensionObject Encode()
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    var writer = new UaBinaryWriter(buffer);
                    writer.WriteUInt32((HasLabel ? 1u : 0u) | (HasSamples ? 2u : 0u));
                    writer.WriteInt32(Number);
                    if (HasLabel) writer.WriteString(Label);
                    if (HasSamples) writer.WriteUnmanagedArray(Samples);
                    return new UaExtensionObject(new UaNodeId(2002u, NamespaceIndex), 1, buffer.WrittenSpan.ToArray());
                }
                /// <summary>从完整二进制正文恢复存在位和可选字段。</summary>
                internal override void Decode(UaExtensionObject extension)
                {
                    if (extension.Encoding != 1 || extension.EncodingId != new UaNodeId(2002u, NamespaceIndex) || extension.Body == null)
                        throw new InvalidOperationException("The optional model encoding identity is incorrect.");
                    var reader = new UaBinaryReader(extension.Body);
                    var mask = reader.ReadUInt32();
                    if (mask > 3) throw new InvalidOperationException("The optional model mask is invalid.");
                    HasLabel = (mask & 1) != 0;
                    HasSamples = (mask & 2) != 0;
                    Number = reader.ReadInt32();
                    Label = HasLabel ? reader.ReadString() : null;
                    Samples = HasSamples ? reader.ReadUnmanagedArray<double>() : null;
                    reader.EnsureEnd();
                }
            }
            """);
        source.AppendLine();
        source.Append("""

            /// <summary>子类型容器保留独立扩展身份及强类型记录正文。</summary>
            internal sealed class StaticRecord3 : StaticModelRecord
            {
                /// <summary>容器及其子类型共享当前会话命名空间。</summary>
                internal StaticRecord3(ushort ns) : base(ns) { Payload = new StaticRecord1(ns); }
                /// <summary>容器的数据类型编号。</summary>
                internal override uint TypeNumber => 1003;
                /// <summary>真正参与容器编码的强类型扩展值。</summary>
                internal StaticRecord1 Payload { get; set; }
                /// <summary>完整比较扩展正文及其独立类型身份。</summary>
                internal override bool ContentEquals(StaticModelRecord? other) => other is StaticRecord3 value && Payload.ContentEquals(value.Payload);
            """);
        if (official)
            source.Append("""

                /// <summary>通过官方扩展编码写出具名子类型。</summary>
                public override void Encode(IEncoder encoder) => encoder.WriteExtensionObject(nameof(Payload), new ExtensionObject(Payload));
                /// <summary>官方工厂必须还原确切的生成类型。</summary>
                public override void Decode(IDecoder decoder)
                {
                    if (!decoder.ReadExtensionObject(nameof(Payload)).TryGetValue(out StaticRecord1? value, decoder.Context))
                        throw new InvalidOperationException("The generated subtype could not be decoded.");
                    Payload = value;
                }
                /// <summary>复制内层数组，禁止克隆与源共享可变正文。</summary>
                public override object Clone()
                {
                    var copy = (StaticRecord3)base.Clone();
                    copy.Payload = (StaticRecord1)Payload.Clone();
                    return copy;
                }
            }
            """);
        else
            source.Append("""

                /// <summary>扩展头与子类型正文都经过产品原生编码器。</summary>
                internal override UaExtensionObject Encode()
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    var writer = new UaBinaryWriter(buffer);
                    writer.WriteExtensionObject(Payload.Encode());
                    return new UaExtensionObject(new UaNodeId(2003u, NamespaceIndex), 1, buffer.WrittenSpan.ToArray());
                }
                /// <summary>读取并核对子类型，完整消费外层正文。</summary>
                internal override void Decode(UaExtensionObject extension)
                {
                    if (extension.Encoding != 1 || extension.EncodingId != new UaNodeId(2003u, NamespaceIndex) || extension.Body == null)
                        throw new InvalidOperationException("The container model encoding identity is incorrect.");
                    var reader = new UaBinaryReader(extension.Body);
                    Payload.Decode(reader.ReadExtensionObject());
                    reader.EnsureEnd();
                }
            }
            """);
        source.AppendLine();
        source.Append("""

            /// <summary>位集保留值位与有效位两个独立字节串。</summary>
            internal sealed class StaticRecord5 : StaticModelRecord
            {
                /// <summary>绑定当前命名空间的位集类型。</summary>
                internal StaticRecord5(ushort ns) : base(ns) { }
                /// <summary>位集的数据类型编号。</summary>
                internal override uint TypeNumber => 1005;
                /// <summary>当前置位值，完整正文参与往返。</summary>
                internal byte[] Value { get; set; } = Array.Empty<byte>();
                /// <summary>声明哪些值位有效。</summary>
                internal byte[] ValidBits { get; set; } = Array.Empty<byte>();
                /// <summary>位集比较包含值位和有效位。</summary>
                internal override bool ContentEquals(StaticModelRecord? other) => other is StaticRecord5 value
                    && Value.AsSpan().SequenceEqual(value.Value) && ValidBits.AsSpan().SequenceEqual(value.ValidBits);
            """);
        if (official)
            source.Append("""

                /// <summary>两个字节串由官方编码器按位集布局写出。</summary>
                public override void Encode(IEncoder encoder)
                {
                    encoder.WriteByteString(nameof(Value), ByteString.Create(Value));
                    encoder.WriteByteString(nameof(ValidBits), ByteString.Create(ValidBits));
                }
                /// <summary>分别恢复值位和有效位的完整数组。</summary>
                public override void Decode(IDecoder decoder)
                {
                    Value = decoder.ReadByteString(nameof(Value)).ToArray();
                    ValidBits = decoder.ReadByteString(nameof(ValidBits)).ToArray();
                }
                /// <summary>两个可变字节串均复制为独占正文。</summary>
                public override object Clone()
                {
                    var copy = (StaticRecord5)base.Clone();
                    copy.Value = (byte[])Value.Clone();
                    copy.ValidBits = (byte[])ValidBits.Clone();
                    return copy;
                }
            }
            """);
        else
            source.Append("""

                /// <summary>直接写入两个独立字节串。</summary>
                internal override UaExtensionObject Encode()
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    var writer = new UaBinaryWriter(buffer);
                    writer.WriteByteString(Value);
                    writer.WriteByteString(ValidBits);
                    return new UaExtensionObject(new UaNodeId(2005u, NamespaceIndex), 1, buffer.WrittenSpan.ToArray());
                }
                /// <summary>读取两个字节串并拒绝多余正文。</summary>
                internal override void Decode(UaExtensionObject extension)
                {
                    if (extension.Encoding != 1 || extension.EncodingId != new UaNodeId(2005u, NamespaceIndex) || extension.Body == null)
                        throw new InvalidOperationException("The option-set encoding identity is incorrect.");
                    var reader = new UaBinaryReader(extension.Body);
                    Value = reader.ReadByteString() ?? throw new InvalidOperationException("The option-set value is null.");
                    ValidBits = reader.ReadByteString() ?? throw new InvalidOperationException("The option-set validity is null.");
                    reader.EnsureEnd();
                }
            }
            """);
    }

    /// <summary>将每个固定编号直接映射到生成类型，运行时不搜索或激活反射类型。</summary>
    private static void EmitCatalog(StringBuilder source, bool official)
    {
        source.Append("""

            /// <summary>静态模型的固定类型工厂及完整字段验证。</summary>
            internal static class StaticModelCatalog
            {
                /// <summary>按共有模型编号直接创建真实 CLR 类型。</summary>
                internal static StaticModelRecord Create(int index, ushort ns) => index switch
                {
            """);
        for (var index = 1; index <= 1000; index++)
        {
            if (index == 4) continue;
            source.Append("        ").Append(index).Append(" => new StaticRecord").Append(index).Append("(ns),\n");
        }
        source.Append("""
                    _ => throw new ArgumentOutOfRangeException(nameof(index))
                };
                /// <summary>轮换覆盖指定规模的每个记录，完整字段随迭代变化。</summary>
                internal static StaticModelRecord Value(int iteration, ushort ns)
                {
                    var value = Create(iteration % ModelContract.TypeCount + 1, ns);
                    value.Number = iteration;
                    value.Label = ModelContract.Label;
                    value.Samples = ModelContract.Samples(iteration);
                    if (value is StaticRecord2 optional)
                    {
                        optional.HasLabel = (iteration & 1) == 0;
                        optional.HasSamples = iteration % 3 == 0;
                        if (!optional.HasLabel) optional.Label = null;
                        if (!optional.HasSamples) optional.Samples = null;
                    }
                    else if (value is StaticRecord3 container)
                    {
                        container.Payload.Number = iteration;
                        container.Payload.Label = ModelContract.Label;
                        container.Payload.Samples = ModelContract.Samples(iteration);
                    }
                    else if (value is StaticRecord5 flags)
                    {
                        flags.Value = new byte[] { (byte)(iteration & 0x89) };
                        flags.ValidBits = new byte[] { 0x89 };
                    }
                    if (value is StaticRecord3 or StaticRecord5)
                    {
                        value.Number = 0;
                        value.Label = null;
                        value.Samples = null;
                    }
                    return value;
                }
                /// <summary>枚举值轮换覆盖全部声明状态。</summary>
                internal static int StateValue(int iteration) => (int)((iteration % 3) switch
                {
                    0 => StaticModelState.Stopped, 1 => StaticModelState.Running, _ => StaticModelState.Faulted
                });
            """);
        if (official)
            source.Append("""

                /// <summary>每个显式编号注册自己的无反射构造工厂。</summary>
                internal static void Register(IEncodeableFactory factory, ushort ns)
                {
                    var builder = factory.Builder;
                    builder.AddEnumeratedType(new ExpandedNodeId(1004u, ns), new StaticStateType());
                    for (var index = 1; index <= ModelContract.TypeCount; index++)
                    {
                        if (index == 4) continue;
                        var type = new StaticModelFactory(index, ns);
                        builder.AddEncodeableType(new ExpandedNodeId((uint)(1000 + index), ns), type);
                        builder.AddEncodeableType(new ExpandedNodeId((uint)(2000 + index), ns), type);
                        builder.AddEncodeableType(new ExpandedNodeId((uint)(3000 + index), ns), type);
                    }
                    builder.Commit();
                }
            """);
        else
            source.Append("""

                /// <summary>把编译期记录布局安装为当前会话的完整静态记录模型。</summary>
                internal static UaComplexTypeRegistry Install(ushort ns)
                {
                    var fields = new[] { new UaFieldDescriptor(nameof(StaticModelRecord.Number), UaNodeIds.Int32),
                        new UaFieldDescriptor(nameof(StaticModelRecord.Label), UaNodeIds.String),
                        new UaFieldDescriptor(nameof(StaticModelRecord.Samples), UaNodeIds.Double, IsArray: true) };
                    var descriptors = new UaTypeDescriptor[ModelContract.TypeCount];
                    for (var slot = 0; slot < descriptors.Length; slot++)
                    {
                        var index = slot + 1;
                        descriptors[slot] = new UaTypeDescriptor(new UaNodeId((uint)(1000 + index), ns),
                            new UaNodeId((uint)(2000 + index), ns), ModelContract.TypeName(index), UaTypeKind.Structure,
                            fields, namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId((uint)(3000 + index), ns));
                    }
                    descriptors[1] = new UaTypeDescriptor(new UaNodeId(1002u, ns), new UaNodeId(2002u, ns), "OptionalRecord", UaTypeKind.OptionalStructure,
                        new[] { fields[0], fields[1] with { IsOptional = true }, fields[2] with { IsOptional = true } },
                        namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId(3002u, ns));
                    descriptors[2] = new UaTypeDescriptor(new UaNodeId(1003u, ns), new UaNodeId(2003u, ns), "Container", UaTypeKind.Structure,
                        new[] { new UaFieldDescriptor(nameof(StaticRecord3.Payload), UaNodeIds.Structure, AllowSubtypes: true) },
                        namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId(3003u, ns));
                    descriptors[3] = new UaTypeDescriptor(new UaNodeId(1004u, ns), default, "State", UaTypeKind.Enumeration,
                        enumMembers: new[] { new UaEnumMember(nameof(StaticModelState.Stopped), 0), new UaEnumMember(nameof(StaticModelState.Running), 4), new UaEnumMember(nameof(StaticModelState.Faulted), 9) },
                        namespaceUri: ModelContract.NamespaceUri);
                    descriptors[4] = new UaTypeDescriptor(new UaNodeId(1005u, ns), new UaNodeId(2005u, ns), "Flags", UaTypeKind.OptionSet,
                        new[] { new UaFieldDescriptor(nameof(StaticRecord5.Value), UaNodeIds.ByteString), new UaFieldDescriptor(nameof(StaticRecord5.ValidBits), UaNodeIds.ByteString) },
                        enumMembers: new[] { new UaEnumMember("Read", 0), new UaEnumMember("Write", 3), new UaEnumMember("Alarm", 7) },
                        namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId(3005u, ns));
                    var registry = new UaComplexTypeRegistry();
                    registry.InstallModels(new[] { new UaComplexTypeModel(ModelContract.NamespaceUri, "1.0.0", descriptors) });
                    return registry;
                }
            """);
        source.Append("}\n");
    }

    /// <summary>官方工厂使用直接生成构造器并暴露实际 CLR 类型。</summary>
    private static void EmitFactory(StringBuilder source)
    {
        source.Append("""

            /// <summary>官方解码工厂绑定固定模型编号与当前命名空间。</summary>
            internal sealed class StaticModelFactory : IEncodeableType
            {
                /// <summary>当前类型在共有模型中的编号。</summary>
                private readonly int _index;
                /// <summary>当前会话的命名空间绑定。</summary>
                private readonly ushort _namespaceIndex;
                /// <summary>实际生成的 CLR 类型，供官方元数据查找使用。</summary>
                public Type Type { get; }
                /// <summary>固定的 XML 模型名。</summary>
                public System.Xml.XmlQualifiedName XmlName { get; }
                /// <summary>注册一次保存元数据，创建值不使用反射。</summary>
                internal StaticModelFactory(int index, ushort ns)
                {
                    _index = index;
                    _namespaceIndex = ns;
                    Type = StaticModelCatalog.Create(index, ns).GetType();
                    XmlName = new System.Xml.XmlQualifiedName(ModelContract.TypeName(index), ModelContract.NamespaceUri);
                }
                /// <summary>直接调用与编号对应的生成构造器。</summary>
                public IEncodeable CreateInstance() => StaticModelCatalog.Create(_index, _namespaceIndex);
            }
            """);
    }

    /// <summary>官方枚举元数据与生成的 CLR 声明直接关联，不使用反射枚举成员。</summary>
    private static void EmitEnumeration(StringBuilder source)
    {
        source.Append("""

            /// <summary>静态枚举的官方原生元数据工厂。</summary>
            internal sealed class StaticStateType : IEnumeratedType
            {
                /// <summary>枚举使用实际生成的 CLR 类型。</summary>
                public Type Type => typeof(StaticModelState);
                /// <summary>枚举符号归属共同模型命名空间。</summary>
                public System.Xml.XmlQualifiedName XmlName => new("State", ModelContract.NamespaceUri);
                /// <summary>默认值与共同模型声明的停止状态一致。</summary>
                public EnumValue Default => new((int)StaticModelState.Stopped, this);
                /// <summary>未知线值保留数值且不伪造符号。</summary>
                public bool TryGetSymbol(int value, out string? symbol)
                {
                    symbol = value switch
                    {
                        0 => nameof(StaticModelState.Stopped), 4 => nameof(StaticModelState.Running),
                        9 => nameof(StaticModelState.Faulted), _ => null
                    };
                    return symbol != null;
                }
                /// <summary>符号只接受生成声明中的三个当前成员。</summary>
                public bool TryGetValue(string symbol, out int value)
                {
                    value = symbol switch
                    {
                        nameof(StaticModelState.Stopped) => 0, nameof(StaticModelState.Running) => 4,
                        nameof(StaticModelState.Faulted) => 9, _ => int.MinValue
                    };
                    return value != int.MinValue;
                }
            }
            """);
    }
}
