using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 原始安全 TCP 测试端，允许测试显式管理会话头、nonce 和签名，不修改生产客户端内部状态。
/// </summary>
internal sealed class UaSecureTestPeer : IDisposable
{
    /// <summary>
    /// 最小协商缓冲能容纳双证书 OPN，同时让服务分块边界实际可达。
    /// </summary>
    private const int ChunkLength = 8192;

    /// <summary>
    /// 当前测试独占的底层连接，释放时通知服务端真实 EOF。
    /// </summary>
    private readonly TcpClient _client = new();

    /// <summary>
    /// 测试独占的安全保护和序号，不与公开 UaClient 共享状态。
    /// </summary>
    private readonly UaSecureConversation _secure;

    /// <summary>
    /// 测试借用的时间来源，只影响当前通道Token期限和线上时间。
    /// </summary>
    private readonly TimeProvider _clock;

    /// <summary>
    /// 当前连接固定模式，与服务器公布的端点模式分别核对。
    /// </summary>
    private readonly MessageSecurityMode _mode;

    /// <summary>
    /// 顺序请求编号可在测试断言中与响应头独立关联。
    /// </summary>
    private uint _requestId;

    /// <summary>
    /// HEL 之后只通过当前流读写，不通过日志控制请求次序。
    /// </summary>
    private NetworkStream _stream = null!;

    /// <summary>
    /// 测试使用真实 CreateSession 返回的认证身份，可主动构造错误激活而不添加生产 setter。
    /// </summary>
    internal UaNodeId AuthenticationToken { get; set; }

    /// <summary>
    /// 基于两份独立应用证书配置完整发送链及精确对端链。
    /// </summary>
    internal UaSecureTestPeer(SecurityHandshakeFixture fixture, MessageSecurityMode mode, string policyUri = UaSecurityPolicies.Basic256Sha256)
        : this(UaSecurityPolicy.Resolve(policyUri).CreateProtection(mode, fixture.ClientCertificate, fixture.ServerCertificate,
            CertificateFixture.EncodeChain(fixture.ClientCertificate, fixture.Certificates.Issuer),
            CertificateFixture.EncodeChain(fixture.ServerCertificate, fixture.Certificates.Issuer)), mode, fixture.Clock)
    {
    }

    /// <summary>
    /// 测试自有保护交给真实通道管理，RSA与ECC负向会话用例沿用相同原始TCP流程。
    /// </summary>
    internal UaSecureTestPeer(UaMessageProtection protection, MessageSecurityMode mode, TimeProvider clock)
    {
        _clock = clock;
        _mode = mode;
        _secure = new UaSecureConversation(UaEncodingLimits.Default.MaxMessageLength, protection) { SendChunkLength = ChunkLength };
    }

    /// <summary>
    /// 仅建立 HEL 与安全通道，后续会话创建和签名完全由当前测试显式控制。
    /// </summary>
    internal async Task ConnectAsync(string endpoint, CancellationToken cancellationToken, uint maximumChunks = 0)
    {
        var uri = new Uri(endpoint);
        await _client.ConnectAsync(uri.Host, uri.Port, cancellationToken);
        _stream = _client.GetStream();
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteUInt32(0);
        writer.WriteUInt32(ChunkLength);
        writer.WriteUInt32(ChunkLength);
        writer.WriteUInt32(0);
        writer.WriteUInt32(maximumChunks);
        writer.WriteString(endpoint);
        var hello = new byte[UaSecureConversation.TcpHeaderLength + buffer.WrittenCount];
        new UaTcpHeader(UaTcpMessageType.Hello, (byte)'F', hello.Length).Write(hello);
        buffer.WrittenSpan.CopyTo(hello.AsSpan(UaSecureConversation.TcpHeaderLength));
        await _stream.WriteAsync(hello, cancellationToken);
        var acknowledgement = await ReadFrameAsync(cancellationToken);
        Assert.That(acknowledgement.AsSpan(0, 4).SequenceEqual("ACKF"u8), Is.True);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(acknowledgement.AsSpan(12)), Is.EqualTo(ChunkLength));
        var nonce = _secure.CreateNonce()!;
        var created = _clock.GetTimestamp();
        var opened = (OpenSecureChannelResponse)await RequestAsync(new OpenSecureChannelRequest
        {
            RequestType = SecurityTokenRequestType.Issue,
            SecurityMode = _mode,
            ClientNonce = nonce,
            RequestedLifetime = 60000
        }, cancellationToken);
        _secure.ChannelId = opened.SecurityToken.ChannelId;
        _secure.InstallToken(opened.SecurityToken.TokenId, opened.SecurityToken.RevisedLifetime, nonce, opened.ServerNonce,
            true, _clock, created);
    }

    /// <summary>
    /// 一个显式请求使用真实生成编码器与安全分块，完整响应或故障必须匹配本次句柄。
    /// </summary>
    internal async Task<IUaServiceResponse> RequestAsync(IUaServiceRequest request, CancellationToken cancellationToken)
    {
        var id = ++_requestId;
        var body = UaMessageEncoding.EncodeRequest(request, new RequestHeader
        {
            RequestHandle = id,
            AuthenticationToken = AuthenticationToken,
            Timestamp = _clock.GetUtcNow().UtcDateTime,
            AdditionalHeader = request.RequestHeader?.AdditionalHeader ?? default
        });
        var type = request is OpenSecureChannelRequest ? UaTcpMessageType.Open : UaTcpMessageType.Message;
        var capacity = _secure.PayloadCapacity(type);
        for (var offset = 0; offset < body.Length;)
        {
            var length = Math.Min(capacity, body.Length - offset);
            var wire = _secure.EncodeChunk(type, offset + length == body.Length ? (byte)'F' : (byte)'C', id, body.AsSpan(offset, length));
            await _stream.WriteAsync(wire, cancellationToken);
            offset += length;
        }
        while (true)
        {
            var wire = await ReadFrameAsync(cancellationToken);
            var decoded = _secure.DecodeChunk(new UaTcpMessage(UaTcpHeader.Read(wire, ChunkLength), wire));
            Assert.That(decoded.RequestId, Is.EqualTo(id));
            if (decoded.Body == null)
                continue;
            var reader = new UaBinaryReader(decoded.Body.Value.Span);
            var encoding = reader.ReadNodeId();
            var response = (IUaServiceResponse)UaProtocolCodec.Decode(encoding.NumericIdentifier, ref reader)!;
            reader.EnsureEnd();
            Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(id));
            return response;
        }
    }

    /// <summary>
    /// 在申请完整数组前独立校验线上长度，截断和关闭不能被当作有效故障响应。
    /// </summary>
    private async Task<byte[]> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var header = new byte[UaSecureConversation.TcpHeaderLength];
        await _stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        Assert.That(length, Is.InRange(header.Length, ChunkLength));
        var wire = new byte[length];
        header.CopyTo(wire, 0);
        await _stream.ReadExactlyAsync(wire.AsMemory(header.Length), cancellationToken);
        return wire;
    }

    /// <summary>
    /// 清除本测试拥有的密钥与套接字，不释放借用应用身份。
    /// </summary>
    public void Dispose()
    {
        _client.Dispose();
        _secure.Clear();
    }
}
