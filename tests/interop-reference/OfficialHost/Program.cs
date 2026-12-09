using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using Opc.Ua.Bindings;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 以冻结官方库提供独立客户端与服务器进程，双方互操作均不调用新库的任何代码。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 两个独立进程共同约定的安全客户端 URI，与签发的 SAN 保持完全一致。
    /// </summary>
    internal const string SecureClientUri = "urn:TGateway.OpcUa:SecureClient";

    /// <summary>
    /// 安全服务器 URI 同时用于显式证书、监听配置和会话端点。
    /// </summary>
    internal const string SecureServerUri = "urn:TGateway.OpcUa:SecureServer";

    /// <summary>
    /// QuickStart 业务模型的命名空间和节点身份，在独立进程之间以协议数据约定。
    /// </summary>
    private static readonly NodeId SetpointId = new("Setpoint", 1);

    /// <summary>
    /// 输入为两个 Int32、输出为 Int64 的业务方法。
    /// </summary>
    private static readonly NodeId AddId = new("Add", 1);

    /// <summary>
    /// 用于同批错误隔离的未知业务节点，不与标准数字编号混用。
    /// </summary>
    private static readonly NodeId UnknownId = new("Unknown", 1);

    /// <summary>
    /// 所有验证有总期限，异常输出英文诊断并返回非零状态，不将协议拒绝算作成功。
    /// </summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "security-pki")
            {
                await CreateSecurityIdentitiesAsync(args[1]);
                return 0;
            }
            if (args.Length == 3 && args[0] == "unsecured-session-client")
            {
                VerifyAssembly(typeof(BinaryEncoder).Assembly.Location, "Opc.Ua.Types");
                VerifyAssembly(typeof(DiscoveryClient).Assembly.Location, "Opc.Ua.Core");
                VerifyAssembly(typeof(Opc.Ua.Client.DefaultSessionFactory).Assembly.Location, "Opc.Ua.Client");
                using var unsecuredTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
                await OfficialSessionClient.RunAsync(args[1], MessageSecurityMode.None, args[2], unsecuredTimeout.Token, SecurityPolicies.None);
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] is "secure-server" or "secure-client" or "session-client")
            {
                var mode = ParseSecurityMode(args[2]);
                var policyUri = ParseSecurityPolicy(args.Length == 5 ? args[4] : "Basic256Sha256");
                VerifyAssembly(typeof(BinaryEncoder).Assembly.Location, "Opc.Ua.Types");
                VerifyAssembly(typeof(DiscoveryClient).Assembly.Location, "Opc.Ua.Core");
                using var secureTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
                if (args[0] == "secure-server")
                    await OfficialServer.RunAsync(args[1], Path.Combine(args[3], "official-server"), secureTimeout.Token, mode, policyUri);
                else if (args[0] == "session-client")
                {
                    VerifyAssembly(typeof(Opc.Ua.Client.DefaultSessionFactory).Assembly.Location, "Opc.Ua.Client");
                    await OfficialSessionClient.RunAsync(args[1], mode, args[3], secureTimeout.Token, policyUri);
                }
                else
                {
                    await VerifyClientAsync(args[1], secureTimeout.Token, mode, args[3], policyUri);
                    Console.WriteLine($"PASS: frozen official client -> independent server; {policyUri} {mode}, explicit trust, session signatures, read/write, Call and renewal.");
                }
                return 0;
            }
            if (args.Length != 1 && (args.Length != 3 || args[0] != "server"))
            {
                throw new ArgumentException("Usage: OfficialHost <endpoint> | server <endpoint> <pki-directory>");
            }

            VerifyAssembly(typeof(BinaryEncoder).Assembly.Location, "Opc.Ua.Types");
            VerifyAssembly(typeof(DiscoveryClient).Assembly.Location, "Opc.Ua.Core");
            if (args.Length == 3)
            {
                VerifyAssembly(typeof(StandardServer).Assembly.Location, "Opc.Ua.Server");
                VerifyAssembly(typeof(ApplicationInstance).Assembly.Location, "Opc.Ua.Configuration");
                VerifyAssembly(typeof(Opc.Ua.Schema.UaSchemaFormat).Assembly.Location, "Opc.Ua.Core.Schema");
                using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(75));
                await OfficialServer.RunAsync(args[1], args[2], lifetime.Token);
                return 0;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await VerifyClientAsync(args[0], timeout.Token);
            Console.WriteLine("PASS: frozen official TCP client -> independent server; discovery, session, read/write, metadata, Call and per-item errors.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            Console.Error.WriteLine(exception.StackTrace);
            return 1;
        }
    }

    /// <summary>
    /// 核对实际加载的各层官方程序集与本任务隔离编译产物完全一致。
    /// </summary>
    private static void VerifyAssembly(string loaded, string name)
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Reference output paths are not configured.");
        var expected = Path.GetFullPath(Path.Combine(artifacts, "..", "reference", "bin", name, "Release", "net10.0", name + ".dll"));
        using var original = File.OpenRead(expected);
        using var actual = File.OpenRead(loaded);
        var hash = SHA256.HashData(actual);
        if (!hash.AsSpan().SequenceEqual(SHA256.HashData(original)))
        {
            throw new InvalidOperationException("The loaded official assembly does not match the frozen source build.");
        }

        Console.WriteLine($"Reference: {name}; SHA256={Convert.ToHexString(hash)}");
    }

    /// <summary>
    /// 直接使用官方传输服务请求，观察线上结果；服务句柄与认证状态由当前独立客户端拥有。
    /// </summary>
    private static async Task VerifyClientAsync(string endpoint, CancellationToken cancellationToken,
        MessageSecurityMode securityMode = MessageSecurityMode.None, string? pkiRoot = null, string policyUri = SecurityPolicies.Basic256Sha256)
    {
        var telemetry = new ReferenceTelemetry();
        using var discovery = await DiscoveryClient.CreateAsync(new Uri(endpoint), EndpointConfiguration.Create(), telemetry, ct: cancellationToken);
        var endpoints = await discovery.GetEndpointsAsync(default, cancellationToken);
        var selected = endpoints.Memory.ToArray().First(item => item.SecurityMode == securityMode
            && item.SecurityPolicyUri == (securityMode == MessageSecurityMode.None ? SecurityPolicies.None : policyUri));
        var requestedToken = OfficialCertificateUsers.Enabled ? UserTokenType.Certificate : OfficialUserNames.Enabled ? UserTokenType.UserName : UserTokenType.Anonymous;
        var policy = selected.UserIdentityTokens.Memory.ToArray().First(item => item.TokenType == requestedToken);
        var channel = discovery.TransportChannel;
        await using var application = securityMode == MessageSecurityMode.None ? null : new ApplicationInstance(telemetry)
        {
            ApplicationName = "TGateway.OpcUa.SecureClient",
            ApplicationType = ApplicationType.Client
        };
        using var localCertificate = pkiRoot == null ? null : new OfficialCertificate(File.ReadAllBytes(Path.Combine(pkiRoot, "client.pfx")),
            (string?)null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        using var serverCertificate = pkiRoot == null ? null : new OfficialCertificate(File.ReadAllBytes(Path.Combine(pkiRoot, "server.der")));
        using var secureChannel = securityMode == MessageSecurityMode.None ? null : new TcpTransportChannel(telemetry);
        if (application != null)
        {
            var roleRoot = Path.Combine(pkiRoot!, "official-client");
            var configuration = await application.Build(SecureClientUri, "urn:TGateway.OpcUa:Interop").AsClient()
                .AddSecurityConfiguration(SecurityIdentifiers(roleRoot, "TGateway.OpcUa.SecureClient"), roleRoot)
                .CreateAsync(cancellationToken);
            var endpointConfiguration = EndpointConfiguration.Create();
            endpointConfiguration.SecurityTokenLifetime = 10000;
            if (!selected.ServerCertificate.Memory.Span.SequenceEqual(serverCertificate!.RawData))
                throw new InvalidOperationException("The discovered server identity does not match the explicitly selected certificate.");
            await secureChannel!.OpenAsync(new Uri(endpoint), new TransportChannelSettings
            {
                Description = selected,
                Configuration = endpointConfiguration,
                ClientCertificate = localCertificate,
                ServerCertificate = serverCertificate,
                CertificateValidator = configuration.CertificateManager,
                Factory = EncodeableFactory.Create()
            }, cancellationToken);
            channel = secureChannel;
        }
        uint handle = 0;
        var token = default(NodeId);
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var created = (CreateSessionResponse)await channel.SendRequestAsync(new CreateSessionRequest
        {
            RequestHeader = Header(token, ref handle),
            ClientDescription = new ApplicationDescription
            {
                ApplicationUri = securityMode == MessageSecurityMode.None ? "urn:TGateway.OpcUa:OfficialInterop" : SecureClientUri,
                ProductUri = "urn:TGateway.OpcUa:OfficialInterop",
                ApplicationName = new LocalizedText("OfficialInterop"),
                ApplicationType = ApplicationType.Client
            },
            EndpointUrl = endpoint,
            SessionName = "OfficialInterop",
            ClientNonce = ByteString.Create(clientNonce),
            ClientCertificate = localCertificate == null ? default : ByteString.Create(localCertificate.RawData),
            RequestedSessionTimeout = 60000,
            MaxResponseMessageSize = 16 * 1024 * 1024
        }, cancellationToken);
        RequireGood(created.ResponseHeader.ServiceResult);
        var clientSignature = new SignatureData();
        if (localCertificate != null)
        {
            var pss = policyUri == SecurityPolicies.Aes256_Sha256_RsaPss;
            var signatureUri = pss ? SecurityAlgorithms.RsaPssSha256 : SecurityAlgorithms.RsaSha256;
            var signaturePadding = pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;
            using var peer = serverCertificate!.AsX509Certificate2();
            using var publicKey = peer.GetRSAPublicKey()!;
            if (created.ServerSignature.Algorithm != signatureUri
                || !publicKey.VerifyData(localCertificate.RawData.Concat(clientNonce).ToArray(), created.ServerSignature.Signature.Memory.Span,
                    HashAlgorithmName.SHA256, signaturePadding))
                throw new InvalidOperationException("The independent server application signature is invalid.");
            using var local = localCertificate.AsX509Certificate2();
            using var privateKey = local.GetRSAPrivateKey()!;
            clientSignature = new SignatureData { Algorithm = signatureUri,
                Signature = ByteString.Create(privateKey.SignData(created.ServerCertificate.Memory.ToArray().Concat(created.ServerNonce.Memory.ToArray()).ToArray(),
                    HashAlgorithmName.SHA256, signaturePadding)) };
        }
        token = created.AuthenticationToken;
        var certificateIdentity = OfficialCertificateUsers.Enabled
            ? await OfficialCertificateUsers.CreateAsync(pkiRoot!, application!.CertificateManager!.CertificateProvider, cancellationToken) : null;
        var (userToken, userSignature) = await CreateUserProofAsync(certificateIdentity, policy, serverCertificate,
            created.ServerCertificate, created.ServerNonce, securityMode == MessageSecurityMode.None ? SecurityPolicies.None : policyUri,
            channel.MessageContext, cancellationToken);
        var activated = await channel.SendRequestAsync(new ActivateSessionRequest
        {
            RequestHeader = Header(token, ref handle),
            ClientSignature = clientSignature,
            UserIdentityToken = userToken,
            UserTokenSignature = userSignature
        }, cancellationToken);
        RequireGood(activated.ResponseHeader.ServiceResult);
        if (securityMode != MessageSecurityMode.None)
            await Task.Delay(TimeSpan.FromSeconds(11), cancellationToken);
        var read = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(token, ref handle),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId { NodeId = SetpointId, AttributeId = Attributes.Value },
                new ReadValueId { NodeId = UnknownId, AttributeId = Attributes.Value }
            }
        }, cancellationToken);
        RequireGood(read.ResponseHeader.ServiceResult);
        RequireGood(read.Results[0].StatusCode);
        if (read.Results.Count != 2 || read.Results[0].WrappedValue.GetDouble() != 42.5 || read.Results[1].StatusCode != StatusCodes.BadNodeIdUnknown)
        {
            throw new InvalidOperationException("Official Read did not preserve values and per-item errors.");
        }

        var written = (WriteResponse)await channel.SendRequestAsync(new WriteRequest
        {
            RequestHeader = Header(token, ref handle),
            NodesToWrite = new[]
            {
                new WriteValue { NodeId = SetpointId, AttributeId = Attributes.Value, Value = new DataValue(Variant.From(44.5)) }
            }
        }, cancellationToken);
        RequireGood(written.ResponseHeader.ServiceResult);
        RequireGood(written.Results[0]);
        var after = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(token, ref handle),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = SetpointId, AttributeId = Attributes.Value } }
        }, cancellationToken);
        RequireGood(after.Results[0].StatusCode);
        if (after.Results[0].WrappedValue.GetDouble() != 44.5)
        {
            throw new InvalidOperationException("Official Write did not update the independently read value.");
        }

        var browsed = (BrowseResponse)await channel.SendRequestAsync(new BrowseRequest
        {
            RequestHeader = Header(token, ref handle),
            NodesToBrowse = new[]
            {
                new BrowseDescription { NodeId = AddId, ReferenceTypeId = ReferenceTypeIds.HasProperty, ResultMask = (uint)BrowseResultMask.All }
            }
        }, cancellationToken);
        RequireGood(browsed.Results[0].StatusCode);
        if (!browsed.Results[0].References.Memory.ToArray().Select(item => item.BrowseName.Name).OrderBy(item => item, StringComparer.Ordinal)
            .SequenceEqual(new[] { "InputArguments", "OutputArguments" }))
        {
            throw new InvalidOperationException("Official Browse did not discover method argument metadata.");
        }

        var called = (CallResponse)await channel.SendRequestAsync(new CallRequest
        {
            RequestHeader = Header(token, ref handle),
            MethodsToCall = new[]
            {
                new CallMethodRequest
                {
                    ObjectId = ObjectIds.ObjectsFolder,
                    MethodId = AddId,
                    InputArguments = new[] { Variant.From(int.MaxValue), Variant.From(1) }
                }
            }
        }, cancellationToken);
        RequireGood(called.Results[0].StatusCode);
        if (called.Results[0].OutputArguments.Count != 1 || called.Results[0].OutputArguments[0].GetInt64() != (long)int.MaxValue + 1)
        {
            throw new InvalidOperationException("Official Call did not preserve the Int64 result.");
        }

        await OfficialSubscriptionVerification.VerifyAsync(channel, token, SetpointId, cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_NODE_MANAGEMENT_SERVICES") == "true")
            await OfficialNodeManagementVerification.VerifyAsync(channel, token, SetpointId, cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_QUERY_SERVICES") == "true")
            await OfficialQueryServiceVerification.VerifyAsync(channel, token, SetpointId, cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_EVENT_SERVICES") == "true")
            await OfficialEventVerification.VerifyAsync(channel, token, new NodeId("RaiseEvent", SetpointId.NamespaceIndex), cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_HISTORY_SERVICES") == "true")
        {
            await OfficialHistoryVerification.VerifyAsync(channel, token, new NodeId("History", SetpointId.NamespaceIndex), cancellationToken);
            await OfficialAggregateVerification.VerifyAsync(channel, token, SetpointId.NamespaceIndex, cancellationToken);
        }
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_SUBSCRIPTION_TRANSFER") == "true")
            await OfficialSubscriptionTransferVerification.VerifyAsync(channel, token, SetpointId, selected,
                localCertificate!, serverCertificate!, SecureClientUri,
                (nonce, ct) => CreateUserProofAsync(certificateIdentity, policy, serverCertificate, selected.ServerCertificate,
                    nonce, policyUri, channel.MessageContext, ct), requestedToken != UserTokenType.Anonymous, cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_SESSION_RECOVERY") == "true"
            && securityMode == MessageSecurityMode.Sign && requestedToken == UserTokenType.Anonymous)
            await OfficialSessionLifecycle.VerifyAnonymousSignRefusalAsync(channel, token, ((ActivateSessionResponse)activated).ServerNonce,
                selected, localCertificate!, serverCertificate!, application!.CertificateManager!, cancellationToken);
        var closed = await channel.SendRequestAsync(new CloseSessionRequest
        {
            RequestHeader = Header(token, ref handle),
            DeleteSubscriptions = true
        }, cancellationToken);
        RequireGood(closed.ResponseHeader.ServiceResult);
        await OfficialSessionLifecycle.VerifyAsync(channel, endpoint, policy.PolicyId, localCertificate, serverCertificate,
            securityMode == MessageSecurityMode.None ? SecurityPolicies.None : policyUri, cancellationToken, certificateIdentity);
        await channel.CloseAsync(cancellationToken);
    }

    /// <summary>首次激活与转移目标分别按当前Session挑战构造用户证明，不重放其它Session的加密或签名。</summary>
    private static async Task<(ExtensionObject Token, SignatureData Signature)> CreateUserProofAsync(UserIdentity? certificateIdentity,
        UserTokenPolicy policy, OfficialCertificate? serverCertificate, ByteString serverCertificateBytes, ByteString nonce,
        string policyUri, IServiceMessageContext context, CancellationToken cancellationToken)
    {
        if (certificateIdentity != null)
            return await OfficialCertificateUsers.EncodeAsync(certificateIdentity, policy, serverCertificateBytes, nonce, policyUri, cancellationToken);
        return (await OfficialUserNames.EncodeAsync(policy, serverCertificate, nonce, policyUri, context, cancellationToken), new SignatureData());
    }

    /// <summary>
    /// 两个原始运行模式必须精确命名，不把未知值自动解释为弱安全模式。
    /// </summary>
    private static MessageSecurityMode ParseSecurityMode(string mode)
    {
        return mode switch
        {
            "Sign" => MessageSecurityMode.Sign,
            "SignAndEncrypt" => MessageSecurityMode.SignAndEncrypt,
            _ => throw new ArgumentException("Expected Sign or SignAndEncrypt.", nameof(mode))
        };
    }

    /// <summary>
    /// 明确映射官方已有策略，客户端、服务器及高层 Session 选择同一身份，未知名称不能降级。
    /// </summary>
    private static string ParseSecurityPolicy(string name)
    {
        return name switch
        {
            "Basic256Sha256" => SecurityPolicies.Basic256Sha256,
            "Aes128_Sha256_RsaOaep" => SecurityPolicies.Aes128_Sha256_RsaOaep,
            "Aes256_Sha256_RsaPss" => SecurityPolicies.Aes256_Sha256_RsaPss,
            _ => throw new ArgumentException("Expected an implemented RSA security policy name.", nameof(name))
        };
    }

    /// <summary>
    /// 官方配置从当前任务独占目录加载私钥，不注册系统证书或使用自动信任回调。
    /// </summary>
    internal static ArrayOf<CertificateIdentifier> SecurityIdentifiers(string roleRoot, string applicationName)
    {
        return new[] { new CertificateIdentifier { StoreType = CertificateStoreType.Directory,
            StorePath = Path.Combine(roleRoot, "own"), SubjectName = "CN=" + applicationName + ", DC=localhost",
            CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType } };
    }

    /// <summary>
    /// 独立 BCL 签发两份真实自签应用身份，并分别安装任务专用私钥及精确对端信任。
    /// </summary>
    private static async Task CreateSecurityIdentitiesAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var telemetry = new ReferenceTelemetry();
        foreach (var role in new[] { "client", "server" })
        {
            using var key = RSA.Create(2048);
            var name = role == "client" ? "TGateway.OpcUa.SecureClient" : "TGateway.OpcUa.SecureServer";
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=" + name + ", DC=localhost", key,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation
                | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DataEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
            {
                new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")
            }, false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddUri(new Uri(role == "client" ? SecureClientUri : SecureServerUri));
            san.AddDnsName("localhost");
            san.AddDnsName(Environment.MachineName);
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
            var pfx = certificate.Export(X509ContentType.Pkcs12);
            File.WriteAllBytes(Path.Combine(directory, role + ".pfx"), pfx);
            File.WriteAllBytes(Path.Combine(directory, role + ".der"), certificate.RawData);
            using var identity = new OfficialCertificate(pfx, (string?)null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            using var own = new DirectoryCertificateStore(telemetry);
            own.Open(Path.Combine(directory, "official-" + role, "own"));
            await own.AddAsync(identity);
        }
        foreach (var role in new[] { "client", "server" })
        {
            using var peer = new OfficialCertificate(File.ReadAllBytes(Path.Combine(directory, role == "client" ? "server.der" : "client.der")));
            using var trusted = new DirectoryCertificateStore(telemetry);
            trusted.Open(Path.Combine(directory, "official-" + role, "trusted"));
            await trusted.AddAsync(peer);
        }
        await OfficialCertificateUsers.CreateIdentityAsync(directory, telemetry);
        Console.WriteLine("PASS: isolated explicit application and user identities and peer trust stores created.");
    }

    /// <summary>
    /// 每个真实服务取得递增且独占的句柄，不修改此前已提交请求的认证或关联状态。
    /// </summary>
    private static RequestHeader Header(NodeId token, ref uint handle)
    {
        return new RequestHeader
        {
            AuthenticationToken = token,
            Timestamp = DateTimeUtc.Now,
            RequestHandle = ++handle,
            TimeoutHint = 10000
        };
    }

    /// <summary>
    /// 同时拒绝 Bad 与 Uncertain，不把服务级成功代替具体操作结果。
    /// </summary>
    private static void RequireGood(StatusCode status)
    {
        if (status != StatusCodes.Good)
        {
            throw new ServiceResultException(status);
        }
    }
}
