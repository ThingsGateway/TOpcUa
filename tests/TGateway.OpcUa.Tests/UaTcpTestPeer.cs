using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 测试独占的 None 原始 TCP 端，显式指定线请求句柄与接收配额，不使用生产客户端内部状态。
/// </summary>
internal sealed class UaTcpTestPeer : IDisposable
{
    /// <summary>
    /// 最小合法协商缓冲用于低成本触发真实分块。
    /// </summary>
    internal const int ChunkLength = 8192;

    /// <summary>
    /// TCP 固定头与 None 对称分块头的字节数，测试同时独立核对在线长度。
    /// </summary>
    private const int TcpHeaderLength = 8;

    /// <summary>
    /// 扣除 TCP、安全通道、Token 与序列头之后的对称分块正文容量。
    /// </summary>
    internal const int PayloadLength = ChunkLength - 24;

    /// <summary>
    /// 测试进程独占套接字，释放即解除服务器上的对应连接。
    /// </summary>
    private readonly TcpClient _client = new();

    /// <summary>
    /// 已建立的线上连接，所有测试读写由调用方顺序安排。
    /// </summary>
    private NetworkStream _stream = null!;

    /// <summary>
    /// 当前 None 通道与 Token 由 OPN 响应取得。
    /// </summary>
    private uint _channelId;

    /// <summary>
    /// 当前通道允许的对称消息 Token。
    /// </summary>
    private uint _tokenId;

    /// <summary>
    /// 独立递增的出站消息序号。
    /// </summary>
    private uint _sentSequence;

    /// <summary>
    /// 用于核对服务器实际发送顺序的入站序号。
    /// </summary>
    private uint _receivedSequence;

    /// <summary>
    /// 线 RequestId 与测试指定的 RequestHandle 相互独立。
    /// </summary>
    private uint _requestId;

    /// <summary>
    /// 仅当前 Session 可用的认证 Token。
    /// </summary>
    internal UaNodeId AuthenticationToken { get; set; }

    /// <summary>
    /// 建立真实 HEL、None OPN 与匿名 Session；零配额在线上保留未声明上限的含义。
    /// </summary>
    internal async Task ConnectAsync(string endpoint, CancellationToken cancellationToken, uint maximumMessage = 0,
        uint maximumChunks = 0, uint maximumResponse = 0, double sessionTimeout = 60000)
    {
        var uri = new Uri(endpoint);
        await _client.ConnectAsync(uri.Host, uri.Port, cancellationToken);
        _stream = _client.GetStream();
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteUInt32(0);
        writer.WriteUInt32(ChunkLength);
        writer.WriteUInt32(ChunkLength);
        writer.WriteUInt32(maximumMessage);
        writer.WriteUInt32(maximumChunks);
        writer.WriteString(endpoint);
        var hello = new byte[TcpHeaderLength + buffer.WrittenCount];
        new UaTcpHeader(UaTcpMessageType.Hello, (byte)'F', hello.Length).Write(hello);
        buffer.WrittenSpan.CopyTo(hello.AsSpan(TcpHeaderLength));
        await _stream.WriteAsync(hello, cancellationToken);
        var acknowledgement = await ReadFrameAsync(cancellationToken);
        Assert.That(acknowledgement.AsSpan(0, 3).ToArray(), Is.EqualTo("ACK"u8.ToArray()));
        var openId = await SendAsync(new OpenSecureChannelRequest
        {
            SecurityMode = MessageSecurityMode.None,
            RequestType = SecurityTokenRequestType.Issue,
            RequestedLifetime = 60000
        }, 1, cancellationToken);
        var opened = await ReadResponseAsync(cancellationToken);
        Assert.That(opened.RequestId, Is.EqualTo(openId));
        var channel = (OpenSecureChannelResponse)opened.Response;
        _channelId = channel.SecurityToken.ChannelId;
        _tokenId = channel.SecurityToken.TokenId;
        var createId = await SendAsync(new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription
            {
                ApplicationUri = "urn:TGateway.OpcUa.Tests:RawPeer",
                ApplicationType = ApplicationType.Client
            },
            EndpointUrl = endpoint,
            SessionName = "RawPeer",
            RequestedSessionTimeout = sessionTimeout,
            MaxResponseMessageSize = maximumResponse
        }, 2, cancellationToken);
        var created = await ReadResponseAsync(cancellationToken);
        Assert.That(created.RequestId, Is.EqualTo(createId));
        AuthenticationToken = ((CreateSessionResponse)created.Response).AuthenticationToken;
        var activateId = await SendAsync(new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, 3, cancellationToken);
        var activated = await ReadResponseAsync(cancellationToken);
        Assert.That(activated.RequestId, Is.EqualTo(activateId));
        Assert.That(activated.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 固定本次请求的句柄，单块提交后立即返回 RequestId，允许测试在业务屏障期间发送 Cancel。
    /// </summary>
    internal async Task<uint> SendAsync(IUaServiceRequest request, uint handle, CancellationToken cancellationToken, byte chunk = (byte)'F')
    {
        request.RequestHeader = new RequestHeader
        {
            AuthenticationToken = AuthenticationToken,
            RequestHandle = handle,
            TimeoutHint = 60000
        };
        var requestId = ++_requestId;
        var type = request is OpenSecureChannelRequest ? UaTcpMessageType.Open : UaTcpMessageType.Message;
        var body = UaMessageEncoding.EncodeMessage(request);
        await SendChunkAsync(type, chunk, requestId, chunk == 'C' ? body.AsMemory(0, body.Length - 1) : body, cancellationToken);
        return requestId;
    }

    /// <summary>
    /// 提交测试自有的继续块或中止块，可验证服务请求在完整重组之前不会进入业务。
    /// </summary>
    internal async Task SendChunkAsync(UaTcpMessageType type, byte chunk, uint requestId, ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteUInt32(_channelId);
        if (type == UaTcpMessageType.Open)
        {
            writer.WriteString("http://opcfoundation.org/UA/SecurityPolicy#None");
            writer.WriteByteString(null);
            writer.WriteByteString(null);
        }
        else
        {
            writer.WriteUInt32(_tokenId);
        }

        writer.WriteUInt32(++_sentSequence);
        writer.WriteUInt32(requestId);
        var frame = new byte[TcpHeaderLength + buffer.WrittenCount + body.Length];
        new UaTcpHeader(type, chunk, frame.Length).Write(frame);
        buffer.WrittenSpan.CopyTo(frame.AsSpan(TcpHeaderLength));
        body.Span.CopyTo(frame.AsSpan(TcpHeaderLength + buffer.WrittenCount));
        await _stream.WriteAsync(frame, cancellationToken);
    }

    /// <summary>
    /// 独立核对每块长度、序列、RequestId 与末块标记后解码生成服务，返回实际正文与块数。
    /// </summary>
    internal async Task<(uint RequestId, IUaServiceResponse Response, int BodyLength, int Chunks)> ReadResponseAsync(
        CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        uint requestId = 0;
        var chunks = 0;
        while (true)
        {
            var frame = await ReadFrameAsync(cancellationToken);
            var type = UaTcpHeader.Read(frame, ChunkLength).Type;
            var reader = new UaBinaryReader(frame.AsSpan(TcpHeaderLength));
            var channelId = reader.ReadUInt32();
            if (type == UaTcpMessageType.Open)
            {
                Assert.That(reader.ReadString(), Is.EqualTo("http://opcfoundation.org/UA/SecurityPolicy#None"));
                Assert.That(reader.ReadByteString(), Is.Null);
                Assert.That(reader.ReadByteString(), Is.Null);
            }
            else
            {
                Assert.That(type, Is.EqualTo(UaTcpMessageType.Message));
                Assert.That(channelId, Is.EqualTo(_channelId));
                Assert.That(reader.ReadUInt32(), Is.EqualTo(_tokenId));
            }

            Assert.That(reader.ReadUInt32(), Is.EqualTo(++_receivedSequence));
            var current = reader.ReadUInt32();
            if (chunks++ == 0)
            {
                requestId = current;
            }

            Assert.That(current, Is.EqualTo(requestId));
            Assert.That(frame[3], Is.AnyOf((byte)'C', (byte)'F'));
            body.Write(frame.AsSpan(TcpHeaderLength + reader.Position));
            Assert.That(body.Length, Is.LessThanOrEqualTo(UaEncodingLimits.Default.MaxMessageLength));
            if (frame[3] == 'F')
            {
                break;
            }
        }

        var decoder = new UaBinaryReader(body.GetBuffer().AsSpan(0, (int)body.Length));
        var encodingId = decoder.ReadNodeId();
        var response = (IUaServiceResponse)UaProtocolCodec.Decode(encodingId.NumericIdentifier, ref decoder)!;
        decoder.EnsureEnd();
        return (requestId, response, (int)body.Length, chunks);
    }

    /// <summary>
    /// 按固定小缓冲读取服务端完整帧，先拒绝不合法声明再申请正文数组。
    /// </summary>
    private async Task<byte[]> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var header = new byte[TcpHeaderLength];
        await _stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        if (length < TcpHeaderLength || length > ChunkLength)
        {
            throw new InvalidOperationException("Invalid frame length from the test server.");
        }

        var frame = new byte[length];
        header.CopyTo(frame, 0);
        await _stream.ReadExactlyAsync(frame.AsMemory(TcpHeaderLength), cancellationToken);
        return frame;
    }

    /// <summary>
    /// 终止测试独占连接，不保留任何测试后台线程或服务器连接资源。
    /// </summary>
    public void Dispose()
    {
        _client.Dispose();
    }
}
