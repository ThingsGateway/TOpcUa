using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>
/// 提供独立服务器、独立客户端及自动退出的本机闭环三种入口，使用同一公开协议 API。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 示例仅使用回环地址与显式 None 策略，调用方可通过第二参数指定其它测试端点。
    /// </summary>
    private const string DefaultEndpoint = "opc.tcp://127.0.0.1:48491/quickstart";

    /// <summary>
    /// server 等待 Ctrl+C；client 与 roundtrip 在有限期限内校验结果后退出，失败返回非零状态。
    /// </summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "json-defaults")
            {
                SampleJsonDefaults.Run();
                return 0;
            }
            if (args.Length == 2 && args[0] == "node-metadata-roundtrip")
            {
                using var metadataTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleNodeMetadata.RunAsync(args[1], metadataTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "async-write-roundtrip")
            {
                using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleAsyncValueWrite.RunAsync(args[1], writeTimeout.Token);
                return 0;
            }
            if (args.Length is 4 or 5 && args[0] == "endpoint-options-roundtrip")
            {
                using var endpointTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                await SampleEndpointConfiguration.RunAsync(args[1], args[2], args[3],
                    args.Length == 5 && args[4] == "accept-untrusted", endpointTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "username-none-roundtrip")
            {
                using var userNameTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await SampleEndpointConfiguration.RunUnsecuredAsync(args[1], userNameTimeout.Token);
                return 0;
            }
            if (args.Length is 5 or 6 && args[0] == "wss-reverse-roundtrip")
            {
                using var reverseWebSocketTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleWebSocketReverse.RunAsync(args[1], args[2], args[3], args[4], args.Length == 6 ? args[5] : null, reverseWebSocketTimeout.Token);
                return 0;
            }
            if (args.Length is 2 or 3 && args[0] is "wss-uacp-client" or "wss-json-client" or "wss-openapi-client")
            {
                using var webSocketTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var protocol = args[0] == "wss-uacp-client" ? UaWebSocketProfiles.UacpSubProtocol
                    : args[0] == "wss-json-client" ? UaWebSocketProfiles.UaJsonSubProtocol : UaWebSocketProfiles.OpenApiSubProtocol;
                await SampleWebSocket.RunAsync(args[1], args.Length == 3 ? args[2] : null, protocol, webSocketTimeout.Token);
                return 0;
            }
            if (args.Length is 2 or 3 && args[0] == "webapi-sessionless")
            {
                using var sessionlessTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleHttpsSessionless.RunAsync(args[1], args.Length == 3 ? args[2] : null, sessionlessTimeout.Token);
                return 0;
            }
            if (args.Length is 2 or 3 && args[0] is "https-json-client" or "https-json-session" or "https-json-managed-session")
            {
                using var jsonTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleHttpsJson.RunAsync(args[1], args.Length == 3 ? args[2] : null, jsonTimeout.Token,
                    args[0] == "https-json-session", args[0] == "https-json-managed-session");
                return 0;
            }
            if (args.Length is 2 or 3 && args[0] is "webapi-client" or "webapi-session" or "webapi-managed-session")
            {
                using var webApiTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleHttpsJson.RunAsync(args[1], args.Length == 3 ? args[2] : null, webApiTimeout.Token,
                    args[0] == "webapi-session", args[0] == "webapi-managed-session", UaHttpServiceMapping.WebApi);
                return 0;
            }
            if (args.Length is 5 or 6 && args[0] is "https-certificate-user-session" or "https-enhanced-certificate-user-session"
                or "https-json-certificate-user-session" or "https-json-enhanced-certificate-user-session")
            {
                using var certificateUserTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleHttpsCertificateUser.RunAsync(args[1], args[2], args[3], args[4], args.Length == 6 ? args[5] : null,
                    args[0] is "https-enhanced-certificate-user-session" or "https-json-enhanced-certificate-user-session", certificateUserTimeout.Token,
                    args[0] is "https-json-certificate-user-session" or "https-json-enhanced-certificate-user-session"
                        ? UaServiceMessageEncoding.Json : UaServiceMessageEncoding.Binary);
                return 0;
            }
            if (args.Length is 5 or 6 && args[0] is "https-mutual-session" or "https-enhanced-session" or "https-sign-session" or "https-enhanced-sign-session")
            {
                using var mutualTlsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleHttpsMutualTls.RunAsync(args[1], args[2], args[3], args[4], args.Length == 6 ? args[5] : null,
                    args[0] is "https-enhanced-session" or "https-enhanced-sign-session", mutualTlsTimeout.Token,
                    args[0] is "https-sign-session" or "https-enhanced-sign-session" ? MessageSecurityMode.Sign : MessageSecurityMode.SignAndEncrypt);
                return 0;
            }
            if (args.Length is 2 or 3 && args[0] is "https-client" or "https-session" or "https-managed-session")
            {
                using var httpsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await SampleHttpsBinary.RunAsync(args[1], args.Length == 3 ? args[2] : null, httpsTimeout.Token,
                    args[0] == "https-session", args[0] == "https-managed-session");
                return 0;
            }
            if (args.Length == 2 && args[0] == "namespace-metadata-roundtrip")
            {
                using var namespaceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleNamespaceMetadata.RunAsync(args[1], namespaceTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "node-values-roundtrip")
            {
                using var valuesTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleNodeValues.RunAsync(args[1], valuesTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "alias-names-roundtrip")
            {
                using var aliasTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleAliasNames.RunAsync(args[1], aliasTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "server-model-roundtrip")
            {
                using var modelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleServerModel.RunAsync(args[1], modelTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "diagnostics-roundtrip")
            {
                using var diagnosticTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleServerDiagnostics.RunAsync(args[1], diagnosticTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "owned-programs-roundtrip")
            {
                using var ownedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleOwnedPrograms.RunAsync(args[1], ownedTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "component-programs-roundtrip")
            {
                using var componentTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleComponentPrograms.RunAsync(args[1], componentTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "machine-members-roundtrip")
            {
                using var memberTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleMachineMembers.RunAsync(args[1], memberTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "programs-roundtrip")
            {
                using var programTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SamplePrograms.RunAsync(args[1], programTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "hierarchical-machines-roundtrip")
            {
                using var hierarchyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleHierarchicalStateMachines.RunAsync(args[1], hierarchyTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "state-machines-roundtrip")
            {
                using var machineTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleStateMachines.RunAsync(args[1], machineTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "alarm-effects-roundtrip")
            {
                using var effectsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleAlarmEffects.RunAsync(args[1], effectsTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "alarm-summary-roundtrip")
            {
                using var summaryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleAlarmSummary.RunAsync(args[1], summaryTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "alarm-metrics-roundtrip")
            {
                using var metricsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleAlarmMetrics.RunAsync(args[1], metricsTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "alarm-types-roundtrip")
            {
                using var alarmTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleAlarmTypes.RunAsync(args[1], alarmTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "alarm-groups-roundtrip")
            {
                using var groupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleAlarmGroups.RunAsync(args[1], groupTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "filtered-retain-roundtrip")
            {
                using var filteredTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleFilteredRetain.RunAsync(args[1], filteredTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "conditions-roundtrip")
            {
                using var conditionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleConditions.RunAsync(args[1], conditionTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "external-history-roundtrip")
            {
                using var historyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleExternalHistory.RunAsync(args[1], historyTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "condition-import-roundtrip")
            {
                using var conditionImportTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleConditionImport.RunAsync(args[1], conditionImportTimeout.Token);
                return 0;
            }
            if (args.Length == 4 && args[0] is "durable-write" or "durable-read")
            {
                using var durableTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SampleDurableSubscriptions.RunAsync(args[1], args[2], args[3], args[0] == "durable-read", durableTimeout.Token);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "discover-client")
            {
                using var endpointTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await DiscoverAndRunClientAsync(args[1..], endpointTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "discover-client-roundtrip")
            {
                using var endpointTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await using var server = new UaServer(SampleModel.ApplicationUri);
                SampleModel.Install(server);
                await server.StartAsync(args[1], endpointTimeout.Token);
                await DiscoverAndRunClientAsync(new[] { args[1] }, endpointTimeout.Token);
                return 0;
            }
            if (args.Length == 3 && args[0] == "discovery-roundtrip")
            {
                using var discoveryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SampleDiscoveryRegistration.RunAsync(args[1], args[2], discoveryTimeout.Token);
                return 0;
            }
            if (args.Length == 3 && args[0] == "reverse-roundtrip")
            {
                using var reverseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SampleReverseConnect.RunAsync(args[1], args[2], reverseTimeout.Token);
                return 0;
            }
            if (args.Length == 3 && args[0] == "files-roundtrip")
            {
                using var filesTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SampleFileSystem.RunAsync(args[1], args[2], filesTimeout.Token);
                return 0;
            }
            if ((args.Length == 2 || args.Length == 3) && args[0] == "security-pki")
            {
                var policyName = args.Length == 3 ? args[2] : "Basic256Sha256";
                SampleSecurity.CreateIdentities(args[1], policyName);
                SampleUserCertificate.CreateIdentity(args[1], policyName);
                Console.WriteLine("PASS: explicit sample identities created in the selected directory.");
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] == "authorization-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var authorizationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleAuthorization.RunAsync(args[1], clientSecurity, serverSecurity, authorizationTimeout.Token);
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] == "configuration-reset-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var resetTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SampleConfigurationReset.RunAsync(args[1], clientSecurity, serverSecurity, args[3], resetTimeout.Token);
                return 0;
            }
            if (args.Length == 2 && args[0] == "channel-sessions-roundtrip")
            {
                using var sessionsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleChannelSessions.RunAsync(args[1], sessionsTimeout.Token);
                return 0;
            }
            if (args.Length is 4 or 5 && args[0] == "tcp-sessionless-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var sessionlessTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleTcpSessionless.RunAsync(args[1], clientSecurity, serverSecurity, sessionlessTimeout.Token);
                return 0;
            }
            if (args.Length is 5 or 6 && args[0] == "configuration-file-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 6 ? args[5] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var fileTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                await SampleConfigurationFile.RunAsync(args[1], clientSecurity, serverSecurity, args[4], fileTimeout.Token);
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] == "configuration-audit-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var auditTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                await SampleConfigurationAudit.RunAsync(args[1], clientSecurity, serverSecurity, auditTimeout.Token);
                return 0;
            }
            if (args.Length == 3 && args[0] == "https-group-roundtrip")
            {
                using var httpsGroupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SampleHttpsCertificateGroup.RunAsync(args[1], args[2], httpsGroupTimeout.Token);
                return 0;
            }
            if (args.Length is 4 or 5 && args[0] == "user-token-group-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var userGroupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                await SampleUserTokenGroup.RunAsync(args[1], args[3], clientSecurity, serverSecurity, userGroupTimeout.Token);
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] == "server-configuration-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var configurationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                await SampleServerConfiguration.RunAsync(args[1], clientSecurity, serverSecurity, configurationTimeout.Token);
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] == "user-management-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var userTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SampleUserManagement.RunAsync(args[1], clientSecurity, serverSecurity, userTimeout.Token);
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] == "roles-roundtrip" && args[2] == "SignAndEncrypt")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var clientSecurity = new SampleSecurity(args[3], args[2], false, policyName);
                using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                using var rolesTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await SampleRoles.RunAsync(args[1], clientSecurity, serverSecurity, rolesTimeout.Token);
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] is "secure-server" or "secure-client" or "secure-roundtrip"
                or "username-server" or "username-client" or "username-roundtrip"
                or "certificate-server" or "certificate-client" or "certificate-roundtrip")
            {
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                var userName = args[0].StartsWith("username-", StringComparison.Ordinal);
                var certificateUser = args[0].StartsWith("certificate-", StringComparison.Ordinal);
                var serverMode = args[0] is "secure-server" or "username-server" or "certificate-server";
                using var identity = userName ? new SampleUserName() : null;
                using var certificate = certificateUser ? new SampleUserCertificate(args[3], !serverMode) : null;
                var certificateIdentity = certificate == null ? null : new UaUserCertificateIdentity { Certificate = certificate.Certificate };
                using var security = new SampleSecurity(args[3], args[2], serverMode, policyName);
                if (serverMode)
                    await RunServerAsync(args[1], security, userName, certificate?.Authentication());
                else
                {
                    using var secureTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    if (args[0] is "secure-roundtrip" or "username-roundtrip" or "certificate-roundtrip")
                    {
                        using var serverSecurity = new SampleSecurity(args[3], args[2], true, policyName);
                        using var serverUser = certificateUser ? new SampleUserCertificate(args[3], false) : null;
                        await using var server = serverSecurity.CreateServer(userName ? SampleUserName.Validate : null, serverUser?.Authentication());
                        SampleModel.Install(server);
                        await server.StartAsync(args[1], secureTimeout.Token);
                        await RunClientAsync(args[1], secureTimeout.Token, security, identity?.ClientIdentity, certificateIdentity);
                    }
                    else
                    {
                        await RunClientAsync(args[1], secureTimeout.Token, security, identity?.ClientIdentity, certificateIdentity);
                    }
                }
                return 0;
            }
            var mode = args.Length == 0 ? "roundtrip" : args[0];
            var endpoint = args.Length > 1 ? args[1] : DefaultEndpoint;
            if (args.Length > 2 || mode is not ("server" or "client" or "roundtrip" or "nodeset-roundtrip" or "attributes-roundtrip" or "recovery-roundtrip" or "subscription-methods-roundtrip"))
            {
                Console.Error.WriteLine("User management: user-management-roundtrip <endpoint> SignAndEncrypt <identity-directory> [policy]");
                Console.Error.WriteLine("Server configuration: server-configuration-roundtrip <endpoint> SignAndEncrypt <identity-directory> [policy]");
                Console.Error.WriteLine("User token group: user-token-group-roundtrip <endpoint> SignAndEncrypt <identity-directory> [policy]");
                Console.Error.WriteLine("HTTPS certificate group: https-group-roundtrip <https-endpoint> <identity-directory>");
                Console.Error.WriteLine("Configuration audit: configuration-audit-roundtrip <endpoint> SignAndEncrypt <identity-directory> [policy]");
                Console.Error.WriteLine("TCP sessionless: tcp-sessionless-roundtrip <endpoint> SignAndEncrypt <identity-directory> [policy]");
                Console.Error.WriteLine("Channel sessions: channel-sessions-roundtrip <endpoint>");
                Console.Error.WriteLine("Configuration file: configuration-file-roundtrip <endpoint> SignAndEncrypt <identity-directory> <configuration-file> [policy]");
                Console.Error.WriteLine("Usage: TGateway.OpcUa.QuickStart [server|client|roundtrip|nodeset-roundtrip|attributes-roundtrip|recovery-roundtrip|subscription-methods-roundtrip] [endpoint] | programs-roundtrip|hierarchical-machines-roundtrip|state-machines-roundtrip|conditions-roundtrip|filtered-retain-roundtrip|alarm-groups-roundtrip|alarm-types-roundtrip|alarm-metrics-roundtrip|alarm-summary-roundtrip|alarm-effects-roundtrip <endpoint> | durable-write|durable-read <endpoint> <identity-directory> <checkpoint-file> | files-roundtrip <endpoint> <artifact-parent> | reverse-roundtrip <server-endpoint> <listener-endpoint> | discover-client <discovery-endpoint> [...] | discover-client-roundtrip <endpoint> | discovery-roundtrip <endpoint> <lds-endpoint> | security-pki <new-directory> [policy] | authorization-roundtrip <endpoint> SignAndEncrypt <identity-directory> [policy] | secure-server|secure-client|secure-roundtrip|username-server|username-client|username-roundtrip|certificate-server|certificate-client|certificate-roundtrip <endpoint> <Sign|SignAndEncrypt> <identity-directory> [policy: RSA, ECC CBC, ECC _AesGcm or _ChaChaPoly, RSA_DH_AesGcm or RSA_DH_ChaChaPoly; platform support required]");
                return 2;
            }

            if (mode == "server")
            {
                await RunServerAsync(endpoint);
                return 0;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            if (mode == "recovery-roundtrip")
            {
                await SampleSessionRecovery.RunAsync(endpoint, timeout.Token);
                return 0;
            }
            if (mode == "attributes-roundtrip")
            {
                await SampleNodeAttributes.RunAsync(endpoint, timeout.Token);
                return 0;
            }
            if (mode == "subscription-methods-roundtrip")
            {
                await SampleSubscriptionMethods.RunAsync(endpoint, timeout.Token);
                return 0;
            }
            if (mode == "nodeset-roundtrip")
            {
                await SampleNodeSets.RunAsync(endpoint, timeout.Token);
                return 0;
            }
            if (mode == "roundtrip")
            {
                await using var server = new UaServer(SampleModel.ApplicationUri);
                SampleModel.Install(server);
                await server.StartAsync(endpoint, timeout.Token);
                await RunClientAsync(endpoint, timeout.Token);
            }
            else
            {
                await RunClientAsync(endpoint, timeout.Token);
            }

            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>
    /// 显式发现回环None端点后执行完整客户端示例，不能以选出广告代替真实业务验证。
    /// </summary>
    private static async Task DiscoverAndRunClientAsync(string[] addresses, CancellationToken cancellationToken)
    {
        var selected = await UaEndpointSelector.DiscoverAsync(addresses, new UaEndpointSelectionOptions
        {
            ApplicationUri = SampleModel.ApplicationUri,
            SecurityPolicies = new[] { UaSecurityPolicies.None },
            SecurityModes = new[] { MessageSecurityMode.None }
        }, cancellationToken);
        await RunClientAsync(selected.ConnectUrl.AbsoluteUri, cancellationToken);
        Console.WriteLine($"PASS: selected {selected.ConnectUrl.AbsoluteUri} from {selected.DiscoveryUrl.AbsoluteUri}; policy={selected.Endpoint.SecurityPolicyUri}.");
    }

    /// <summary>
    /// 控制台关闭只取消当前服务器宿主，退出时解除事件并异步释放 Foundation 通道。
    /// </summary>
    private static async Task RunServerAsync(string endpoint, SampleSecurity? security = null, bool userName = false,
        UaUserCertificateAuthentication? certificateAuthentication = null)
    {
        using var stopped = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, args) =>
        {
            args.Cancel = true;
            stopped.Cancel();
        };
        Console.CancelKeyPress += stop;
        try
        {
            await using var server = security?.CreateServer(userName ? SampleUserName.Validate : null, certificateAuthentication) ?? new UaServer(SampleModel.ApplicationUri);
            SampleModel.Install(server);
            await server.StartAsync(endpoint, stopped.Token);
            Console.WriteLine($"Listening: {endpoint}; security={server.Security?.SecurityMode ?? MessageSecurityMode.None}; policy={server.Security?.SecurityPolicyUri ?? UaSecurityPolicies.None}; identity={(userName ? "Anonymous,UserName" : certificateAuthentication != null ? "Anonymous,Certificate" : "Anonymous")}; press Ctrl+C to stop.");
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stopped.Token);
            }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested)
            {
            }
        }
        finally
        {
            Console.CancelKeyPress -= stop;
        }
    }

    /// <summary>
    /// 批量读取、写回、浏览方法参数并执行 Call，所有成功均检查逐操作状态及实际返回值。
    /// </summary>
    private static async Task RunClientAsync(string endpoint, CancellationToken cancellationToken, SampleSecurity? security = null,
        UaUserNameIdentity? userIdentity = null, UaUserCertificateIdentity? certificateIdentity = null)
    {
        await using var client = security?.CreateClient(userIdentity, certificateIdentity) ?? new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        Console.WriteLine($"Session identity: {(userIdentity != null ? "UserName" : certificateIdentity != null ? "Certificate" : "Anonymous")}; credentials are not logged.");
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = SampleModel.SetpointId,
                    AttributeId = UaAttributeIds.Value
                }
            }
        }, cancellationToken);
        RequireGood(read.Results![0].StatusCode);
        if (read.Results[0].Value?.Value is not double before)
        {
            throw new InvalidOperationException("Setpoint did not contain a Double value.");
        }

        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            {
                new WriteValue
                {
                    NodeId = SampleModel.SetpointId,
                    AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(UaVariant.FromDouble(before + 1))
                }
            }
        }, cancellationToken);
        RequireGood(written.Results![0]);
        var verified = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = SampleModel.SetpointId,
                    AttributeId = UaAttributeIds.Value
                }
            }
        }, cancellationToken);
        RequireGood(verified.Results![0].StatusCode);
        if (verified.Results[0].Value?.Value is not double after || after != before + 1)
        {
            throw new InvalidOperationException("Setpoint write/read verification failed.");
        }

        Console.WriteLine($"PASS: Setpoint {before} -> {after}.");
        var browsed = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[]
            {
                new BrowseDescription
                {
                    NodeId = SampleModel.AddId,
                    ReferenceTypeId = UaNodeIds.HasProperty,
                    ResultMask = UaBrowseResultMasks.All
                }
            }
        }, cancellationToken);
        RequireGood(browsed.Results![0].StatusCode);
        Console.WriteLine("Method metadata: " + string.Join(", ", browsed.Results[0].References!.Select(value => value.BrowseName.Name)));
        var called = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[]
            {
                new CallMethodRequest
                {
                    ObjectId = UaNodeIds.ObjectsFolder,
                    MethodId = SampleModel.AddId,
                    InputArguments = new[]
                    {
                        UaVariant.FromInt32(int.MaxValue),
                        UaVariant.FromInt32(1)
                    }
                }
            }
        }, cancellationToken);
        RequireGood(called.Results![0].StatusCode);
        if (called.Results[0].OutputArguments![0].Value is not long sum || sum != (long)int.MaxValue + 1)
        {
            throw new InvalidOperationException("Method result lost Int64 precision.");
        }

        Console.WriteLine($"PASS: Add(Int32.MaxValue, 1) = {sum} (Int64).");
        await VerifyComplexValueAsync(client, cancellationToken);
        await SampleSubscriptions.VerifyAsync(client, after, cancellationToken);
        await SampleEvents.VerifyAsync(client, cancellationToken);
        await SampleModelChanges.VerifyAsync(client, cancellationToken);
    }

    /// <summary>
    /// 从服务器读取 DataType 后发现未知结构，按字段名修改、写回并再次解码，不进行运行时 CLR 代码生成。
    /// </summary>
    private static async Task VerifyComplexValueAsync(UaClient client, CancellationToken cancellationToken)
    {
        var request = new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = SampleModel.MeasurementId,
                    AttributeId = UaAttributeIds.DataType
                },
                new ReadValueId
                {
                    NodeId = SampleModel.MeasurementId,
                    AttributeId = UaAttributeIds.Value
                }
            }
        };
        var read = await client.ReadAsync(request, cancellationToken);
        foreach (var item in read.Results!)
        {
            RequireGood(item.StatusCode);
        }

        using var loader = new UaComplexTypeLoader(client);
        await loader.LoadAsync((UaNodeId)read.Results[0].Value!.Value.Value!, cancellationToken);
        var value = loader.Registry.Decode((UaExtensionObject)read.Results[1].Value!.Value.Value!)
            ?? throw new InvalidOperationException("Runtime model discovery returned no structure.");
        value["Value"] = 25.0;
        value["Label"] = "updated";
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            {
                new WriteValue
                {
                    NodeId = SampleModel.MeasurementId,
                    AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, loader.Registry.Encode(value)))
                }
            }
        }, cancellationToken);
        RequireGood(written.Results![0]);
        var verified = await client.ReadAsync(request, cancellationToken);
        RequireGood(verified.Results![1].StatusCode);
        var result = loader.Registry.Decode((UaExtensionObject)verified.Results[1].Value!.Value.Value!)!;
        if (result["Value"] is not double number || number != 25.0 || result["Label"] is not "updated")
        {
            throw new InvalidOperationException("Runtime structure write/read verification failed.");
        }

        Console.WriteLine("PASS: discovered MeasurementType; Value=25, optional Label=updated.");
    }

    /// <summary>
    /// 示例逐项拒绝非 Good 结果，服务层成功不代表每个读写或方法操作成功。
    /// </summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good)
        {
            throw new UaException(status, "Sample operation did not complete with Good status.");
        }
    }
}
