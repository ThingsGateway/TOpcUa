using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;
using TOpcUa.QuickStart;

namespace TOpcUa.InteropIndependent;

/// <summary>
/// 只引用新驱动，通过真实 TCP 检查冻结官方服务器的基础服务、方法与线上复杂类型。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 模型 URI 是两个独立进程之间的公开约定，业务索引必须从 NamespaceArray 读取。
    /// </summary>
    private const string ModelNamespace = "urn:TOpcUa:ReferenceModel";

    /// <summary>
    /// 普通入口选择 None，安全入口通过显式证书目录和模式建立独立连接。
    /// </summary>
    private const string NonePolicy = "http://opcfoundation.org/UA/SecurityPolicy#None";

    /// <summary>
    /// ExtensionObject 的标准 Binary 正文标记，断言具名使用以免与业务数值混淆。
    /// </summary>
    private const byte BinaryExtensionEncoding = 1;

    /// <summary>
    /// 当前三个 RSA/SHA256 策略的通道挑战均为三十二字节，外部宿主不访问产品内部实现。
    /// </summary>
    private const int RsaSha256NonceLength = 32;

    /// <summary>
    /// 身份维度由本批运行器固定，普通互通继续保留匿名默认值。
    /// </summary>
    private static bool UseUserName => Environment.GetEnvironmentVariable("OPCUA_INTEROP_IDENTITY") == "UserName";

    /// <summary>
    /// 证书用户与应用身份分别加载和验证，不由安全通道认证推导账户许可。
    /// </summary>
    private static bool UseCertificate => Environment.GetEnvironmentVariable("OPCUA_INTEROP_IDENTITY") == "Certificate";

    /// <summary>恢复是显式请求的独立验收范围，基础互通不能凭普通会话成功冒充已经恢复。</summary>
    private static bool VerifySessionRecovery => Environment.GetEnvironmentVariable("OPCUA_INTEROP_SESSION_RECOVERY") == "true";

    /// <summary>跨Session转移必须显式启用，并通过完整所有权、缓存和后继数据检查。</summary>
    private static bool VerifySubscriptionTransfer => Environment.GetEnvironmentVariable("OPCUA_INTEROP_SUBSCRIPTION_TRANSFER") == "true";

    /// <summary>事件场景显式增加官方事件源，基础浏览合同同步核对完整节点集合。</summary>
    private static bool VerifyEventServices => Environment.GetEnvironmentVariable("OPCUA_INTEROP_EVENT_SERVICES") == "true";

    /// <summary>历史数据、计算和事件均为显式专项，普通读写通过不能扩大为历史协议已验证。</summary>
    private static bool VerifyHistoryServices => Environment.GetEnvironmentVariable("OPCUA_INTEROP_HISTORY_SERVICES") == "true";

    /// <summary>
    /// 与官方进程分别声明的精确验收密码，包含多字节字符且超过新版封装切换边界。
    /// </summary>
    private static ReadOnlySpan<byte> InteropPassword => "protocol-verification-0123456789-ABCDEFGHIJKLMNOPQRSTUVWXYZ-中文-password-65-boundary"u8;

    /// <summary>
    /// 验收有独立总期限，任何服务或逐项结果不符均以非零退出码保留完整诊断。
    /// </summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "unsecured-username-server")
            {
                VerifyAssembly();
                using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(75));
                await using var server = new UaServer("urn:TOpcUa:SecureServer")
                {
                    AllowAnonymous = false,
                    AllowUnsecuredUserName = true,
                    UserNameValidator = ValidateUserName
                };
                SampleModel.Install(server);
                await server.StartAsync(args[1], lifetime.Token);
                Console.WriteLine($"Listening: {args[1]}; security=None; identity=UserName.");
                await Console.In.ReadLineAsync(lifetime.Token);
                return 0;
            }
            if ((args.Length == 4 || args.Length == 5) && args[0] is "secure-server" or "secure-client")
            {
                VerifyAssembly();
                var policyName = args.Length == 5 ? args[4] : "Basic256Sha256";
                using var security = new SampleSecurity(args[3], args[2], args[0] == "secure-server", policyName);
                using var certificate = UseCertificate ? new SampleUserCertificate(args[3], args[0] != "secure-server") : null;
                using var secureTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                if (args[0] == "secure-server")
                {
                    var authentication = certificate == null ? null : new UaUserCertificateAuthentication
                    {
                        CertificateValidator = certificate.Validator,
                        Validator = leaf =>
                        {
                            var accepted = leaf.RawDataMemory.Span.SequenceEqual(certificate.Certificate.RawDataMemory.Span);
                            if (accepted)
                                Console.WriteLine("IdentityVerification: Certificate; independent server validated exact user certificate.");
                            return accepted;
                        }
                    };
                    using var history = VerifyHistoryServices ? new UaMemoryHistoryStore() : null;
                    await using var server = security.CreateServer(UseUserName ? ValidateUserName : null, authentication, historyStore: history);
                    SampleModel.Install(server);
                    if (VerifyHistoryServices) IndependentHistoryModel.Install(server);
                    await server.StartAsync(args[1], secureTimeout.Token);
                    Console.WriteLine($"Listening: {args[1]}; security={server.Security!.SecurityMode}; policy={policyName}; identity={(UseCertificate ? "Anonymous,Certificate" : UseUserName ? "Anonymous,UserName" : "Anonymous")}.");
                    await Console.In.ReadLineAsync(secureTimeout.Token);
                }
                else
                {
                    if (UseCertificate)
                    {
                        using var incorrectUser = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(args[3], "client.pfx"), null,
                            X509KeyStorageFlags.EphemeralKeySet);
                        await VerifyRejectedCertificateAsync(args[1], security, incorrectUser, secureTimeout.Token);
                    }
                    await VerifyClientAsync(args[1], secureTimeout.Token, security,
                        certificate == null ? null : new UaUserCertificateIdentity { Certificate = certificate.Certificate });
                    Console.WriteLine($"PASS: independent client -> frozen official server; {policyName} {args[2]}, explicit trust, session signatures, renewal and complete model checks.");
                }
                return 0;
            }
            if (args.Length != 1)
            {
                throw new ArgumentException("Usage: IndependentHost opc.tcp://host:port/path");
            }

            VerifyAssembly();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await VerifyClientAsync(args[0], timeout.Token);
            Console.WriteLine("PASS: independent TCP client -> frozen official server; discovery, session, namespace, browse, mixed read/write, ranges, methods, runtime complex types and close.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>
    /// JIT 核对实际加载库，原生进程核对自身 EXE，拒绝旧输出或参考包替换的新实现。
    /// </summary>
    private static void VerifyAssembly()
    {
#if UA_INTEROP_NATIVE
        var expected = Environment.GetEnvironmentVariable("OPCUA_INTEROP_EXECUTABLE_SHA256")
            ?? throw new InvalidOperationException("The native executable identity is not configured.");
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("The native process path is unavailable.");
        if (RuntimeFeature.IsDynamicCodeSupported || RuntimeFeature.IsDynamicCodeCompiled)
        {
            throw new InvalidOperationException("Native interoperation must execute without dynamic-code support or compilation.");
        }

        Console.WriteLine("NativeAOT: dynamic-code-supported=False; dynamic-code-compiled=False.");
#else
        var expected = Environment.GetEnvironmentVariable("OPCUA_INTEROP_CANDIDATE_SHA256")
            ?? throw new InvalidOperationException("The candidate assembly identity is not configured.");
        var path = typeof(UaClient).Assembly.Location;
#endif
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The loaded independent binary does not match the completed build.");
        }

        Console.WriteLine($"Candidate: {Path.GetFileName(path)}; SHA256={actual}");
    }

    /// <summary>
    /// 独立核对服务端实际解密得到的用户名及完整密码，不记录秘密字节。
    /// </summary>
    private static bool ValidateUserName(string name, ReadOnlySpan<byte> password)
    {
        var accepted = name == "interop-operator" && password.SequenceEqual(InteropPassword);
        if (accepted)
            Console.WriteLine("IdentityVerification: UserName; independent server validated exact credentials.");
        return accepted;
    }

    /// <summary>
    /// 用合法受信应用身份签署错误用户叶，证明服务器的独立用户信任实际拒绝，再由后继真实用户恢复业务。
    /// </summary>
    private static async Task VerifyRejectedCertificateAsync(string endpoint, SampleSecurity security, X509Certificate2 certificate,
        CancellationToken cancellationToken)
    {
        await using var rejected = security.CreateClient(certificateIdentity: new UaUserCertificateIdentity { Certificate = certificate });
        await rejected.ConnectAsync(endpoint, cancellationToken);
        uint actual = UaStatusCodes.Good;
        try
        {
            await rejected.OpenSessionAsync(cancellationToken);
        }
        catch (UaException exception)
        {
            actual = exception.StatusCode;
        }
        if (actual != UaStatusCodes.BadIdentityTokenRejected || !rejected.AuthenticationToken.IsNull)
            throw new InvalidOperationException("The official server did not reject the incorrect user certificate and clear authentication.");
        Console.WriteLine("IdentityNegativeVerification: Certificate/untrusted-user; passed.");
    }

    /// <summary>
    /// 在标准节点和自定义模型之间验证类型、权限与逐项错误，失败项后仍须成功读取已提交结果。
    /// </summary>
    private static async Task VerifyClientAsync(string endpoint, CancellationToken cancellationToken, SampleSecurity? security = null,
        UaUserCertificateIdentity? certificateIdentity = null)
    {
        if (UseUserName)
            await VerifyRejectedCredentialsAsync(endpoint, security!, cancellationToken);
        await using var client = security?.CreateClient(UseUserName
            ? new UaUserNameIdentity { UserName = "interop-operator", PasswordUtf8 = InteropPassword.ToArray() } : null, certificateIdentity)
            ?? new UaClient
            {
                AllowUnsecuredUserName = UseUserName,
                UserIdentity = UseUserName ? new UaUserNameIdentity { UserName = "interop-operator", PasswordUtf8 = InteropPassword.ToArray() } : null
            };
        await client.ConnectAsync(endpoint, cancellationToken);
        var discovery = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = endpoint }, cancellationToken);
        RequireGood(discovery.ResponseHeader!.ServiceResult);
        var selected = discovery.Endpoints!.Single(item => item.SecurityMode == (client.Security?.SecurityMode ?? MessageSecurityMode.None)
            && item.SecurityPolicyUri == (client.Security?.SecurityPolicyUri ?? NonePolicy));
        if (!selected.UserIdentityTokens!.Any(item => item.TokenType == UserTokenType.Anonymous))
        {
            throw new InvalidOperationException("The official endpoint did not advertise the expected anonymous identity.");
        }

        await client.OpenSessionAsync(cancellationToken);
        if (UseUserName)
            Console.WriteLine("IdentityVerification: UserName; independent client activated explicit credentials.");
        if (UseCertificate)
            Console.WriteLine("IdentityVerification: Certificate; independent client activated exact user certificate.");
        if (security != null)
        {
            await client.OpenSecureChannelAsync(new OpenSecureChannelRequest
            {
                RequestType = SecurityTokenRequestType.Renew,
                SecurityMode = client.Security!.SecurityMode,
                ClientNonce = RandomNumberGenerator.GetBytes(RsaSha256NonceLength),
                RequestedLifetime = 10000
            }, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(8), cancellationToken);
        }
        var namespaces = await ReadAsync(client, new[] { UaNodeIds.NamespaceArray }, cancellationToken);
        RequireGood(namespaces[0].StatusCode);
        if (namespaces[0].Value?.Value is not string[] uris)
        {
            throw new InvalidOperationException("NamespaceArray was not a String array.");
        }

        var index = Array.IndexOf(uris, ModelNamespace);
        if (index <= 0 || index > ushort.MaxValue || Array.LastIndexOf(uris, ModelNamespace) != index)
        {
            throw new InvalidOperationException("The official model namespace was absent, ambiguous or invalid.");
        }

        var namespaceIndex = checked((ushort)index);
        var setpoint = new UaNodeId("Setpoint", namespaceIndex);
        var counter = new UaNodeId("ReadOnlyCounter", namespaceIndex);
        var array = new UaNodeId("Array", namespaceIndex);
        var unknown = new UaNodeId("Unknown", namespaceIndex);
        var values = await ReadAsync(client, new[] { setpoint, unknown, counter, array }, cancellationToken);
        RequireGood(values[0].StatusCode);
        RequireStatus(values[1].StatusCode, UaStatusCodes.BadNodeIdUnknown);
        RequireGood(values[2].StatusCode);
        RequireGood(values[3].StatusCode);
        if (values[0].Value?.Value is not double before || before != 42.5
            || values[2].Value?.Value is not ulong maximum || maximum != ulong.MaxValue
            || values[3].Value?.Value is not int[] initial || !initial.SequenceEqual(new[] { 10, 20, 30, 40 })
            || !values[0].SourceTimestamp.HasValue || !values[0].ServerTimestamp.HasValue)
        {
            throw new InvalidOperationException("Official Read lost a scalar type, array value or requested timestamp.");
        }

        var expectedNodes = new[]
        {
            setpoint, counter, array, new UaNodeId("Calculator", namespaceIndex), new UaNodeId("Complex", namespaceIndex)
        };
        if (VerifyEventServices) expectedNodes = expectedNodes.Append(new UaNodeId("EventSource", namespaceIndex)).ToArray();
        if (VerifyHistoryServices) expectedNodes = expectedNodes.Concat(new[] { new UaNodeId("History", namespaceIndex),
            new UaNodeId("HistoryEvents", namespaceIndex), new UaNodeId("AggregateHistory", namespaceIndex) }).ToArray();
        await VerifyBrowseAsync(client, namespaceIndex, expectedNodes, cancellationToken);
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            {
                Write(setpoint, UaVariant.FromDouble(44.5)),
                Write(counter, UaVariant.FromUInt64(1)),
                Write(setpoint, new UaVariant(UaBuiltInType.String, "invalid")),
                Write(unknown, UaVariant.FromDouble(1)),
                Write(array, new UaVariant(UaBuiltInType.Int32, new[] { 101, 102 }, IsArray: true), "1:2")
            }
        }, cancellationToken);
        RequireGood(written.ResponseHeader!.ServiceResult);
        var expected = new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadNotWritable, UaStatusCodes.BadTypeMismatch,
            UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.Good
        };
        if (written.Results == null || !written.Results.SequenceEqual(expected))
        {
            throw new InvalidOperationException("Official mixed Write did not preserve the exact per-item statuses.");
        }

        var after = await ReadAsync(client, new[] { setpoint, counter, array }, cancellationToken);
        foreach (var value in after)
        {
            RequireGood(value.StatusCode);
        }

        if (after[0].Value?.Value is not double current || current != 44.5
            || after[1].Value?.Value is not ulong retained || retained != ulong.MaxValue
            || after[2].Value?.Value is not int[] updated || !updated.SequenceEqual(new[] { 10, 101, 102, 40 }))
        {
            throw new InvalidOperationException("Read-back did not preserve committed writes, rejected writes and untouched array elements.");
        }

        var ranges = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId { NodeId = array, AttributeId = UaAttributeIds.Value, IndexRange = "1:2" },
                new ReadValueId { NodeId = array, AttributeId = UaAttributeIds.Value, IndexRange = "4" }
            }
        }, cancellationToken);
        RequireGood(ranges.ResponseHeader!.ServiceResult);
        if (ranges.Results == null || ranges.Results.Length != 2)
        {
            throw new InvalidOperationException("Official range Read returned the wrong result count.");
        }

        RequireGood(ranges.Results[0].StatusCode);
        RequireStatus(ranges.Results[1].StatusCode, UaStatusCodes.BadIndexRangeNoData);
        if (ranges.Results[0].Value?.Value is not int[] slice || !slice.SequenceEqual(new[] { 101, 102 })
            || ranges.Results[0].SourceTimestamp.HasValue || ranges.Results[0].ServerTimestamp.HasValue)
        {
            throw new InvalidOperationException("Range Read did not preserve selection or TimestampsToReturn.Neither.");
        }

        await VerifyMethodsAsync(client, namespaceIndex, setpoint, cancellationToken);
        await VerifyComplexValuesAsync(client, namespaceIndex, cancellationToken);
        await SubscriptionVerification.VerifyAsync(client, setpoint, cancellationToken);
        await SharedChannelSessions.VerifyAsync(client, setpoint, cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_NODE_MANAGEMENT_SERVICES") == "true")
            await NodeManagementVerification.VerifyAsync(client, namespaceIndex, setpoint, cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_QUERY_SERVICES") == "true")
            await QueryServiceVerification.VerifyAsync(client, setpoint, cancellationToken);
        if (VerifyEventServices)
            await EventVerification.VerifyAsync(client, namespaceIndex, cancellationToken);
        if (VerifySubscriptionTransfer)
            await SubscriptionTransferVerification.VerifyAsync(client, setpoint, cancellationToken);
        if (VerifyHistoryServices)
        {
            await AggregateVerification.VerifyAsync(client, namespaceIndex, cancellationToken);
            await HistoryVerification.VerifyAsync(client, namespaceIndex, cancellationToken);
        }
        var originalToken = client.AuthenticationToken;
        var closed = await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        RequireGood(closed.ResponseHeader!.ServiceResult);
        if (!client.AuthenticationToken.IsNull)
            throw new InvalidOperationException("The client retained authentication after the official server closed its session.");
        await client.OpenSessionAsync(cancellationToken);
        if (client.AuthenticationToken.IsNull || client.AuthenticationToken == originalToken)
            throw new InvalidOperationException("The client did not establish a new authentication generation on the official channel.");
        var reopened = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = setpoint, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        if (reopened.Results is not { Length: 1 } || reopened.Results[0].StatusCode != UaStatusCodes.Good
            || reopened.Results[0].Value?.Value is not double persisted || persisted != 44.5)
            throw new InvalidOperationException("The reopened official session did not preserve the committed business value.");
        RequireGood((await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken)).ResponseHeader.ServiceResult);
        if (VerifySessionRecovery)
        {
            await client.OpenSessionAsync(cancellationToken);
            await SessionRecoveryVerification.VerifyAsync(client, setpoint, cancellationToken);
        }
    }

    /// <summary>
    /// 错误密码和错误用户名均必须被官方服务器精确拒绝，失败客户端清认证；后继正常实例继续验证完整业务。
    /// </summary>
    private static async Task VerifyRejectedCredentialsAsync(string endpoint, SampleSecurity? security, CancellationToken cancellationToken)
    {
        foreach (var incorrectUserName in new[] { false, true })
        {
            var identity = new UaUserNameIdentity
            {
                UserName = incorrectUserName ? "rejected-interop-user" : "interop-operator",
                PasswordUtf8 = incorrectUserName ? InteropPassword.ToArray() : "rejected-interop-password"u8.ToArray()
            };
            await using var rejected = security?.CreateClient(identity)
                ?? new UaClient { AllowUnsecuredUserName = true, UserIdentity = identity };
            await rejected.ConnectAsync(endpoint, cancellationToken);
            var status = UaStatusCodes.Good;
            try
            {
                await rejected.OpenSessionAsync(cancellationToken);
            }
            catch (UaException exception)
            {
                status = exception.StatusCode;
            }
            if (status != UaStatusCodes.BadUserAccessDenied || !rejected.AuthenticationToken.IsNull)
                throw new InvalidOperationException($"Official credential rejection returned {status}; authentication must remain empty.");
            Console.WriteLine(incorrectUserName
                ? "IdentityNegativeVerification: UserName/wrong-username; passed."
                : "IdentityNegativeVerification: UserName/wrong-password; passed.");
        }
    }

    /// <summary>
    /// 发布后模型只能从远端定义装载，三次写回同时验证官方解码、独立计数与原快照所有权。
    /// </summary>
    private static async Task VerifyComplexValuesAsync(UaClient client, ushort namespaceIndex, CancellationToken cancellationToken)
    {
        var packetId = new UaNodeId("Complex.Packet", namespaceIndex);
        var counterId = new UaNodeId("Complex.WriteCount", namespaceIndex);
        var metadata = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId { NodeId = packetId, AttributeId = UaAttributeIds.DataType },
                new ReadValueId { NodeId = packetId, AttributeId = UaAttributeIds.ValueRank }
            }
        }, cancellationToken);
        RequireGood(metadata.ResponseHeader!.ServiceResult);
        if (metadata.Results is not { Length: 2 })
        {
            throw new InvalidOperationException("Official complex metadata returned the wrong result count.");
        }

        foreach (var item in metadata.Results)
        {
            RequireGood(item.StatusCode);
        }

        if (metadata.Results[0].Value is not { Type: UaBuiltInType.NodeId, IsArray: false } type
            || type.Value is not UaNodeId dataTypeId || dataTypeId != new UaNodeId("PacketType", namespaceIndex)
            || metadata.Results[1].Value is not { Type: UaBuiltInType.Int32, IsArray: false } rank || rank.GetInt32() != UaValueRanks.Scalar)
        {
            throw new InvalidOperationException("Official complex variable lost its custom type or scalar rank.");
        }

        using var loader = new UaComplexTypeLoader(client);
        var initial = await ReadAsync(client, new[] { packetId, counterId }, cancellationToken);
        var raw = RequireComplexExtension(initial[0]);
        RequireComplexCount(initial[1], 0);
        if (loader.Registry.Decode(raw) != null)
        {
            throw new InvalidOperationException("An undiscovered model unexpectedly had a precompiled value codec.");
        }

        var descriptor = await loader.LoadAsync(dataTypeId, cancellationToken);
        RequireComplexDescriptor(descriptor, "PacketType", UaTypeKind.OptionalStructure, namespaceIndex, new[]
        {
            new UaFieldDescriptor("Sequence", UaNodeIds.UInt64),
            new UaFieldDescriptor("Primary", new UaNodeId("ReadingType", namespaceIndex)),
            new UaFieldDescriptor("Choice", new UaNodeId("SelectionType", namespaceIndex)),
            new UaFieldDescriptor("Records", new UaNodeId("ReadingType", namespaceIndex), IsArray: true),
            new UaFieldDescriptor("Opaque", UaNodeIds.Structure),
            new UaFieldDescriptor("Note", UaNodeIds.String, IsOptional: true),
            new UaFieldDescriptor("Numbers", UaNodeIds.Int32, IsArray: true, IsOptional: true),
            new UaFieldDescriptor("Raw", UaNodeIds.ByteString, IsOptional: true)
        });
        if (!loader.Registry.TryGet(descriptor.Fields[1].DataTypeId, out var reading)
            || !loader.Registry.TryGet(descriptor.Fields[2].DataTypeId, out var choice))
        {
            throw new InvalidOperationException("Online complex discovery did not publish the complete dependency graph.");
        }

        RequireComplexDescriptor(reading!, "ReadingType", UaTypeKind.Structure, namespaceIndex, new[]
        {
            new UaFieldDescriptor("Code", UaNodeIds.Int32),
            new UaFieldDescriptor("Text", UaNodeIds.String),
            new UaFieldDescriptor("Samples", UaNodeIds.Double, IsArray: true)
        });
        RequireComplexDescriptor(choice!, "SelectionType", UaTypeKind.Union, namespaceIndex, new[]
        {
            new UaFieldDescriptor("Integer", UaNodeIds.Int64),
            new UaFieldDescriptor("Text", UaNodeIds.String),
            new UaFieldDescriptor("Record", reading!.DataTypeId)
        });
        var snapshot = loader.Registry.Decode(raw) ?? throw new InvalidOperationException("Online packet discovery did not enable binary decoding.");
        RequireComplexSnapshot(snapshot, 0, loader.Registry, namespaceIndex);
        var rejected = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            {
                Write(packetId, new UaVariant(UaBuiltInType.ExtensionObject, raw)),
                Write(packetId, new UaVariant(UaBuiltInType.String, "invalid"))
            }
        }, cancellationToken);
        RequireGood(rejected.ResponseHeader!.ServiceResult);
        if (rejected.Results == null || !rejected.Results.SequenceEqual(new[] { UaStatusCodes.BadInvalidArgument, UaStatusCodes.BadTypeMismatch }))
        {
            throw new InvalidOperationException("Official complex Write did not reject the decoded wrong-stage packet and wrong scalar type.");
        }

        var unchanged = await ReadAsync(client, new[] { packetId, counterId }, cancellationToken);
        RequireComplexCount(unchanged[1], 0);
        RequireComplexSnapshot(loader.Registry.Decode(RequireComplexExtension(unchanged[0]))
            ?? throw new InvalidOperationException("Rejected writes changed the packet encoding."), 0, loader.Registry, namespaceIndex);

        for (var stage = 1; stage <= 3; stage++)
        {
            var value = loader.Registry.Decode(raw) ?? throw new InvalidOperationException("The original packet snapshot could not be decoded again.");
            PrepareComplexWrite(value, stage, reading!, choice!);
            var response = await client.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[] { Write(packetId, new UaVariant(UaBuiltInType.ExtensionObject, loader.Registry.Encode(value))) }
            }, cancellationToken);
            RequireGood(response.ResponseHeader!.ServiceResult);
            if (response.Results is not { Length: 1 })
            {
                throw new InvalidOperationException("Official complex Write returned the wrong result count.");
            }

            RequireGood(response.Results[0]);
            var verified = await ReadAsync(client, new[] { packetId, counterId }, cancellationToken);
            var decoded = loader.Registry.Decode(RequireComplexExtension(verified[0]))
                ?? throw new InvalidOperationException("Written packet no longer matched its online definition.");
            RequireComplexSnapshot(decoded, stage, loader.Registry, namespaceIndex);
            RequireComplexCount(verified[1], checked((uint)stage));
            RequireComplexSnapshot(snapshot, 0, loader.Registry, namespaceIndex);
        }

        Console.WriteLine("PASS: VerifyComplexValuesAsync; online three-type graph, optional presence, null/empty arrays, four Union states, opaque bytes, rejected writes, three official-decoded writes and retained snapshot.");
    }

    /// <summary>
    /// 编码身份、命名空间 URI、字段顺序、秩及可选声明均来自实际网络定义，不注册本地模型。
    /// </summary>
    private static void RequireComplexDescriptor(UaTypeDescriptor descriptor, string name, UaTypeKind kind,
        ushort namespaceIndex, UaFieldDescriptor[] fields)
    {
        if (descriptor.Name != name || descriptor.Kind != kind || descriptor.NamespaceUri != ModelNamespace
            || descriptor.DataTypeId != new UaNodeId(name, namespaceIndex)
            || descriptor.BinaryEncodingId != new UaNodeId(name + ".Binary", namespaceIndex)
            || !descriptor.Fields.SequenceEqual(fields))
        {
            throw new InvalidOperationException("The online complex definition lost its identity, ordered fields or wire shape: " + name);
        }
    }

    /// <summary>
    /// 原始扩展对象必须保留二进制编码身份和非空正文，不能被静默转换为标准结构或字符串。
    /// </summary>
    private static UaExtensionObject RequireComplexExtension(UaDataValue value)
    {
        RequireGood(value.StatusCode);
        if (value.Value is not { Type: UaBuiltInType.ExtensionObject, IsArray: false } variant
            || variant.Value is not UaExtensionObject { Encoding: BinaryExtensionEncoding, Body.Length: > 0 } extension)
        {
            throw new InvalidOperationException("Official packet Read did not preserve a scalar binary ExtensionObject.");
        }

        return extension;
    }

    /// <summary>
    /// 只读计数由官方成功解码且验证整个写入后更新，独立读取排除不透明正文回显的假通过。
    /// </summary>
    private static void RequireComplexCount(UaDataValue value, uint count)
    {
        RequireGood(value.StatusCode);
        if (value.Value is not { Type: UaBuiltInType.UInt32, IsArray: false } variant || variant.GetUInt32() != count)
        {
            throw new InvalidOperationException("Official complex write validation count did not match committed writes.");
        }
    }

    /// <summary>
    /// 每次从原始独占正文解码后修改，分别覆盖可选 null、非空嵌套分支和空 Union。
    /// </summary>
    private static void PrepareComplexWrite(UaStructureValue value, int stage, UaTypeDescriptor reading, UaTypeDescriptor choice)
    {
        var primary = new UaStructureValue(reading);
        var selection = new UaStructureValue(choice);
        value["Primary"] = primary;
        value["Choice"] = selection;
        switch (stage)
        {
            case 1:
                value["Sequence"] = 0UL;
                primary["Code"] = int.MaxValue;
                primary["Text"] = "written Δ";
                primary["Samples"] = new[] { 0.25, -3.5 };
                selection["Text"] = null;
                value["Records"] = Array.Empty<UaStructureValue>();
                value["Note"] = null;
                value["Numbers"] = null;
                value["Raw"] = Array.Empty<byte>();
                break;
            case 2:
                value["Sequence"] = ulong.MaxValue - 1;
                primary["Code"] = 0;
                primary["Text"] = string.Empty;
                primary["Samples"] = Array.Empty<double>();
                var nested = new UaStructureValue(reading);
                nested["Code"] = 17;
                nested["Text"] = "nested";
                nested["Samples"] = new[] { 17.5 };
                selection["Record"] = nested;
                value["Records"] = null;
                value.Unset("Note");
                value["Numbers"] = new[] { int.MinValue, 0, int.MaxValue };
                value["Raw"] = null;
                break;
            case 3:
                value["Sequence"] = 42UL;
                primary["Code"] = -1;
                primary["Text"] = null;
                primary["Samples"] = null;
                var item = new UaStructureValue(reading);
                item["Code"] = 7;
                item["Text"] = "a";
                item["Samples"] = new[] { 7.0 };
                value["Records"] = new[] { item };
                value["Note"] = string.Empty;
                value.Unset("Numbers");
                value.Unset("Raw");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(stage));
        }
    }

    /// <summary>
    /// 逐阶段核对所有字段的实际类型、存在位与值，未知扩展对象在修改前后均保持逐字节相同。
    /// </summary>
    private static void RequireComplexSnapshot(UaStructureValue value, int stage, UaComplexTypeRegistry registry, ushort namespaceIndex)
    {
        var sequence = stage switch { 0 => ulong.MaxValue, 1 => 0UL, 2 => ulong.MaxValue - 1, 3 => 42UL, _ => throw new ArgumentOutOfRangeException(nameof(stage)) };
        if (value["Sequence"] is not ulong actual || actual != sequence || !value.IsPresent(0)
            || !value.IsPresent(1) || !value.IsPresent(2) || !value.IsPresent(3) || !value.IsPresent(4)
            || value["Primary"] is not UaStructureValue primary || value["Choice"] is not UaStructureValue choice
            || value["Opaque"] is not UaExtensionObject opaque || opaque.Encoding != BinaryExtensionEncoding
            || opaque.EncodingId != new UaNodeId("Opaque.Binary", namespaceIndex)
            || !SameComplexArray(opaque.Body, new byte[] { 0, 255, 16, 128, 1 }) || registry.Decode(opaque) != null)
        {
            throw new InvalidOperationException("A required packet field, UInt64 value or unknown extension envelope changed.");
        }

        var records = value["Records"] as UaStructureValue[];
        switch (stage)
        {
            case 0:
                RequireComplexRecord(primary, int.MinValue, "初始", new[] { -1.25, 2.5 });
                if (choice.UnionSwitch != 1 || choice["Integer"] is not long integer || integer != long.MinValue
                    || !choice.IsPresent(0) || choice.IsPresent(1) || choice.IsPresent(2)
                    || records is not { Length: 2 } || value.IsPresent(5) || value["Note"] != null
                    || !value.IsPresent(6) || !SameComplexArray(value["Numbers"], Array.Empty<int>())
                    || value.IsPresent(7) || value["Raw"] != null)
                {
                    throw new InvalidOperationException("Initial optional fields, integer Union or structure array changed.");
                }

                RequireComplexRecord(records[0], 1, null, null);
                RequireComplexRecord(records[1], 2, string.Empty, Array.Empty<double>());
                break;
            case 1:
                RequireComplexRecord(primary, int.MaxValue, "written Δ", new[] { 0.25, -3.5 });
                if (choice.UnionSwitch != 2 || choice.IsPresent(0) || !choice.IsPresent(1) || choice.IsPresent(2)
                    || choice["Text"] != null || records is not { Length: 0 }
                    || !value.IsPresent(5) || value["Note"] != null || !value.IsPresent(6) || value["Numbers"] != null
                    || !value.IsPresent(7) || !SameComplexArray(value["Raw"], Array.Empty<byte>()))
                {
                    throw new InvalidOperationException("Selected-null Union or present-null optional fields changed after Write.");
                }

                break;
            case 2:
                RequireComplexRecord(primary, 0, string.Empty, Array.Empty<double>());
                if (choice.UnionSwitch != 3 || choice.IsPresent(0) || choice.IsPresent(1) || !choice.IsPresent(2)
                    || choice["Record"] is not UaStructureValue nested || value["Records"] != null
                    || value.IsPresent(5) || value["Note"] != null || !value.IsPresent(6)
                    || !SameComplexArray(value["Numbers"], new[] { int.MinValue, 0, int.MaxValue })
                    || !value.IsPresent(7) || value["Raw"] != null)
                {
                    throw new InvalidOperationException("Nested Union, null structure array or omitted optional field changed after Write.");
                }

                RequireComplexRecord(nested, 17, "nested", new[] { 17.5 });
                break;
            case 3:
                RequireComplexRecord(primary, -1, null, null);
                if (choice.UnionSwitch != 0 || choice.IsPresent(0) || choice.IsPresent(1) || choice.IsPresent(2)
                    || choice["Integer"] != null || choice["Text"] != null || choice["Record"] != null
                    || records is not { Length: 1 } || !value.IsPresent(5) || value["Note"] is not string { Length: 0 }
                    || value.IsPresent(6) || value["Numbers"] != null || value.IsPresent(7) || value["Raw"] != null)
                {
                    throw new InvalidOperationException("Empty Union, empty optional text or omitted arrays changed after Write.");
                }

                RequireComplexRecord(records[0], 7, "a", new[] { 7.0 });
                break;
        }
    }

    /// <summary>
    /// 嵌套结构明确区分 null 与空文本、数组，并保持 Int32 和 Double 线类型。
    /// </summary>
    private static void RequireComplexRecord(UaStructureValue value, int code, string? text, double[]? samples)
    {
        if (value.Descriptor.Name != "ReadingType" || !value.IsPresent(0) || !value.IsPresent(1) || !value.IsPresent(2)
            || value["Code"] is not int actual || actual != code || !Equals(value["Text"], text)
            || !SameComplexArray(value["Samples"], samples))
        {
            throw new InvalidOperationException("Nested record lost a required field, scalar type, null or array value.");
        }
    }

    /// <summary>
    /// 只接受同元素类型的一维数组，null 与零长度具有不同的验收含义。
    /// </summary>
    private static bool SameComplexArray<T>(object? actual, T[]? expected)
    {
        return actual == null ? expected == null : actual is T[] values && expected != null && values.SequenceEqual(expected);
    }

    /// <summary>
    /// 官方参数声明来自线上属性；混合调用同时验证数值类型、拒绝原因与未执行业务的计数。
    /// </summary>
    private static async Task VerifyMethodsAsync(UaClient client, ushort namespaceIndex, UaNodeId otherObject,
        CancellationToken cancellationToken)
    {
        var owner = new UaNodeId("Calculator", namespaceIndex);
        var method = new UaNodeId("Calculator.Add", namespaceIndex);
        var counter = new UaNodeId("Calculator.CallCount", namespaceIndex);
        await VerifyMethodMetadataAsync(client, method, cancellationToken);
        await RequireMethodCountAsync(client, counter, 0, cancellationToken);
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[]
            {
                MethodRequest(owner, method, UaVariant.FromInt32(int.MaxValue), UaVariant.FromInt32(1), UaVariant.FromUInt64(ulong.MaxValue)),
                MethodRequest(owner, method, UaVariant.FromInt32(1), UaVariant.FromInt32(2)),
                MethodRequest(owner, method, UaVariant.FromInt32(1), UaVariant.FromInt32(2), UaVariant.FromUInt64(3), UaVariant.FromInt32(4)),
                MethodRequest(owner, method, new UaVariant(UaBuiltInType.String, "invalid"), UaVariant.FromInt32(2), UaVariant.FromUInt64(3)),
                MethodRequest(owner, method, UaVariant.FromInt32(1), UaVariant.FromInt32(2), UaVariant.FromInt32(3)),
                MethodRequest(owner, method, new UaVariant(UaBuiltInType.Int32, new[] { 1 }, IsArray: true), UaVariant.FromInt32(2), UaVariant.FromUInt64(3)),
                MethodRequest(otherObject, method, UaVariant.FromInt32(1), UaVariant.FromInt32(2), UaVariant.FromUInt64(3)),
                MethodRequest(owner, new UaNodeId("Unknown", namespaceIndex), UaVariant.FromInt32(1), UaVariant.FromInt32(2), UaVariant.FromUInt64(3)),
                MethodRequest(owner, new UaNodeId("Calculator.Disabled", namespaceIndex), UaVariant.FromInt32(1), UaVariant.FromInt32(2), UaVariant.FromUInt64(3)),
                MethodRequest(owner, method, UaVariant.FromInt32(int.MinValue), UaVariant.FromInt32(int.MinValue), UaVariant.FromUInt64(ulong.MaxValue - 1))
            }
        }, cancellationToken);
        RequireGood(response.ResponseHeader!.ServiceResult);
        var expected = new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadArgumentsMissing, UaStatusCodes.BadTooManyArguments,
            UaStatusCodes.BadInvalidArgument, UaStatusCodes.BadInvalidArgument, UaStatusCodes.BadInvalidArgument,
            UaStatusCodes.BadMethodInvalid, UaStatusCodes.BadMethodInvalid, UaStatusCodes.BadNotExecutable,
            UaStatusCodes.Good
        };
        if (response.Results == null || !response.Results.Select(item => item.StatusCode).SequenceEqual(expected))
        {
            throw new InvalidOperationException("Official mixed Call returned a different ordered status array.");
        }

        RequireMethodOutput(response.Results[0], (long)int.MaxValue + 1, ulong.MaxValue, 1);
        RequireMethodOutput(response.Results[^1], (long)int.MinValue + int.MinValue, ulong.MaxValue - 1, 2);
        for (var index = 1; index < response.Results.Length - 1; index++)
        {
            if (response.Results[index].OutputArguments is { Length: > 0 })
            {
                throw new InvalidOperationException("An official rejected method returned successful outputs.");
            }
        }

        foreach (var index in new[] { 3, 4, 5 })
        {
            var invalid = index == 4 ? 2 : 0;
            var arguments = new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good };
            arguments[invalid] = UaStatusCodes.BadTypeMismatch;
            if (response.Results[index].InputArgumentResults == null
                || !response.Results[index].InputArgumentResults!.SequenceEqual(arguments))
            {
                throw new InvalidOperationException("Official Call lost the exact per-input type or rank rejection.");
            }
        }

        await RequireMethodCountAsync(client, counter, 2, cancellationToken);
        try
        {
            await client.CallAsync(new CallRequest(), cancellationToken);
            throw new InvalidOperationException("An empty official Call unexpectedly succeeded.");
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadNothingToDo)
        {
        }

        var recovered = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { MethodRequest(owner, method, UaVariant.FromInt32(-1), UaVariant.FromInt32(1), UaVariant.FromUInt64(0)) }
        }, cancellationToken);
        RequireGood(recovered.ResponseHeader!.ServiceResult);
        if (recovered.Results is not { Length: 1 })
        {
            throw new InvalidOperationException("The method following an official service fault lost its result.");
        }

        RequireMethodOutput(recovered.Results[0], 0, 0, 3);
        await RequireMethodCountAsync(client, counter, 3, cancellationToken);
    }

    /// <summary>
    /// 标准 HasProperty 的两个属性按名称映射，逐字段核对 Argument 的数据类型、秩与维度。
    /// </summary>
    private static async Task VerifyMethodMetadataAsync(UaClient client, UaNodeId method, CancellationToken cancellationToken)
    {
        var browsed = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[]
            {
                new BrowseDescription
                {
                    NodeId = method,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = UaNodeIds.HasProperty,
                    ResultMask = UaBrowseResultMasks.All
                }
            }
        }, cancellationToken);
        RequireGood(browsed.ResponseHeader!.ServiceResult);
        if (browsed.Results is not { Length: 1 })
        {
            throw new InvalidOperationException("Official method Browse returned the wrong result count.");
        }

        RequireGood(browsed.Results[0].StatusCode);
        var properties = browsed.Results[0].References?.OrderBy(item => item.BrowseName.Name, StringComparer.Ordinal).ToArray();
        if (properties is not { Length: 2 }
            || !properties.Select(item => item.BrowseName.Name).SequenceEqual(new[] { "InputArguments", "OutputArguments" })
            || properties.Any(item => !item.IsForward || item.ReferenceTypeId != UaNodeIds.HasProperty
                || item.NodeClass != NodeClass.Variable || item.BrowseName.NamespaceIndex != 0
                || item.NodeId.NodeId.NamespaceIndex != method.NamespaceIndex || item.TypeDefinition.NodeId != UaNodeIds.PropertyType)
            || properties[0].NodeId == properties[1].NodeId)
        {
            throw new InvalidOperationException("Official method metadata references did not match the declared properties.");
        }

        var values = await ReadAsync(client, properties.Select(item => item.NodeId.NodeId).ToArray(), cancellationToken);
        var names = new[] { new[] { "Left", "Right", "Stamp" }, new[] { "Sum", "Stamp", "CallCount" } };
        var types = new[] { new[] { UaNodeIds.Int32, UaNodeIds.Int32, UaNodeIds.UInt64 }, new[] { UaNodeIds.Int64, UaNodeIds.UInt64, UaNodeIds.UInt32 } };
        for (var property = 0; property < values.Length; property++)
        {
            RequireGood(values[property].StatusCode);
            if (values[property].Value is not { Type: UaBuiltInType.ExtensionObject, IsArray: true } variant
                || variant.Value is not UaExtensionObject[] arguments || arguments.Length != names[property].Length)
            {
                throw new InvalidOperationException("Official argument metadata lost its ExtensionObject array.");
            }

            for (var argument = 0; argument < arguments.Length; argument++)
            {
                if (UaMessageEncoding.DecodeExtension(arguments[argument]) is not Argument decoded
                    || decoded.Name != names[property][argument] || decoded.DataType != types[property][argument]
                    || decoded.ValueRank != UaValueRanks.Scalar || decoded.ArrayDimensions is { Length: > 0 })
                {
                    throw new InvalidOperationException("Official argument metadata did not preserve a complete declaration.");
                }
            }
        }
    }

    /// <summary>
    /// 同时核对输出的线类型、秩、值和成功计数，不允许把 Int64 或 UInt64 通过 Double 中转。
    /// </summary>
    private static void RequireMethodOutput(CallMethodResult result, long sum, ulong stamp, uint count)
    {
        RequireGood(result.StatusCode);
        if (result.OutputArguments is not { Length: 3 } outputs
            || outputs.Any(item => item.IsArray)
            || outputs[0].Type != UaBuiltInType.Int64 || outputs[0].GetInt64() != sum
            || outputs[1].Type != UaBuiltInType.UInt64 || outputs[1].GetUInt64() != stamp
            || outputs[2].Type != UaBuiltInType.UInt32 || outputs[2].GetUInt32() != count)
        {
            throw new InvalidOperationException("Official Call lost its exact numeric outputs or invocation count.");
        }
    }

    /// <summary>
    /// 通过独立 Read 观察业务副作用，拒绝项不得增加方法实际执行次数。
    /// </summary>
    private static async Task RequireMethodCountAsync(UaClient client, UaNodeId counter, uint count, CancellationToken cancellationToken)
    {
        var values = await ReadAsync(client, new[] { counter }, cancellationToken);
        RequireGood(values[0].StatusCode);
        if (values[0].Value is not { Type: UaBuiltInType.UInt32, IsArray: false } value || value.GetUInt32() != count)
        {
            throw new InvalidOperationException("Official method invocation count did not match committed calls.");
        }
    }

    /// <summary>
    /// 每个调用独立拥有请求和参数数组，业务标识由已解析的命名空间 URI 决定。
    /// </summary>
    private static CallMethodRequest MethodRequest(UaNodeId owner, UaNodeId method, params UaVariant[] inputs)
    {
        return new CallMethodRequest { ObjectId = owner, MethodId = method, InputArguments = inputs };
    }

    /// <summary>
    /// Objects 浏览只筛选已解析的业务命名空间，同时核对节点身份、名字及标准引用方向。
    /// </summary>
    private static async Task VerifyBrowseAsync(UaClient client, ushort namespaceIndex, UaNodeId[] expected,
        CancellationToken cancellationToken)
    {
        var browsed = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[]
            {
                new BrowseDescription
                {
                    NodeId = UaNodeIds.ObjectsFolder,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = UaNodeIds.Organizes,
                    ResultMask = UaBrowseResultMasks.All
                }
            }
        }, cancellationToken);
        RequireGood(browsed.ResponseHeader!.ServiceResult);
        if (browsed.Results == null || browsed.Results.Length != 1)
        {
            throw new InvalidOperationException("Official Browse returned the wrong result count.");
        }

        RequireGood(browsed.Results[0].StatusCode);
        var references = browsed.Results[0].References!
            .Where(item => item.NodeId.NodeId.NamespaceIndex == namespaceIndex).ToArray();
        if (references.Length != expected.Length || !expected.All(id => references.Count(item => item.NodeId.NodeId == id
            && item.IsForward && item.ReferenceTypeId == UaNodeIds.Organizes
            && item.NodeClass == (id.StringIdentifier is "Calculator" or "Complex" or "EventSource" or "HistoryEvents" ? NodeClass.Object : NodeClass.Variable)
            && item.BrowseName.Name == id.StringIdentifier && item.BrowseName.NamespaceIndex == namespaceIndex) == 1))
        {
            throw new InvalidOperationException("Official Browse did not preserve the expected model references and metadata.");
        }
    }

    /// <summary>
    /// 每次读取核对服务状态与结果长度，后续业务检查逐项状态而不依赖成功日志。
    /// </summary>
    private static async Task<UaDataValue[]> ReadAsync(UaClient client, UaNodeId[] nodes, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = nodes.Select(id => new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value }).ToArray()
        }, cancellationToken);
        RequireGood(response.ResponseHeader!.ServiceResult);
        if (response.Results == null || response.Results.Length != nodes.Length)
        {
            throw new InvalidOperationException("Official Read returned the wrong result count.");
        }

        return response.Results;
    }

    /// <summary>
    /// 生成独立的写操作对象，范围为空时提交完整标量或完整数组。
    /// </summary>
    private static WriteValue Write(UaNodeId node, UaVariant value, string? range = null)
    {
        return new WriteValue
        {
            NodeId = node,
            AttributeId = UaAttributeIds.Value,
            IndexRange = range,
            Value = new UaDataValue(value)
        };
    }

    /// <summary>
    /// 拒绝任何非预期状态，逐项错误不会因服务层成功而被忽略。
    /// </summary>
    private static void RequireStatus(uint actual, uint expected)
    {
        if (actual != expected)
        {
            throw new UaException(actual, $"Expected status {expected:X8}; received {actual:X8}.");
        }
    }

    /// <summary>
    /// 验收成功只接受 Good，不将 Uncertain 作为读取或写入成功。
    /// </summary>
    private static void RequireGood(uint status)
    {
        RequireStatus(status, UaStatusCodes.Good);
    }
}
