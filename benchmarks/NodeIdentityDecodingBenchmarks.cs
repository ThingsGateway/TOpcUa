using System;
using System.Buffers;

using BenchmarkDotNet.Attributes;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 对照完整节点标量流的解码成本，分别保留重复、交替和唯一身份的负载。
/// </summary>
[MemoryDiagnoser]
public class NodeIdentityDecodingBenchmarks
{
    /// <summary>
    /// 单节点覆盖首次创建，批量节点覆盖近期身份复用和连续未命中。
    /// </summary>
    [Params(1, 256)]
    public int Count { get; set; }

    /// <summary>
    /// 四类节点均经过真实 Variant 入口，GUID 同时区分标识变化和命名空间变化。
    /// </summary>
    [Params("NumericRepeat", "StringRepeat", "UnicodeRepeat", "GuidRepeat", "GuidAlternating", "GuidNamespace", "GuidUnique", "OpaqueRepeat")]
    public string Shape { get; set; } = null!;

    /// <summary>
    /// 双方共同消费的标准 Binary 正文由 Setup 独立核对。
    /// </summary>
    private byte[] _encoded = null!;

    /// <summary>
    /// 官方上下文和配额在计量外固定，读取器构造和释放保留在计量内。
    /// </summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>
    /// 核对完整线字节和节点身份，随后破坏来源缓冲验证双方结果的独占所有权。
    /// </summary>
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
        var values = new UaNodeId[Count];
        var identifier = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var other = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        var officialBuffer = new ArrayBufferWriter<byte>();
        using (var officialWriter = new Opc.Ua.BinaryEncoder(officialBuffer, _context))
        {
            for (var index = 0; index < Count; index++)
            {
                values[index] = Shape switch
                {
                    "NumericRepeat" => UaNodeIds.BaseEventType,
                    "StringRepeat" => new UaNodeId("History.Events", ushort.MaxValue),
                    "UnicodeRepeat" => new UaNodeId("设备.事件😀", ushort.MaxValue),
                    "GuidRepeat" => new UaNodeId(identifier, ushort.MaxValue),
                    "GuidAlternating" => new UaNodeId(index % 2 == 0 ? identifier : other, ushort.MaxValue),
                    "GuidNamespace" => new UaNodeId(identifier, index % 2 == 0 ? (ushort)1 : ushort.MaxValue),
                    "GuidUnique" => new UaNodeId(new Guid(index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ushort.MaxValue),
                    "OpaqueRepeat" => new UaNodeId(new byte[] { 1, 2, 3 }, ushort.MaxValue),
                    _ => throw new InvalidOperationException("Unknown node identity workload.")
                };
                writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, values[index]));
                officialWriter.WriteVariant(null, Opc.Ua.Variant.From(Opc.Ua.NodeId.Parse(values[index].ToString())));
            }
        }
        if (!buffer.WrittenSpan.SequenceEqual(officialBuffer.WrittenSpan))
            throw new InvalidOperationException("Node identity benchmark wire bytes differ.");
        _encoded = buffer.WrittenSpan.ToArray();
        var reader = new UaBinaryReader(_encoded);
        using var official = new Opc.Ua.BinaryDecoder(_encoded, _context);
        var decoded = new UaNodeId[Count];
        var officialDecoded = new Opc.Ua.NodeId[Count];
        for (var index = 0; index < Count; index++)
        {
            decoded[index] = (UaNodeId)reader.ReadVariant().Value!;
            officialDecoded[index] = official.ReadVariant(null).GetNodeId();
            if (decoded[index] != values[index] || officialDecoded[index].ToString() != values[index].ToString())
                throw new InvalidOperationException("A decoded node differs from its complete input identity.");
        }
        reader.EnsureEnd();
        Array.Clear(_encoded);
        for (var index = 0; index < Count; index++)
            if (decoded[index] != values[index] || officialDecoded[index].ToString() != values[index].ToString())
                throw new InvalidOperationException("A decoded identity retained borrowed input bytes.");
        buffer.WrittenSpan.CopyTo(_encoded);
        if (FoundationDecode() != OfficialDecode())
            throw new InvalidOperationException("Node decoding consumed different namespace values.");
    }

    /// <summary>
    /// 消费全部节点的命名空间，保留真实解码器、Variant 和节点载体的成本。
    /// </summary>
    [Benchmark]
    public int FoundationDecode()
    {
        var reader = new UaBinaryReader(_encoded);
        var sum = 0;
        for (var index = 0; index < Count; index++)
            sum += ((UaNodeId)reader.ReadVariant().Value!).NamespaceIndex;
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>
    /// 官方同样消费完整节点流，读取器的创建和释放计入每次操作。
    /// </summary>
    [Benchmark(Baseline = true)]
    public int OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        var sum = 0;
        for (var index = 0; index < Count; index++)
            sum += reader.ReadVariant(null).GetNodeId().NamespaceIndex;
        return sum;
    }
}
