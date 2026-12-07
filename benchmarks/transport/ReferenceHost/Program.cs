using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>冻结官方实现的独立进程入口，和新宿主共享阶段协议而不共享产品实现。</summary>
internal static class Program
{
    /// <summary>服务器和客户端均完整释放后报告关闭快照，任何校验失败保留非零退出码。</summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            var security = TransportSecurity.FromEnvironment();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            if (args.Length == 4 && args[0] == "server")
                await RunServerAsync(args[1], args[2], args[3], security, timeout.Token);
            else if (args.Length == 5 && args[0] == "client")
            {
                var batch = int.Parse(args[3], CultureInfo.InvariantCulture);
                var operations = int.Parse(args[4], CultureInfo.InvariantCulture);
                TransportContract.Validate(args[2], batch, operations);
                await using (var client = new ReferenceClient(args[2], batch, security))
                    await TransportMeasurement.RunAsync(client, args[1], args[2], batch, operations, timeout.Token, security);
                TransportMeasurement.Write(new TransportMessage("client-closed", TransportMeasurement.Collect()));
            }
            else
                throw new ArgumentException("Use server <endpoint> <workload> <pki> or client <endpoint> <workload> <batch> <operations>.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>使用官方标准服务器及明确选择的匿名安全端点；证书初始化发生在就绪前。</summary>
    private static async Task RunServerAsync(string endpoint, string workload, string pki, TransportSecurity security, CancellationToken cancellationToken)
    {
        var telemetry = new ReferenceTelemetry();
        using var identity = security.IsProtected ? new ReferenceSecurity(security, true) : null;
        if (identity != null) await identity.InitializeStoresAsync(telemetry, cancellationToken);
        await using (var application = new ApplicationInstance(telemetry)
        {
            ApplicationName = TransportContract.ServerUri, ApplicationType = ApplicationType.Server
        })
        {
            var certificates = identity?.Identifiers ?? ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                "CN=TransportBenchmark, DC=localhost", CertificateStoreType.Directory, pki);
            var builder = application.Build(TransportContract.ServerUri, TransportContract.ModelUri).AsServer(new[] { endpoint })
                .AddUnsecurePolicyNone();
            if (identity != null) builder.AddPolicy(security.Mode == "Sign" ? MessageSecurityMode.Sign : MessageSecurityMode.SignAndEncrypt, security.PolicyUri);
            await builder.AddUserTokenPolicy(UserTokenType.Anonymous)
                .AddSecurityConfiguration(certificates, identity?.StoreRoot ?? pki).CreateAsync(cancellationToken);
            var quotas = application.ApplicationConfiguration!.TransportQuotas!;
            quotas.MaxMessageSize = TransportContract.MaximumMessageBytes;
            quotas.MaxBufferSize = TransportContract.MaximumChunkBytes;
            quotas.MaxStringLength = TransportContract.MaximumFieldBytes;
            quotas.MaxByteStringLength = TransportContract.MaximumFieldBytes;
            quotas.MaxArrayLength = TransportContract.MaximumArrayLength;
            quotas.MaxEncodingNestingLevels = TransportContract.MaximumNestingLevels;
            var subscriptions = application.ApplicationConfiguration.ServerConfiguration!;
            subscriptions.DiagnosticsEnabled = TransportContract.DiagnosticsEnabled;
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
            var server = new StandardServer(telemetry);
            server.AddNodeManager(new ReferenceModelFactory(workload));
            await application.StartAsync(server, cancellationToken);
            await TransportMeasurement.ServeAsync(cancellationToken, security);
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await application.StopAsync(shutdown.Token);
        }
        TransportMeasurement.Write(new TransportMessage("server-closed", TransportMeasurement.Collect()));
    }
}
