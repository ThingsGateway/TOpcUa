using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Validation;

namespace TGateway.OpcUa.History;

/// <summary>
/// 两个独立进程分别通过 TCP 写入和验证同一文件历史，真实退出后重新打开归档。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 本示例固定的业务命名空间进入日志头，重开时必须保持相同 URI 与索引。
    /// </summary>
    private const string ApplicationUri = "urn:TGateway.OpcUa:History";

    /// <summary>
    /// write 创建和修改历史，read 在全新进程验证；非法模式和业务失败均以非零状态退出。
    /// </summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length != 3 || args[0] is not ("write" or "read"))
                throw new ArgumentException("Usage: History write|read <journal-path> <opc.tcp-endpoint>");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var options = new UaHistoryOptions { PageSize = 2 };
            using var store = new UaFileHistoryStore(args[1], new[] { UaBinarySchema.UaNamespaceUri, ApplicationUri }, options);
            await using var server = new UaServer(ApplicationUri) { HistoryStore = store, HistoryOptions = options };
            SampleHistory.Install(server);
            await server.StartAsync(args[2], timeout.Token);
            await using var client = new UaClient();
            await client.ConnectAsync(args[2], timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            if (args[0] == "write") await SampleHistory.WriteAsync(client, timeout.Token);
            await SampleHistory.VerifyAsync(client, timeout.Token);
            Console.WriteLine(args[0] == "write" ? "PASS: durable history committed and verified over TCP."
                : "PASS: durable history restored in a new process, exact pages, modifications, interpolation, aggregates, annotations and events verified over TCP.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
