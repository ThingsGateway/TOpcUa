using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>在线配置示例使用真实管理Session验证诊断、TrustList取消、自签证书轮换及新身份握手。</summary>
internal static class SampleServerConfiguration
{
    /// <summary>样例管理员显式初始化，全部管理请求走公开客户端，不改变宿主或系统证书目录。</summary>
    internal static async Task RunAsync(string endpoint, SampleSecurity clientSecurity, SampleSecurity serverSecurity, CancellationToken token)
    {
        using var administrator = new SampleUserName(); await using var server = serverSecurity.CreateServer(); var configuration = server.EnableServerConfiguration();
        var users = server.EnableUserManagement(); var name = administrator.ClientIdentity.UserName;
        users.AddUser(name, Encoding.UTF8.GetString(administrator.ClientIdentity.PasswordUtf8.Span));
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = name });
        await server.StartAsync(endpoint, token);
        await using var client = clientSecurity.CreateClient(administrator.ClientIdentity); await Open(client, endpoint, token);
        await SampleCertificateGroupAlarms.RunAsync(client, token);
        var remote = new UaServerConfigurationClient(client); var trust = new UaTrustListClient(client);
        var capabilities = await remote.ReadCapabilitiesAsync(token); var original = await remote.GetCertificatesAsync(default, token);
        if (capabilities.ApplicationUri != SampleSecurity.ServerApplicationUri || capabilities.SupportsTransactions != true || original.Certificates.Length != 1)
            throw new InvalidOperationException("The standard configuration identity or transaction capability is incorrect.");
        if ((await remote.GetCertificateGroupRejectedListAsync(cancellationToken: token)).Length != 0)
            throw new InvalidOperationException("A new application certificate group already has rejected certificates.");
        var peerSecurity = client.Security!; var localIdentity = server.Security!.ApplicationCertificate;
        await using (var rejected = new UaClient { ApplicationUri = SampleSecurity.ServerApplicationUri, Security = new() {
            ApplicationCertificate = localIdentity, ApplicationCertificateChain = server.Security.ApplicationCertificateChain,
            ServerCertificate = peerSecurity.ServerCertificate, ServerApplicationUri = SampleSecurity.ServerApplicationUri,
            CertificateValidator = peerSecurity.CertificateValidator, SecurityMode = peerSecurity.SecurityMode, SecurityPolicyUri = peerSecurity.SecurityPolicyUri } })
        {
            try { await rejected.ConnectAsync(endpoint, token); throw new InvalidOperationException("An untrusted application certificate was accepted."); }
            catch (UaException error) when (error.StatusCode == UaStatusCodes.BadSecureChannelClosed) { }
        }
        var groupRejected = await remote.GetCertificateGroupRejectedListAsync(UaServerConfigurationIds.DefaultApplicationGroup, token);
        var allRejected = await remote.GetRejectedListAsync(token);
        if (groupRejected.Length != 1 || allRejected.Length != 1 || !groupRejected[0].AsSpan().SequenceEqual(localIdentity.RawData)
            || !allRejected[0].AsSpan().SequenceEqual(groupRejected[0]))
            throw new InvalidOperationException("The application group rejected list does not match the actual rejected peer certificate.");
        var type = original.CertificateTypeIds.Single(); var originalTrust = await trust.ReadAsync(cancellationToken: token);
        var request = await remote.CreateSigningRequestAsync(default, type, null, false, null, token);
        if (request.Length == 0) throw new InvalidOperationException("The certificate signing request is empty.");
        await trust.AddCertificateAsync(original.Certificates[0], true, token);
        var pending = await remote.ReadTransactionDiagnosticsAsync(token);
        if (!pending.AffectedTrustLists.Contains(UaTrustListIds.Instance) || !pending.AffectedCertificateGroups.Contains(UaServerConfigurationIds.DefaultApplicationGroup))
            throw new InvalidOperationException("The transaction omitted a staged certificate group or trust list.");
        await remote.CancelChangesAsync(token);
        var restoredTrust = await trust.ReadAsync(cancellationToken: token);
        if (restoredTrust.TrustedCertificates!.Length != originalTrust.TrustedCertificates!.Length)
            throw new InvalidOperationException("CancelChanges did not discard the staged trust entry.");
        await remote.DeleteCertificateAsync(default, type, token);
        try { await remote.ApplyChangesAsync(token); throw new InvalidOperationException("An endpoint-referenced certificate deletion was committed."); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadInvalidState) { }
        var failed = await remote.ReadTransactionDiagnosticsAsync(token);
        if (failed.Result != UaStatusCodes.BadInvalidState || failed.Errors.Length != 1)
            throw new InvalidOperationException("The failed configuration attempt did not report its diagnostic.");
        await remote.DeleteCertificateAsync(default, type, token);
        var host = new Uri(endpoint).Host; var address = IPAddress.TryParse(host, out _);
        var encoded = await remote.CreateSelfSignedCertificateAsync(default, type, null, address ? null : new[] { host }, address ? new[] { host } : null, 7, 0, token);
        using var certificate = X509CertificateLoader.LoadCertificate(encoded);
        if (!(await remote.GetCertificatesAsync(default, token)).Certificates.Single().AsSpan().SequenceEqual(original.Certificates[0]))
            throw new InvalidOperationException("The certificate changed before ApplyChanges.");
        await remote.ApplyChangesAsync(token);
        var security = client.Security!;
        await using var successor = new UaClient { ApplicationUri = SampleSecurity.ClientApplicationUri, UserIdentity = administrator.ClientIdentity,
            Security = new() { SecurityMode = security.SecurityMode, SecurityPolicyUri = security.SecurityPolicyUri,
                ApplicationCertificate = security.ApplicationCertificate, ApplicationCertificateChain = security.ApplicationCertificateChain,
                ServerCertificate = certificate.RawData, ServerApplicationUri = SampleSecurity.ServerApplicationUri,
                CertificateValidator = new(new() { TrustedCertificates = new[] { certificate } }) } };
        await Open(successor, endpoint, token);
        var read = await successor.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, token);
        if (read.Results?.Single().StatusCode != UaStatusCodes.Good || !configuration.GetCertificates().Certificates.Single().AsSpan().SequenceEqual(certificate.RawData))
            throw new InvalidOperationException("The rotated certificate did not establish a usable successor session.");
        Console.WriteLine("PASS: application-group rejected certificates, configuration transactions, diagnostics, trust cancellation and self-signed certificate rotation completed over TCP.");
    }

    /// <summary>证书握手与用户激活均完成后才调用管理服务，连接成功本身不作为配置验收。</summary>
    private static async Task Open(UaClient client, string endpoint, CancellationToken token)
    {
        await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token);
    }
}
