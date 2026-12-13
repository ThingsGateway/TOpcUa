using System;
using System.Buffers;

using BenchmarkDotNet.Attributes;

namespace TOpcUa.Benchmarks;

/// <summary>以相同标量流对比分段解码，覆盖字段跨段时的临时分配和位模式保真。</summary>
[MemoryDiagnoser]
public class SegmentedScalarDecodingBenchmarks
{
    /// <summary>固定批量放大逐字段成本，输入和分段节点在测量前建立。</summary>
    [Params(256)]
    public int Count { get; set; }

    /// <summary>逐字节、小块和较长分段分别覆盖持续跨段与间歇跨段。</summary>
    [Params(1, 7, 64)]
    public int SegmentLength { get; set; }

    /// <summary>各类型保留自己的公开读取入口，浮点和日期沿整数解码路径验证。</summary>
    [Params("Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Float", "Double", "DateTime", "Guid")]
    public string Shape { get; set; } = null!;

    /// <summary>两方读取同一组分段字节，读取器和官方流视图的创建均计入测量。</summary>
    private ReadOnlySequence<byte> _sequence;

    /// <summary>官方配置与候选使用相同协议配额。</summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>独立编码并逐元素核对两方结果，不以累计校验和替代完整输入等价性。</summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        _context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        _context.MaxMessageSize = UaEncodingLimits.Default.MaxMessageLength;
        _context.MaxByteStringLength = UaEncodingLimits.Default.MaxByteStringLength;
        _context.MaxArrayLength = UaEncodingLimits.Default.MaxArrayLength;
        _context.MaxEncodingNestingLevels = UaEncodingLimits.Default.MaxDepth;
        var output = new ArrayBufferWriter<byte>();
        var reference = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var timestamp = new DateTime(2026, 12, 7, 8, 9, 10, DateTimeKind.Utc);
        using (var official = new Opc.Ua.BinaryEncoder(reference, _context))
        {
            for (var index = 0; index < Count; index++)
            {
                switch (Shape)
                {
                    case "Int16": writer.WriteInt16((short)(short.MinValue + index)); official.WriteInt16(null, (short)(short.MinValue + index)); break;
                    case "UInt16": writer.WriteUInt16((ushort)(ushort.MaxValue - index)); official.WriteUInt16(null, (ushort)(ushort.MaxValue - index)); break;
                    case "Int32": writer.WriteInt32(int.MinValue + index); official.WriteInt32(null, int.MinValue + index); break;
                    case "UInt32": writer.WriteUInt32(uint.MaxValue - (uint)index); official.WriteUInt32(null, uint.MaxValue - (uint)index); break;
                    case "Int64": writer.WriteInt64(long.MinValue + index); official.WriteInt64(null, long.MinValue + index); break;
                    case "UInt64": writer.WriteUInt64(ulong.MaxValue - (uint)index); official.WriteUInt64(null, ulong.MaxValue - (uint)index); break;
                    case "Float": writer.WriteFloat(index + 0.5f); official.WriteFloat(null, index + 0.5f); break;
                    case "Double": writer.WriteDouble(index + 0.5); official.WriteDouble(null, index + 0.5); break;
                    case "DateTime": writer.WriteDateTime(timestamp.AddTicks(index)); official.WriteDateTime(null, timestamp.AddTicks(index)); break;
                    case "Guid":
                        var guid = new Guid(index, short.MinValue, short.MaxValue, 1, 2, 3, 4, 5, 6, 7, 8);
                        writer.WriteGuid(guid);
                        official.WriteGuid(null, new Opc.Ua.Uuid(guid));
                        break;
                    default: throw new InvalidOperationException("Unknown segmented scalar shape.");
                }
            }
        }
        if (!output.WrittenSpan.SequenceEqual(reference.WrittenSpan))
            throw new InvalidOperationException("Segmented scalar wire bytes differ.");
        var first = new UaMessageSegment(output.WrittenMemory[..Math.Min(SegmentLength, output.WrittenCount)], 0);
        var last = first;
        for (var offset = first.Memory.Length; offset < output.WrittenCount; offset += SegmentLength)
            last = last.Append(output.WrittenMemory.Slice(offset, Math.Min(SegmentLength, output.WrittenCount - offset)));
        _sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        var reader = new UaBinaryReader(_sequence);
        using var stream = new BenchmarkSequenceStream(_sequence);
        using var decoder = new Opc.Ua.BinaryDecoder(stream, _context);
        for (var index = 0; index < Count; index++)
            if (ReadCandidate(ref reader) != ReadOfficial(decoder))
                throw new InvalidOperationException("A segmented scalar value differs between implementations.");
        reader.EnsureEnd();
        if (stream.Position != stream.Length)
            throw new InvalidOperationException("The reference decoder did not consume the complete scalar input.");
    }

    /// <summary>完整消费本库标量流，返回位模式校验和避免省略解码工作。</summary>
    [Benchmark]
    public long FoundationDecode()
    {
        var reader = new UaBinaryReader(_sequence);
        long sum = 0;
        for (var index = 0; index < Count; index++) sum = unchecked(sum + ReadCandidate(ref reader));
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>官方通过自己的流读取器消费相同字段，保留完整构造和释放成本。</summary>
    [Benchmark(Baseline = true)]
    public long OfficialDecode()
    {
        using var stream = new BenchmarkSequenceStream(_sequence);
        using var reader = new Opc.Ua.BinaryDecoder(stream, _context);
        long sum = 0;
        for (var index = 0; index < Count; index++) sum = unchecked(sum + ReadOfficial(reader));
        return sum;
    }

    /// <summary>标量直接转为无分配校验值，浮点数按原始位比较，GUID保留完整值的哈希。</summary>
    private long ReadCandidate(ref UaBinaryReader reader) => Shape switch
    {
        "Int16" => reader.ReadInt16(),
        "UInt16" => reader.ReadUInt16(),
        "Int32" => reader.ReadInt32(),
        "UInt32" => reader.ReadUInt32(),
        "Int64" => reader.ReadInt64(),
        "UInt64" => unchecked((long)reader.ReadUInt64()),
        "Float" => BitConverter.SingleToInt32Bits(reader.ReadFloat()),
        "Double" => BitConverter.DoubleToInt64Bits(reader.ReadDouble()),
        "DateTime" => reader.ReadDateTime().Ticks,
        "Guid" => reader.ReadGuid().GetHashCode(),
        _ => throw new InvalidOperationException("Unknown segmented scalar shape.")
    };

    /// <summary>使用对应官方标量入口，校验方式与候选一致且不装箱。</summary>
    private long ReadOfficial(Opc.Ua.BinaryDecoder reader) => Shape switch
    {
        "Int16" => reader.ReadInt16(null),
        "UInt16" => reader.ReadUInt16(null),
        "Int32" => reader.ReadInt32(null),
        "UInt32" => reader.ReadUInt32(null),
        "Int64" => reader.ReadInt64(null),
        "UInt64" => unchecked((long)reader.ReadUInt64(null)),
        "Float" => BitConverter.SingleToInt32Bits(reader.ReadFloat(null)),
        "Double" => BitConverter.DoubleToInt64Bits(reader.ReadDouble(null)),
        "DateTime" => reader.ReadDateTime(null).ToDateTime().Ticks,
        "Guid" => ((Guid)reader.ReadGuid(null)).GetHashCode(),
        _ => throw new InvalidOperationException("Unknown segmented scalar shape.")
    };
}
