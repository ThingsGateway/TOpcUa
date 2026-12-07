using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Xml;

using BenchmarkDotNet.Attributes;

using Opc.Ua;

using OfficialUnion = Opc.Ua.Encoders.Union;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 共享同一模型比较动态 Union 的实例、分支更新及完整 Binary 正文。
/// </summary>
[MemoryDiagnoser]
public class UnionValueBenchmarks
{
    /// <summary>
    /// 双方独立模型使用同一个业务命名空间 URI。
    /// </summary>
    private const string ModelNamespace = "urn:tgateway:benchmark:union";

    /// <summary>
    /// 业务模型使用第一个应用命名空间项。
    /// </summary>
    private const ushort ModelNamespaceIndex = 1;

    /// <summary>
    /// 从小型布局到支持上限，区分值实例和共享描述器的成本。
    /// </summary>
    [Params(2, 128, 10000)]
    public int FieldCount { get; set; }

    /// <summary>
    /// 所有实例共享的不可变字段计划。
    /// </summary>
    private UaTypeDescriptor _descriptor = null!;

    /// <summary>
    /// 通过公开注册器执行类型解析、配额和编解码。
    /// </summary>
    private UaComplexTypeRegistry _registry = null!;

    /// <summary>
    /// 官方共享类型通过 CreateInstance 生成值，描述器不计入每个实例的成本。
    /// </summary>
    private OfficialUnion _officialType = null!;

    /// <summary>
    /// 更新与编码使用已经选中末字段的独立值。
    /// </summary>
    private UaStructureValue _value = null!;

    /// <summary>
    /// 官方值与候选保持相同的选中字段和正文。
    /// </summary>
    private OfficialUnion _officialValue = null!;

    /// <summary>
    /// 内容相同的独立值保证比较进入字段逻辑，避免相同引用的提前返回。
    /// </summary>
    private UaStructureValue _copy = null!;

    /// <summary>
    /// 官方比较也使用独立复制的容器和同一选中分支。
    /// </summary>
    private OfficialUnion _officialCopy = null!;

    /// <summary>
    /// 官方编码上下文在测量前准备。
    /// </summary>
    private ServiceMessageContext _context = null!;

    /// <summary>
    /// 两侧复用同一不可变文本，不把调用方文本构造计入赋值。
    /// </summary>
    private readonly string _text = "设备报警😀";

    /// <summary>
    /// 官方赋值复用已创建的 Variant 包装。
    /// </summary>
    private Variant _officialText;

    /// <summary>
    /// 双方已逐字节核对的共同 Binary 输入。
    /// </summary>
    private UaExtensionObject _encoded;

    /// <summary>
    /// 末字段和首字段共同覆盖跨大型布局的分支切换。
    /// </summary>
    private int Last => FieldCount - 1;

    /// <summary>
    /// 独立构建双方模型，核对线字节、选中分支、完整读取及空 Union。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        var fields = new UaFieldDescriptor[FieldCount];
        var officialFields = new StructureField[FieldCount];
        var fieldTypes = new Dictionary<string, BuiltInType>(FieldCount, StringComparer.Ordinal);
        for (var index = 0; index < fields.Length; index++)
        {
            var name = "Field" + index.ToString(CultureInfo.InvariantCulture);
            fields[index] = new UaFieldDescriptor(name, UaNodeIds.String);
            officialFields[index] = new StructureField { Name = name, DataType = DataTypeIds.String, ValueRank = ValueRanks.Scalar };
            fieldTypes.Add(name, BuiltInType.String);
        }
        _descriptor = new UaTypeDescriptor(new UaNodeId("Choice", ModelNamespaceIndex), new UaNodeId("Choice.Binary", ModelNamespaceIndex),
            "Choice", UaTypeKind.Union, fields, namespaceUri: ModelNamespace);
        _registry = new UaComplexTypeRegistry();
        _registry.Register(new[] { _descriptor });
        _context = ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        _context.NamespaceUris.GetIndexOrAppend(ModelNamespace);
        _officialType = new OfficialUnion(new XmlQualifiedName("Choice", ModelNamespace),
            new ExpandedNodeId("Choice", ModelNamespace), new ExpandedNodeId("Choice.Binary", ModelNamespace),
            new ExpandedNodeId("Choice.Xml", ModelNamespace),
            new StructureDefinition { StructureType = StructureType.Union, Fields = officialFields.ToArrayOf() }, fieldTypes);
        _officialText = Variant.From(_text);
        _value = FoundationCreateSelected();
        _officialValue = OfficialCreateSelected();
        _encoded = _registry.Encode(_value);
        if (!_encoded.Body!.AsSpan().SequenceEqual(OfficialEncode()))
            throw new InvalidOperationException("Dynamic Union encoders produced different wire bytes.");
        var candidate = FoundationDecode();
        var official = OfficialDecode();
        if (candidate.UnionSwitch != FieldCount || official.SwitchField != FieldCount
            || !Equals(candidate[Last], _text) || official[Last].GetString() != _text
            || candidate[0] != null || !official[0].IsNull)
            throw new InvalidOperationException("Dynamic Union decoders produced different selected fields.");
        var empty = (OfficialUnion)_officialType.CreateInstance();
        using var reader = new BinaryDecoder(new byte[sizeof(uint)], _context);
        empty.Decode(reader);
        if (empty.SwitchField != 0 || FoundationCreateEmpty().UnionSwitch != 0)
            throw new InvalidOperationException("An empty dynamic Union selected a branch.");
        _copy = FoundationClone();
        _officialCopy = OfficialClone();
        if (ReferenceEquals(_value, _copy) || ReferenceEquals(_officialValue, _officialCopy)
            || !FoundationContentEquals() || !OfficialContentEquals()
            || _copy.UnionSwitch != _officialCopy.SwitchField
            || !Equals(_copy[Last], _text) || _officialCopy[Last].GetString() != _text)
            throw new InvalidOperationException("Dynamic Union copies lost their independent container or selected content.");
        if (!_registry.Encode(_copy).Body!.AsSpan().SequenceEqual(_encoded.Body))
            throw new InvalidOperationException("The dynamic Union copy changed its binary body.");
        var copiedBuffer = new ArrayBufferWriter<byte>();
        using (var writer = new BinaryEncoder(copiedBuffer, _context))
            _officialCopy.Encode(writer);
        if (!copiedBuffer.WrittenSpan.SequenceEqual(_encoded.Body))
            throw new InvalidOperationException("The official dynamic Union copy changed its binary body.");
    }

    /// <summary>
    /// 新建空值保留完整值容器分配。
    /// </summary>
    [Benchmark]
    public UaStructureValue FoundationCreateEmpty() => new(_descriptor);

    /// <summary>
    /// 官方从共享模型创建空实例。
    /// </summary>
    [Benchmark]
    public OfficialUnion OfficialCreateEmpty() => (OfficialUnion)_officialType.CreateInstance();

    /// <summary>
    /// 新建并填充末字段，包含首次选择需要的存储。
    /// </summary>
    [Benchmark]
    public UaStructureValue FoundationCreateSelected() => new(_descriptor) { [Last] = _text };

    /// <summary>
    /// 官方新实例首次选择同一个末字段。
    /// </summary>
    [Benchmark]
    public OfficialUnion OfficialCreateSelected()
    {
        var value = (OfficialUnion)_officialType.CreateInstance();
        value[Last] = _officialText;
        return value;
    }

    /// <summary>
    /// 对已有分支重复赋同一文本，调用前后保持相同状态。
    /// </summary>
    [Benchmark]
    public UaStructureValue FoundationReplaceBranch()
    {
        _value[Last] = _text;
        return _value;
    }

    /// <summary>
    /// 官方已有分支重复赋同一个不可变正文。
    /// </summary>
    [Benchmark]
    public OfficialUnion OfficialReplaceBranch()
    {
        _officialValue[Last] = _officialText;
        return _officialValue;
    }

    /// <summary>
    /// 每次从末字段切到首字段再返回，保证重复调用有相同起点。
    /// </summary>
    [Benchmark]
    public UaStructureValue FoundationSwitchBranches()
    {
        _value[0] = _text;
        _value[Last] = _text;
        return _value;
    }

    /// <summary>
    /// 官方执行同样的首末字段切换，保留其实际字段访问和存储策略。
    /// </summary>
    [Benchmark]
    public OfficialUnion OfficialSwitchBranches()
    {
        _officialValue[0] = _officialText;
        _officialValue[Last] = _officialText;
        return _officialValue;
    }

    /// <summary>
    /// 公共注册器返回独占 Binary 正文，保留 writer 和最终数组成本。
    /// </summary>
    [Benchmark]
    public byte[] FoundationEncode() => _registry.Encode(_value).Body!;

    /// <summary>
    /// 官方编码同样返回完整独占正文数组。
    /// </summary>
    [Benchmark]
    public byte[] OfficialEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new BinaryEncoder(buffer, _context);
        _officialValue.Encode(writer);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 公共注册器解码包括类型查找、逻辑配额和结果实例。
    /// </summary>
    [Benchmark]
    public UaStructureValue FoundationDecode() => _registry.Decode(_encoded)!;

    /// <summary>
    /// 官方实例从共享类型创建后完整解码相同正文。
    /// </summary>
    [Benchmark]
    public OfficialUnion OfficialDecode()
    {
        var value = (OfficialUnion)_officialType.CreateInstance();
        using var reader = new BinaryDecoder(_encoded.Body!, _context);
        value.Decode(reader);
        if (reader.Position != _encoded.Body!.Length)
            throw new InvalidOperationException("The official dynamic Union decoder left trailing bytes.");
        return value;
    }

    /// <summary>
    /// 完整复制选中分支，包含公开入口的模型、深度、配额及字段类型检查。
    /// </summary>
    [Benchmark]
    public UaStructureValue FoundationClone() => _registry.DeepClone(_value);

    /// <summary>
    /// 官方通过公开复制入口创建独立值容器并保留实际字段复制成本。
    /// </summary>
    [Benchmark]
    public OfficialUnion OfficialClone() => (OfficialUnion)_officialValue.Clone();

    /// <summary>
    /// 比较内容相同的两个独立值，完整经过公开模型与字段校验。
    /// </summary>
    [Benchmark]
    public bool FoundationContentEquals() => _registry.ContentEquals(_value, _copy);

    /// <summary>
    /// 官方比较相同内容的独立副本，避免引用相同直接返回。
    /// </summary>
    [Benchmark]
    public bool OfficialContentEquals() => _officialValue.IsEqual(_officialCopy);
}
