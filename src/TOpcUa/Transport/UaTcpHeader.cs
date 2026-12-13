using System;
using System.Buffers.Binary;
using System.Text.Json.Serialization;

namespace TOpcUa;

/// <summary>
/// UA TCP 三字节消息种类，数值按线上的小端字节顺序定义。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UaTcpMessageType>))]
public enum UaTcpMessageType : uint
{
    /// <summary>
    /// 客户端传输协商。
    /// </summary>
    Hello = 0x4c4548,
    /// <summary>
    /// 服务器传输协商确认。
    /// </summary>
    Acknowledge = 0x4b4341,
    /// <summary>
    /// 传输层错误。
    /// </summary>
    Error = 0x525245,
    /// <summary>
    /// 打开或续期安全通道。
    /// </summary>
    Open = 0x4e504f,
    /// <summary>
    /// 服务消息。
    /// </summary>
    Message = 0x47534d,
    /// <summary>
    /// 关闭安全通道。
    /// </summary>
    Close = 0x4f4c43,
    /// <summary>
    /// 反向连接的初始问候。
    /// </summary>
    ReverseHello = 0x454852
}

/// <summary>
/// 有界 UA TCP 固定头，分帧阶段即拒绝未知类型与非法长度。
/// </summary>
public readonly record struct UaTcpHeader(UaTcpMessageType Type, byte Chunk, int Length)
{
    /// <summary>默认本地分块能力，单位字节，握手只能协商为该值或更小。</summary>
    public const int DefaultMaximumChunkLength = 64 * 1024;

    /// <summary>UA TCP 协议允许的最小收发缓冲尺寸，单位字节。</summary>
    internal const int MinimumChunkLength = 8192;

    /// <summary>
    /// 固定头低三字节保存消息类型，最高字节单独保存分块标记。
    /// </summary>
    private const uint MessageTypeMask = 0x00ffffff;

    /// <summary>
    /// 读取固定八字节头；不完整输入由外层缓存，非法输入不得重新扫描同步。
    /// </summary>
    public static UaTcpHeader Read(ReadOnlySpan<byte> bytes, int maximumLength)
    {
        if (bytes.Length < 8)
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "Truncated UA TCP header.");
        var raw = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var type = (UaTcpMessageType)(raw & MessageTypeMask);
        var chunk = (byte)(raw >> 24);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        var minimum = type switch
        {
            UaTcpMessageType.Hello or UaTcpMessageType.Open => 32,
            UaTcpMessageType.Acknowledge => 28,
            UaTcpMessageType.Error or UaTcpMessageType.ReverseHello => 16,
            UaTcpMessageType.Message or UaTcpMessageType.Close => 24,
            _ => throw new UaException(UaStatusCodes.BadTcpMessageTypeInvalid, "Unknown UA TCP message type.")
        };
        if (chunk is not ((byte)'F' or (byte)'C' or (byte)'A') ||
            type is not (UaTcpMessageType.Open or UaTcpMessageType.Message or UaTcpMessageType.Close) && chunk != 'F')
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "Invalid UA TCP chunk type.");
        if (length < minimum || length > maximumLength)
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA TCP chunk length is outside the negotiated limit.");
        return new UaTcpHeader(type, chunk, (int)length);
    }

    /// <summary>
    /// 写出已校验的固定头，调用方负责提供完整长度。
    /// </summary>
    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)Type | ((uint)Chunk << 24));
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], (uint)Length);
    }
}
