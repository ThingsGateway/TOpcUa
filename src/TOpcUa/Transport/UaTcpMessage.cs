using System;

using TouchSocket.Core;

using TUtility;

namespace TOpcUa;

/// <summary>
/// UA 接收帧；Content 仅在接收回调内有效，留存原文须显式复制。
/// </summary>
public sealed class UaTcpMessage : OperResultClass<ReadOnlyMemory<byte>>, IRequestInfo, IWaitHandle, IDisposable
{
    /// <summary>UA 固定传输头的字节数。</summary>
    public long HeaderLength { get; set; }

    /// <summary>固定传输头之后的负载字节数。</summary>
    public long BodyLength { get; set; }

    /// <summary>当前响应匹配的等待签名。</summary>
    public int Sign { get; set; } = -1;

    /// <summary>
    /// 当前完整 TCP 消息头，与回调期间的原始帧保持一致。
    /// </summary>
    public UaTcpHeader Header { get; internal set; }

    /// <summary>
    /// 已校验的安全通道编号，供打开通道响应与 Token 交叉核对。
    /// </summary>
    internal uint SecureChannelId { get; set; }

    /// <summary>接收阶段已独立解码的响应，等待者无需持有原始帧或解密缓冲。</summary>
    internal IUaServiceResponse? Response { get; set; }

    /// <summary>
    /// 流适配器使用公共无参构造入口创建接收载体。
    /// </summary>
    public UaTcpMessage()
    {
    }

    /// <summary>
    /// 绑定当前有效帧内容，观察器需要跨回调留存时调用 CopyContent。
    /// </summary>
    public UaTcpMessage(UaTcpHeader header, ReadOnlyMemory<byte> bytes)
    {
        Header = header;
        HeaderLength = 8;
        BodyLength = Math.Max(0, bytes.Length - 8);
        Content = bytes;
        OperCode = null;
    }

    /// <summary>在原始输入有效期内取得完整帧的独占副本，供跟踪、存档或异步观察使用。</summary>
    public byte[] CopyContent() => Content.ToArray();

    /// <summary>接收分发完成后解除借用引用，已交付的业务模型具有自己的存储。</summary>
    internal void ReleaseContent() => Content = default;

    /// <summary>消费或放弃等待结果时清除响应模型，不改变接收回调的输入有效期。</summary>
    public void Dispose()
    {
        Response = null;
    }
}
