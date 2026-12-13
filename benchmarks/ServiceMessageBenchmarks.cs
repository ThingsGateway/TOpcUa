using System;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

using Official = Opc.Ua;

namespace TOpcUa.Benchmarks;

/// <summary>比较读写服务的完整 Binary 消息。编码交付独占数组，解码交付包含请求头和全部节点的原生对象。</summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ServiceMessageBenchmarks
{
    /// <summary>每条请求包含的节点数，覆盖单点及两个批量规模。</summary>
    [Params(1, 100, 1000)]
    public int Count { get; set; }

    /// <summary>读请求保留索引范围与具名数据编码，写请求为每个节点提供独立的数值。</summary>
    [Params("Read", "Write")]
    public string Service { get; set; } = null!;

    /// <summary>两侧使用相同数组、消息、字符串及嵌套上限。</summary>
    private readonly UaEncodingLimits _limits = new();

    /// <summary>官方类型工厂和配额随本负载实例存活。</summary>
    private Official.ServiceMessageContext _context = null!;

    /// <summary>本库公开编码入口消费预先建好的完整请求。</summary>
    private IUaEncodable _request = null!;

    /// <summary>官方编码入口消费具有相同字段和节点顺序的原生请求。</summary>
    private Official.IEncodeable _officialRequest = null!;

    /// <summary>两侧解码相同的完整 Binary 正文和类型编号。</summary>
    private byte[] _wire = null!;

    /// <summary>逐字节验证输入等价并破坏原始线缓冲，用双方返回的完整对象重新编码以核对内容和所有权。</summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        _context = BenchmarkReference.CreateContext(_limits);
        _context.Factory.Builder.AddEncodeableType(typeof(Official.ReadRequest))
            .AddEncodeableType(typeof(Official.WriteRequest)).Commit();
        _request = CreateRequest();
        var officialHeader = new Official.RequestHeader { RequestHandle = 17, TimeoutHint = 3000 };
        if (Service == "Read")
        {
            var officialReads = new Official.ReadValueId[Count];
            for (var index = 0; index < officialReads.Length; index++)
            {
                var id = (uint)(1001 + index);
                officialReads[index] = new Official.ReadValueId
                {
                    NodeId = new Official.NodeId(id, 2),
                    AttributeId = Official.Attributes.Value,
                    IndexRange = "1:3",
                    DataEncoding = new Official.QualifiedName(UaXmlNames.DefaultBinary)
                };
            }
            _officialRequest = new Official.ReadRequest { RequestHeader = officialHeader, TimestampsToReturn = Official.TimestampsToReturn.Neither, NodesToRead = officialReads };
        }
        else
        {
            var officialWrites = new Official.WriteValue[Count];
            for (var index = 0; index < officialWrites.Length; index++)
            {
                var id = (uint)(1001 + index);
                var value = index + 0.5;
                officialWrites[index] = new Official.WriteValue
                {
                    NodeId = new Official.NodeId(id, 2),
                    AttributeId = Official.Attributes.Value,
                    Value = new Official.DataValue(Official.Variant.From(value))
                };
            }
            _officialRequest = new Official.WriteRequest { RequestHeader = officialHeader, NodesToWrite = officialWrites };
        }
        var expected = OfficialEncode();
        _wire = FoundationEncode();
        if (!_wire.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("Service request wire bytes differ.");
        var candidate = FoundationDecode();
        var reference = OfficialDecode();
        Array.Fill(_wire, (byte)0xA5);
        if (!UaMessageEncoding.EncodeMessage(candidate, _limits).AsSpan().SequenceEqual(expected)
            || !Official.BinaryEncoder.EncodeMessage(reference, _context).AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("Decoded service requests lost fields or borrowed the source.");
        _wire = expected;
    }

    /// <summary>自动基准和交互采样使用相同的带头请求、命名空间和逐节点输入。</summary>
    private IUaEncodable CreateRequest()
    {
        var header = new Protocol.RequestHeader { RequestHandle = 17, TimeoutHint = 3000 };
        if (Service == "Read")
        {
            var reads = new Protocol.ReadValueId[Count];
            for (var index = 0; index < reads.Length; index++)
                reads[index] = new Protocol.ReadValueId
                {
                    NodeId = new UaNodeId((uint)(1001 + index), 2),
                    AttributeId = UaAttributeIds.Value,
                    IndexRange = "1:3",
                    DataEncoding = new UaQualifiedName(0, UaXmlNames.DefaultBinary)
                };
            return new Protocol.ReadRequest { RequestHeader = header, TimestampsToReturn = Protocol.TimestampsToReturn.Neither, NodesToRead = reads };
        }
        var writes = new Protocol.WriteValue[Count];
        for (var index = 0; index < writes.Length; index++)
            writes[index] = new Protocol.WriteValue
            {
                NodeId = new UaNodeId((uint)(1001 + index), 2),
                AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(UaVariant.FromDouble(index + 0.5))
            };
        return new Protocol.WriteRequest { RequestHeader = header, NodesToWrite = writes };
    }

    /// <summary>官方返回完整消息的独占字节数组，包含编码类型编号。</summary>
    [Benchmark(Baseline = true), BenchmarkCategory("Encode")]
    public byte[] OfficialEncode() => Official.BinaryEncoder.EncodeMessage(_officialRequest, _context);

    /// <summary>本库从相同服务模型交付完整消息的独占字节数组。</summary>
    [Benchmark, BenchmarkCategory("Encode")]
    public byte[] FoundationEncode() => UaMessageEncoding.EncodeMessage(_request, _limits);

    /// <summary>从线格式类型编号经官方工厂还原完整请求。</summary>
    [Benchmark(Baseline = true), BenchmarkCategory("Decode")]
    public Official.IEncodeable OfficialDecode() => Official.BinaryDecoder.DecodeMessage<Official.IEncodeable>(_wire, _context);

    /// <summary>从相同编号经生成目录还原完整请求，核对正文已全部消费。</summary>
    [Benchmark, BenchmarkCategory("Decode")]
    public IUaEncodable FoundationDecode() => DecodeBinaryMessage(_wire, _limits);

    /// <summary>按标准编码编号读取独立服务对象，消费完整正文并拒绝未知编号或尾随字节。</summary>
    internal static IUaEncodable DecodeBinaryMessage(byte[] wire, UaEncodingLimits limits)
    {
        var reader = new UaBinaryReader(wire, limits);
        var id = reader.ReadNodeId();
        var result = Protocol.UaProtocolCodec.Decode(id.NumericIdentifier, ref reader)
            ?? throw new InvalidOperationException("Unknown service encoding.");
        reader.EnsureEnd();
        return result;
    }
}
