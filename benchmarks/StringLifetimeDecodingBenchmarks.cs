using System;
using System.Buffers;
using System.Globalization;

using BenchmarkDotNet.Attributes;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>分别测量报文内重复、跨报文稳定值和持续变化文本，避免把固定输入的缓存命中视为全部解码成本。</summary>
[MemoryDiagnoser]
public class StringLifetimeDecodingBenchmarks
{
    /// <summary>持续变化输入轮转四千九十六个不同值，超过被比较实现的短文本缓存工作集。</summary>
    private const int RotatingValueCount = 4096;
    /// <summary>小块网络分段同时覆盖长度字段与 UTF-8 多字节字符的跨段读取。</summary>
    private const int SegmentLength = 7;
    /// <summary>长文本超过常见短文本缓存上限，用于观察报文内复用而不是缓存容量。</summary>
    private const int LongTextLength = 128;

    /// <summary>单条字段和批量字段分别衡量读取器固定成本及逐项解码成本。</summary>
    [Params(1, 256)]
    public int Count { get; set; }

    /// <summary>ASCII 与包含中文、代理对的文本使用相同的内容生命周期。</summary>
    [Params("Ascii", "Unicode")]
    public string Alphabet { get; set; } = null!;

    /// <summary>固定唯一值与轮转唯一值分开，后者不会在每次调用中重复同一条报文。</summary>
    [Params("Repeated", "Alternating", "StableUnique", "RotatingUnique", "LongRepeated")]
    public string Shape { get; set; } = null!;

    /// <summary>连续字节和相同正文的网络分段分别报告，不把流包装成本隐去。</summary>
    [Params("Contiguous", "Fragmented")]
    public string Segmentation { get; set; } = null!;

    /// <summary>全部报文在计量前编码，测量中只轮转已准备的完整字节。</summary>
    private byte[][] _messages = null!;
    /// <summary>分段视图引用同一组消息字节，其节点构造位于计量之外。</summary>
    private ReadOnlySequence<byte>[] _sequences = null!;
    /// <summary>双方复用相同限额与无输出日志上下文，官方读取器的创建释放仍在计量内。</summary>
    private Opc.Ua.ServiceMessageContext _context = null!;
    /// <summary>本库独立推进到下一条准备好的报文。</summary>
    private int _foundationCursor;
    /// <summary>官方报文位置与本库独立，调用任一实现不会推进另一方输入。</summary>
    private int _officialCursor;

    /// <summary>双方独立编码并逐字段核对全部报文，随后从同一初始报文开始正式测量。</summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        _context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        _context.MaxMessageSize = UaEncodingLimits.Default.MaxMessageLength;
        _context.MaxStringLength = UaEncodingLimits.Default.MaxByteStringLength;
        var batches = Shape == "RotatingUnique" ? RotatingValueCount / Count : 1;
        _messages = new byte[batches][];
        _sequences = new ReadOnlySequence<byte>[batches];
        for (var batch = 0; batch < batches; batch++)
        {
            var expected = new string[Count];
            var buffer = new ArrayBufferWriter<byte>();
            var referenceBuffer = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(buffer);
            using (var referenceWriter = new Opc.Ua.BinaryEncoder(referenceBuffer, _context))
            {
                for (var index = 0; index < expected.Length; index++)
                {
                    expected[index] = CreateText(batch, index);
                    writer.WriteString(expected[index]);
                    referenceWriter.WriteString(null, expected[index]);
                }
            }
            if (!buffer.WrittenSpan.SequenceEqual(referenceBuffer.WrittenSpan))
                throw new InvalidOperationException("The string lifetime inputs use different wire bytes.");
            _messages[batch] = buffer.WrittenSpan.ToArray();
            _sequences[batch] = CreateSequence(_messages[batch]);
            var reader = CreateReader(batch);
            using var referenceReader = CreateOfficialReader(batch);
            foreach (var value in expected)
            {
                if (reader.ReadString() != value || referenceReader.ReadString(null) != value)
                    throw new InvalidOperationException("A string lifetime field differs from its source.");
            }
            reader.EnsureEnd();
        }
        _foundationCursor = 0;
        _officialCursor = 0;
    }

    /// <summary>只解码当前完整报文，累加所有字符并前进到下一条准备好的输入。</summary>
    [Benchmark]
    public int FoundationDecode()
    {
        var reader = CreateReader(_foundationCursor);
        if (++_foundationCursor == _messages.Length) _foundationCursor = 0;
        var length = 0;
        for (var index = 0; index < Count; index++) length += reader.ReadString()?.Length ?? 0;
        reader.EnsureEnd();
        return length;
    }

    /// <summary>官方解码相同消息序列，分段时计入其必需流视图的构造与释放。</summary>
    [Benchmark(Baseline = true)]
    public int OfficialDecode()
    {
        using var reader = CreateOfficialReader(_officialCursor);
        if (++_officialCursor == _messages.Length) _officialCursor = 0;
        var length = 0;
        for (var index = 0; index < Count; index++) length += reader.ReadString(null)?.Length ?? 0;
        return length;
    }

    /// <summary>字段身份决定重复范围，使用固定文化构造跨消息唯一文本。</summary>
    private string CreateText(int batch, int index)
    {
        var prefix = Alphabet == "Ascii" ? "Tag.Value." : "设备.温度😀.";
        return Shape switch
        {
            "Repeated" => prefix,
            "Alternating" => prefix + (index % 2).ToString(CultureInfo.InvariantCulture),
            "StableUnique" => prefix + index.ToString("D4", CultureInfo.InvariantCulture),
            "RotatingUnique" => prefix + (batch * Count + index).ToString("D4", CultureInfo.InvariantCulture),
            "LongRepeated" => prefix + new string(Alphabet == "Ascii" ? 'x' : '温', LongTextLength),
            _ => throw new InvalidOperationException("Unknown string lifetime shape.")
        };
    }

    /// <summary>固定小块分段共享输入数组，构造成本和节点存活不计入逐报文解码分配。</summary>
    private ReadOnlySequence<byte> CreateSequence(byte[] message)
    {
        if (Segmentation == "Contiguous") return new ReadOnlySequence<byte>(message);
        if (Segmentation != "Fragmented") throw new InvalidOperationException("Unknown string segmentation.");
        var first = new UaMessageSegment(message.AsMemory(0, Math.Min(SegmentLength, message.Length)), 0);
        var last = first;
        for (var offset = first.Memory.Length; offset < message.Length; offset += SegmentLength)
            last = last.Append(message.AsMemory(offset, Math.Min(SegmentLength, message.Length - offset)));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    /// <summary>连续消息使用公开字节入口，分段消息沿真实消息序列解码。</summary>
    private UaBinaryReader CreateReader(int batch) => Segmentation == "Contiguous"
        ? new UaBinaryReader(_messages[batch]) : new UaBinaryReader(_sequences[batch]);

    /// <summary>官方序列输入通过既有可定位流适配，不提前拼接为连续副本。</summary>
    private Opc.Ua.BinaryDecoder CreateOfficialReader(int batch) => Segmentation == "Contiguous"
        ? new Opc.Ua.BinaryDecoder(_messages[batch], _context)
        : new Opc.Ua.BinaryDecoder(new BenchmarkSequenceStream(_sequences[batch]), _context);
}
