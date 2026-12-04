using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>真实安全Session恢复演示配置，核对源生成方法、关机原因、文件副作用和实际服务器退场。</summary>
internal static class SampleConfigurationReset
{
    /// <summary>示例目录由调用方选择，供应商默认值仅影响本例自己的模式文件。</summary>
    internal static async Task RunAsync(string endpoint, SampleSecurity clientSecurity, SampleSecurity serverSecurity,
        string directory, CancellationToken token)
    {
        var path = Path.Combine(Path.GetFullPath(directory), "reset-demo-mode.txt");
        await File.WriteAllTextAsync(path, "configured", Encoding.UTF8, token);
        var provider = new SampleConfigurationResetProvider(path);
        using var administrator = new SampleUserName(); await using var server = serverSecurity.CreateServer();
        var configuration = server.EnableServerConfiguration(new() { ResetProvider = provider, ResetShutdownDelay = TimeSpan.FromMilliseconds(200) });
        var name = administrator.ClientIdentity.UserName;
        server.EnableUserManagement().AddUser(name, Encoding.UTF8.GetString(administrator.ClientIdentity.PasswordUtf8.Span));
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = name });
        await server.StartAsync(endpoint, token);
        await using var client = clientSecurity.CreateClient(administrator.ClientIdentity);
        await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token);
        await new UaServerConfigurationClient(client).ResetToServerDefaultsAsync(token);
        await configuration.WaitForResetAsync(token);
        if (provider.Calls != 1 || await File.ReadAllTextAsync(path, token) != "vendor-default"
            || server.ServerStatus.State != ServerState.Shutdown || server.ServerStatus.SecondsTillShutdown != 0
            || string.IsNullOrEmpty(server.ServerStatus.ShutdownReason.Text))
            throw new InvalidOperationException("The configuration reset did not complete its actual file and server lifecycle effects.");
        try { configuration.GetCertificates(); throw new InvalidOperationException("The server configuration remained active after reset shutdown."); }
        catch (ObjectDisposedException) { }
        Console.WriteLine("PASS: generated ResetToServerDefaults over TCP, one atomic vendor configuration reset and complete server shutdown.");
    }
}
