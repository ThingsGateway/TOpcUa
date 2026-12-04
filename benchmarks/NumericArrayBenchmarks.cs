using System;
using System.Buffers;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 在相同配额、输入与输出所有权下对照固定提交官方库的数值数组编解码。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class NumericArrayBenchmarks
{
    /// <summary>
    /// 输入在测量前生成，覆盖单值、四千字节与一兆字节正文。
    /// </summary>
    private int[] _values = null!;

    /// <summary>
    /// 两侧解码共用已经逐字节核对的输入。
    /// </summary>
    private byte[] _encoded = null!;

    /// <summary>
    /// 官方工厂及配额在测量前创建，不关闭校验以换取性能。
    /// </summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>
    /// 新库固定使用与官方相同的消息、数组、字符串和嵌套上限。
    /// </summary>
    private readonly UaEncodingLimits _limits = new();

    /// <summary>
    /// 元素数量决定实际载荷，所有运行使用相同确定性分布。
    /// </summary>
    [Params(1, 1024, 262144)]
    public int ElementCount { get; set; }

    /// <summary>
    /// 在计量外构造输入，并验证双方字节一致及各自解码内容正确。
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
        _values = new int[ElementCount];
        for (var index = 0; index < _values.Length; index++)
            _values[index] = unchecked(index * 7919 + int.MinValue);
        var official = OfficialEncode();
        var generated = FoundationEncode();
        if (!official.Span.SequenceEqual(generated.Span))
            throw new InvalidOperationException("Benchmark encoders produced different UA wire bytes.");
        _encoded = generated.ToArray();
        if (!OfficialDecode().Span.SequenceEqual(_values) || !FoundationDecode().Span.SequenceEqual(_values))
            throw new InvalidOperationException("Benchmark decoders did not preserve the expected values.");
    }

    /// <summary>
    /// 官方编码到调用方的缓冲，结果内存可独立保留，不额外要求数组复制。
    /// </summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Encode")]
    public ReadOnlyMemory<byte> OfficialEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Opc.Ua.BinaryEncoder(buffer, _context);
        writer.WriteInt32Array(null, new Opc.Ua.ArrayOf<int>(_values.AsMemory()));
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 新库编码到相同类型和初始容量的缓冲，包含相同的最终存储分配。
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("Encode")]
    public ReadOnlyMemory<byte> FoundationEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, _limits);
        writer.WriteUnmanagedArray(_values);
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 官方返回自有元素数组的只读内存视图，不增加不必要的 ToArray 复制。
    /// </summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Decode")]
    public ReadOnlyMemory<int> OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        return reader.ReadInt32Array(null).Memory;
    }

    /// <summary>
    /// 新库返回同样具有稳定所有权的元素内存，校验长度与解码分配预算。
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("Decode")]
    public ReadOnlyMemory<int> FoundationDecode()
    {
        var reader = new UaBinaryReader(_encoded, _limits);
        return reader.ReadUnmanagedArray<int>();
    }
}
