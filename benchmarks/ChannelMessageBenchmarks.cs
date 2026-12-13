using System;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

using Official = Opc.Ua;

namespace TOpcUa.Benchmarks;

/// <summary>比较安全通道的服务消息编解码，两侧使用同一标准类型编号、令牌字段和独占正文。</summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ChannelMessageBenchmarks
{
    /// <summary>区分首次签发、续期、返回通道令牌以及关闭请求的线格式。</summary>
    [Params("Issue", "Renew", "TokenResponse", "Close")]
    public string Message { get; set; } = null!;

    /// <summary>固定两侧的消息、数组及嵌套配额。</summary>
    private readonly UaEncodingLimits _limits = new();

    /// <summary>两侧消息中的固定时间用于检查完整令牌和服务头。</summary>
    private readonly DateTime _time = new(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    /// <summary>固定的三十二字节输入只用于消息编解码，不参与真实通道密钥生成。</summary>
    private readonly byte[] _nonce = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31];

    /// <summary>本库编码从已经填充的标准服务对象开始。</summary>
    private IUaEncodable _message = null!;

    /// <summary>官方编码从独立构造且字段等价的标准服务对象开始。</summary>
    private Official.IEncodeable _officialMessage = null!;

    /// <summary>官方读取器按线类型编号查找标准服务模型。</summary>
    private Official.ServiceMessageContext _context = null!;

    /// <summary>两个解码入口读取相同的完整消息。</summary>
    private byte[] _wire = null!;

    /// <summary>独立构造两套模型并验证线字节、类型编号和覆写来源后两个解码结果的所有权。</summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        _context = BenchmarkReference.CreateContext(_limits);
        _context.Factory.Builder.AddEncodeableType(typeof(Official.OpenSecureChannelRequest))
            .AddEncodeableType(typeof(Official.OpenSecureChannelResponse))
            .AddEncodeableType(typeof(Official.CloseSecureChannelRequest)).Commit();
        var stamp = new Official.DateTimeUtc(_time);
        var header = new Official.RequestHeader { Timestamp = stamp, RequestHandle = 17, TimeoutHint = 3000 };
        _officialMessage = Message switch
        {
            "Issue" or "Renew" => new Official.OpenSecureChannelRequest
            {
                RequestHeader = header,
                RequestType = Message == "Issue" ? Official.SecurityTokenRequestType.Issue : Official.SecurityTokenRequestType.Renew,
                SecurityMode = Official.MessageSecurityMode.SignAndEncrypt,
                ClientNonce = new Official.ByteString(_nonce),
                RequestedLifetime = 600000
            },
            "TokenResponse" => new Official.OpenSecureChannelResponse
            {
                ResponseHeader = new Official.ResponseHeader { Timestamp = stamp, RequestHandle = 17, StringTable = Array.Empty<string>() },
                SecurityToken = new Official.ChannelSecurityToken { ChannelId = 77, TokenId = 2, CreatedAt = stamp, RevisedLifetime = 600000 },
                ServerNonce = new Official.ByteString(_nonce)
            },
            "Close" => new Official.CloseSecureChannelRequest { RequestHeader = header },
            _ => throw new InvalidOperationException("Unknown secure channel message.")
        };
        _message = CreateMessage();
        var referenceBytes = OfficialEncode();
        _wire = FoundationEncode();
        if (!_wire.AsSpan().SequenceEqual(referenceBytes))
            throw new InvalidOperationException($"Wire mismatch for {Message}. SDK {Convert.ToHexString(_wire)}, official {Convert.ToHexString(referenceBytes)}.");
        var decoded = FoundationDecode();
        var officialDecoded = OfficialDecode();
        Array.Fill(_wire, (byte)0xA5);
        if (!UaMessageEncoding.EncodeMessage(decoded, _limits).AsSpan().SequenceEqual(referenceBytes)
            || !Official.BinaryEncoder.EncodeMessage(officialDecoded, _context).AsSpan().SequenceEqual(referenceBytes))
            throw new InvalidOperationException("Decoded secure channel messages lost fields or borrowed the input.");
        _wire = referenceBytes;
    }

    /// <summary>自动基准和交互采样使用相同的通道参数、时间、服务头与正文。</summary>
    private IUaEncodable CreateMessage()
    {
        var header = new Protocol.RequestHeader { Timestamp = _time, RequestHandle = 17, TimeoutHint = 3000 };
        return Message switch
        {
            "Issue" or "Renew" => new Protocol.OpenSecureChannelRequest
            {
                RequestHeader = header,
                RequestType = Message == "Issue" ? Protocol.SecurityTokenRequestType.Issue : Protocol.SecurityTokenRequestType.Renew,
                SecurityMode = Protocol.MessageSecurityMode.SignAndEncrypt,
                ClientNonce = _nonce,
                RequestedLifetime = 600000
            },
            "TokenResponse" => new Protocol.OpenSecureChannelResponse
            {
                ResponseHeader = new Protocol.ResponseHeader { Timestamp = _time, RequestHandle = 17, StringTable = Array.Empty<string>() },
                SecurityToken = new Protocol.ChannelSecurityToken { ChannelId = 77, TokenId = 2, CreatedAt = _time, RevisedLifetime = 600000 },
                ServerNonce = _nonce
            },
            "Close" => new Protocol.CloseSecureChannelRequest { RequestHeader = header },
            _ => throw new InvalidOperationException("Unknown secure channel message.")
        };
    }

    /// <summary>交付带标准编码编号的独占 Binary 消息。</summary>
    [Benchmark, BenchmarkCategory("Encode")]
    public byte[] FoundationEncode() => UaMessageEncoding.EncodeMessage(_message, _limits);

    /// <summary>经官方消息编码入口交付完整且可独立持有的字节数组。</summary>
    [Benchmark(Baseline = true), BenchmarkCategory("Encode")]
    public byte[] OfficialEncode() => Official.BinaryEncoder.EncodeMessage(_officialMessage, _context);

    /// <summary>解码并交付拥有全部服务字段的标准通道对象。</summary>
    [Benchmark, BenchmarkCategory("Decode")]
    public IUaEncodable FoundationDecode() => ServiceMessageBenchmarks.DecodeBinaryMessage(_wire, _limits);

    /// <summary>由官方工厂按编码编号解码并交付同一服务对象。</summary>
    [Benchmark(Baseline = true), BenchmarkCategory("Decode")]
    public Official.IEncodeable OfficialDecode() => Official.BinaryDecoder.DecodeMessage<Official.IEncodeable>(_wire, _context);
}
