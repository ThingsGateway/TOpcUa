using System;

namespace TGateway.OpcUa;

/// <summary>
/// Foundation 接收结果，正文使用独立数组或其切片，不能引用通道临时序列。
/// </summary>
public sealed class UaTcpMessage : DeviceMessage
{
    /// <summary>
    /// 当前完整 TCP 消息头；服务响应投递时可只保留正文。
    /// </summary>
    public UaTcpHeader Header { get; internal set; }

    /// <summary>
    /// 已校验的安全通道编号，供打开通道响应与 Token 交叉核对。
    /// </summary>
    internal uint SecureChannelId { get; set; }

    /// <summary>
    /// Foundation 通用流适配器需要公共无参构造入口。
    /// </summary>
    public UaTcpMessage()
    {
    }

    /// <summary>
    /// 将独占字节数组交给当前消息，避免再次复制。
    /// </summary>
    internal UaTcpMessage(UaTcpHeader header, ReadOnlyMemory<byte> bytes)
    {
        Header = header;
        HeaderLength = 8;
        BodyLength = Math.Max(0, bytes.Length - 8);
        Content = bytes;
        OperCode = null;
    }
}
