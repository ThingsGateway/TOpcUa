using System;

using TouchSocket.Core;

using TUtility;

namespace TOpcUa;

/// <summary>UA TCP 拨号或监听实际使用的地址、容量和连接预算。</summary>
internal sealed class ChannelOptions : IDisposable
{
    /// <summary>主动拨号或接受连接的 TCP 角色。</summary>
    internal ChannelTypeEnum ChannelType { get; init; }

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

    /// <summary>通道退出后释放其配置资源。</summary>
    public void Dispose() => Config.Dispose();
}
