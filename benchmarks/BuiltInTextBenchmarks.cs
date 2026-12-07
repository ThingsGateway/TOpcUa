using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 对照全部内置值的现代 JSON 三种模式与 XML，编码、解码分别包含完整独占正文成本。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class BuiltInTextBenchmarks
{
    /// <summary>共同外层字段避免官方自动对象包装与新库裸值之间的不等价比较。</summary>
    private const string ValueField = "Value";

    /// <summary>XML 根只承担与 JSON 根对象相同的单值包装，不参与业务类型绑定。</summary>
    private const string XmlRoot = "Envelope";

    /// <summary>双方命名空间表在同一索引保存业务 URI，完整 ExpandedNodeId 另有远程 URI。</summary>
    private const string ModelUri = "urn:benchmark:local";

    /// <summary>破坏源正文验证返回值所有权，不能用借用 JsonDocument 或 XML 缓冲取得优势。</summary>
    private const byte SourcePoison = 0xA5;

    /// <summary>XML 输出使用与新库相同的严格 UTF-8，独占结果不包含 BOM。</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>官方上下文和新库文本上下文具有相同目录、字段、消息、数组及递归配额。</summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>固定文本上下文只在准备阶段建立，不在逐消息成本中重复创建目录。</summary>
    private UaTextEncodingContext _textContext = null!;

    /// <summary>配额检查保持开启，数组返回值及中间存储全部计入对应实现。</summary>
    private readonly UaEncodingLimits _limits = new();

    /// <summary>官方编码器使用与新库完全对应的现代模式选项。</summary>
    private Opc.Ua.JsonEncoderOptions _officialOptions = null!;

    /// <summary>新库 JSON 选项在准备阶段固定，Variant 在 RawData 模式仍保存必要类型身份。</summary>
    private UaJsonEncodingOptions _candidateOptions = null!;

    /// <summary>通过双向交叉解码确认等价后，双方解码测量消费相同的官方线正文。</summary>
    private byte[] _encoded = null!;

    /// <summary>每项输入形成双实现的编码和解码，模式和形状身份在完整报告中保留。</summary>
    [ParamsSource(nameof(Inputs))]
    public TextEncodingInput Input { get; set; } = null!;

    /// <summary>枚举四种模式的全部 240 种合法类型与规模，XML 使用含转义与换行的合法字符串。</summary>
    public IEnumerable<TextEncodingInput> Inputs
    {
        get
        {
            foreach (var format in new[] { "JsonCompact", "JsonVerbose", "JsonRawData", "Xml" })
            {
                var values = BuiltInBinaryInputs.Create(format == "Xml", true).ToArray();
                var named = values.ToDictionary(static value => value.Name, StringComparer.Ordinal);
                foreach (var value in values)
                {
                    var expected = format != "Xml" && value.Name.EndsWith(".NullArray", StringComparison.Ordinal)
                        ? named[value.Name.Replace(".NullArray", ".EmptyArray", StringComparison.Ordinal)]
                        : value;
                    yield return new TextEncodingInput(format, value, expected);
                }
            }
        }
    }

    /// <summary>
    /// 核对两方自产与交叉解码的完整值、矩阵和所有权，文本词法差异不通过忽略业务字段来掩盖。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        _context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        _context.MaxArrayLength = _limits.MaxArrayLength;
        _context.MaxMessageSize = _limits.MaxMessageLength;
        _context.MaxStringLength = _limits.MaxByteStringLength;
        _context.MaxByteStringLength = _limits.MaxByteStringLength;
        _context.MaxEncodingNestingLevels = _limits.MaxDepth;
        _context.NamespaceUris.Append(ModelUri);
        var servers = new[] { "urn:benchmark:server:local", "urn:benchmark:server:one", "urn:benchmark:server:two", "urn:benchmark:server:remote" };
        foreach (var server in servers) _context.ServerUris.Append(server);
        _textContext = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, ModelUri }, servers, _limits);
        (_officialOptions, _candidateOptions) = Input.Format switch
        {
            "JsonCompact" => (Opc.Ua.JsonEncoderOptions.Compact, UaJsonEncodingOptions.Compact),
            "JsonVerbose" => (Opc.Ua.JsonEncoderOptions.Verbose, UaJsonEncodingOptions.Verbose),
            "JsonRawData" => (Opc.Ua.JsonEncoderOptions.RawData, UaJsonEncodingOptions.RawData),
            "Xml" => (Opc.Ua.JsonEncoderOptions.Verbose, UaJsonEncodingOptions.Verbose),
            _ => throw new InvalidOperationException("The text benchmark format is not supported.")
        };
        var official = OfficialEncode();
        var candidate = FoundationEncode();
        if (Input.RequiresMetadata)
        {
            using var first = JsonDocument.Parse(official);
            using var second = JsonDocument.Parse(candidate);
            if (!JsonElement.DeepEquals(first.RootElement, second.RootElement))
                throw new InvalidOperationException("RawData encoders did not produce the same complete metadata-dependent payload: " + Input);
            return;
        }
        foreach (var body in new[] { official, candidate })
        {
            _encoded = body;
            var officialValue = OfficialDecode();
            var candidateValue = FoundationDecode();
            Validate(officialValue, candidateValue);
            Array.Fill(body, SourcePoison);
            Validate(officialValue, candidateValue);
        }
        _encoded = OfficialEncode();
    }

    /// <summary>两方值分别与独立声明的完整预期比较，不把彼此一致但都错误当作通过。</summary>
    private void Validate(Opc.Ua.Variant official, UaVariant candidate)
    {
        if (!Binary(official).AsSpan().SequenceEqual(Binary(Input.Expected.Official))
            || !Binary(candidate).AsSpan().SequenceEqual(Binary(Input.Expected.Candidate)))
            throw new InvalidOperationException("Text benchmark values, dimensions or ownership differ: " + Input
                + "; official=" + Describe(official) + "; expectedOfficial=" + Describe(Input.Expected.Official)
                + "; candidate=" + Describe(candidate) + "; expectedCandidate=" + Describe(Input.Expected.Candidate));
    }

    /// <summary>以完整Binary正文核对官方类型和值，等价的URI映射不因包装对象的Equals实现不同而误判。</summary>
    private byte[] Binary(Opc.Ua.Variant value)
    {
        var output = new ArrayBufferWriter<byte>();
        using var writer = new Opc.Ua.BinaryEncoder(output, _context);
        writer.WriteVariant(null, value);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>新库独立生成完整Binary字段序列，来源破坏前后的检查都不进入性能计量。</summary>
    private byte[] Binary(UaVariant value)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output, _limits);
        writer.WriteVariant(value);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>异常只展示完整Binary正文的有限前缀，实际相等判断始终覆盖全部字节。</summary>
    private string Describe(Opc.Ua.Variant value)
    {
        var bytes = Binary(value);
        return Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 1024)));
    }

    /// <summary>候选异常诊断限制输出长度，不裁剪实际字段校验或基准负载。</summary>
    private string Describe(UaVariant value)
    {
        var bytes = Binary(value);
        return Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 1024)));
    }

    /// <summary>官方以公开池化入口直接生成 UTF-8，最终复制与新库保持相同独占数组合同。</summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Encode")]
    public byte[] OfficialEncode()
    {
        if (Input.Format == "Xml")
        {
            using var output = new MemoryStream();
            using var xml = XmlWriter.Create(output, new XmlWriterSettings
            {
                Encoding = StrictUtf8, OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize, CloseOutput = false
            });
            using var writer = new Opc.Ua.XmlEncoder(new XmlQualifiedName(XmlRoot, Opc.Ua.Namespaces.OpcUaXsd), xml, _context);
            writer.WriteVariant(ValueField, Input.Value.Official);
            writer.Close();
            return output.ToArray();
        }
        using var buffer = new Opc.Ua.PooledBufferWriter();
        using (var writer = new Opc.Ua.JsonEncoder(buffer, _context, _officialOptions))
            writer.WriteVariant(ValueField, Input.Value.Official);
        return buffer.WrittenMemory.ToArray();
    }

    /// <summary>新库保留根包装、完整字段检查、词法写入器和最终独占副本的全部成本。</summary>
    [Benchmark]
    [BenchmarkCategory("Encode")]
    public byte[] FoundationEncode()
    {
        if (Input.Format == "Xml")
        {
            using var writer = new UaXmlWriter(_textContext, _limits);
            writer.StartElement(XmlRoot);
            writer.WriteVariant(ValueField, Input.Value.Candidate);
            writer.EndElement();
            return writer.GetEncodedBytes();
        }
        using var json = new UaJsonWriter(_textContext, _limits, _candidateOptions);
        json.StartObject();
        json.WriteProperty(ValueField);
        json.WriteVariant(Input.Value.Candidate);
        json.EndObject();
        return json.GetEncodedBytes();
    }

    /// <summary>官方解码直接消费相同 UTF-8，不在测量外预建 JsonDocument 或 XML DOM。</summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Decode")]
    public Opc.Ua.Variant OfficialDecode()
    {
        if (Input.Format == "Xml")
        {
            using var stream = new MemoryStream(_encoded, false);
            using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            using var reader = new Opc.Ua.XmlDecoder(null, xml, _context);
            return reader.ReadVariant(ValueField);
        }
        using var json = new Opc.Ua.JsonDecoder(new ReadOnlySequence<byte>(_encoded), _context);
        return json.ReadVariant(ValueField);
    }

    /// <summary>新库使用相同正文并确认根完整消费，返回值不能依赖读取器或来源缓冲继续存活。</summary>
    [Benchmark]
    [BenchmarkCategory("Decode")]
    public UaVariant FoundationDecode()
    {
        if (Input.Format == "Xml")
        {
            using var reader = new UaXmlReader(_encoded, _textContext, _limits);
            if (!reader.StartElement(XmlRoot)) throw new InvalidOperationException("The XML benchmark root is missing.");
            var value = reader.ReadVariant(ValueField);
            reader.EndElement();
            reader.EnsureEnd();
            return value;
        }
        var json = new UaJsonReader(_encoded, _textContext, _limits);
        json.StartObject();
        if (!json.HasProperty && Input.Value.Candidate.Type == UaBuiltInType.Null)
        {
            json.EndObject();
            json.EnsureEnd();
            return default;
        }
        if (!json.PropertyEquals(ValueField)) throw new InvalidOperationException("The JSON benchmark field is missing.");
        json.ReadPropertyValue();
        var result = json.ReadVariant();
        json.EndObject();
        json.EnsureEnd();
        return result;
    }
}
