using System;
using System.Buffers;

using BenchmarkDotNet.Attributes;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>对照完整不透明节点的独占解码，跨段负载分别覆盖长度前缀、正文及最后一字节。</summary>
[MemoryDiagnoser]
public class OpaqueNodeIdDecodingBenchmarks
{
    /// <summary>覆盖小字段、较大的小对象堆字段以及大对象堆字段，单位为标识正文的字节数。</summary>
    [Params(1024, 65536, 262144)]
    public int Length { get; set; }

    /// <summary>连续入口与不同跨段位置均保持在完整基准集合中。</summary>
    [Params("Contiguous", "PrefixSplit", "BodySplit", "TailSplit")]
    public string Shape { get; set; } = null!;

    /// <summary>双方消费完全相同的线字节。</summary>
    private byte[] _wire = null!;

    /// <summary>消息段在准备阶段固定，解码操作只创建结果和必要的读取器。</summary>
    private ReadOnlySequence<byte> _sequence;

    /// <summary>官方上下文在计量外创建，配额与本库缺省值对齐。</summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>核对双方独立编码、完整标识、最大命名空间和覆写输入后的结果所有权。</summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        var limits = UaEncodingLimits.Default;
        _context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        _context.MaxArrayLength = limits.MaxArrayLength;
        _context.MaxMessageSize = limits.MaxMessageLength;
        _context.MaxStringLength = limits.MaxByteStringLength;
        _context.MaxByteStringLength = limits.MaxByteStringLength;
        _context.MaxEncodingNestingLevels = limits.MaxDepth;
        var input = new byte[Length];
        for (var index = 0; index < input.Length; index++) input[index] = (byte)(index * 31 + 7);
        var expected = new UaNodeId(input, ushort.MaxValue);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(expected);
        var officialBuffer = new ArrayBufferWriter<byte>();
        using (var officialWriter = new Opc.Ua.BinaryEncoder(officialBuffer, _context))
            officialWriter.WriteNodeId(null, Opc.Ua.NodeId.Parse(expected.ToString()));
        if (!buffer.WrittenSpan.SequenceEqual(officialBuffer.WrittenSpan))
            throw new InvalidOperationException("Opaque NodeId benchmark wire bytes differ.");
        _wire = buffer.WrittenSpan.ToArray();
        if (Shape == "Contiguous")
            _sequence = new ReadOnlySequence<byte>(_wire);
        else
        {
            var split = Shape switch
            {
                "PrefixSplit" => 4,
                "BodySplit" => 32,
                "TailSplit" => _wire.Length - 1,
                _ => throw new InvalidOperationException("Unknown opaque NodeId input shape.")
            };
            var first = new UaMessageSegment(_wire.AsMemory(0, split), 0);
            var last = first.Append(_wire.AsMemory(split));
            _sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }
        var reader = CreateReader();
        var decoded = reader.ReadNodeId();
        reader.EnsureEnd();
        using var official = CreateOfficialReader();
        var officialDecoded = official.ReadNodeId(null);
        if (!officialDecoded.TryGetValue(out Opc.Ua.ByteString officialBytes))
            throw new InvalidOperationException("The official decoder did not return an opaque identity.");
        Array.Clear(_wire);
        if (decoded != expected || officialDecoded.NamespaceIndex != ushort.MaxValue || !officialBytes.Span.SequenceEqual(input))
            throw new InvalidOperationException("A decoded opaque identity changed after its input was overwritten.");
        buffer.WrittenSpan.CopyTo(_wire);
        if (FoundationDecode() != OfficialDecode())
            throw new InvalidOperationException("Opaque NodeId decoding consumed different contents.");
    }

    /// <summary>直接解码完整标识并消费边界字节，不提前拼接输入或丢弃独占结果。</summary>
    [Benchmark]
    public int FoundationDecode()
    {
        var reader = CreateReader();
        var value = reader.ReadNodeId();
        reader.EnsureEnd();
        var bytes = value.OpaqueIdentifier.Span;
        return value.NamespaceIndex + bytes[0] + bytes[^1];
    }

    /// <summary>连续输入使用官方数组入口，跨段输入经可定位流读取，包装和结果分配计入同次操作。</summary>
    [Benchmark(Baseline = true)]
    public int OfficialDecode()
    {
        using var reader = CreateOfficialReader();
        var value = reader.ReadNodeId(null);
        if (!value.TryGetValue(out Opc.Ua.ByteString body))
            throw new InvalidOperationException("The official decoder did not return an opaque identity.");
        var bytes = body.Span;
        return value.NamespaceIndex + bytes[0] + bytes[^1];
    }

    /// <summary>连续场景覆盖公开Span入口，其余场景复用生产内部消息段读取器。</summary>
    private UaBinaryReader CreateReader() => Shape == "Contiguous" ? new UaBinaryReader(_wire) : new UaBinaryReader(_sequence);

    /// <summary>官方没有分段序列入口，使用同一输入的流视图保留等价读取和独占结果。</summary>
    private Opc.Ua.BinaryDecoder CreateOfficialReader() => Shape == "Contiguous"
        ? new Opc.Ua.BinaryDecoder(_wire, _context)
        : new Opc.Ua.BinaryDecoder(new BenchmarkSequenceStream(_sequence), _context);
}
