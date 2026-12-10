using System;
using System.Buffers;
using System.Threading.Tasks;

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

    /// <summary>跨段帧的连接内连续工作区；分发串行完成后才能复用，容量不超过接收分块上限。</summary>
    private byte[]? _receiveBuffer;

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

    /// <summary>整个接收分发完成后清除借用引用，异步观察器完成之前输入仍由传输保持有效。</summary>
    protected override Task GoReceivedAsync(ReadOnlyMemory<byte> memory, IRequestInfo requestInfo)
    {
        var message = (UaTcpMessage)requestInfo;
        Task received;
        try
        {
            received = base.GoReceivedAsync(memory, requestInfo);
        }
        catch
        {
            message.ReleaseContent();
            throw;
        }
        if (!received.IsCompleted) return CompleteReceiveAsync(received, message);
        message.ReleaseContent();
        return received;
    }

    /// <summary>等待全部异步回调结束后解除输入引用，异常出口同样释放。</summary>
    private static async Task CompleteReceiveAsync(Task received, UaTcpMessage message)
    {
        try { await received.ConfigureAwait(false); }
        finally { message.ReleaseContent(); }
    }

    /// <summary>关闭适配器时解除工作区引用，仍在执行的回调由消息自身保持数组有效。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        _receiveBuffer = null;
        base.SafetyDispose(disposing);
    }

    /// <summary>
    /// 处理半头、半体与粘包；连续帧借用输入，跨段帧复制到连接工作区后再交付。
    /// </summary>
    protected override FilterResult Filter<TReader>(ref TReader byteBlock, bool beCached, ref UaTcpMessage request)
    {
        if (_failed || byteBlock.BytesRemaining < 8)
            return FilterResult.Cache;
        var unread = byteBlock.TotalSequence;
        if (byteBlock.BytesRead != 0)
            unread = unread.Slice(byteBlock.BytesRead);
        var first = unread.First;
        UaTcpHeader header;
        try
        {
            if (first.Length >= 8)
                header = UaTcpHeader.Read(first.Span, _maximumLength);
            else
            {
                Span<byte> headerBytes = stackalloc byte[8];
                unread.Slice(0, headerBytes.Length).CopyTo(headerBytes);
                header = UaTcpHeader.Read(headerBytes, _maximumLength);
            }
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
        ReadOnlyMemory<byte> bytes;
        if (first.Length >= header.Length)
            bytes = first[..header.Length];
        else
        {
            if (_receiveBuffer == null || _receiveBuffer.Length < header.Length)
            {
                var capacity = (int)Math.Min(_maximumLength,
                    Math.Max(header.Length, (_receiveBuffer?.LongLength ?? 0) * 2));
                _receiveBuffer = GC.AllocateUninitializedArray<byte>(capacity);
            }
            unread.Slice(0, header.Length).CopyTo(_receiveBuffer);
            bytes = _receiveBuffer.AsMemory(0, header.Length);
        }
        byteBlock.BytesRead += header.Length;
        request = new UaTcpMessage(header, bytes);
        return FilterResult.Success;
    }
}
