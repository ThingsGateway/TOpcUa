using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;

using BenchmarkDotNet.Attributes;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 对照历史查询实际使用的六字段事件流，保留字符串节点和消息交替读取的真实成本。
/// </summary>
[MemoryDiagnoser]
public class EventFieldDecodingBenchmarks
{
    /// <summary>
    /// 本地模型的固定命名空间仅用于共同线输入，不引用运行中服务器的索引。
    /// </summary>
    private const ushort ModelNamespaceIndex = 1;

    /// <summary>
    /// 每个事件身份使用十六字节独占正文，前四字节记录事件序号。
    /// </summary>
    private const int EventIdentifierLength = 16;

    /// <summary>
    /// 单个事件覆盖冷数据，批量覆盖事件类型、来源节点和文本的交错复用。
    /// </summary>
    [Params(1, 256)]
    public int Count { get; set; }

    /// <summary>
    /// 分别保留固定、交替和唯一消息，不能只测同值字段连续出现的理想路径。
    /// </summary>
    [Params("Repeat", "Alternating", "Unique")]
    public string MessageShape { get; set; } = null!;

    /// <summary>
    /// 固定的来源身份与协议基准保持字符串节点形态。
    /// </summary>
    private readonly UaNodeId _source = new("History.Events", ModelNamespaceIndex);

    /// <summary>
    /// 双方已经核对的输入，计量内只进行解码及字段消费。
    /// </summary>
    private byte[] _encoded = null!;

    /// <summary>
    /// 官方上下文在计量外准备，解码器创建和释放仍计入每次操作。
    /// </summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>
    /// 对每个字段独立编码并核对完整内容，清空来源后再检查文本和EventId所有权。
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
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        var officialBuffer = new ArrayBufferWriter<byte>();
        using (var official = new Opc.Ua.BinaryEncoder(officialBuffer, _context))
        {
            for (var index = 0; index < Count; index++)
            {
                var id = EventId(index);
                var time = DateTime.UnixEpoch.AddSeconds(index);
                var message = Message(index);
                writer.WriteVariant(new UaVariant(UaBuiltInType.ByteString, id));
                writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType));
                writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, _source));
                writer.WriteVariant(UaVariant.FromDateTime(time));
                writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(message)));
                writer.WriteVariant(UaVariant.FromUInt16((ushort)(index + UaEvent.MinimumSeverity)));
                official.WriteVariant(null, Opc.Ua.Variant.From(Opc.Ua.ByteString.From(id)));
                official.WriteVariant(null, Opc.Ua.Variant.From(Opc.Ua.NodeId.Parse(UaNodeIds.BaseEventType.ToString())));
                official.WriteVariant(null, Opc.Ua.Variant.From(Opc.Ua.NodeId.Parse(_source.ToString())));
                official.WriteVariant(null, Opc.Ua.Variant.From(new Opc.Ua.DateTimeUtc(time)));
                official.WriteVariant(null, Opc.Ua.Variant.From(new Opc.Ua.LocalizedText(message)));
                official.WriteVariant(null, Opc.Ua.Variant.From((ushort)(index + UaEvent.MinimumSeverity)));
            }
        }
        if (!buffer.WrittenSpan.SequenceEqual(officialBuffer.WrittenSpan))
            throw new InvalidOperationException("Event field benchmark wire bytes differ.");
        _encoded = buffer.WrittenSpan.ToArray();
        var reader = new UaBinaryReader(_encoded);
        using var officialReader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        var ids = new byte[Count][];
        var officialIds = new Opc.Ua.ByteString[Count];
        var messages = new UaLocalizedText[Count];
        var officialMessages = new Opc.Ua.LocalizedText[Count];
        for (var index = 0; index < Count; index++)
        {
            ids[index] = (byte[])reader.ReadVariant().Value!;
            officialIds[index] = officialReader.ReadVariant(null).GetByteString();
            if ((UaNodeId)reader.ReadVariant().Value! != UaNodeIds.BaseEventType
                || officialReader.ReadVariant(null).GetNodeId().ToString() != UaNodeIds.BaseEventType.ToString()
                || (UaNodeId)reader.ReadVariant().Value! != _source
                || officialReader.ReadVariant(null).GetNodeId().ToString() != _source.ToString()
                || reader.ReadVariant().GetDateTime() != DateTime.UnixEpoch.AddSeconds(index)
                || officialReader.ReadVariant(null).GetDateTime().ToDateTime() != DateTime.UnixEpoch.AddSeconds(index))
                throw new InvalidOperationException("A decoded event identity or timestamp differs.");
            messages[index] = (UaLocalizedText)reader.ReadVariant().Value!;
            officialMessages[index] = officialReader.ReadVariant(null).GetLocalizedText();
            if (reader.ReadVariant().GetUInt16() != index + UaEvent.MinimumSeverity
                || officialReader.ReadVariant(null).GetUInt16() != index + UaEvent.MinimumSeverity)
                throw new InvalidOperationException("A decoded event severity differs.");
        }
        reader.EnsureEnd();
        if (officialReader.Position != _encoded.Length)
            throw new InvalidOperationException("The official decoder left trailing event bytes.");
        Array.Clear(_encoded);
        for (var index = 0; index < Count; index++)
        {
            var id = EventId(index);
            if (!ids[index].AsSpan().SequenceEqual(id) || !officialIds[index].Span.SequenceEqual(id)
                || messages[index] != new UaLocalizedText(Message(index))
                || officialMessages[index].Text != Message(index) || officialMessages[index].Locale != null)
                throw new InvalidOperationException("An event field differs or retained borrowed input bytes.");
        }
        buffer.WrittenSpan.CopyTo(_encoded);
        if (FoundationDecode() != OfficialDecode())
            throw new InvalidOperationException("Event decoding consumed different field values.");
    }

    /// <summary>
    /// 从序号确定唯一事件身份，编码及来源破坏后的核验共用相同业务输入。
    /// </summary>
    private static byte[] EventId(int index)
    {
        var value = new byte[EventIdentifierLength];
        BinaryPrimitives.WriteInt32LittleEndian(value, index);
        return value;
    }

    /// <summary>
    /// 固定和交替消息与唯一消息共用相同生成规则，只在准备阶段构造文本。
    /// </summary>
    private string Message(int index) => MessageShape switch
    {
        "Repeat" => "Alarm",
        "Alternating" => index % 2 == 0 ? "Alarm" : "恢复",
        "Unique" => "Event." + index.ToString(CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException("Unknown event message workload.")
    };

    /// <summary>
    /// 完整消费每个事件的六个标量字段，真实字节数组所有权成本保留在计量内。
    /// </summary>
    [Benchmark]
    public long FoundationDecode()
    {
        var reader = new UaBinaryReader(_encoded);
        long sum = 0;
        for (var index = 0; index < Count; index++)
        {
            sum += ((byte[])reader.ReadVariant().Value!).Length;
            sum += ((UaNodeId)reader.ReadVariant().Value!).NumericIdentifier;
            sum += ((UaNodeId)reader.ReadVariant().Value!).StringIdentifier!.Length;
            sum ^= reader.ReadVariant().GetDateTime().Ticks;
            sum += ((UaLocalizedText)reader.ReadVariant().Value!).Text!.Length;
            sum += reader.ReadVariant().GetUInt16();
        }
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>按强类型访问本地化文本，其余事件字段和消费顺序与对象入口一致。</summary>
    public long FoundationDecodeTyped()
    {
        var reader = new UaBinaryReader(_encoded);
        long sum = 0;
        for (var index = 0; index < Count; index++)
        {
            sum += ((byte[])reader.ReadVariant().Value!).Length;
            sum += ((UaNodeId)reader.ReadVariant().Value!).NumericIdentifier;
            sum += ((UaNodeId)reader.ReadVariant().Value!).StringIdentifier!.Length;
            sum ^= reader.ReadVariant().GetDateTime().Ticks;
            sum += reader.ReadVariant().GetLocalizedText().Text!.Length;
            sum += reader.ReadVariant().GetUInt16();
        }
        reader.EnsureEnd();
        return sum;
    }

    /// <summary>官方消息文本同样经过对象入口，其余字段保留原有消费与返回值。</summary>
    public long OfficialDecodeObject()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        long sum = 0;
        for (var index = 0; index < Count; index++)
        {
            sum += reader.ReadVariant(null).GetByteString().Length;
            reader.ReadVariant(null).GetNodeId().TryGetValue(out uint type);
            reader.ReadVariant(null).GetNodeId().TryGetValue(out string source);
            sum += type;
            sum += source.Length;
            sum ^= reader.ReadVariant(null).GetDateTime().ToDateTime().Ticks;
            sum += ((Opc.Ua.LocalizedText)reader.ReadVariant(null).AsBoxedObject(Opc.Ua.Variant.BoxingBehavior.Legacy)!).Text!.Length;
            sum += reader.ReadVariant(null).GetUInt16();
        }
        return sum;
    }

    /// <summary>
    /// 官方读取相同六个字段并消费相同内容，包含读取器创建与释放。
    /// </summary>
    [Benchmark(Baseline = true)]
    public long OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        long sum = 0;
        for (var index = 0; index < Count; index++)
        {
            sum += reader.ReadVariant(null).GetByteString().Length;
            reader.ReadVariant(null).GetNodeId().TryGetValue(out uint type);
            reader.ReadVariant(null).GetNodeId().TryGetValue(out string source);
            sum += type;
            sum += source.Length;
            sum ^= reader.ReadVariant(null).GetDateTime().ToDateTime().Ticks;
            sum += reader.ReadVariant(null).GetLocalizedText().Text!.Length;
            sum += reader.ReadVariant(null).GetUInt16();
        }
        return sum;
    }
}
