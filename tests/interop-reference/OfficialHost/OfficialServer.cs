using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 使用冻结官方服务端及独立测试模型提供反向互操作端点，不引用新驱动的协议实现。
/// </summary>
internal static class OfficialServer
{
    /// <summary>
    /// 自有服务按入口公布 None 或显式安全策略及匿名身份，标准输入关闭后停止并释放应用资源。
    /// </summary>
    internal static async Task RunAsync(string endpoint, string pkiRoot, CancellationToken cancellationToken,
        MessageSecurityMode mode = MessageSecurityMode.None, string policyUri = SecurityPolicies.Basic256Sha256)
    {
        Directory.CreateDirectory(pkiRoot);
        var telemetry = new ReferenceTelemetry();
        await using var application = new ApplicationInstance(telemetry)
        {
            ApplicationName = "TGateway.OpcUa.ReferenceServer",
            ApplicationType = ApplicationType.Server
        };
        var certificates = mode == MessageSecurityMode.None ? ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
            "CN=TGateway.OpcUa.ReferenceServer, DC=localhost", CertificateStoreType.Directory, pkiRoot)
            : Program.SecurityIdentifiers(pkiRoot, "TGateway.OpcUa.SecureServer");
        var builder = application.Build(mode == MessageSecurityMode.None ? "urn:TGateway.OpcUa:ReferenceServer" : Program.SecureServerUri,
            "urn:TGateway.OpcUa:Interop").AsServer(new[] { endpoint }).AddUnsecurePolicyNone();
        if (mode != MessageSecurityMode.None)
            builder.AddPolicy(mode, policyUri);
        if (OfficialUserNames.Enabled)
            builder.AddUserTokenPolicy(new UserTokenPolicy { TokenType = UserTokenType.UserName,
                SecurityPolicyUri = mode == MessageSecurityMode.None ? SecurityPolicies.None : policyUri });
        if (OfficialCertificateUsers.Enabled)
            builder.AddUserTokenPolicy(UserTokenType.Certificate);
        await builder
            .AddUserTokenPolicy(UserTokenType.Anonymous)
            .AddSecurityConfiguration(certificates, pkiRoot)
            .CreateAsync(cancellationToken);
        if (!await application.CheckApplicationInstanceCertificatesAsync(true, ct: cancellationToken))
        {
            throw new InvalidOperationException("The reference application certificate could not be created.");
        }

        var certificateAuthenticator = OfficialCertificateUsers.Enabled
            ? new OfficialCertificateAuthenticator(application.CertificateManager!, File.ReadAllBytes(Path.Combine(pkiRoot, "..", "user.der"))) : null;
        var server = new UserNameReferenceServer(telemetry, certificateAuthenticator);
        server.AddNodeManager(new InteropNodeManagerFactory());
        await application.StartAsync(server, cancellationToken);
        Console.WriteLine($"Listening: {endpoint}; security={mode}; policy={policyUri}; identity=Anonymous.");
        await Console.In.ReadLineAsync(cancellationToken);
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await application.StopAsync(shutdown.Token);
    }
}
