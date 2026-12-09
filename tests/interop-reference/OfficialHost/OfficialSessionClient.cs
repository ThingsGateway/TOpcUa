using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 冻结官方高层 Session 独立完成端点选择、应用签名、命名空间、保活与通道续期。
/// </summary>
internal static class OfficialSessionClient
{
    /// <summary>
    /// 通过官方公开工厂完成身份检查；自动订阅使用 ManagedSession 协调重连、服务准入与订阅恢复。
    /// </summary>
    internal static async Task RunAsync(string endpoint, MessageSecurityMode mode, string directory, CancellationToken cancellationToken,
        string policyUri = SecurityPolicies.Basic256Sha256)
    {
        var telemetry = new ReferenceTelemetry();
        using var discovery = await DiscoveryClient.CreateAsync(new Uri(endpoint), EndpointConfiguration.Create(), telemetry, ct: cancellationToken);
        var endpoints = await discovery.GetEndpointsAsync(default, cancellationToken);
        var selected = endpoints.Memory.ToArray().Single(item => item.SecurityMode == mode && item.SecurityPolicyUri == policyUri);
        await using var application = new ApplicationInstance(telemetry)
        {
            ApplicationName = "TGateway.OpcUa.SecureClient",
            ApplicationType = ApplicationType.Client
        };
        var roleRoot = Path.Combine(directory, "official-client");
        var configuration = await application.Build(Program.SecureClientUri, "urn:TGateway.OpcUa:Interop").AsClient()
            .AddSecurityConfiguration(Program.SecurityIdentifiers(roleRoot, "TGateway.OpcUa.SecureClient"), roleRoot)
            .SetAllowUnencryptedUserNameTokens(mode == MessageSecurityMode.None && OfficialUserNames.Enabled)
            .CreateAsync(cancellationToken);
        if (!await application.CheckApplicationInstanceCertificatesAsync(true, ct: cancellationToken))
        {
            throw new InvalidOperationException("The official high-level client identity could not be loaded.");
        }
        var channelOptions = EndpointConfiguration.Create();
        channelOptions.SecurityTokenLifetime = 10000;
        var configured = new ConfiguredEndpoint(null, selected, channelOptions);
        var identity = OfficialCertificateUsers.Enabled
            ? await OfficialCertificateUsers.CreateAsync(directory, application.CertificateManager!.CertificateProvider, cancellationToken)
            : OfficialUserNames.CreateIdentity();
        var verifySubscriptions = Environment.GetEnvironmentVariable("OPCUA_INTEROP_SESSION_SUBSCRIPTIONS") == "true";
        var factory = verifySubscriptions
            ? new ManagedSessionFactory(telemetry).WithSubscriptionEngine(DefaultSubscriptionEngineFactory.Instance)
            : (ISessionFactory)new DefaultSessionFactory(telemetry);
        await using var session = await factory.CreateAsync(configuration, configured, false, true,
            "OfficialSessionInterop", 60000, identity, default, cancellationToken);
        if (OfficialUserNames.Enabled && session.Identity.TokenType != UserTokenType.UserName)
            throw new InvalidOperationException("The high-level session did not activate the requested username identity.");
        if (OfficialUserNames.Enabled)
            Console.WriteLine("IdentityVerification: UserName; official high-level Session activated exact identity.");
        if (OfficialCertificateUsers.Enabled && session.Identity.TokenType != UserTokenType.Certificate)
            throw new InvalidOperationException("The high-level session did not activate the requested certificate identity.");
        if (OfficialCertificateUsers.Enabled)
            Console.WriteLine("IdentityVerification: Certificate; official high-level Session activated exact identity.");
        var namespaceIndex = session.NamespaceUris.GetIndex(Program.SecureServerUri);
        if (namespaceIndex < 1)
        {
            throw new InvalidOperationException("The high-level session did not load the independent server namespace.");
        }
        var nodeId = new NodeId("Setpoint", checked((ushort)namespaceIndex));
        var value = await session.ReadValueAsync(nodeId, cancellationToken);
        if (value.StatusCode != StatusCodes.Good || value.WrappedValue.GetDouble() != 42.5)
        {
            throw new InvalidOperationException("The high-level session did not read the expected Double value.");
        }
        var alive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        KeepAliveEventHandler onKeepAlive = (_, args) =>
        {
            if (ServiceResult.IsBad(args.Status))
            {
                alive.TrySetException(new ServiceResultException(args.Status!));
            }
            else if (args.CurrentState != ServerState.Running || args.CurrentTime == default)
            {
                alive.TrySetException(new InvalidOperationException("The session keepalive did not contain a running server and timestamp."));
            }
            else
            {
                alive.TrySetResult(true);
            }
        };
        session.KeepAlive += onKeepAlive;
        try
        {
            session.KeepAliveInterval = 1000;
            await alive.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(11), cancellationToken);
            value = await session.ReadValueAsync(nodeId, cancellationToken);
            if (value.StatusCode != StatusCodes.Good || value.WrappedValue.GetDouble() != 42.5)
            {
                throw new InvalidOperationException("The high-level session did not preserve its value after token renewal.");
            }
        }
        finally
        {
            session.KeepAlive -= onKeepAlive;
        }
        if (verifySubscriptions)
            await OfficialHighLevelSubscriptionVerification.VerifyAsync(session, nodeId, cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_SESSION_RECOVERY") == "true")
            await OfficialSessionRecoveryVerification.VerifyAsync(session, nodeId, cancellationToken);
        var closed = await session.CloseAsync(10000, true, cancellationToken);
        if (closed != StatusCodes.Good)
        {
            throw new ServiceResultException(closed);
        }
        if (verifySubscriptions)
        {
            var classicFactory = new ManagedSessionFactory(telemetry).WithSubscriptionEngine(ClassicSubscriptionEngineFactory.Instance);
            await using var classic = await classicFactory.CreateAsync(configuration, configured, false, true,
                "OfficialClassicSessionInterop", 60000, identity, default, cancellationToken);
            var classicNamespace = classic.NamespaceUris.GetIndex(Program.SecureServerUri);
            if (classicNamespace < 1) throw new InvalidOperationException("The official Classic session did not load the independent namespace.");
            await OfficialClassicSubscriptionVerification.VerifyAsync(classic, new NodeId("Setpoint", checked((ushort)classicNamespace)), telemetry, cancellationToken);
            var classicClosed = await classic.CloseAsync(10000, true, cancellationToken);
            if (classicClosed != StatusCodes.Good) throw new ServiceResultException(classicClosed);
        }
        Console.WriteLine($"PASS: frozen high-level Session -> independent server; {policyUri} {mode}, certificate and signature validation, namespace loading, keepalive, renewal, ReadValue and Close.");
    }
}
