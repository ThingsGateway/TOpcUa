using System;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

using TouchSocket.Core;
using TouchSocket.Sockets;

namespace TGateway.OpcUa.Tests;

/// <summary>在真实 TCP 写入前提供异步屏障，验证原请求期限能取消正在等待的完整帧。</summary>
internal sealed class ClientCompletionChannel : TcpClientChannel, IUaExternalChannel
{
    /// <summary>指定本次要暂停的协议类型，握手默认直接传输。</summary>
    internal UaTcpMessageType TargetType { get; set; } = UaTcpMessageType.Message;

    /// <summary>目标类型中的第几块触发屏障。</summary>
    internal int TargetChunk { get; set; } = 1;

    /// <summary>允许先完成真实会话准备，再对后续第一条目标服务启用屏障。</summary>
    internal bool PauseEnabled { get; set; } = true;

    /// <summary>先提交目标帧再暂停返回，用真实响应覆盖发送完成前已到达的结果。</summary>
    internal bool PauseAfterWrite { get; set; }

    /// <summary>仅在指定帧到达异步提交点时完成。</summary>
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>未放行时由调用的真实发送令牌终止等待。</summary>
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>暂停时借用的令牌用于验证连接退出确实到达发送阶段。</summary>
    internal CancellationToken ActiveSendToken { get; private set; }

    /// <summary>实际进入的帧数只用于当前连接，不与请求响应统计混用。</summary>
    private int _chunks;

    /// <summary>复用 Foundation TCP 连接和原适配器，不实现另一份协议编解码。</summary>
    internal ClientCompletionChannel(string endpoint) : base(new ChannelOptions
    {
        ChannelType = ChannelTypeEnum.TcpClient,
        RemoteUrl = "tcp://" + new Uri(endpoint).Authority,
        ConnectTimeout = 5000
    })
    {
    }

    /// <summary>与公开 TCP 客户端相同，先安装真实 Foundation 配置再建立连接。</summary>
    public override async Task ConnectAsync(CancellationToken token)
    {
        Config.SetRemoteIPHost(ChannelOptions.RemoteUrl);
        await SetupAsync(Config);
        await base.ConnectAsync(token);
    }

    /// <summary>原帧仍在调用租期内，等待可由实际发送令牌中止，再原样写入 TCP。</summary>
    async ValueTask IUaExternalChannel.SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        var type = UaTcpHeader.Read(frame.Span, UaTcpDevice.DefaultMaximumChunkLength).Type;
        if (PauseEnabled && type == TargetType && ++_chunks == TargetChunk)
        {
            ActiveSendToken = cancellationToken;
            if (PauseAfterWrite) await base.SendAsync(frame, cancellationToken);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (PauseAfterWrite) return;
        }
        await base.SendAsync(frame, cancellationToken);
    }

    /// <summary>每次发送已经等待真实 TCP 交付，此夹具没有另设缓冲。</summary>
    ValueTask IUaExternalChannel.CompleteSendAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    /// <summary>使用原物理连接退出入口，使等待池与 ClosedToken 一起退场。</summary>
    async ValueTask IUaExternalChannel.CloseTransportAsync(string reason)
        => _ = await CloseTransportAsync(reason, CancellationToken.None);
}
