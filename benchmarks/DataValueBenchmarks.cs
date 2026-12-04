using System;
using System.Buffers;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 对照批量数据值的 Binary 编解码，包含 UInt64、品质、双时标与皮秒，避免只测裸数值数组。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class DataValueBenchmarks
{
    /// <summary>
    /// 新库预构建的业务输入，计量内不进行模型转换。
    /// </summary>
    private UaDataValue[] _values = null!;

    /// <summary>
    /// 官方相同字段与形状的输入，采用其当前值类型与 Variant 路径。
    /// </summary>
    private Opc.Ua.DataValue[] _officialValues = null!;

    /// <summary>
    /// 两侧共用已经逐字节验证的线格式正文。
    /// </summary>
    private byte[] _encoded = null!;

    /// <summary>
    /// 官方上下文不计入每次操作，但解码器自身成本仍包含在计量内。
    /// </summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>
    /// 两侧使用相同消息、数组、字符串与嵌套预算。
    /// </summary>
    private readonly UaEncodingLimits _limits = new();

    /// <summary>
    /// 一次操作是一整个批次数组，与计划 B01 的 1/100/1000 个数据值对齐。
    /// </summary>
    [Params(1, 100, 1000)]
    public int ValueCount { get; set; }

    /// <summary>
    /// 建立确定性的极值与时间数据，在测量前核对双方编码及每个返回字段。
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
        _values = new UaDataValue[ValueCount];
        _officialValues = new Opc.Ua.DataValue[ValueCount];
        for (var index = 0; index < ValueCount; index++)
        {
            var source = DateTime.UnixEpoch.AddTicks(index * 1234567L);
            var server = source.AddTicks(7);
            var value = ulong.MaxValue - (uint)index;
            var status = index % 2 == 0 ? UaStatusCodes.Good : UaStatusCodes.Uncertain;
            _values[index] = new UaDataValue(new UaVariant(UaBuiltInType.UInt64, value), status, source, server, 123, 456);
            _officialValues[index] = new Opc.Ua.DataValue(Opc.Ua.Variant.From(value), new Opc.Ua.StatusCode(status),
                new Opc.Ua.DateTimeUtc(source), new Opc.Ua.DateTimeUtc(server), 123, 456);
        }

        var official = OfficialEncode();
        var generated = FoundationEncode();
        if (!official.Span.SequenceEqual(generated.Span))
        {
            throw new InvalidOperationException("DataValue benchmark wire bytes differ.");
        }

        _encoded = generated.ToArray();
        var officialDecoded = OfficialDecode();
        var decoded = FoundationDecode();
        if (officialDecoded.Length != ValueCount || decoded.Length != ValueCount)
        {
            throw new InvalidOperationException("DataValue benchmark decoded the wrong array length.");
        }

        for (var index = 0; index < ValueCount; index++)
        {
            var expected = _values[index];
            var other = officialDecoded.Span[index];
            if (decoded.Span[index] != expected || other.WrappedValue.GetUInt64() != (ulong)expected.Value!.Value.Value!
                || other.StatusCodeValue != expected.StatusCode || other.SourceTimestamp.ToDateTime() != expected.SourceTimestamp
                || other.ServerTimestamp.ToDateTime() != expected.ServerTimestamp
                || other.SourcePicoseconds != expected.SourcePicoseconds || other.ServerPicoseconds != expected.ServerPicoseconds)
            {
                throw new InvalidOperationException("DataValue benchmark did not preserve every field.");
            }
        }
    }

    /// <summary>
    /// 官方编码器使用当前数组 API，输出为调用方拥有且可独立保留的缓冲视图。
    /// </summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Encode")]
    public ReadOnlyMemory<byte> OfficialEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Opc.Ua.BinaryEncoder(buffer, _context);
        writer.WriteDataValueArray(null, new Opc.Ua.ArrayOf<Opc.Ua.DataValue>(_officialValues.AsMemory()));
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 新库写出同一个协议数组；循环是数组编码工作本身，不是重复基准操作。
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("Encode")]
    public ReadOnlyMemory<byte> FoundationEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, _limits);
        writer.WriteArrayLength(_values.Length);
        foreach (var value in _values)
        {
            writer.WriteDataValue(value);
        }

        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 官方返回自有数据值数组，无额外复制或装箱转换。
    /// </summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Decode")]
    public ReadOnlyMemory<Opc.Ua.DataValue> OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        return reader.ReadDataValueArray(null).Memory;
    }

    /// <summary>
    /// 新库同样返回自有数据值数组，保留每个值的品质和双时标。
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("Decode")]
    public ReadOnlyMemory<UaDataValue> FoundationDecode()
    {
        var reader = new UaBinaryReader(_encoded, _limits);
        var count = reader.ReadArrayLength(1);
        var values = new UaDataValue[count];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = reader.ReadDataValue();
        }

        reader.EnsureEnd();
        return values;
    }
}
