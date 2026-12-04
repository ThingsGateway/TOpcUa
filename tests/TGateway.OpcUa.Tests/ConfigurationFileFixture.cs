using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>每个配置文件用例独占端点、证书、管理员和Session，释放时真实等待所有网络资源退出。</summary>
internal sealed class ConfigurationFileFixture : IAsyncDisposable
{
    /// <summary>证书与信任材料在服务器和客户端停止后才释放。</summary>
    internal SecurityHandshakeFixture Security { get; } = new();
    /// <summary>不修改用户时钟，边界用例显式提供可推进时钟。</summary>
    internal TimeProvider Clock { get; }
    /// <summary>真实提供者跨重启用例由调用者拥有。</summary>
    internal ConfigurationFileProvider Provider { get; }
    /// <summary>标准安全服务器只启用本例明确需要的配置功能。</summary>
    internal UaServer Server { get; }
    /// <summary>管理客户端使用与服务器不同的应用证书。</summary>
    internal UaClient Client { get; }
    /// <summary>绑定真实逻辑Session的标准文件客户端。</summary>
    internal UaConfigurationFileClient Remote { get; }
    /// <summary>本例唯一端点由夹具分配，不停止外部服务器。</summary>
    internal string Endpoint { get; } = SecurityHandshakeFixture.AllocateEndpoint();
    /// <summary>启用前固定提供者、配额、通道模式与时钟。</summary>
    internal ConfigurationFileFixture(ConfigurationFileProvider? provider = null, Func<UaConfigurationFileOptions, UaConfigurationFileOptions>? options = null,
        TimeProvider? clock = null, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt, bool auditing = false)
    {
        Provider = provider ?? new(); Clock = clock ?? Security.Clock;
        Server = new(SecurityHandshakeFixture.ServerUri, Clock) { Security = Security.ServerOptions(mode), Auditing = auditing };
        var fileOptions = new UaConfigurationFileOptions { Provider = Provider };
        Server.EnableServerConfiguration(new() { ConfigurationFile = options?.Invoke(fileOptions) ?? fileOptions });
        Server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        Server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        Client = ServerConfigurationTests.Client(Security, mode: mode); Remote = new(Client);
    }
    /// <summary>启动完成及Session激活后才允许用例进入文件方法。</summary>
    internal async Task StartAsync(CancellationToken token)
    { await Server.StartAsync(Endpoint, token); await ServerConfigurationTests.Open(Client, Endpoint, token); }
    /// <summary>同一标准目标用于证明上传、验证与实际应用，而不是仅断言返回码。</summary>
    internal static ConfigurationUpdateTargetType[] Targets() => new[] { new ConfigurationUpdateTargetType { Path = "ApplicationIdentity", UpdateType = ConfigurationUpdateType.Replace } };
    /// <summary>有序停止不让证书、端口或文件操作泄漏到下一用例。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await Client.DisposeAsync(); }
        finally { try { await Server.DisposeAsync(); } finally { Security.Dispose(); } }
    }
}
