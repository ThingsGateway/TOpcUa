using System;
using System.Buffers;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace TOpcUa.Benchmarks;

/// <summary>
/// 对照完整节点标量流的解码成本，分别保留重复、交替和唯一身份的负载。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class NodeIdentityDecodingBenchmarks
{
    /// <summary>跨批轮转四千零九十六个身份，避免把固定输入的缓存命中当作持续变化的成本。</summary>
    private const int RotationIdentityCount = 4096;

    /// <summary>冲突输入使 GUID 哈希的低九位相同，用完整身份验证缓存淘汰。</summary>
    private const int CollisionStride = 512;

    /// <summary>固定输入的两个完整身份由正式基准及启动器使用同一份定义。</summary>
    private static readonly Guid RepeatedGuid = new("00112233-4455-6677-8899-aabbccddeeff");

    /// <summary>交替输入中的第二个身份与固定身份的四个字段组均不同。</summary>
    private static readonly Guid AlternateGuid = new("ffeeddcc-bbaa-9988-7766-554433221100");

    /// <summary>
    /// 单节点覆盖首次创建，批量节点覆盖近期身份复用和连续未命中。
    /// </summary>
    [Params(1, 256)]
    public int Count { get; set; }

    /// <summary>
    /// 四类节点均经过真实 Variant 入口，GUID 同时区分标识变化和命名空间变化。
    /// </summary>
    [Params("NumericRepeat", "StringRepeat", "UnicodeRepeat", "GuidRepeat", "GuidAlternating", "GuidNamespace", "GuidUnique",
        "GuidStreaming", "GuidCollision", "GuidMixed", "GuidRandom", "OpaqueRepeat")]
    public string Shape { get; set; } = null!;

    /// <summary>
    /// 双方共同消费的标准 Binary 正文由 Setup 独立核对。
    /// </summary>
    private byte[][] _encoded = null!;

    /// <summary>本库独立推进输入批次，准备校验不会改变官方消费顺序。</summary>
    private int _candidateBatch;

    /// <summary>官方使用相同的批次轮转顺序，计量内不创建或改写正文。</summary>
    private int _officialBatch;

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
        _context = BenchmarkReference.CreateContext(limits);
        _encoded = new byte[GetBatchCount()][];
        for (var batch = 0; batch < _encoded.Length; batch++)
            _encoded[batch] = PrepareBatch(batch * Count);
        _candidateBatch = _officialBatch = 0;
        for (var batch = 0; batch < _encoded.Length; batch++)
            if (FoundationDecode() != OfficialDecode())
                throw new InvalidOperationException("Node decoding consumed different namespace values.");
        _candidateBatch = _officialBatch = 0;
        for (var batch = 0; batch < _encoded.Length; batch++)
            if (FoundationDecodeTyped() != OfficialDecodeTyped())
                throw new InvalidOperationException("Typed node decoding consumed different namespace values.");
        _candidateBatch = _officialBatch = 0;
    }

    /// <summary>每个批次分别核对双方线格式、完整身份与来源清空后的所有权。</summary>
    private byte[] PrepareBatch(int firstIdentity)
    {
        var values = new UaNodeId[Count];
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        var officialBuffer = new ArrayBufferWriter<byte>();
        using (var officialWriter = new Opc.Ua.BinaryEncoder(officialBuffer, _context))
        {
            for (var index = 0; index < Count; index++)
            {
                values[index] = CreateInputNode(firstIdentity + index);
                writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, values[index]));
                officialWriter.WriteVariant(null, Opc.Ua.Variant.From(Opc.Ua.NodeId.Parse(values[index].ToString())));
            }
        }
        if (!buffer.WrittenSpan.SequenceEqual(officialBuffer.WrittenSpan))
            throw new InvalidOperationException("Node identity benchmark wire bytes differ.");
        var encoded = buffer.WrittenSpan.ToArray();
        var reader = new UaBinaryReader(encoded);
        using var official = new Opc.Ua.BinaryDecoder(encoded, _context);
        var decoded = new UaNodeId[Count];
        var officialDecoded = new Opc.Ua.NodeId[Count];
        for (var index = 0; index < Count; index++)
        {
            var candidate = reader.ReadVariant();
            decoded[index] = candidate.GetNodeId();
            var reference = official.ReadVariant(null);
            officialDecoded[index] = reference.GetNodeId();
            if (decoded[index] != (UaNodeId)candidate.Value! || officialDecoded[index] != (Opc.Ua.NodeId)reference.AsBoxedObject()!)
                throw new InvalidOperationException("Boxed and typed node identities differ.");
            if (decoded[index] != values[index] || officialDecoded[index].ToString() != values[index].ToString())
                throw new InvalidOperationException("A decoded node differs from its complete input identity.");
        }
        reader.EnsureEnd();
        Array.Clear(encoded);
        for (var index = 0; index < Count; index++)
            if (decoded[index] != values[index] || officialDecoded[index].ToString() != values[index].ToString())
                throw new InvalidOperationException("A decoded identity retained borrowed input bytes.");
        buffer.WrittenSpan.CopyTo(encoded);
        return encoded;
    }

    /// <summary>轮转负载用完 4,096 个身份后才重复首批，固定输入只准备一个批次。</summary>
    private int GetBatchCount() => Shape is "GuidStreaming" or "GuidCollision" or "GuidMixed" or "GuidRandom"
        ? RotationIdentityCount / Count : 1;

    /// <summary>按整条输入流的位置构造节点；非轮转负载的位置从零开始，编码准备在计量窗外完成。</summary>
    private UaNodeId CreateInputNode(int position) => Shape switch
    {
        "NumericRepeat" => UaNodeIds.BaseEventType,
        "StringRepeat" => new UaNodeId("History.Events", ushort.MaxValue),
        "UnicodeRepeat" => new UaNodeId("设备.事件😀", ushort.MaxValue),
        "GuidRepeat" => new UaNodeId(RepeatedGuid, ushort.MaxValue),
        "GuidAlternating" => new UaNodeId(position % 2 == 0 ? RepeatedGuid : AlternateGuid, ushort.MaxValue),
        "GuidNamespace" => new UaNodeId(RepeatedGuid, position % 2 == 0 ? (ushort)1 : ushort.MaxValue),
        "GuidUnique" or "GuidStreaming" => new UaNodeId(new Guid(position, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ushort.MaxValue),
        "GuidCollision" => new UaNodeId(new Guid(position * CollisionStride, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ushort.MaxValue),
        "GuidMixed" => position % 2 == 0 ? UaNodeIds.BaseEventType
            : new UaNodeId(new Guid(position, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ushort.MaxValue),
        "GuidRandom" => new UaNodeId(CreateMixedGuid(position), ushort.MaxValue),
        "OpaqueRepeat" => new UaNodeId(new byte[] { 1, 2, 3 }, ushort.MaxValue),
        _ => throw new InvalidOperationException("Unknown node identity workload.")
    };

    /// <summary>在准备阶段用固定种子打散全部 GUID 字节，覆盖后缀无法共享且跨消息持续变化的身份。</summary>
    private static Guid CreateMixedGuid(int identity)
    {
        Span<byte> bytes = stackalloc byte[16];
        var state = unchecked((uint)identity + 1);
        for (var offset = 0; offset < bytes.Length; offset++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            bytes[offset] = (byte)state;
        }
        return new Guid(bytes);
    }

    /// <summary>
    /// 消费全部节点的命名空间，保留真实解码器、Variant 和节点载体的成本。
    /// </summary>
    [Benchmark, BenchmarkCategory("Decode")]
    public int FoundationDecode()
    {
        var reader = new UaBinaryReader(NextBatch(ref _candidateBatch));
        var sum = 0;
        for (var index = 0; index < Count; index++)
            sum += ((UaNodeId)reader.ReadVariant().Value!).NamespaceIndex;
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>
    /// 官方通过通用对象入口交付每个节点，再拆箱读取命名空间；读取器的创建和释放计入每次操作。
    /// </summary>
    [Benchmark(Baseline = true), BenchmarkCategory("Decode")]
    public int OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(NextBatch(ref _officialBatch), _context);
        var sum = 0;
        for (var index = 0; index < Count; index++)
            sum += ((Opc.Ua.NodeId)reader.ReadVariant(null).AsBoxedObject()!).NamespaceIndex;
        return sum;
    }

    /// <summary>已知字段类型为节点标识时，直接读取每个 Variant 的节点值并消费整份消息。</summary>
    [Benchmark, BenchmarkCategory("DecodeTyped")]
    public int FoundationDecodeTyped()
    {
        var reader = new UaBinaryReader(NextBatch(ref _candidateBatch));
        var sum = 0;
        for (var index = 0; index < Count; index++)
            sum += reader.ReadVariant().GetNodeId().NamespaceIndex;
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>官方使用对应的类型化访问器，解码同一批完整节点并读取命名空间。</summary>
    [Benchmark(Baseline = true), BenchmarkCategory("DecodeTyped")]
    public int OfficialDecodeTyped()
    {
        using var reader = new Opc.Ua.BinaryDecoder(NextBatch(ref _officialBatch), _context);
        var sum = 0;
        for (var index = 0; index < Count; index++)
            sum += reader.ReadVariant(null).GetNodeId().NamespaceIndex;
        return sum;
    }

    /// <summary>按当前实现的独立游标取完整消息，耗尽固定输入后从首批重新开始。</summary>
    private byte[] NextBatch(ref int batch)
    {
        var encoded = _encoded[batch];
        if (++batch == _encoded.Length) batch = 0;
        return encoded;
    }
}
