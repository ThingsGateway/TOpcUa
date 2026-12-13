using System;
using System.IO.Pipelines;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>UA TCP 拨号或监听实际使用的地址、容量和连接预算。</summary>
internal sealed class ChannelOptions : IDisposable
{
    /// <summary>实际流解析器的接收分块上限，在创建通道前固定。</summary>
    internal int MaximumChunkLength { get; init; } = UaTcpHeader.DefaultMaximumChunkLength;

    /// <summary>主动连接的 TCP 地址。</summary>
    internal string? RemoteUrl { get; init; }

    /// <summary>监听的本地 TCP 地址。</summary>
    internal string? BindUrl { get; init; }

    /// <summary>主动建立物理连接的最长时间，单位毫秒。</summary>
    internal int ConnectTimeout { get; init; } = 10000;

    /// <summary>单个监听允许同时保持的连接数。</summary>
    internal int MaxClientCount { get; init; } = 256;

    /// <summary>当前通道独占的 TouchSocket 配置。</summary>
    internal TouchSocketConfig Config { get; } = new();

    /// <summary>为主动连接配置地址及有界管道，协议回调只绑定一次。</summary>
    internal TcpClientChannel CreateClient(IUaChannelHandler handler)
    {
        ConfigureTransport();
        Config.SetRemoteIPHost(RemoteUrl!);
        return new TcpClientChannel(this) { Handler = handler };
    }

    /// <summary>为接受连接配置同一分帧规则，监听容量保持显式上限。</summary>
    /// <remarks>Windows 使用 SOMAXCONN_HINT 请求 backlog，避免普通正值落入提供程序的队列上限。</remarks>
    internal TcpServiceChannel<TcpSessionClientChannel> CreateListener(IUaChannelHandler handler)
    {
        ConfigureTransport();
        var backlog = Math.Max(512, MaxClientCount);
        if (OperatingSystem.IsWindows()) backlog = ~Math.Min(backlog, ushort.MaxValue);
        Config.SetListenIPHosts(BindUrl!).SetMaxCount(MaxClientCount).SetBacklog(backlog);
        return new TcpServiceChannel<TcpSessionClientChannel>(this) { Handler = handler };
    }

    /// <summary>收发管道均有背压，帧工厂绑定配置本身以保持每条物理流的独立解析状态。</summary>
    private void ConfigureTransport()
    {
        Config.SetTransportOption(static option =>
        {
            option.ReceivePipeOptions = new PipeOptions(pauseWriterThreshold: 1024 * 1024, resumeWriterThreshold: 512 * 1024, useSynchronizationContext: false);
            option.SendPipeOptions = new PipeOptions(pauseWriterThreshold: 1024 * 1024, resumeWriterThreshold: 512 * 1024, useSynchronizationContext: false);
        });
        Config.SetSingleStreamDataHandlingAdapter(CreateDataHandlingAdapter);
    }

    /// <summary>每条物理流使用独立适配器，分帧上限来自监听或拨号时固定的配置。</summary>
    private SingleStreamDataHandlingAdapter CreateDataHandlingAdapter() => new UaTcpDataHandleAdapter(MaximumChunkLength);

    /// <summary>通道退出后释放其配置资源。</summary>
    public void Dispose() => Config.Dispose();
}
