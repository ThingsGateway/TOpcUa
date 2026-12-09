using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 测试独占的原始 None 服务端，直接检查客户端线上分块、序列及关联身份。
/// </summary>
internal sealed class UaTcpTestServer : IDisposable
{
    /// <summary>
    /// 以最小合法缓冲低成本触发客户端真实分块。
    /// </summary>
    internal const int ChunkLength = 8192;

    /// <summary>
    /// 对称 None 帧包含固定头、通道、Token 和序列/请求编号。
    /// </summary>
    internal const int PayloadCapacity = ChunkLength - 24;

    /// <summary>
    /// 固定头在未读取正文之前提供完整帧长度。
    /// </summary>
    private const int TcpHeaderLength = 8;

    /// <summary>
    /// 当前测试进程分配的通道编号，不与客户端线请求编号混用。
    /// </summary>
    private const uint ChannelId = 17;

    /// <summary>初次OPN请求尚未建立安全通道时使用的未分配通道编号。</summary>
    private const uint InitialChannelId = 0;

    /// <summary>
    /// 当前测试连接固定的有效 Token 编号。
    /// </summary>
    private const uint TokenId = 19;

    /// <summary>续期回包使用不同的协议令牌身份，避免测试夹具重用旧Token。</summary>
    private const uint RenewedTokenId = TokenId + 1;

    /// <summary>测试服务器给续期响应的协商期限，单位为毫秒。</summary>
    private const uint RenewedTokenLifetimeMilliseconds = 60000;

    /// <summary>
    /// 每个夹具仅拥有一个回环监听及一个连接。
    /// </summary>
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    /// <summary>
    /// 释放夹具时关闭测试独占的远端连接。
    /// </summary>
    private TcpClient? _connection;

    /// <summary>
    /// 握手建立后仅由当前测试顺序读取原始字节。
    /// </summary>
    private NetworkStream _stream = null!;

    /// <summary>
    /// 接收序号由线上值核对，拒绝丢号、跳号及重放。
    /// </summary>
    private uint _receivedSequence;

    /// <summary>
    /// 回复按实际写入顺序分配序号。
    /// </summary>
    private uint _sentSequence;

    /// <summary>
    /// 当前监听独占的客户端地址。
    /// </summary>
    internal string Endpoint { get; }

    /// <summary>保留原始 HEL 字节供配额测试逐字段核对，不从被测客户端配置推导线上值。</summary>
    internal byte[] Hello { get; private set; } = Array.Empty<byte>();

    /// <summary>
    /// 仅检查本夹具监听器已排队的连接，用另一实例真实推进后的屏障核对停止隔离。
    /// </summary>
    internal bool HasPendingConnection => _listener.Pending();

    /// <summary>
    /// 先保留真实端口再发布地址，避免测试之间争用预先释放的端口。
    /// </summary>
    internal UaTcpTestServer()
    {
        _listener.Start();
        Endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/send-review";
    }

    /// <summary>
    /// 读取真实 HEL，回复指定 ACK 配额并完成单块 OPN，不创建 Session。
    /// </summary>
    internal async Task ConnectAsync(UaClient client, CancellationToken cancellationToken, uint maximumMessage = 0, uint maximumChunks = 0)
    {
        var connecting = client.ConnectAsync(Endpoint, cancellationToken).AsTask();
        await AcceptAsync(cancellationToken, maximumMessage, maximumChunks);
        await connecting;
    }

    /// <summary>
    /// 接受自行建立的发现客户端；新物理连接重新拥有序号，不复用上轮安全通道。
    /// </summary>
    internal async Task AcceptAsync(CancellationToken cancellationToken, uint maximumMessage = 0, uint maximumChunks = 0)
    {
        _connection?.Dispose();
        _connection = await _listener.AcceptTcpClientAsync(cancellationToken);
        _stream = _connection.GetStream();
        _receivedSequence = 0;
        _sentSequence = 0;
        var hello = await ReadFrameAsync(cancellationToken);
        Hello = hello;
        Assert.That(hello.AsSpan(0, 4).SequenceEqual("HELF"u8), Is.True);
        var reply = new byte[28];
        new UaTcpHeader(UaTcpMessageType.Acknowledge, (byte)'F', reply.Length).Write(reply);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(12), ChunkLength);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(16), ChunkLength);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(20), maximumMessage);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(24), maximumChunks);
        await _stream.WriteAsync(reply, cancellationToken);
        var opened = await ReadRequestAsync(cancellationToken);
        Assert.That(opened.Request, Is.TypeOf<OpenSecureChannelRequest>());
        Assert.That(opened.Chunks, Is.EqualTo(1));
        await SendResponseAsync(UaTcpMessageType.Open, opened.RequestId, new OpenSecureChannelResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = opened.Request.RequestHeader.RequestHandle },
            SecurityToken = new ChannelSecurityToken
            {
                ChannelId = ChannelId,
                TokenId = TokenId,
                CreatedAt = DateTime.UtcNow,
                RevisedLifetime = 60000
            }
        }, cancellationToken);
    }

    /// <summary>
    /// 在固定头验证之后才申请完整数组，握手和后续帧均受小型测试预算约束。
    /// </summary>
    internal async Task<byte[]> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var header = new byte[TcpHeaderLength];
        await _stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        Assert.That(length, Is.InRange((uint)TcpHeaderLength, (uint)ChunkLength));
        var frame = new byte[length];
        header.CopyTo(frame, 0);
        await _stream.ReadExactlyAsync(frame.AsMemory(TcpHeaderLength), cancellationToken);
        return frame;
    }

    /// <summary>
    /// 独立解析安全头与完整重组，检查真实序号和每块稳定的请求身份。
    /// </summary>
    internal async Task<UaTestRequest> ReadRequestAsync(CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        uint requestId = 0;
        var openChannelId = InitialChannelId;
        var chunks = 0;
        while (true)
        {
            var frame = await ReadFrameAsync(cancellationToken);
            var type = UaTcpHeader.Read(frame, ChunkLength).Type;
            var reader = new UaBinaryReader(frame.AsSpan(TcpHeaderLength));
            var channelId = reader.ReadUInt32();
            if (type == UaTcpMessageType.Open)
            {
                if (chunks == 0)
                    openChannelId = channelId;
                Assert.That(channelId, Is.EqualTo(openChannelId));
                Assert.That(reader.ReadString(), Is.EqualTo(UaSecurityPolicies.None));
                Assert.That(reader.ReadByteString(), Is.Null);
                Assert.That(reader.ReadByteString(), Is.Null);
            }
            else
            {
                Assert.That(type, Is.EqualTo(UaTcpMessageType.Message));
                Assert.That(channelId, Is.EqualTo(ChannelId));
                Assert.That(reader.ReadUInt32(), Is.EqualTo(TokenId));
            }
            Assert.That(reader.ReadUInt32(), Is.EqualTo(++_receivedSequence));
            var current = reader.ReadUInt32();
            if (chunks++ == 0)
            {
                requestId = current;
            }
            Assert.That(current, Is.EqualTo(requestId).And.Not.Zero);
            Assert.That(frame[3], Is.AnyOf((byte)'C', (byte)'F'));
            body.Write(frame.AsSpan(TcpHeaderLength + reader.Position));
            Assert.That(body.Length, Is.LessThanOrEqualTo(4 * ChunkLength));
            if (frame[3] == 'F')
            {
                break;
            }
        }
        var decoder = new UaBinaryReader(body.GetBuffer().AsSpan(0, (int)body.Length));
        var encoding = decoder.ReadNodeId();
        var request = (IUaServiceRequest)UaProtocolCodec.Decode(encoding.NumericIdentifier, ref decoder)!;
        decoder.EnsureEnd();
        if (request is OpenSecureChannelRequest open)
        {
            var expectedChannelId = open.RequestType == SecurityTokenRequestType.Issue ? InitialChannelId : ChannelId;
            Assert.That(openChannelId, Is.EqualTo(expectedChannelId));
        }
        return new UaTestRequest(requestId, request, chunks, (int)body.Length);
    }

    /// <summary>
    /// 回复实际请求的字符串，调用方可区分旧响应、超限请求和后继请求。
    /// </summary>
    internal Task ReplyEndpointsAsync(UaTestRequest received, CancellationToken cancellationToken)
    {
        Assert.That(received.Request, Is.TypeOf<GetEndpointsRequest>());
        return SendResponseAsync(UaTcpMessageType.Message, received.RequestId, new GetEndpointsResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = received.Request.RequestHeader.RequestHandle },
            Endpoints = new[] { new EndpointDescription { EndpointUrl = ((GetEndpointsRequest)received.Request).EndpointUrl } }
        }, cancellationToken);
    }

    /// <summary>为同一通道签发新的Token编号，真实完成None安全模式的续期请求。</summary>
    internal Task ReplyOpenChannelAsync(UaTestRequest received, CancellationToken cancellationToken)
    {
        Assert.That(received.Request, Is.TypeOf<OpenSecureChannelRequest>());
        return SendResponseAsync(UaTcpMessageType.Open, received.RequestId, new OpenSecureChannelResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = received.Request.RequestHeader.RequestHandle },
            SecurityToken = new ChannelSecurityToken
            {
                ChannelId = ChannelId,
                TokenId = RenewedTokenId,
                CreatedAt = DateTime.UtcNow,
                RevisedLifetime = RenewedTokenLifetimeMilliseconds
            }
        }, cancellationToken);
    }

    /// <summary>
    /// 读到后继业务标记才结束，不能用短暂未收到字节证明超限请求没有提交。
    /// </summary>
    internal async Task<List<UaTestRequest>> ServeEndpointsUntilAsync(string marker, CancellationToken cancellationToken)
    {
        var requests = new List<UaTestRequest>();
        while (true)
        {
            var received = await ReadRequestAsync(cancellationToken);
            requests.Add(received);
            await ReplyEndpointsAsync(received, cancellationToken);
            if (((GetEndpointsRequest)received.Request).EndpointUrl == marker)
            {
                return requests;
            }
        }
    }

    /// <summary>
    /// 在发送故障后直接读取物理流，任何额外字节都会使退场断言失败。
    /// </summary>
    internal async Task<int> ReadClosureAsync(CancellationToken cancellationToken)
    {
        return await _stream.ReadAsync(new byte[1], cancellationToken);
    }

    /// <summary>
    /// 主动关闭本夹具的真实远端连接，验证客户端在传输失败后新建下一轮通道。
    /// </summary>
    internal void CloseConnection()
    {
        _connection?.Dispose();
    }

    /// <summary>
    /// 从服务正文独立构造传输头与安全头，不调用产品 UASC 构包器。
    /// </summary>
    internal async Task SendResponseAsync(UaTcpMessageType type, uint requestId, IUaServiceResponse response, CancellationToken cancellationToken)
    {
        var body = UaMessageEncoding.EncodeMessage(response);
        await SendResponseBodyAsync(type, requestId, body, cancellationToken);
    }

    /// <summary>原样发送测试正文，使截断和尾随数据仍经过客户端实际传输及响应解码。</summary>
    internal async Task SendResponseBodyAsync(UaTcpMessageType type, uint requestId, byte[] body, CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < body.Length;)
        {
            var prefix = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(prefix);
            writer.WriteUInt32(ChannelId);
            if (type == UaTcpMessageType.Open)
            {
                writer.WriteString(UaSecurityPolicies.None);
                writer.WriteByteString(null);
                writer.WriteByteString(null);
            }
            else
            {
                writer.WriteUInt32(TokenId);
            }
            writer.WriteUInt32(++_sentSequence);
            writer.WriteUInt32(requestId);
            var count = Math.Min(ChunkLength - TcpHeaderLength - prefix.WrittenCount, body.Length - offset);
            var frame = new byte[TcpHeaderLength + prefix.WrittenCount + count];
            new UaTcpHeader(type, offset + count == body.Length ? (byte)'F' : (byte)'C', frame.Length).Write(frame);
            prefix.WrittenSpan.CopyTo(frame.AsSpan(TcpHeaderLength));
            body.AsSpan(offset, count).CopyTo(frame.AsSpan(TcpHeaderLength + prefix.WrittenCount));
            await _stream.WriteAsync(frame, cancellationToken);
            offset += count;
        }
    }

    /// <summary>独立构造当前请求的对称中止帧，验证客户端把原始错误交给对应等待者。</summary>
    internal async Task AbortResponseAsync(uint requestId, uint status, string reason, CancellationToken cancellationToken)
    {
        var payload = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(payload);
        writer.WriteUInt32(ChannelId);
        writer.WriteUInt32(TokenId);
        writer.WriteUInt32(++_sentSequence);
        writer.WriteUInt32(requestId);
        writer.WriteUInt32(status);
        writer.WriteString(reason);
        var frame = new byte[TcpHeaderLength + payload.WrittenCount];
        new UaTcpHeader(UaTcpMessageType.Message, (byte)'A', frame.Length).Write(frame);
        payload.WrittenSpan.CopyTo(frame.AsSpan(TcpHeaderLength));
        await _stream.WriteAsync(frame, cancellationToken);
    }

    /// <summary>
    /// 仅结束当前夹具拥有的连接和监听，不保留后台服务。
    /// </summary>
    public void Dispose()
    {
        _connection?.Dispose();
        _listener.Dispose();
    }
}

/// <summary>
/// 保存真实接收的请求及其线上规模，避免将服务解码成功等同于分块预算正确。
/// </summary>
internal readonly record struct UaTestRequest(uint RequestId, IUaServiceRequest Request, int Chunks, int BodyLength);
