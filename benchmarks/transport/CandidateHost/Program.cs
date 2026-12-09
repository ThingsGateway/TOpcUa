using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>新驱动的独立进程入口，控制消息只安排测量阶段，业务请求始终经过真实TCP。</summary>
internal static class Program
{
    /// <summary>完整释放后才报告关闭快照；失败保留异常与非零退出码。</summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "security-pki")
            {
                TransportCertificates.Create(args[1]);
                return 0;
            }
            var security = TransportSecurity.FromEnvironment();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            if (args.Length == 3 && args[0] == "server")
            {
                await using (var server = await CandidateServer.StartAsync(args[1], args[2], security, timeout.Token))
                    await TransportMeasurement.ServeAsync(timeout.Token, security);
                TransportMeasurement.Write(new TransportMessage("server-closed", TransportMeasurement.Collect()));
            }
            else if (args.Length == 5 && args[0] == "client")
            {
                var batch = int.Parse(args[3], CultureInfo.InvariantCulture);
                var operations = int.Parse(args[4], CultureInfo.InvariantCulture);
                TransportContract.Validate(args[2], batch, operations);
                await using (var client = new CandidateClient(args[2], batch, security))
                    await TransportMeasurement.RunAsync(client, args[1], args[2], batch, operations, timeout.Token, security);
                TransportMeasurement.Write(new TransportMessage("client-closed", TransportMeasurement.Collect()));
            }
            else
                throw new ArgumentException("Use server <endpoint> <workload> or client <endpoint> <workload> <batch> <operations>.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
