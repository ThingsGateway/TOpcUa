using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace TGateway.OpcUa;

/// <summary>
/// 为反向握手复用源生成字段codec，集中约束Part 6的UTF-8长度、完整正文和端点格式。
/// </summary>
internal static class UaReverseHelloMessage
{
    /// <summary>
    /// Part 6要求两个身份字段分别小于4096字节，限制按UTF-8字节而不是字符数计算。
    /// </summary>
    internal const int MaximumFieldBytes = 4095;

    /// <summary>
    /// 两个字段的UTF-16分配预算加上固定长度；接收帧另由TCP适配器限制。
    /// </summary>
    private static readonly UaEncodingLimits Limits = new(32 * 1024, MaximumFieldBytes, 0, 1);

    /// <summary>
    /// 从完整RHE提取独占字符串，超长字段返回端点错误，截断和非法UTF-8保留解码错误。
    /// </summary>
    internal static UaTcpReverseHello Decode(UaTcpMessage message)
    {
        if (message.Header.Type != UaTcpMessageType.ReverseHello)
            throw new UaException(UaStatusCodes.BadTcpMessageTypeInvalid, "Expected UA ReverseHello before channel establishment.");
        try
        {
            ValidateFieldLengths(message.Content.Span[8..]);
            var reader = new UaBinaryReader(message.Content.Span[8..], Limits);
            var value = UaTcpProtocolCodec.ReadReverseHello(ref reader);
            reader.EnsureEnd();
            Validate(value.ServerUri, value.EndpointUrl);
            return value;
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadEncodingLimitsExceeded)
        {
            throw new UaException(UaStatusCodes.BadTcpEndpointUrlInvalid, "A ReverseHello identity exceeds the TCP endpoint limit.", exception);
        }
    }

    /// <summary>
    /// Binary通用读取器将超长与截断统一报告解码错误，RHE须在分配前额外保留专属的端点长度错误。
    /// </summary>
    private static void ValidateFieldLengths(ReadOnlySpan<byte> body)
    {
        for (var index = 0; index < 2 && body.Length >= sizeof(int); index++)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(body);
            if (length > MaximumFieldBytes)
                throw new UaException(UaStatusCodes.BadTcpEndpointUrlInvalid, "A ReverseHello identity exceeds the TCP endpoint limit.");
            if (length < -1 || length > body.Length - sizeof(int)) return;
            body = body[(sizeof(int) + Math.Max(length, 0))..];
        }
    }

    /// <summary>
    /// 在联网前检查本地主机声明，再由生成codec写出精确RHE帧。
    /// </summary>
    internal static byte[] Encode(string serverUri, string endpointUrl)
    {
        Validate(serverUri, endpointUrl);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, Limits);
        UaTcpProtocolCodec.WriteReverseHello(ref writer, new UaTcpReverseHello { ServerUri = serverUri, EndpointUrl = endpointUrl });
        return Frame(UaTcpMessageType.ReverseHello, buffer.WrittenSpan);
    }

    /// <summary>
    /// 拒绝接纳时发送标准ERR，诊断正文由调用点提供固定英文文本。
    /// </summary>
    internal static byte[] Error(uint code, string reason)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, Limits);
        UaTcpProtocolCodec.WriteError(ref writer, new UaTcpError { StatusCode = code, Reason = reason });
        return Frame(UaTcpMessageType.Error, buffer.WrittenSpan);
    }

    /// <summary>
    /// 握手始终为单个Final块，最终数组由传输发送调用独占至完成。
    /// </summary>
    private static byte[] Frame(UaTcpMessageType type, ReadOnlySpan<byte> body)
    {
        var frame = new byte[8 + body.Length];
        new UaTcpHeader(type, (byte)'F', frame.Length).Write(frame);
        body.CopyTo(frame.AsSpan(8));
        return frame;
    }

    /// <summary>
    /// RHE只声明应用身份，后续OPN仍需独立证书信任；只允许明确的UA TCP或安全WebSocket业务端点。
    /// </summary>
    internal static void Validate(string? serverUri, string? endpointUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUri) || Encoding.UTF8.GetByteCount(serverUri) > MaximumFieldBytes
            || endpointUrl == null || Encoding.UTF8.GetByteCount(endpointUrl) > MaximumFieldBytes
            || !Uri.TryCreate(serverUri, UriKind.Absolute, out _)
            || !Uri.TryCreate(endpointUrl, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("opc.tcp" or "wss" or "opc.wss")
            || endpoint.Port < 1 && !(endpoint.Scheme == "opc.wss" && endpoint.Port == -1)
            || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
            throw new UaException(UaStatusCodes.BadTcpEndpointUrlInvalid, "The ReverseHello server identity or endpoint URL is invalid.");
    }
}
