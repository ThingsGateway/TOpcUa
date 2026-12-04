using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立构造 TCP 握手与安全通道帧，验证双向协商上限及实际接收边界。
/// </summary>
public sealed class TcpNegotiationTests
{
    /// <summary>
    /// 本夹具客户端提出的本地缓冲能力，供伪服务器从实际 HEL 字段交叉核对。
    /// </summary>
    private const int OfferedBufferLength = 64 * 1024;

    /// <summary>
    /// OPC UA TCP 最小缓冲尺寸，也是实际安全分块的边界负载。
    /// </summary>
    private const int MinimumBufferLength = 8192;

    /// <summary>
    /// ACK 的接收/发送能力分别受 HEL 的发送/接收上限约束，不能相互交换或向上取整。
    /// </summary>
    [TestCase(8192u, 8192u, 8192u, 8192u)]
    [TestCase(16384u, 32768u, 32768u, 16384u)]
    [TestCase(65535u, 65535u, 65535u, 65535u)]
    [TestCase(131072u, 65535u, 65535u, 65536u)]
    [TestCase(65536u, 131072u, 65536u, 65536u)]
    public async Task ServerAcknowledgementPreservesBothClientBufferLimits(uint receiveSize, uint sendSize, uint expectedReceive, uint expectedSend)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = AllocateEndpoint();
        await using var server = new UaServer();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, new Uri(endpoint).Port, timeout.Token);
        var stream = peer.GetStream();
        await stream.WriteAsync(Hello(endpoint, receiveSize, sendSize), timeout.Token);
        var acknowledgement = await ReadFrameAsync(stream, timeout.Token);
        Assert.That(acknowledgement.AsSpan(0, 4).SequenceEqual("ACKF"u8), Is.True);
        Assert.That(acknowledgement, Has.Length.EqualTo(28));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(acknowledgement.AsSpan(8)), Is.Zero);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(acknowledgement.AsSpan(12)), Is.EqualTo(expectedReceive));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(acknowledgement.AsSpan(16)), Is.EqualTo(expectedSend));
    }

    /// <summary>
    /// 以相同合法 OPN 仅改变一个 nonce 字节，恰好达到协商上限成功，超过一个字节即关闭连接。
    /// </summary>
    [TestCase(MinimumBufferLength, true)]
    [TestCase(MinimumBufferLength + 1, false)]
    public async Task ServerEnforcesTheNegotiatedReceiveChunkBoundary(int chunkLength, bool accepted)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = AllocateEndpoint();
        await using var server = new UaServer();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, new Uri(endpoint).Port, timeout.Token);
        var stream = peer.GetStream();
        await stream.WriteAsync(Hello(endpoint, OfferedBufferLength, MinimumBufferLength), timeout.Token);
        await ReadFrameAsync(stream, timeout.Token);
        await stream.WriteAsync(OpenFrame(chunkLength), timeout.Token);
        if (!accepted)
        {
            Assert.That(await stream.ReadAsync(new byte[1], timeout.Token), Is.Zero);
            Assert.That(timeout.IsCancellationRequested, Is.False);
            return;
        }

        var response = await ReadFrameAsync(stream, timeout.Token);
        Assert.That(response.AsSpan(0, 4).SequenceEqual("OPNF"u8), Is.True);
        var reader = new UaBinaryReader(response.AsSpan(8));
        var channelId = reader.ReadUInt32();
        Assert.That(reader.ReadString(), Is.EqualTo("http://opcfoundation.org/UA/SecurityPolicy#None"));
        reader.ReadByteString();
        reader.ReadByteString();
        Assert.That(reader.ReadUInt32(), Is.EqualTo(1u));
        Assert.That(reader.ReadUInt32(), Is.EqualTo(1u));
        var typeId = reader.ReadNodeId();
        var opened = UaProtocolCodec.Decode(typeId.NumericIdentifier, ref reader) as OpenSecureChannelResponse;
        Assert.That(opened, Is.Not.Null);
        Assert.That(opened!.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(opened.SecurityToken.ChannelId, Is.EqualTo(channelId).And.Not.Zero);
        reader.EnsureEnd();
    }

    /// <summary>
    /// 服务器不能在 ACK 中抬高任一方向的能力，客户端必须在发送 OPN 之前拒绝并关闭。
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ClientRejectsAnAcknowledgementThatRaisesAnOfferedBuffer(bool raisesReceive)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/test";
        await using var client = new UaClient();
        var connect = client.ConnectAsync(endpoint, timeout.Token).AsTask();
        using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = accepted.GetStream();
        var hello = await ReadFrameAsync(stream, timeout.Token);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(hello.AsSpan(12)), Is.EqualTo(OfferedBufferLength));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(hello.AsSpan(16)), Is.EqualTo(OfferedBufferLength));
        var reply = new byte[28];
        new UaTcpHeader(UaTcpMessageType.Acknowledge, (byte)'F', reply.Length).Write(reply);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(12), (uint)OfferedBufferLength + (raisesReceive ? 1u : 0u));
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(16), (uint)OfferedBufferLength + (raisesReceive ? 0u : 1u));
        await stream.WriteAsync(reply, timeout.Token);
        Assert.That(await stream.ReadAsync(new byte[1], timeout.Token), Is.Zero, "Invalid ACK must not lead to an OPN request.");
        var error = await Assert.ThrowsAsync<UaException>(async () => await connect);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 构造真实 HEL 正文，数组与消息零配额按协议表示未声明上限。
    /// </summary>
    private static byte[] Hello(string endpoint, uint receiveSize, uint sendSize)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteUInt32(0);
        writer.WriteUInt32(receiveSize);
        writer.WriteUInt32(sendSize);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0);
        writer.WriteString(endpoint);
        var frame = new byte[8 + buffer.WrittenCount];
        new UaTcpHeader(UaTcpMessageType.Hello, (byte)'F', frame.Length).Write(frame);
        buffer.WrittenSpan.CopyTo(frame.AsSpan(8));
        return frame;
    }

    /// <summary>
    /// 使用有效 None 安全头和可变 nonce 填充到指定总帧长度，边界差异不引入其它协议错误。
    /// </summary>
    private static byte[] OpenFrame(int chunkLength)
    {
        var prefix = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(prefix);
        writer.WriteUInt32(0);
        writer.WriteString("http://opcfoundation.org/UA/SecurityPolicy#None");
        writer.WriteByteString(null);
        writer.WriteByteString(null);
        writer.WriteUInt32(1);
        writer.WriteUInt32(1);
        var request = new OpenSecureChannelRequest
        {
            RequestHeader = new RequestHeader { RequestHandle = 1 },
            RequestType = SecurityTokenRequestType.Issue,
            SecurityMode = MessageSecurityMode.None,
            ClientNonce = Array.Empty<byte>(),
            RequestedLifetime = 60000
        };
        var empty = UaMessageEncoding.EncodeMessage(request);
        request.ClientNonce = new byte[chunkLength - 8 - prefix.WrittenCount - empty.Length];
        var body = UaMessageEncoding.EncodeMessage(request);
        var frame = new byte[chunkLength];
        new UaTcpHeader(UaTcpMessageType.Open, (byte)'F', frame.Length).Write(frame);
        prefix.WrittenSpan.CopyTo(frame.AsSpan(8));
        body.CopyTo(frame.AsSpan(8 + prefix.WrittenCount));
        return frame;
    }

    /// <summary>
    /// 独立检查固定头和测试预算后按线上声明读取完整帧，不依赖生产分帧器的验证结论。
    /// </summary>
    private static async Task<byte[]> ReadFrameAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        if (length < header.Length || length > OfferedBufferLength)
        {
            throw new InvalidOperationException("Unexpected frame length in TCP negotiation test.");
        }

        var frame = new byte[length];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(header.Length), cancellationToken);
        return frame;
    }

    /// <summary>
    /// 只为当前验收申请回环端口，不停止或复用其它宿主实例。
    /// </summary>
    private static string AllocateEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/test";
    }
}
