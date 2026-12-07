using System;
using System.Buffers;

using BenchmarkDotNet.Attributes;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 同一批完整字段由双方正式读取器消费，重复和独特名称分别测量，避免仅呈现命中路径。
/// </summary>
[MemoryDiagnoser]
public class UnicodeDecodingBenchmarks
{
    /// <summary>
    /// 每次调用消费固定字段数，返回总字符数以保留全部解码工作。
    /// </summary>
    private const int FieldCount = 256;

    /// <summary>
    /// 输入同时包括 ASCII、中文、代理对、分段长名、两个名称交替和不命中场景。
    /// </summary>
    [Params("AsciiRepeat", "AsciiUnique", "CjkRepeat", "UnicodeAlternating", "EmojiRepeat", "LongUnicodeRepeat", "UnicodeUnique", "MixedUnicode")]
    public string Shape { get; set; } = null!;

    /// <summary>
    /// 双方共同解码的独立标准字段正文。
    /// </summary>
    private byte[] _encoded = null!;

    /// <summary>
    /// 官方配额和无输出日志在计量外固定，每次解码器的成本仍进入测量。
    /// </summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>
    /// 核对运行库、完整线格式和逐字段值；消费后的名称不再借用输入正文。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        _context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        var limits = UaEncodingLimits.Default;
        _context.MaxMessageSize = limits.MaxMessageLength;
        _context.MaxStringLength = limits.MaxByteStringLength;
        var values = new string?[FieldCount];
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = Shape switch
            {
                "AsciiRepeat" => "Tag.Value",
                "AsciiUnique" => "Tag." + index,
                "CjkRepeat" => "设备.温度",
                "UnicodeAlternating" => index % 2 == 0 ? "设备.温度" : "来源.压力",
                "EmojiRepeat" => "温度😀",
                "LongUnicodeRepeat" => new string('温', 127) + "😀尾",
                "UnicodeUnique" => "设备." + index,
                "MixedUnicode" => (index % 6) switch { 0 => null, 1 => "", 2 or 3 => "中文.变量", _ => "温度😀" },
                _ => throw new InvalidOperationException("Unknown Unicode decoding workload.")
            };
            writer.WriteString(values[index]);
        }
        _encoded = buffer.WrittenSpan.ToArray();
        var candidate = new UaBinaryReader(_encoded);
        using var official = new Opc.Ua.BinaryDecoder(_encoded, _context);
        var decoded = new string?[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            decoded[index] = candidate.ReadString();
            if (decoded[index] != values[index] || official.ReadString(null) != values[index])
                throw new InvalidOperationException("Decoded Unicode field differs from the input.");
        }
        candidate.EnsureEnd();
        Array.Clear(_encoded);
        for (var index = 0; index < values.Length; index++)
            if (decoded[index] != values[index])
                throw new InvalidOperationException("Decoded field borrowed mutable source bytes.");
        buffer.WrittenSpan.CopyTo(_encoded);
        if (FoundationDecode() != OfficialDecode())
            throw new InvalidOperationException("Complete Unicode decoding did not consume equivalent values.");
    }

    /// <summary>
    /// 正式读取器逐个消费字段，包含字符串分配和配额检查。
    /// </summary>
    [Benchmark]
    public int FoundationDecode()
    {
        var reader = new UaBinaryReader(_encoded);
        var length = 0;
        for (var index = 0; index < FieldCount; index++)
            length += reader.ReadString()?.Length ?? 0;
        reader.EnsureEnd();
        return length;
    }

    /// <summary>
    /// 官方读取器同样消费全部字段，保持其正常构造和释放成本。
    /// </summary>
    [Benchmark(Baseline = true)]
    public int OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        var length = 0;
        for (var index = 0; index < FieldCount; index++)
            length += reader.ReadString(null)?.Length ?? 0;
        return length;
    }
}
