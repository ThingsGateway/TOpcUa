using System;
using System.Buffers;
using System.Globalization;

using BenchmarkDotNet.Attributes;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 对比本地化文本标量流的完整解码，分别测量重复命中、交替、淘汰及唯一文本。
/// </summary>
[MemoryDiagnoser]
public class LocalizedTextDecodingBenchmarks
{
    /// <summary>
    /// 单值覆盖首次解码，批量覆盖同一读取器中的重复和唯一值成本。
    /// </summary>
    [Params(1, 256)]
    public int Count { get; set; }

    /// <summary>
    /// 九种分布显式保留单字段、双字段、Unicode 与超出近期容量的独立身份。
    /// </summary>
    [Params("Empty", "TextRepeat", "LocaleRepeat", "TextAndLocaleRepeat", "Alternating", "CyclingThree", "UniqueText", "UniqueBoth", "UnicodeRepeat")]
    public string Shape { get; set; } = null!;

    /// <summary>
    /// 两方逐字节核对后的共同输入，不在计量中重新编码。
    /// </summary>
    private byte[] _encoded = null!;

    /// <summary>
    /// 官方上下文在预备阶段创建，读取器创建与释放继续计入解码成本。
    /// </summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>
    /// 核对线字节、完整字段和来源破坏后的结果，空字符串差异由独立协议回归覆盖。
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
        var expected = new UaLocalizedText[Count];
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        var officialBuffer = new ArrayBufferWriter<byte>();
        using (var officialWriter = new Opc.Ua.BinaryEncoder(officialBuffer, _context))
        {
            for (var index = 0; index < Count; index++)
            {
                var text = Shape switch
                {
                    "Empty" => default,
                    "TextRepeat" => new UaLocalizedText("Alarm"),
                    "LocaleRepeat" => new UaLocalizedText(null, "en-US"),
                    "TextAndLocaleRepeat" => new UaLocalizedText("Alarm", "en-US"),
                    "Alternating" => index % 2 == 0 ? new UaLocalizedText("Alarm", "en-US") : new UaLocalizedText("恢复", "zh-CN"),
                    "CyclingThree" => new UaLocalizedText("Alarm" + (index % 3).ToString(CultureInfo.InvariantCulture), "en-US"),
                    "UniqueText" => new UaLocalizedText("Alarm" + index.ToString(CultureInfo.InvariantCulture), "en-US"),
                    "UniqueBoth" => new UaLocalizedText("Alarm" + index.ToString(CultureInfo.InvariantCulture), "locale" + index.ToString(CultureInfo.InvariantCulture)),
                    "UnicodeRepeat" => new UaLocalizedText("设备报警😀", "zh-CN"),
                    _ => throw new InvalidOperationException("Unknown localized text workload.")
                };
                expected[index] = text;
                writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, text));
                officialWriter.WriteVariant(null, Opc.Ua.Variant.From(new Opc.Ua.LocalizedText(text.Locale, text.Text)));
            }
        }
        if (!buffer.WrittenSpan.SequenceEqual(officialBuffer.WrittenSpan))
            throw new InvalidOperationException("Localized text benchmark wire bytes differ.");
        _encoded = buffer.WrittenSpan.ToArray();
        var reader = new UaBinaryReader(_encoded);
        using var official = new Opc.Ua.BinaryDecoder(_encoded, _context);
        var decoded = new UaVariant[Count];
        var officialDecoded = new Opc.Ua.LocalizedText[Count];
        for (var index = 0; index < Count; index++)
        {
            decoded[index] = reader.ReadVariant();
            officialDecoded[index] = official.ReadVariant(null).GetLocalizedText();
        }
        reader.EnsureEnd();
        if (official.Position != _encoded.Length)
            throw new InvalidOperationException("The official decoder left trailing localized text bytes.");
        Array.Clear(_encoded);
        for (var index = 0; index < Count; index++)
        {
            if (decoded[index].Type != UaBuiltInType.LocalizedText || decoded[index].IsArray
                || decoded[index].Value is not UaLocalizedText text || text != expected[index]
                || officialDecoded[index].Text != expected[index].Text || officialDecoded[index].Locale != expected[index].Locale)
                throw new InvalidOperationException("A localized text field differs or retained borrowed bytes.");
        }
        buffer.WrittenSpan.CopyTo(_encoded);
        if (FoundationDecode() != OfficialDecode())
            throw new InvalidOperationException("Localized text decoding consumed different field lengths.");
    }

    /// <summary>
    /// 从真实 Variant 对象入口消费两个完整字段，保留标量载体与读取器的成本。
    /// </summary>
    [Benchmark]
    public int FoundationDecode()
    {
        var reader = new UaBinaryReader(_encoded);
        var sum = 0;
        for (var index = 0; index < Count; index++)
        {
            var text = (UaLocalizedText)reader.ReadVariant().Value!;
            sum += (text.Text?.Length ?? 0) + (text.Locale?.Length ?? 0);
        }
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>消费相同的语言和正文，通过强类型访问器保留无装箱路径。</summary>
    public int FoundationDecodeTyped()
    {
        var reader = new UaBinaryReader(_encoded);
        var sum = 0;
        for (var index = 0; index < Count; index++)
        {
            var text = reader.ReadVariant().GetLocalizedText();
            sum += (text.Text?.Length ?? 0) + (text.Locale?.Length ?? 0);
        }
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>官方同样经过通用对象入口再拆箱，与候选保留相同的调用方行为。</summary>
    public int OfficialDecodeObject()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        var sum = 0;
        for (var index = 0; index < Count; index++)
        {
            var text = (Opc.Ua.LocalizedText)reader.ReadVariant(null).AsBoxedObject(Opc.Ua.Variant.BoxingBehavior.Legacy)!;
            sum += (text.Text?.Length ?? 0) + (text.Locale?.Length ?? 0);
        }
        return sum;
    }

    /// <summary>
    /// 官方解码相同标量流并消费相同字段，包含读取器创建和释放。
    /// </summary>
    [Benchmark(Baseline = true)]
    public int OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        var sum = 0;
        for (var index = 0; index < Count; index++)
        {
            var text = reader.ReadVariant(null).GetLocalizedText();
            sum += (text.Text?.Length ?? 0) + (text.Locale?.Length ?? 0);
        }
        return sum;
    }
}
