using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http.WebSockets;

namespace TGateway.OpcUa.Tests;

/// <summary>独立 TLS 原始对端精确构造 WS 帧，能在不发送正文时验证生产入口的声明长度拒绝。</summary>
internal sealed class WebSocketWireConnection : IAsyncDisposable
{
    /// <summary>独立测试帧的 RFC 6455 位标记和扩展长度哨兵。</summary>
    internal const byte FinalFlag = 0x80, MaskFlag = 0x80, ReservedFlag = 0x40, MediumLength = 126, LargeLength = 127;

    /// <summary>只拥有该例 TLS 连接，不与产品 TouchSocket 网络实现共享帧解析器。</summary>
    private readonly HttpsWireConnection _wire = new();

    /// <summary>先通过真实 TLS，再确认准确 UACP 子协议和标准 101 升级响应。</summary>
    internal async Task ConnectAsync(Uri endpoint, X509Certificate2 certificate, CancellationToken token, string? protocol = null)
    {
        await _wire.ConnectAsync(endpoint, certificate, token);
        var key = Convert.ToBase64String("0123456789abcdef"u8);
        await _wire.SendAsync($"GET {endpoint.PathAndQuery} HTTP/1.1\r\nHost: {endpoint.Authority}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Protocol: {protocol ?? UaWebSocketProfiles.UacpSubProtocol}\r\n\r\n", token);
        var response = await _wire.ReadResponseAsync(token);
        if (!response.Header.StartsWith("HTTP/1.1 101 ", StringComparison.Ordinal)
            || !response.Header.Contains("Sec-WebSocket-Protocol: " + (protocol ?? UaWebSocketProfiles.UacpSubProtocol), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The independent WebSocket upgrade failed: " + response.Header);
    }

    /// <summary>原始头可以声明尚未发送的巨大正文，产品必须仅凭头就拒绝且保持内存有界。</summary>
    internal ValueTask SendRawAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => _wire.Stream.WriteAsync(bytes, token);

    /// <summary>测试固定掩码保证输入可复现，所有正文与 FIN/RSV/操作码均由该例显式提供。</summary>
    internal async Task SendAsync(WSDataType opcode, ReadOnlyMemory<byte> payload, CancellationToken token,
        bool final = true, bool masked = true, bool reserved = false)
    {
        var extension = payload.Length < MediumLength ? 0 : payload.Length <= ushort.MaxValue ? 2 : 8;
        var headerLength = 2 + extension + (masked ? 4 : 0);
        var bytes = new byte[headerLength + payload.Length];
        bytes[0] = (byte)((byte)opcode | (final ? FinalFlag : 0) | (reserved ? ReservedFlag : 0));
        bytes[1] = (byte)((masked ? MaskFlag : 0) | (extension == 0 ? payload.Length : extension == 2 ? MediumLength : LargeLength));
        if (extension == 2) BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), checked((ushort)payload.Length));
        if (extension == 8) BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(2), checked((ulong)payload.Length));
        if (masked) "mask"u8.CopyTo(bytes.AsSpan(headerLength - 4));
        payload.Span.CopyTo(bytes.AsSpan(headerLength));
        if (masked)
            for (var index = 0; index < payload.Length; index++) bytes[headerLength + index] ^= "mask"u8[index % 4];
        await SendRawAsync(bytes, token);
    }

    /// <summary>独立解读服务器未掩码帧，拒绝无界长度，只有完整帧才能供协议断言消费。</summary>
    internal async Task<(WSDataType Opcode, byte[] Payload)> ReadAsync(CancellationToken token)
    {
        var header = new byte[2];
        await _wire.Stream.ReadExactlyAsync(header, token);
        if ((header[0] & FinalFlag) == 0 || (header[1] & MaskFlag) != 0)
            throw new InvalidDataException("The independent peer expected a final unmasked server frame.");
        var length = (ulong)(header[1] & ~MaskFlag);
        if (length is MediumLength or LargeLength)
        {
            var extension = new byte[length == MediumLength ? 2 : 8];
            await _wire.Stream.ReadExactlyAsync(extension, token);
            length = extension.Length == 2 ? BinaryPrimitives.ReadUInt16BigEndian(extension) : BinaryPrimitives.ReadUInt64BigEndian(extension);
        }
        if (length > UaTcpDevice.DefaultMaximumChunkLength) throw new InvalidDataException("The server WS frame exceeded its chunk budget.");
        var payload = new byte[checked((int)length)];
        await _wire.Stream.ReadExactlyAsync(payload, token);
        return ((WSDataType)(header[0] & ~FinalFlag), payload);
    }

    /// <summary>已收到关闭帧后只允许 TLS 结束，额外字节表示关闭期间仍交付了新数据。</summary>
    internal async ValueTask<bool> ReadEndAsync(CancellationToken token)
        => await _wire.Stream.ReadAsync(new byte[1], token) == 0;

    /// <summary>测试退出只关闭该独立 TLS 流和 socket。</summary>
    public ValueTask DisposeAsync() => _wire.DisposeAsync();
}
