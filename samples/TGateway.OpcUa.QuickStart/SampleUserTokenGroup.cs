using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>标准用户证书组的独立用法，用户信任经真实管理员会话提交，应用身份始终保持原值。</summary>
internal static class SampleUserTokenGroup
{
    /// <summary>借用显式示例身份，验证暂存、取消、撤权、拒绝记录和原Session重新认证，不自动信任远端证书。</summary>
    internal static async Task RunAsync(string endpoint, string directory, SampleSecurity clientSecurity, SampleSecurity serverSecurity, CancellationToken token)
    {
        using var administrator = new SampleUserName(); using var user = new SampleUserCertificate(directory);
        using var publicUser = new SampleUserCertificate(directory, signing: false);
        await using var server = serverSecurity.CreateServer(certificateAuthentication: publicUser.Authentication());
        var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var name = administrator.ClientIdentity.UserName;
        server.EnableUserManagement().AddUser(name, Encoding.UTF8.GetString(administrator.ClientIdentity.PasswordUtf8.Span));
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = name });
        await server.StartAsync(endpoint, token);
        await using var admin = clientSecurity.CreateClient(administrator.ClientIdentity); await Open(admin, endpoint, token);
        await using var signed = clientSecurity.CreateClient(certificateIdentity: new() { Certificate = user.Certificate }); await Open(signed, endpoint, token);
        using var recovery = signed.CaptureSessionRecovery(); var originalSession = signed.AuthenticationToken;
        var remote = new UaServerConfigurationClient(admin); var users = new UaTrustListClient(admin, UaTrustListIds.UserInstance);
        var original = await users.ReadAsync(cancellationToken: token); var application = await remote.GetCertificatesAsync(default, token);
        var slot = await remote.GetCertificatesAsync(UaServerConfigurationIds.DefaultUserTokenGroup, token);
        if (slot.Certificates.Length != 0 || slot.CertificateTypeIds.Length != 0)
            throw new InvalidOperationException("The user token group exposed an application certificate slot.");
        await users.RemoveCertificateAsync(publicUser.Certificate.Thumbprint, true, token);
        await Read(signed, token); await remote.CancelChangesAsync(token);
        if ((await users.ReadAsync(cancellationToken: token)).TrustedCertificates?.Length != original.TrustedCertificates?.Length)
            throw new InvalidOperationException("CancelChanges did not restore the user trust list.");
        await users.WriteAsync(new() { SpecifiedLists = (uint)TrustListMasks.All }, token); await remote.ApplyChangesAsync(token);
        await RequireRevoked(signed, token); await Read(admin, token);
        await using (var rejected = clientSecurity.CreateClient(certificateIdentity: new() { Certificate = user.Certificate }))
        {
            await rejected.ConnectAsync(endpoint, token);
            try { await rejected.OpenSessionAsync(token); throw new InvalidOperationException("A revoked certificate user established a new session."); }
            catch (UaException error) when (error.StatusCode == UaStatusCodes.BadIdentityTokenRejected) { }
        }
        var rejectedUsers = await remote.GetCertificateGroupRejectedListAsync(UaServerConfigurationIds.DefaultUserTokenGroup, token);
        if (rejectedUsers.Length != 1 || !rejectedUsers[0].AsSpan().SequenceEqual(publicUser.Certificate.RawDataMemory.Span)
            || (await remote.GetCertificateGroupRejectedListAsync(cancellationToken: token)).Length != 0)
            throw new InvalidOperationException("A rejected certificate was assigned to the wrong certificate group.");
        await users.WriteAsync(original, token); await remote.ApplyChangesAsync(token); await RequireRevoked(signed, token);
        await using var resumed = clientSecurity.CreateClient(certificateIdentity: new() { Certificate = user.Certificate });
        await resumed.ConnectAsync(endpoint, token); await resumed.RecoverSessionAsync(recovery, token);
        if (resumed.AuthenticationToken != originalSession) throw new InvalidOperationException("Certificate reactivation replaced the original session.");
        await Read(resumed, token); await Read(admin, token);
        var retainedApplication = await remote.GetCertificatesAsync(default, token);
        if (!retainedApplication.Certificates.Single().AsSpan().SequenceEqual(application.Certificates.Single())
            || signed.Channel!.ClosedToken.IsCancellationRequested)
            throw new InvalidOperationException("A user trust update changed the application identity or closed its channel.");
        await resumed.CloseSessionAsync(new() { DeleteSubscriptions = true }, token);
        await admin.CloseSessionAsync(new() { DeleteSubscriptions = true }, token);
        Console.WriteLine("PASS: user trust staging, cancellation, revocation, group rejection and original-session reactivation completed over TCP.");
    }

    /// <summary>证书用户撤权应返回身份拒绝，成功业务或其它故障都不能冒充正确的撤权结果。</summary>
    private static async Task RequireRevoked(UaClient client, CancellationToken token)
    {
        try { await Read(client, token); throw new InvalidOperationException("The revoked activation still has data access."); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadIdentityTokenRejected) { }
    }

    /// <summary>读取标准运行状态确认真实业务可用，逐项状态、类型和运行值均须准确。</summary>
    private static async Task Read(UaClient client, CancellationToken token)
    {
        var response = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, token);
        if (response.Results is not { Length: 1 } values || values[0].StatusCode != UaStatusCodes.Good
            || values[0].Value?.GetInt32() != (int)ServerState.Running)
            throw new InvalidOperationException("The certificate-group session did not read a running server.");
    }

    /// <summary>只在完整连接及激活成功后使用目录方法，不把TCP建连当作身份通过。</summary>
    private static async Task Open(UaClient client, string endpoint, CancellationToken token)
    { await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token); }
}
