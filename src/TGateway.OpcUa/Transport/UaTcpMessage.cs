using System;
using System.Threading;

using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>
/// Foundation 接收结果；完整帧和中间帧均持有独占存储，接收回调结束后内容仍然有效。
/// </summary>
public sealed class UaTcpMessage : DeviceMessage, IDisposable
{
    /// <summary>
    /// 当前完整 TCP 消息头，与原始独占帧保持一致。
    /// </summary>
    public UaTcpHeader Header { get; internal set; }

    /// <summary>
    /// 已校验的安全通道编号，供打开通道响应与 Token 交叉核对。
    /// </summary>
    internal uint SecureChannelId { get; set; }

    /// <summary>暂存待解码正文，消费或投递失败后清除引用；原始 Content 始终保留完整独占帧。</summary>
    internal ReadOnlyMemory<byte> ResponseBody { get; set; }

    /// <summary>已交给等待者的解密缓冲由本帧唯一归还，原始Content不引用这份租赁存储。</summary>
    private ByteBlock? _responseBuffer;

    /// <summary>借用解密缓冲时，响应读取器必须立即复制扩展正文，不能让结果模型保存租赁切片。</summary>
    internal bool HasBorrowedResponse => _responseBuffer != null;

    /// <summary>
    /// Foundation 通用流适配器需要公共无参构造入口。
    /// </summary>
    public UaTcpMessage()
    {
    }

    /// <summary>
    /// 绑定独占帧内容；服务响应可共享该稳定数组内的正文切片。
    /// </summary>
    internal UaTcpMessage(UaTcpHeader header, ReadOnlyMemory<byte> bytes)
    {
        Header = header;
        HeaderLength = 8;
        BodyLength = Math.Max(0, bytes.Length - 8);
        Content = bytes;
        OperCode = null;
    }

    /// <summary>投递前接管当前解密缓冲，等待者成功消费或放弃响应时均由本帧清空归还。</summary>
    internal void SetBorrowedResponse(ReadOnlyMemory<byte> body, ByteBlock buffer)
    {
        ResponseBody = body;
        _responseBuffer = buffer;
    }

    /// <summary>消费及放弃响应共用一次归还，观察器保留的原始帧仍然有效。</summary>
    public void Dispose()
    {
        ResponseBody = default;
        Interlocked.Exchange(ref _responseBuffer, null)?.Dispose();
    }
}
