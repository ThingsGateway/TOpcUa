using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>持有一次候选服务器运行的地址空间、历史存储及应用证书，供自动和交互宿主共用。</summary>
internal sealed class CandidateServer : IAsyncDisposable
{
    /// <summary>应用证书必须活到服务器及其全部连接关闭之后。</summary>
    private readonly CandidateSecurity? _identity;

    /// <summary>历史归档仅在对应负载中创建，由本次服务器运行独占。</summary>
    private readonly UaMemoryHistoryStore? _history;

    /// <summary>真实 TCP 服务器使用与自动基准相同的配额及业务模型。</summary>
    private readonly UaServer _server;

    /// <summary>构造计量外的固定模型；部分初始化失败时回收已取得的资源。</summary>
    private CandidateServer(string workload, TransportSecurity security)
    {
        _identity = security.IsProtected ? new CandidateSecurity(security, true) : null;
        try
        {
            _history = HistoryContract.IsWorkload(workload) ? new UaMemoryHistoryStore(new UaHistoryOptions
            {
                MaximumNodes = 2,
                MaximumValuesPerNode = HistoryContract.SampleCount
                    * (HistoryContract.IsMutation(workload) ? 3 : HistoryContract.IsModified(workload) ? 2 : 1)
            }) : null;
            _server = new UaServer(TransportContract.ServerUri)
            {
                Security = _identity?.CreateServerOptions(),
                HistoryStore = _history,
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
        }
        catch
        {
            _history?.Dispose();
            _identity?.Dispose();
            throw;
        }
    }

    /// <summary>安装原始业务模型并等待端口监听成功；失败同样关闭本次服务器。</summary>
    internal static async Task<CandidateServer> StartAsync(string endpoint, string workload, TransportSecurity security, CancellationToken cancellationToken)
    {
        var instance = new CandidateServer(workload, security);
        try
        {
            instance._server.Diagnostics.Enabled = TransportContract.DiagnosticsEnabled;
            CandidateModel.Install(instance._server, workload);
            if (instance._history != null) CandidateHistoryModel.Install(instance._server, workload);
            await instance._server.StartAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return instance;
        }
        catch
        {
            await instance.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>先关闭协议连接，再释放地址空间借用的历史和证书。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await _server.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            _history?.Dispose();
            _identity?.Dispose();
        }
    }
}
