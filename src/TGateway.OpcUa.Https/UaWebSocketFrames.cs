using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http.WebSockets;
using TouchSocket.Sockets;

namespace TGateway.OpcUa.Https;

/// <summary>借用真实 TouchSocket 管线先限制帧头，再调用原生解掩码读取；仅为真正分片建立重组缓冲。</summary>
internal sealed class UaWebSocketFrames
{
    /// <summary>RFC 6455 控制帧的最大负载和片数预算不随对端声明扩大。</summary>
    private const int MaximumControlLength = 125, MaximumFragments = 1024;

    /// <summary>RFC 6455 固定头的位掩码，业务代码不散落原始数字。</summary>
    private const byte FinalMask = 0x80, ReservedMask = 0x70, OpcodeMask = 0x0f, LengthMask = 0x7f, MaskFlag = 0x80;

    /// <summary>扩展长度字段的协议哨兵。</summary>
    private const byte MediumLength = 126, LargeLength = 127;

    /// <summary>原生 WS 状态与管线必须来自同一真实连接。</summary>
    private readonly IWebSocket _socket;

    /// <summary>只在手动接收模式读取，不与原生自动接收任务并发消费。</summary>
    private readonly PipeReader _reader;

    /// <summary>单条完整消息的累计上限，UACP 使用本地分块能力。</summary>
    private readonly int _maximumLength;

    /// <summary>服务端只接受已掩码客户端帧，客户端只接受未掩码服务器帧。</summary>
    private readonly bool _server;

    /// <summary>已开始消息的完整接收期限，空闲连接不会因为没有业务而超时。</summary>
    private readonly TimeSpan _receiveTimeout;

    /// <summary>创建每连接独占的读取状态，不复制 TLS 缓冲或安装第二个网络读取器。</summary>
    internal UaWebSocketFrames(IWebSocket socket, PipeReader reader, bool server, int maximumLength, TimeSpan receiveTimeout)
    {
        _socket = socket; _reader = reader; _server = server; _maximumLength = maximumLength; _receiveTimeout = receiveTimeout;
    }

    /// <summary>原生编码关闭帧并排空实际 TLS 写管线，关闭底层连接由唯一拥有者随后执行。</summary>
    internal static async ValueTask CloseAsync(IWebSocket socket, ITransport transport, WebSocketCloseStatus status, CancellationToken token)
    {
        var payload = new byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)status);
        await socket.SendAsync(new WSDataFrame(payload) { Opcode = WSDataType.Close, FIN = true }, true, token).ConfigureAwait(false);
        await transport.CompleteSendAsync(token).ConfigureAwait(false);
    }

    /// <summary>终片直接合并到独占结果，控制帧可穿插分片，错误和 EOF 不交付部分 UA 正文。</summary>
    internal async ValueTask<byte[]?> ReadAsync(WSDataType expected, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        ArrayBufferWriter<byte>? fragments = null;
        var started = false;
        var count = 0;
        try
        {
            while (true)
            {
                if (!await InspectHeaderAsync(started ? deadline.Token : token, deadline, !started).ConfigureAwait(false))
                {
                    if (started) throw new EndOfStreamException("The WebSocket message ended before its final fragment.");
                    return null;
                }
                using var result = await _socket.ReadAsync(deadline.Token).ConfigureAwait(false);
                if (result.IsCompleted) return null;
                var frame = result.DataFrame;
                if (frame.Opcode == WSDataType.Ping)
                {
                    var pong = new WSDataFrame(frame.PayloadData) { Opcode = WSDataType.Pong, FIN = true };
                    await _socket.SendAsync(pong, true, deadline.Token).ConfigureAwait(false);
                    if (!started) deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    continue;
                }
                if (frame.Opcode == WSDataType.Pong)
                {
                    if (!started) deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    continue;
                }
                if (frame.Opcode != (started ? WSDataType.Cont : expected))
                    throw new UaException(UaStatusCodes.BadDecodingError, "The WebSocket data type or continuation order does not match the UA mapping.");
                if (++count > MaximumFragments || frame.PayloadData.Length > _maximumLength - (fragments?.WrittenCount ?? 0))
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The WebSocket message exceeds its byte or fragment budget.");
                if (!started && frame.FIN) return frame.PayloadData.ToArray();
                if (frame.FIN)
                {
                    var body = GC.AllocateUninitializedArray<byte>(fragments!.WrittenCount + frame.PayloadData.Length);
                    fragments.WrittenSpan.CopyTo(body);
                    frame.PayloadData.Span.CopyTo(body.AsSpan(fragments.WrittenCount));
                    return body;
                }
                fragments ??= new ArrayBufferWriter<byte>(Math.Min(_maximumLength, Math.Max(256, frame.PayloadData.Length)));
                fragments.Write(frame.PayloadData.Span);
                started = true;
            }
        }
        finally { fragments?.Clear(); }
    }

    /// <summary>任何正文分配前检查原生管线头，保持未消费字节供原生 ReadAsync 继续解析。</summary>
    private async ValueTask<bool> InspectHeaderAsync(CancellationToken token, CancellationTokenSource deadline, bool startBudget)
    {
        var budgetStarted = false;
        while (true)
        {
            var result = await _reader.ReadAsync(token).ConfigureAwait(false);
            var buffer = result.Buffer;
            var complete = false;
            var hasBytes = buffer.Length != 0;
            try
            {
                if (result.IsCanceled) throw new OperationCanceledException(token);
                if (buffer.Length == 0 && result.IsCompleted) return false;
                if (buffer.Length != 0)
                {
                    if (startBudget && !budgetStarted)
                    {
                        deadline.CancelAfter(_receiveTimeout);
                        budgetStarted = true;
                    }
                    complete = TryHeader(buffer);
                    if (complete) return true;
                    if (result.IsCompleted) throw new EndOfStreamException("The WebSocket frame header is truncated.");
                }
            }
            finally { _reader.AdvanceTo(buffer.Start, complete ? buffer.Start : buffer.End); }
            if (hasBytes) token = deadline.Token;
        }
    }

    /// <summary>最短编码、方向掩码、RSV、操作码、控制帧与单帧预算均先于原生分配检查。</summary>
    private bool TryHeader(ReadOnlySequence<byte> buffer)
    {
        if (buffer.Length < 2) return false;
        Span<byte> header = stackalloc byte[14];
        buffer.Slice(0, Math.Min(buffer.Length, header.Length)).CopyTo(header);
        var opcode = (WSDataType)(header[0] & OpcodeMask);
        var control = opcode is WSDataType.Close or WSDataType.Ping or WSDataType.Pong;
        if ((header[0] & ReservedMask) != 0 || ((header[1] & MaskFlag) != 0) != _server
            || opcode is not (WSDataType.Cont or WSDataType.Text or WSDataType.Binary or WSDataType.Close or WSDataType.Ping or WSDataType.Pong)
            || control && (header[0] & FinalMask) == 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "The WebSocket frame flags, mask or opcode are invalid.");
        var marker = (byte)(header[1] & LengthMask);
        var lengthBytes = marker == LargeLength ? 8 : marker == MediumLength ? 2 : 0;
        var headerLength = 2 + lengthBytes + (_server ? 4 : 0);
        if (buffer.Length < headerLength) return false;
        var length = marker == LargeLength ? BinaryPrimitives.ReadUInt64BigEndian(header[2..])
            : marker == MediumLength ? BinaryPrimitives.ReadUInt16BigEndian(header[2..]) : marker;
        if (length > (ulong)_maximumLength || marker == LargeLength && length <= ushort.MaxValue
            || marker == MediumLength && length < MediumLength || control && (length > MaximumControlLength || opcode == WSDataType.Close && length == 1))
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The WebSocket frame length is invalid or exceeds the receive budget.");
        return true;
    }
}
