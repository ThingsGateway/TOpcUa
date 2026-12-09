using System;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

using TouchSocket.Sockets;

namespace TGateway.OpcUa;

/// <summary>独占一个额外的 Foundation 物理监听，连接及服务状态仍归所属服务器。</summary>
internal sealed class UaServerTcpListener : UaTcpDevice
{
    /// <summary>所有监听共用的协议和会话拥有者。</summary>
    private readonly UaServer _server;

    /// <summary>当前物理监听的配置，在监听关闭后释放。</summary>
    private ChannelOptions? _options;

    /// <summary>当前实际创建的监听；启动失败也保留到统一回收。</summary>
    private TcpServiceChannel<TcpSessionClientChannel>? _listener;

    /// <summary>将额外监听绑定到既有服务器，不建立新的地址空间或会话目录。</summary>
    internal UaServerTcpListener(UaServer server) => _server = server;

    /// <summary>完整复用 Foundation 服务通道插件、帧适配器和接收生命周期。</summary>
    internal async ValueTask StartAsync(string bindUrl, CancellationToken cancellationToken)
    {
        _options = new ChannelOptions { ChannelType = ChannelTypeEnum.TcpService, BindUrl = bindUrl,
            MaxClientCount = UaServer.MaximumListenerClients };
        _listener = (TcpServiceChannel<TcpSessionClientChannel>)await CreateChannelAsync(_options.Config, _options).ConfigureAwait(false);
        InitChannel(new ChannelObject(_listener));
        await _listener.SetupAsync(_options.Config).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await _listener.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>额外监听仅创建 TCP 服务通道。</summary>
    public override ChannelTypeEnum[] SupportedChannelTypes() => new[] { ChannelTypeEnum.TcpService };

    /// <summary>全部物理监听进入服务器已有连接目录。</summary>
    protected override ValueTask OnFrameAsync(IClientChannel client, UaTcpMessage message)
        => _server.ReceiveConnectionFrameAsync(client, message);

    /// <summary>退出只移除本物理连接，服务器逻辑会话按原期限保留。</summary>
    protected override async ValueTask<bool> ChannelStopped(IClientChannel channel, bool last)
    {
        await _server.ConnectionStoppedAsync(channel).ConfigureAwait(false);
        return await base.ChannelStopped(channel, last).ConfigureAwait(false);
    }

    /// <summary>先排空 Foundation 订阅和监听，再回收本实例拥有的通道及配置。</summary>
    protected override async Task SafetyDisposeAsync(bool disposing)
    {
        try { await base.SafetyDisposeAsync(disposing).ConfigureAwait(false); }
        finally
        {
            try { _listener?.Dispose(); }
            finally { _listener = null; _options?.Dispose(); _options = null; }
        }
    }
}
