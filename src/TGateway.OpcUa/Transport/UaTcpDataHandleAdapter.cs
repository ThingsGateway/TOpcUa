using System;
using System.Buffers;

using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>
/// 复用 Foundation 缓存与发送构包，严格按长度分帧，不对无效头进行字节重同步。
/// </summary>
internal sealed class UaTcpDataHandleAdapter : DeviceSingleStreamDataHandleAdapter<UaTcpMessage>
{
    /// <summary>
    /// 当前连接允许接收的最大分块长度。
    /// </summary>
    private readonly int _maximumLength;

    /// <summary>
    /// 一次格式错误后停止继续解析，等待设备关闭所属连接。
    /// </summary>
    private bool _failed;

    /// <summary>
    /// 为每个物理连接建立独立适配器状态，关闭原始负载日志。
    /// </summary>
    internal UaTcpDataHandleAdapter(int maximumLength)
    {
        _maximumLength = maximumLength;
        MaxPackageSize = maximumLength;
        IsSingleThread = false;
        LogRawPayload = false;
        CacheTimeout = TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// 处理半头、半体与粘包；所有已交付帧都取得独占存储，接收观察器可在回调结束后保留内容。
    /// </summary>
    protected override FilterResult Filter<TReader>(ref TReader byteBlock, bool beCached, ref UaTcpMessage request)
    {
        if (_failed || byteBlock.BytesRemaining < 8)
            return FilterResult.Cache;
        Span<byte> headerBytes = stackalloc byte[8];
        byteBlock.TotalSequence.Slice(byteBlock.BytesRead, 8).CopyTo(headerBytes);
        UaTcpHeader header;
        try
        {
            header = UaTcpHeader.Read(headerBytes, _maximumLength);
        }
        catch (UaException exception)
        {
            _failed = true;
            request = new UaTcpMessage
            {
                Exception = exception,
                ErrorMessage = exception.Message,
                OperCode = -1
            };
            byteBlock.BytesRead += byteBlock.BytesRemaining;
            return FilterResult.Success;
        }
        if (byteBlock.BytesRemaining < header.Length)
            return FilterResult.Cache;
        ReadOnlyMemory<byte> bytes = byteBlock.TotalSequence.Slice(byteBlock.BytesRead, header.Length).ToArray();
        byteBlock.BytesRead += header.Length;
        request = new UaTcpMessage(header, bytes);
        return FilterResult.Success;
    }
}
