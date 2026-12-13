using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>冻结官方实现的独立进程入口，和新宿主共享阶段协议而不共享产品实现。</summary>
internal static class Program
{
    /// <summary>服务器和客户端均完整释放后报告关闭快照，任何校验失败保留非零退出码。</summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            var security = TransportSecurity.FromEnvironment();
            var service = args.Length >= 3 ? FanoutContract.Configure(args[2]) : string.Empty;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            if (args.Length == 4 && args[0] == "server")
                await RunServerAsync(args[1], service, args[3], security, timeout.Token);
            else if (args.Length == 5 && args[0] == "client")
            {
                var batch = int.Parse(args[3], CultureInfo.InvariantCulture);
                var operations = int.Parse(args[4], CultureInfo.InvariantCulture);
                TransportContract.Validate(args[2], batch, operations);
                var clients = new ITransportBenchmarkClient[FanoutContract.ClientCount];
                for (var index = 0; index < clients.Length; index++) clients[index] = new ReferenceClient(service, batch, security, index);
                await using (var client = new FanoutClient(clients))
                    await TransportMeasurement.RunAsync(client, args[1], args[2], batch, operations, timeout.Token, security);
                TransportCertificates.ReleasePrivateCertificates();
                TransportMeasurement.Write(new TransportMessage("client-closed", TransportMeasurement.Collect()));
            }
            else
                throw new ArgumentException("Use server <endpoint> <workload> <pki> or client <endpoint> <workload> <batch> <operations>.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            // 官方服务异常的 ToString 不包含调用栈，失败记录仍需保留实际请求位置。
            Console.Error.WriteLine(exception.StackTrace);
            return 1;
        }
        finally { TransportCertificates.ReleasePrivateCertificates(); }
    }

    /// <summary>使用官方标准服务器及明确选择的匿名安全端点；证书初始化发生在就绪前。</summary>
    private static async Task RunServerAsync(string endpoint, string workload, string pki, TransportSecurity security, CancellationToken cancellationToken)
    {
        pki = System.IO.Path.GetFullPath(pki);
        var persistent = PersistenceContract.IsWorkload(workload);
        if (persistent)
        {
            System.IO.Directory.CreateDirectory(PersistenceContract.DataRoot);
            System.IO.Directory.SetCurrentDirectory(PersistenceContract.DataRoot);
        }
        var telemetry = new ReferenceTelemetry();
        using var identity = security.IsProtected || HostingContract.UsesTls ? new ReferenceSecurity(security, true) : null;
        if (identity != null) await identity.InitializeStoresAsync(telemetry, cancellationToken);
        await using (var application = new ApplicationInstance(telemetry)
        {
            ApplicationName = TransportContract.ServerUri,
            ApplicationType = ApplicationType.Server
        })
        {
            var certificates = identity?.Identifiers ?? ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                "CN=TransportBenchmark, DC=localhost", CertificateStoreType.Directory, pki);
            var listenEndpoint = HostingContract.Scheme == "wss" ? new UriBuilder(endpoint) { Scheme = Utils.UriSchemeOpcWss }.Uri.AbsoluteUri : endpoint;
            var builder = application.Build(TransportContract.ServerUri, TransportContract.ModelUri).AsServer(new[] { listenEndpoint })
                .AddUnsecurePolicyNone();
            if (security.IsProtected) builder.AddPolicy(security.Mode == "Sign" ? MessageSecurityMode.Sign : MessageSecurityMode.SignAndEncrypt, security.PolicyUri);
            await builder.AddUserTokenPolicy(Enum.Parse<UserTokenType>(security.Identity))
                .AddSecurityConfiguration(certificates, identity?.StoreRoot ?? pki).CreateAsync(cancellationToken);
            var quotas = application.ApplicationConfiguration!.TransportQuotas!;
            // 持有会话的慢请求同样受写停滞清理约束，期限须覆盖两端共同请求预算。
            quotas.ChannelLifetime = Math.Max(quotas.ChannelLifetime, TransportContract.OperationTimeout);
            quotas.MaxMessageSize = TransportContract.MaximumMessageBytes;
            quotas.MaxBufferSize = TransportContract.MaximumChunkBytes;
            quotas.MaxStringLength = TransportContract.MaximumFieldBytes;
            quotas.MaxByteStringLength = TransportContract.MaximumFieldBytes;
            quotas.MaxArrayLength = TransportContract.MaximumArrayLength;
            quotas.MaxEncodingNestingLevels = TransportContract.MaximumNestingLevels;
            var subscriptions = application.ApplicationConfiguration.ServerConfiguration!;
            subscriptions.DiagnosticsEnabled = TransportContract.DiagnosticsEnabled;
            subscriptions.DurableSubscriptionsEnabled = persistent;
            subscriptions.MaxSessionCount = TransportContract.SessionCapacity;
            subscriptions.MaxChannelCount = TransportContract.ChannelCapacity;
            // 全部客户端分支都能排队，执行槽按处理器数限制，避免同步服务膨胀成数百个工作线程。
            subscriptions.MaxRequestThreadCount = Math.Max(32, Environment.ProcessorCount * 2);
            subscriptions.MaxQueuedRequestCount = Math.Max(200, FanoutContract.ClientCount * FanoutContract.RequestsPerClient * 2 + 32);
            // 每轮每个客户端都故意重放一次旧签名；容量覆盖合同上限，真实签名校验与失败计数仍照常执行。
            if (workload == "AuthenticationGeneration")
                subscriptions.MaxFailedAuthenticationAttempts = checked(FanoutContract.ClientCount * (100000 + TransportContract.WarmupOperations) + 1);
            if (workload is "ReverseConnect" or "ReverseConnectRecovery")
                subscriptions.ReverseConnect = new ReverseConnectServerConfiguration
                { ConnectInterval = 100, ConnectTimeout = 1000, RejectTimeout = 1000 };
            if (workload == "SessionExpiration") subscriptions.MinSessionTimeout = 1000;
            subscriptions.MinPublishingInterval = (int)TransportContract.PublishingInterval;
            subscriptions.PublishingResolution = (int)TransportContract.PublishingInterval;
            subscriptions.MinSupportedSamplingInterval = TransportContract.PublishingInterval;
            subscriptions.MaxNotificationsPerPublish = TransportContract.VariableCount;
            subscriptions.MaxMessageQueueSize = TransportContract.RetransmissionCapacity;
            subscriptions.MaxNotificationQueueSize = TransportContract.NotificationQueueCapacity;
            subscriptions.MaxPublishRequestCount = TransportContract.PublishRequestCapacity;
            subscriptions.MaxSubscriptionCount = TransportContract.SubscriptionCapacity;
            subscriptions.MaxMonitoredItemsPerSubscription = TransportContract.MonitoredItemCapacity;
            subscriptions.MaxMonitoredItemCount = TransportContract.TotalMonitoredItemCapacity;
            if (!await application.CheckApplicationInstanceCertificatesAsync(true, ct: cancellationToken))
                throw new InvalidOperationException("The reference server certificate could not be initialized.");
            /// <summary>每次启动都创建全新节点管理器、持久队列和订阅存储。</summary>
            ReferenceIdentityServer CreateServer()
            {
                var instance = new ReferenceIdentityServer(telemetry, security, application.CertificateManager!, persistent);
                // 同一测试应用证书拥有全部独立连接，其负载额度覆盖本次声明的完整客户端组。
                instance.ResourceIsolationOptions.DefaultOwnerShare = 1;
                instance.RateLimitOptions.MaxConcurrentSessionEstablishment = Math.Max(
                    ServerRateLimitOptions.DefaultMaxConcurrentSessionEstablishment,
                    FanoutContract.ClientCount * FanoutContract.SessionsPerClient + 16);
                instance.RateLimitOptions.SessionEstablishmentQueueLimit = instance.RateLimitOptions.MaxConcurrentSessionEstablishment;
                instance.RateLimitOptions.ConnectionsPerSecond = Math.Max(ServerRateLimitOptions.DefaultConnectionsPerSecond, FanoutContract.ClientCount * 8);
                instance.RateLimitOptions.ConnectionBurst = Math.Max(ServerRateLimitOptions.DefaultConnectionBurst, FanoutContract.ClientCount * 8);
                if (HostingContract.UsesTls)
                {
                    var bindings = DefaultTransportBindingRegistry.WithDefaultTcp();
                    bindings.RegisterListenerFactory(new HttpsTransportListenerFactory());
                    bindings.RegisterListenerFactory(new OpcWssTransportListenerFactory());
                    instance.TransportBindings = bindings;
                }
                instance.AddNodeManager(new ReferenceModelFactory(workload));
                if (FileSystemContract.RequiresMount(workload))
                    instance.AddNodeManager(new ReferenceFileSystemFactory());
                return instance;
            }
            var server = CreateServer();
            await application.StartAsync(server, cancellationToken);
            if (workload is "ReverseConnect" or "ReverseConnectRecovery")
                for (var clientIndex = 0; clientIndex < FanoutContract.ClientCount; clientIndex++)
                    server.AddReverseConnection(new Uri(ChannelContract.ReverseEndpoint(clientIndex)));
            /// <summary>官方停机落盘完成并释放旧服务器后，重新读取同一路径恢复订阅。</summary>
            async Task RestartAsync(CancellationToken ct)
            {
                await application.StopAsync(ct);
                await server.DisposeAsync();
                server = CreateServer();
                await application.StartAsync(server, ct);
            }
            try { await TransportMeasurement.ServeAsync(cancellationToken, security, persistent ? RestartAsync : null); }
            finally
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await application.StopAsync(shutdown.Token);
            }
        }
        TransportCertificates.ReleasePrivateCertificates();
        TransportMeasurement.Write(new TransportMessage("server-closed", TransportMeasurement.Collect()));
    }
}
