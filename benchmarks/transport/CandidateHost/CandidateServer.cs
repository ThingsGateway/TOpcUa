using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;

using TouchSocket.Core;
using TouchSocket.Sockets;

namespace TOpcUa.TransportBenchmarks;

/// <summary>持有一次候选服务器运行的地址空间、历史存储及应用证书，供自动和交互宿主共用。</summary>
internal sealed class CandidateServer : IAsyncDisposable
{
    /// <summary>应用证书必须活到服务器及其全部连接关闭之后。</summary>
    private readonly CandidateSecurity? _identity;

    /// <summary>历史归档仅在对应负载中创建，由本次服务器运行独占。</summary>
    private readonly UaMemoryHistoryStore? _history;

    /// <summary>持久订阅使用独占磁盘存储，重建服务器前释放文件租约。</summary>
    private readonly UaFileDurableSubscriptionStore? _durable;

    /// <summary>真实 TCP 服务器使用与自动基准相同的配额及业务模型。</summary>
    private readonly UaServer _server;

    /// <summary>TLS 宿主借用本次证书，停机顺序先关闭网络再释放证书。</summary>
    private UaHttpsService? _https;

    /// <summary>WebSocket 插件拥有升级连接，关闭时排空所有通道。</summary>
    private UaWebSocketEndpoint? _webSocket;

    /// <summary>操作系统 TLS 私钥覆盖监听器的整个生命周期。</summary>
    private X509Certificate2? _tlsCertificate;
    /// <summary>HTTPS 握手只接受本轮固定的客户端叶，发现请求允许不携带证书。</summary>
    private X509Certificate2? _tlsPeer;

    /// <summary>接管未启动服务器及其本轮独占的存储和凭据。</summary>
    private CandidateServer(UaServer server, CandidateSecurity? identity, UaMemoryHistoryStore? history, UaFileDurableSubscriptionStore? durable)
    {
        _server = server;
        _identity = identity;
        _history = history;
        _durable = durable;
    }

    /// <summary>准备计量外的固定模型；构造失败时按所有权顺序释放部分资源。</summary>
    private static async ValueTask<CandidateServer> CreateAsync(string workload, TransportSecurity security)
    {
        var identity = security.IsProtected ? new CandidateSecurity(security, true) : null;
        UaFileDurableSubscriptionStore? durable = null;
        UaMemoryHistoryStore? history = null;
        try
        {
            durable = PersistenceContract.IsWorkload(workload)
                ? new UaFileDurableSubscriptionStore(System.IO.Path.Combine(PersistenceContract.DataRoot, "subscriptions.bin")) : null;
            history = HistoryContract.IsWorkload(workload) ? new UaMemoryHistoryStore(new UaHistoryOptions
            {
                MaximumNodes = 2,
                MaximumValuesPerNode = HistoryContract.SampleCount
                    * (HistoryContract.IsMutation(workload) ? 3 : HistoryContract.IsModified(workload) ? 2 : 1)
            }) : null;
            var server = new UaServer(TransportContract.ServerUri)
            {
                MaximumSessions = TransportContract.SessionCapacity,
                MaximumListenerClients = TransportContract.ChannelCapacity,
                Security = identity?.CreateServerOptions(),
                UserNameValidator = security.Identity == "UserName" ? static (name, password) =>
                    name == TransportSecurity.UserName && password.SequenceEqual(TransportSecurity.Password) : null,
                UserCertificateAuthentication = identity?.CreateUserAuthentication(),
                HistoryStore = history,
                DurableSubscriptions = durable == null ? null : new UaDurableSubscriptionOptions
                {
                    Store = durable,
                    MaximumLifetimeInHours = 24,
                    CheckpointInterval = 1000,
                    MaximumSnapshotBytes = 64 * 1024 * 1024
                },
                SubscriptionOptions = new UaSubscriptionOptions
                {
                    MinimumInterval = (int)TransportContract.PublishingInterval,
                    MaximumNotificationsPerPublish = TransportContract.VariableCount,
                    MaximumRetransmissionMessages = TransportContract.RetransmissionCapacity,
                    MaximumQueueSize = TransportContract.NotificationQueueCapacity,
                    MaximumPublishRequests = TransportContract.PublishRequestCapacity,
                    MaximumSubscriptions = TransportContract.SubscriptionCapacity,
                    MaximumMonitoredItemsPerSubscription = TransportContract.MonitoredItemCapacity,
                    MaximumMonitoredItems = TransportContract.TotalMonitoredItemCapacity
                }
            };
            return new CandidateServer(server, identity, history, durable);
        }
        catch
        {
            try { if (durable != null) await durable.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                history?.Dispose();
                identity?.Dispose();
            }
            throw;
        }
    }

    /// <summary>安装原始业务模型并等待端口监听成功；失败同样关闭本次服务器。</summary>
    internal static async Task<CandidateServer> StartAsync(string endpoint, string workload, TransportSecurity security, CancellationToken cancellationToken)
    {
        var instance = await CreateAsync(workload, security).ConfigureAwait(false);
        try
        {
            instance._server.Diagnostics.Enabled = TransportContract.DiagnosticsEnabled;
            CandidateModel.Install(instance._server, workload);
            if (FileSystemContract.RequiresMount(workload))
                await instance._server.MountFileSystemAsync(new UaPhysicalFileSystemProvider(FileSystemContract.PrepareDirectory(), writable: true),
                    // 每个并发会话分支都持有真实文件句柄，挂载容量必须覆盖整组业务峰值。
                    new UaFileSystemOptions
                    {
                        Name = FileSystemContract.MountName,
                        NamespaceUri = FileSystemContract.NamespaceUri,
                        MaximumOpenFiles = FileSystemContract.OpenHandleCapacity
                    }, cancellationToken);
            if (instance._history != null) CandidateHistoryModel.Install(instance._server, workload);
            if (HostingContract.UsesTls)
            {
                instance._tlsCertificate = HostingContract.LoadCertificate(true, true);
                instance._tlsPeer = HostingContract.LoadCertificate(false, false);
                instance._https = new UaHttpsService(instance._tlsCertificate, (_, certificate, _, _) =>
                    certificate == null || certificate.GetRawCertData().AsSpan().SequenceEqual(instance._tlsPeer.RawData));
                var address = new Uri(endpoint);
                var config = instance._https.CreateConfiguration(new IPHost(address.Host + ":" + address.Port));
                if (address.Scheme is "wss" or "opc.wss")
                {
                    instance._webSocket = await UaWebSocketEndpoint.CreateAsync(instance._server, endpoint,
                        cancellationToken: cancellationToken);
                    config.ConfigurePlugins(plugins => plugins.Add(instance._webSocket));
                }
                else
                {
                    var transport = await instance._server.CreateHttpsTransportAsync(endpoint, cancellationToken: cancellationToken);
                    config.ConfigurePlugins(plugins => plugins.Add(new UaHttpsEndpoint(transport)));
                }
                await instance._https.SetupAsync(config);
                await instance._https.StartAsync(cancellationToken);
            }
            else await instance._server.StartAsync(endpoint, cancellationToken).ConfigureAwait(false);
            if (workload is "ReverseConnect" or "ReverseConnectRecovery")
                for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
                    instance._server.AddReverseConnection(new UaReverseConnectOptions
                    {
                        ListenerUrl = ChannelContract.ReverseEndpoint(clientIndex),
                        ReconnectInterval = 100,
                        InitialRetryDelay = 100,
                        MaximumRetryDelay = 1000
                    });
            return instance;
        }
        catch
        {
            await instance.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>准备阶段按控制器请求记录实际监听容量和登记连接数，供连接拒绝定位。</summary>
    internal void WriteTransportState()
    {
        if (_server.Channel is not ITcpServiceBase listener) return;
        Console.Error.WriteLine($"TransportState {DateTime.UtcNow:O} count={listener.Count} maximum={listener.MaxCount}");
        foreach (var monitor in listener.Monitors)
            Console.Error.WriteLine($"TransportListener endpoint={monitor.Socket.LocalEndPoint} backlog={monitor.Option.Backlog}");
    }

    /// <summary>先关闭协议连接，再释放地址空间借用的历史和证书。</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            try
            {
                if (_https != null)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var result = await _https.StopAsync(cleanup.Token);
                    if (!result.IsSuccess) throw new InvalidOperationException("The TLS transport host failed to stop: " + result.Message);
                }
            }
            finally
            {
                try { if (_webSocket != null) await _webSocket.DisposeAsync(); }
                finally { _https?.Dispose(); await _server.DisposeAsync().ConfigureAwait(false); }
            }
        }
        finally
        {
            try { if (_durable != null) await _durable.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                _history?.Dispose();
                _identity?.Dispose();
                _tlsPeer?.Dispose();
                _tlsCertificate?.Dispose();
            }
        }
    }
}
