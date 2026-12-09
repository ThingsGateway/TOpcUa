using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Sockets;

namespace TGateway.OpcUa;

/// <summary>
/// Client 与 Server 共用的 Foundation 设备生命周期及完整帧交付边界。
/// </summary>
public abstract class UaTcpDevice : ReceivedDeviceBase
{
    /// <summary>复用Foundation有界发送池，归还前清除帧引用，租期只覆盖一次已等待完成的发送。</summary>
    private static readonly SendPool<UaTcpSendMessage> FrameMessages = new();

    /// <summary>
    /// 当前独立 TCP 设备的本地分块能力，握手只能协商为该值或更小。
    /// </summary>
    internal const int DefaultMaximumChunkLength = 64 * 1024;

    /// <summary>
    /// UA TCP 协议允许的最小收发缓冲尺寸，单位字节。
    /// </summary>
    internal const int MinimumChunkLength = 8192;

    /// <summary>
    /// 每个物理连接的分块接收上限，必须在连接建立前配置。
    /// </summary>
    public int MaximumChunkLength
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, MinimumChunkLength);
            field = value;
        }
    }

    /// <summary>单条消息的编码与解码限额；配置对象不可变，不在多个实例之间共享可写状态。</summary>
    public UaEncodingLimits Limits
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    } = UaEncodingLimits.Default;

    /// <summary>单条消息允许的分块数，包含最后一块；与字节限额分别校验。</summary>
    public int MaximumMessageChunks
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = UaChunkReassembler.DefaultMaximumChunks;

    /// <summary>
    /// 配置 UA 收发配额；自动重连由 UA 会话状态机负责。
    /// </summary>
    protected UaTcpDevice(int maximumChunkLength = DefaultMaximumChunkLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumChunkLength, MinimumChunkLength);
        MaximumChunkLength = maximumChunkLength;
        AutoConnect = false;
    }

    /// <summary>
    /// 为每个 Foundation 连接创建独立的有界流适配器；手工解析须在下一次解析及输入失效前消费帧。
    /// </summary>
    public override DataHandlingAdapter GetDataAdapter()
    {
        return new UaTcpDataHandleAdapter(MaximumChunkLength);
    }

    /// <summary>
    /// 使用标准 Foundation TCP 生命周期插件，不启用网关设备寻址。
    /// </summary>
    public override Action<IPluginManager> ConfigurePlugins(TouchSocketConfig config)
    {
        return Channel is ITcpServiceChannel && Channel.ChannelOptions != null
            ? PluginUtil.GetTcpServicePlugin(Channel.ChannelOptions)
            : static _ => { };
    }

    /// <summary>
    /// UA 请求允许并发，不能继承串行设备的默认单请求限制。
    /// </summary>
    protected override void SetChannel()
    {
        if (Channel?.ChannelOptions != null)
            Channel.ChannelOptions.MaxConcurrentCount = 128;
    }

    /// <summary>
    /// 在借用输入仍有效时处理完整协议帧，将协议错误交给所属连接关闭流程。
    /// </summary>
    protected override async ValueTask ChannelReceived(IClientChannel client, ReceivedDataEventArgs e, bool last)
    {
        if (e.RequestInfo is not UaTcpMessage message)
            return;
        e.Handled = true;
        try
        {
            if (message.Exception != null)
                throw message.Exception;
            await OnFrameAsync(client, message).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            OnTransportFault(exception);
            client.WaitHandlePool.CancelAll();
            await CloseTransportAsync(client, exception.Message).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 由具体 Client 或 Server 处理 UASC 与服务状态，不在适配器中执行业务。
    /// </summary>
    protected abstract ValueTask OnFrameAsync(IClientChannel client, UaTcpMessage message);

    /// <summary>
    /// 在等待者被取消前保存协议故障；服务端默认由连接日志与关闭结果承载。
    /// </summary>
    protected virtual void OnTransportFault(Exception exception)
    {
    }

    /// <summary>
    /// 将一帧交给 Foundation 的设备发送路径，并保留取消与错误结果。
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    protected async ValueTask SendFrameAsync(IClientChannel client, ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        if (client is IUaExternalChannel external)
        {
            await external.SendFrameAsync(frame, cancellationToken).ConfigureAwait(false);
            return;
        }
        using var send = FrameMessages.Get();
        send.SetFrame(frame);
        var result = await SendAsync(client, send, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new UaException(UaStatusCodes.BadSecureChannelClosed, result.ErrorMessage ?? "UA TCP send failed.");
        }
    }

    /// <summary>
    /// 接收回调内关闭传输，不反向等待包含自身的接收任务。
    /// </summary>
    internal static async ValueTask CloseTransportAsync(IClientChannel client, string reason)
    {
        if (client is IUaExternalChannel external)
            await external.CloseTransportAsync(reason).ConfigureAwait(false);
        else if (client is TcpClientChannel active)
            await active.CloseTransportAsync(reason, CancellationToken.None).ConfigureAwait(false);
        else if (client is TcpSessionClientChannel accepted)
            await accepted.CloseTransportAsync(reason, CancellationToken.None).ConfigureAwait(false);
        else
            await client.CloseAsync(reason, CancellationToken.None).ConfigureAwait(false);
    }
}
