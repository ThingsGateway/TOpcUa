using System;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Sockets;

using TUtility;

namespace TOpcUa;

/// <summary>
/// Client 与 Server 共用的 UA 物理连接生命周期及完整帧交付边界。
/// </summary>
public abstract class UaTcpDevice : SafetyDestructionAsyncDisposableObject
{
    /// <summary>载体租期只覆盖一次已经等待完成的发送，归还前解除帧引用。</summary>
    private static readonly UaTcpSendPool FrameMessages = new();

    /// <summary>当前设备拥有的主动连接或监听器，反向客户端借用监听器接受的物理连接。</summary>
    public IUaChannel? Channel { get; private set; }

    /// <summary>
    /// 当前独立 TCP 设备的本地分块能力，握手只能协商为该值或更小。
    /// </summary>
    public const int DefaultMaximumChunkLength = 64 * 1024;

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
    }

    /// <summary>
    /// 为每个物理连接创建有界流适配器；手工解析须在下一次解析及输入失效前消费帧。
    /// </summary>
    public DataHandlingAdapter GetDataAdapter()
    {
        return new UaTcpDataHandleAdapter(MaximumChunkLength);
    }

    /// <summary>
    /// 固定通道拥有者并在 TCP 建立前安装解析器，接受连接交接后保留原监听器的接收分派。
    /// </summary>
    private protected void InitChannel(IUaChannel channel)
    {
        Channel = channel;
        TouchSocketConfig? config = null;
        if (channel is TcpClientChannel active)
        {
            active.Device = this;
            config = active.Config;
        }
        else if (channel is TcpServiceChannel<TcpSessionClientChannel> listener)
        {
            listener.Device = this;
            config = listener.Config;
        }
        else if (channel is TcpSessionClientChannel accepted) accepted.Device = this;
        config?.SetSingleStreamDataHandlingAdapter(() => (SingleStreamDataHandlingAdapter)GetDataAdapter());
    }

    /// <summary>
    /// 根据实际角色配置 TCP 地址和有界管道，配置与通道保持相同所有权。
    /// </summary>
    private protected static IUaChannel CreateChannel(ChannelOptions options)
    {
        var config = options.Config;
        config.SetTransportOption(static option =>
        {
            option.ReceivePipeOptions = new PipeOptions(pauseWriterThreshold: 1024 * 1024, resumeWriterThreshold: 512 * 1024, useSynchronizationContext: false);
            option.SendPipeOptions = new PipeOptions(pauseWriterThreshold: 1024 * 1024, resumeWriterThreshold: 512 * 1024, useSynchronizationContext: false);
        });
        if (options.ChannelType == ChannelTypeEnum.TcpClient)
        {
            config.SetRemoteIPHost(options.RemoteUrl!);
            return new TcpClientChannel(options);
        }
        config.SetListenIPHosts(options.BindUrl!).SetMaxCount(options.MaxClientCount);
        return new TcpServiceChannel<TcpSessionClientChannel>(options);
    }

    /// <summary>
    /// 在借用输入仍有效时处理完整协议帧，将协议错误交给所属连接关闭流程。
    /// </summary>
    internal async ValueTask ReceiveFrameAsync(IClientChannel client, ReceivedDataEventArgs e)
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

    /// <summary>真实连接建立后由设备登记自己的握手状态。</summary>
    internal async ValueTask NotifyChannelStartedAsync(IClientChannel channel) => await ChannelStarted(channel, true).ConfigureAwait(false);

    /// <summary>真实接收退出后由设备退役状态并取消该连接的等待者。</summary>
    internal async ValueTask NotifyChannelStoppedAsync(IClientChannel channel) => await ChannelStopped(channel, true).ConfigureAwait(false);

    /// <summary>普通连接无额外建立状态，反向监听器登记首次握手期限。</summary>
    protected virtual ValueTask<bool> ChannelStarted(IClientChannel channel, bool last) => new(true);

    /// <summary>关闭连接立即取消其全部在途响应等待。</summary>
    protected virtual ValueTask<bool> ChannelStopped(IClientChannel channel, bool last)
    {
        channel.WaitHandlePool.CancelAll();
        return new(true);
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
    /// 交付完整分块并保留取消与发送错误，真实发送完成前保持借用缓冲有效。
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    protected async ValueTask SendFrameAsync(IClientChannel client, ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        if (client is IUaExternalChannel external)
        {
            await external.SendFrameAsync(frame, cancellationToken).ConfigureAwait(false);
            return;
        }
        var send = FrameMessages.Get();
        send.SetFrame(frame);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await client.SendAsync(send, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException) throw;
            cancellationToken.ThrowIfCancellationRequested();
            throw new UaException(UaStatusCodes.BadSecureChannelClosed, error.Message, error);
        }
        finally { FrameMessages.Return(send); }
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

    /// <summary>等待当前物理连接和接收回调退出，具体设备随后回收自己的协议资源。</summary>
    protected override async Task SafetyDisposeAsync(bool disposing)
    {
        if (disposing && Channel != null) await Channel.CloseAsync("The UA device is stopping.", CancellationToken.None).ConfigureAwait(false);
    }
}
