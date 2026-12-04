using System;
using System.Buffers;
using System.Collections.Generic;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 逐项对照全部可由Variant承载的内置值和形状，不用数值数组结果外推字符串或复杂包装。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class BuiltInBinaryBenchmarks
{
    /// <summary>
    /// 破坏来源缓冲后再次检查已解码值，确认计量的返回结果具有独立正文所有权。
    /// </summary>
    private const byte SourcePoison = 0xA5;

    /// <summary>
    /// 两侧解码使用同一份已独立核对的线格式，计量内不转换模型。
    /// </summary>
    private byte[] _encoded = null!;

    /// <summary>
    /// 官方上下文在计量外配置，但每次编码器与解码器自身的成本仍然纳入。
    /// </summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>
    /// 两侧使用同等字符串、数组、消息和递归配额，不移除拒绝检查以获取收益。
    /// </summary>
    private readonly UaEncodingLimits _limits = new();

    /// <summary>
    /// 每个具名负载各自形成四个独立基准，编码与解码不能互相替代。
    /// </summary>
    [ParamsSource(nameof(Inputs))]
    public BuiltInBinaryInput Input { get; set; } = null!;

    /// <summary>
    /// 数据目录在测量外生成，包含每种内置类型的合法形状及明确的空值身份。
    /// </summary>
    public IEnumerable<BuiltInBinaryInput> Inputs => BuiltInBinaryInputs.Create();

    /// <summary>
    /// 先核对冻结程序集、独立线格式、完整值内容与正文所有权，任何差异都阻止采样。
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
        var official = OfficialEncode();
        var candidate = FoundationEncode();
        if (!official.Span.SequenceEqual(candidate.Span))
        {
            throw new InvalidOperationException("Built-in benchmark wire bytes differ: " + Input.Name);
        }

        _encoded = candidate.ToArray();
        var officialDecoded = OfficialDecode();
        var candidateDecoded = FoundationDecode();
        if (!officialDecoded.Equals(Input.Official) || !UaValueOperations.ContentEquals(candidateDecoded, Input.Candidate))
        {
            throw new InvalidOperationException("Built-in benchmark decoding did not preserve every value and dimension: " + Input.Name);
        }

        Array.Fill(_encoded, SourcePoison);
        if (!officialDecoded.Equals(Input.Official) || !UaValueOperations.ContentEquals(candidateDecoded, Input.Candidate))
        {
            throw new InvalidOperationException("Built-in benchmark decoding borrowed mutable source bytes: " + Input.Name);
        }

        official.Span.CopyTo(_encoded);
    }

    /// <summary>
    /// 官方返回独占缓冲视图，不人为增加最终数组复制。
    /// </summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Encode")]
    public ReadOnlyMemory<byte> OfficialEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Opc.Ua.BinaryEncoder(buffer, _context);
        writer.WriteVariant(null, Input.Official);
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 新库使用相同初始容量和独占输出合同，包含全部编码器及缓冲成本。
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("Encode")]
    public ReadOnlyMemory<byte> FoundationEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, _limits);
        writer.WriteVariant(Input.Candidate);
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 官方解码保留自己的原生Variant存储，不添加装箱或重新编码成本。
    /// </summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Decode")]
    public Opc.Ua.Variant OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        return reader.ReadVariant(null);
    }

    /// <summary>
    /// 新库直接返回原生Variant并核对正文完整消费，不经过官方类型转换。
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("Decode")]
    public UaVariant FoundationDecode()
    {
        var reader = new UaBinaryReader(_encoded, _limits);
        var value = reader.ReadVariant();
        reader.EnsureEnd();
        return value;
    }
}
