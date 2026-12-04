using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>真实加密Session展示标准文件上传、持久待确认、重建提供者恢复及超时回滚。</summary>
internal static class SampleConfigurationFile
{
    /// <summary>原实例完全退出后重建提供者读取磁盘事务，最后故意不确认第二次更新以核对回滚。</summary>
    internal static async Task RunAsync(string endpoint, SampleSecurity clientSecurity, SampleSecurity serverSecurity, string store, CancellationToken token)
    {
        Guid pendingId; uint committedVersion; using var administrator = new SampleUserName();
        using (var provider = new SampleConfigurationFileProvider(store))
        {
            await using var server = await ServerAsync(serverSecurity, provider, administrator); await server.StartAsync(endpoint, token);
            await using var client = clientSecurity.CreateClient(administrator.ClientIdentity); await Open(client, endpoint, token);
            var file = new UaConfigurationFileClient(client); var version = await file.ReadVersionAsync(token);
            if (version == uint.MaxValue) throw new InvalidOperationException("The sample configuration version is exhausted.");
            committedVersion = version + 1;
            var result = await file.WriteAsync(SampleConfigurationFileProvider.Encode(committedVersion, "Updated application"), version, Targets(), cancellationToken: token);
            pendingId = result.UpdateId;
            if (result.StatusCode != UaStatusCodes.Good || pendingId == Guid.Empty || await file.ReadVersionAsync(token) != committedVersion
                || SampleConfigurationFileProvider.Decode(await file.ReadAsync(token)).ApplicationIdentity!.ApplicationNames!.Single().Text != "Updated application")
                throw new InvalidOperationException("The sample configuration did not apply its selected application identity.");
        }
        using (var recovered = new SampleConfigurationFileProvider(store))
        {
            await using var server = await ServerAsync(serverSecurity, recovered, administrator); await server.StartAsync(endpoint, token);
            await using var client = clientSecurity.CreateClient(administrator.ClientIdentity); await Open(client, endpoint, token);
            var file = new UaConfigurationFileClient(client);
            if (server.Configuration!.ConfigurationFile!.PendingUpdateId != pendingId) throw new InvalidOperationException("The pending configuration identity did not recover from disk.");
            await file.ConfirmUpdateAsync(pendingId, token); await file.ConfirmUpdateAsync(pendingId, token);
            if (committedVersion == uint.MaxValue) throw new InvalidOperationException("The sample configuration version is exhausted.");
            var result = await file.WriteAsync(SampleConfigurationFileProvider.Encode(committedVersion + 1, "Unconfirmed application"), committedVersion,
                Targets(), TimeSpan.FromMilliseconds(500), cancellationToken: token);
            if (result.NewVersion != committedVersion + 1) throw new InvalidOperationException("The unconfirmed configuration was not applied.");
            while (server.Configuration.ConfigurationFile.PendingUpdateId != null) await Task.Delay(20, token);
            if (await file.ReadVersionAsync(token) != committedVersion || SampleConfigurationFileProvider.Decode(await file.ReadAsync(token)).ApplicationIdentity!.ApplicationNames!.Single().Text != "Updated application")
                throw new InvalidOperationException("The expired configuration did not roll back to its exact previous file.");
        }
        Console.WriteLine("PASS: configuration file transfer, durable restart recovery, exact confirmation and automatic rollback completed over encrypted TCP.");
    }
    /// <summary>提供者和角色显式安装，不创建默认密码或改变现有应用证书身份。</summary>
    private static async ValueTask<UaServer> ServerAsync(SampleSecurity security, SampleConfigurationFileProvider provider, SampleUserName administrator)
    {
        var server = security.CreateServer(SampleUserName.Validate, auditing: true);
        try
        {
            server.EnableServerConfiguration(new() { ConfigurationFile = new() { Provider = provider } });
            server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = administrator.ClientIdentity.UserName });
            return server;
        }
        catch { await server.DisposeAsync(); throw; }
    }
    /// <summary>原应用URI保持与证书一致，示例只选中应用名称所在的身份记录。</summary>
    private static ConfigurationUpdateTargetType[] Targets() => new[] { new ConfigurationUpdateTargetType { Path = "ApplicationIdentity", UpdateType = ConfigurationUpdateType.Replace } };
    /// <summary>管理服务只在真实通道握手和用户激活均完成后调用。</summary>
    private static async Task Open(UaClient client, string endpoint, CancellationToken token)
    { await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token); }
}
