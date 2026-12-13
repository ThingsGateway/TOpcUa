using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>证书组拒绝列表使用真实陌生CA握手产生记录，覆盖标准声明、准确权限、原图和客户端坏响应边界。</summary>
public sealed class CertificateGroupRejectedTests
{
    /// <summary>空列表、关闭记录、去重和先进先出容量都经过真实握手；组、根及宿主读回的正文不能互相污染。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public async Task GroupAndRootExposeTheSameBoundedOwnedLeavesFromActualRejectedHandshakes(int capacity)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45)); using var fixture = new SecurityHandshakeFixture();
        using var first = new CertificateFixture(); using var second = new CertificateFixture();
        await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration(new() { MaximumRejectedCertificates = capacity });
        ConfigureUsers(server); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(admin);
        Assert.That(await remote.GetCertificateGroupRejectedListAsync(cancellationToken: timeout.Token), Is.Empty);
        await Reject(fixture, first, endpoint, timeout.Token); await Reject(fixture, first, endpoint, timeout.Token); await Reject(fixture, second, endpoint, timeout.Token);
        var expected = capacity switch { 0 => Array.Empty<byte[]>(), 1 => new[] { second.Application.RawData }, _ => new[] { first.Application.RawData, second.Application.RawData } };
        var group = await remote.GetCertificateGroupRejectedListAsync(UaServerConfigurationIds.DefaultApplicationGroup, timeout.Token);
        Assert.That(group, Is.EqualTo(expected)); Assert.That(await remote.GetRejectedListAsync(timeout.Token), Is.EqualTo(expected));
        if (group.Length != 0) { group[0][0] ^= 1; group[0] = Array.Empty<byte>(); }
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(expected));
        Assert.That(await remote.GetCertificateGroupRejectedListAsync(cancellationToken: timeout.Token), Is.EqualTo(expected));
        var read = await admin.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(read.Results![0].Value!.Value.GetInt32(), Is.EqualTo((int)ServerState.Running));
    }

    /// <summary>两种签名模式中按实际配置核对组方法；可选实例缺失、声明不执行、撤权及原图缺失均准确拒绝。</summary>
    [TestCase(MessageSecurityMode.Sign, false)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, false)]
    [TestCase(MessageSecurityMode.Sign, true)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, true)]
    public async Task GeneratedGroupMethodsPreserveSignaturesAuthorityAndModelOwnershipAcrossRecovery(MessageSecurityMode mode, bool optionalGroups)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); using var fixture = new SecurityHandshakeFixture();
        var groupValidator = optionalGroups ? new UaCertificateValidator(fixture.Certificates.Options()) : null;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(mode),
            UserCertificateAuthentication = optionalGroups ? new() { CertificateValidator = groupValidator!, Validator = static _ => true } : null
        };
        server.EnableServerConfiguration(new()
        {
            EnableUserTokenGroup = optionalGroups,
            HttpsCertificate = optionalGroups ? new()
            {
                Certificate = fixture.ServerCertificate,
                CertificateChain = CertificateFixture.EncodeChain(fixture.ServerCertificate, fixture.Certificates.Issuer, fixture.Certificates.Root),
                CertificateValidator = groupValidator!
            } : null
        });
        ConfigureUsers(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(fixture, mode: mode); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(admin);
        foreach (var method in UaServerConfigurationDeclarations.GroupRejected)
        {
            var paths = await admin.TranslateBrowsePathsToNodeIdsAsync(new()
            {
                BrowsePaths = new[] { new BrowsePath { StartingNode = method.Owner,
                RelativePath = new() { Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new(0, "GetRejectedList") } } } } }
            }, timeout.Token);
            if (!optionalGroups && method.Name is "UserInstance" or "HttpsInstance")
            {
                Assert.That(paths.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
                Assert.That(paths.Results![0].Targets, Is.Null.Or.Empty);
                var absent = await admin.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = method.MethodId, AttributeId = UaAttributeIds.NodeClass } } }, timeout.Token);
                Assert.That(absent.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
                continue;
            }
            Assert.That(paths.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(paths.Results![0].Targets!.Single().TargetId.NodeId, Is.EqualTo(method.MethodId));
            var signature = await admin.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = method.OutputId, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
            Assert.That(signature.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var arguments = (UaExtensionObject[])signature.Results![0].Value!.Value.Value!;
            var output = (Argument)UaMessageEncoding.DecodeExtension(arguments.Single())!;
            Assert.That(output.Name, Is.EqualTo("Certificates")); Assert.That(output.DataType, Is.EqualTo(UaNodeIds.ByteString)); Assert.That(output.ValueRank, Is.EqualTo(UaValueRanks.OneDimension));
            var called = await Call(admin, method.Owner, method.MethodId, Array.Empty<UaVariant>(), timeout.Token);
            Assert.That(called.StatusCode, Is.EqualTo(method.Name is "Instance" or "UserInstance" or "HttpsInstance" ? UaStatusCodes.Good : UaStatusCodes.BadNotExecutable));
        }
        var id = UaServerConfigurationIds.InstanceGetRejectedListId; var owner = UaServerConfigurationIds.DefaultApplicationGroup;
        Assert.That((await Call(admin, UaServerConfigurationIds.InstanceId, id, Array.Empty<UaVariant>(), timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadMethodInvalid));
        Assert.That((await Call(admin, owner, id, new[] { UaVariant.FromBoolean(true) }, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyArguments));
        server.Roles.RemoveIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        Assert.That((await Call(admin, owner, id, Array.Empty<UaVariant>(), timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        Assert.That(await remote.GetCertificateGroupRejectedListAsync(cancellationToken: timeout.Token), Is.Empty);
        var reference = new UaModelReference(id, UaNodeIds.HasProperty, UaServerConfigurationIds.InstanceGetRejectedListOutputId);
        server.AddressSpace.ApplyUpdate(new(removedReferences: new[] { reference }));
        var missing = await Assert.ThrowsAsync<UaException>(async () => await remote.GetCertificateGroupRejectedListAsync(cancellationToken: timeout.Token));
        Assert.That(missing!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        server.AddressSpace.ApplyUpdate(new(addedReferences: new[] { reference }));
        Assert.That(await remote.GetCertificateGroupRejectedListAsync(cancellationToken: timeout.Token), Is.Empty);
        Assert.That(await remote.GetRejectedListAsync(timeout.Token), Is.Empty);
        var unknown = await Assert.ThrowsAsync<UaException>(async () => await remote.GetCertificateGroupRejectedListAsync(new UaNodeId("unknown-certificate-group", 1), timeout.Token));
        Assert.That(unknown!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
    }

    /// <summary>浏览头、完整路径、方法状态、输出及证书正文损坏各自准确拒绝，读取不能因坏响应被隐式重放。</summary>
    [TestCase("path-header", UaStatusCodes.BadDecodingError)]
    [TestCase("path-service", UaStatusCodes.BadServerHalted)]
    [TestCase("path-count", UaStatusCodes.BadDecodingError)]
    [TestCase("path-null", UaStatusCodes.BadDecodingError)]
    [TestCase("path-error", UaStatusCodes.BadNoMatch)]
    [TestCase("path-incomplete", UaStatusCodes.BadDecodingError)]
    [TestCase("path-remote", UaStatusCodes.BadDecodingError)]
    [TestCase("path-uri", UaStatusCodes.BadDecodingError)]
    [TestCase("path-empty", UaStatusCodes.BadDecodingError)]
    [TestCase("path-no-targets", UaStatusCodes.BadDecodingError)]
    [TestCase("path-empty-targets", UaStatusCodes.BadDecodingError)]
    [TestCase("path-many-targets", UaStatusCodes.BadDecodingError)]
    [TestCase("call-header", UaStatusCodes.BadDecodingError)]
    [TestCase("call-service", UaStatusCodes.BadServerHalted)]
    [TestCase("call-error", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("call-count", UaStatusCodes.BadDecodingError)]
    [TestCase("call-inputs", UaStatusCodes.BadDecodingError)]
    [TestCase("call-diagnostics", UaStatusCodes.BadDecodingError)]
    [TestCase("call-output", UaStatusCodes.BadDecodingError)]
    [TestCase("call-type", UaStatusCodes.BadDecodingError)]
    [TestCase("call-matrix", UaStatusCodes.BadDecodingError)]
    [TestCase("call-certificate", UaStatusCodes.BadDecodingError)]
    [TestCase("call-null-certificate", UaStatusCodes.BadDecodingError)]
    public async Task MalformedGroupBrowseAndMethodResponsesAreRejectedWithoutRepeatingTheCall(string fault, uint expected)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture); server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); var calls = 0;
        var transport = ServerConfigurationTests.Local(server, response =>
        {
            if (response is TranslateBrowsePathsToNodeIdsResponse paths)
            {
                switch (fault)
                {
                    case "path-header": paths.ResponseHeader = null!; break;
                    case "path-service": paths.ResponseHeader.ServiceResult = UaStatusCodes.BadServerHalted; break;
                    case "path-count": paths.Results = Array.Empty<BrowsePathResult>(); break;
                    case "path-null": paths.Results![0] = null!; break;
                    case "path-error": paths.Results![0].StatusCode = UaStatusCodes.BadNoMatch; break;
                    case "path-incomplete": paths.Results![0].Targets![0].RemainingPathIndex = 0; break;
                    case "path-remote": paths.Results![0].Targets![0].TargetId = new(UaServerConfigurationIds.InstanceGetRejectedListId, ServerIndex: 1); break;
                    case "path-uri": paths.Results![0].Targets![0].TargetId = new(UaServerConfigurationIds.InstanceGetRejectedListId, NamespaceUri: "urn:remote"); break;
                    case "path-empty": paths.Results![0].Targets![0].TargetId = default; break;
                    case "path-no-targets": paths.Results![0].Targets = null; break;
                    case "path-empty-targets": paths.Results![0].Targets = Array.Empty<BrowsePathTarget>(); break;
                    case "path-many-targets": paths.Results![0].Targets = new[] { paths.Results[0].Targets![0], paths.Results[0].Targets![0] }; break;
                }
            }
            if (response is CallResponse call)
            {
                calls++; var result = call.Results![0];
                switch (fault)
                {
                    case "call-header": call.ResponseHeader = null!; break;
                    case "call-service": call.ResponseHeader.ServiceResult = UaStatusCodes.BadServerHalted; break;
                    case "call-error": result.StatusCode = UaStatusCodes.BadUserAccessDenied; break;
                    case "call-count": call.Results = Array.Empty<CallMethodResult>(); break;
                    case "call-inputs": result.InputArgumentResults = new[] { UaStatusCodes.Good }; break;
                    case "call-diagnostics": result.InputArgumentDiagnosticInfos = new[] { new UaDiagnosticInfo() }; break;
                    case "call-output": result.OutputArguments = Array.Empty<UaVariant>(); break;
                    case "call-type": result.OutputArguments![0] = UaVariant.FromBoolean(false); break;
                    case "call-matrix": result.OutputArguments![0] = new(UaBuiltInType.ByteString, Array.Empty<byte[]>(), true, new[] { 0 }); break;
                    case "call-certificate": result.OutputArguments![0] = new(UaBuiltInType.ByteString, new[] { Array.Empty<byte>() }, true); break;
                    case "call-null-certificate": result.OutputArguments![0] = new(UaBuiltInType.ByteString, new byte[][] { null! }, true); break;
                }
            }
            return response;
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaServerConfigurationClient(transport).GetCertificateGroupRejectedListAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(expected)); Assert.That(calls, Is.EqualTo(fault.StartsWith("path-", StringComparison.Ordinal) ? 0 : 1));
    }

    /// <summary>取消已完成的浏览响应或方法响应仍由客户端观察；前者不发送Call，后者不重试已经完成的读取。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationAtEitherResponseBoundaryIsObservedWithoutReplayingTheRead(bool afterCall)
    {
        using var cancellation = new CancellationTokenSource(); using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture); server.EnableServerConfiguration(); await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
        var calls = 0;
        var transport = ServerConfigurationTests.Local(server, response =>
        {
            if (response is CallResponse) calls++;
            if (afterCall ? response is CallResponse : response is TranslateBrowsePathsToNodeIdsResponse) cancellation.Cancel();
            return response;
        });
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await new UaServerConfigurationClient(transport).GetCertificateGroupRejectedListAsync(cancellationToken: cancellation.Token));
        Assert.That(calls, Is.EqualTo(afterCall ? 1 : 0));
        Assert.That(await new UaServerConfigurationClient(ServerConfigurationTests.Local(server)).GetCertificateGroupRejectedListAsync(), Is.Empty);
    }

    /// <summary>异步读取在准入后重查原认证、当前授予、取消和原图，拒绝的请求不返回公开证书，恢复后的相同读取正常完成。</summary>
    [TestCase("group", "retired")]
    [TestCase("root", "retired")]
    [TestCase("certificates", "retired")]
    [TestCase("group", "revoked")]
    [TestCase("root", "revoked")]
    [TestCase("certificates", "revoked")]
    [TestCase("group", "cancelled")]
    [TestCase("root", "cancelled")]
    [TestCase("certificates", "cancelled")]
    [TestCase("group", "model")]
    [TestCase("root", "model")]
    [TestCase("certificates", "model")]
    public async Task ReadsRecheckTheirOriginalAuthorityAndModelAfterAdmissionAndAllowAValidSuccessor(string operation, string fault)
    {
        using var cancellation = new CancellationTokenSource(); using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture); var configuration = server.EnableServerConfiguration();
        var users = server.EnableUserManagement(UserManagementTests.Options()); users.AddUser("admin", UserManagementTests.InitialPassword);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); var proof = UserManagementTests.Proof(users, "admin");
        var method = operation switch
        {
            "group" => UaServerConfigurationIds.InstanceGetRejectedListId,
            "root" => UaServerConfigurationIds.GetRejectedListInstanceId,
            _ => UaServerConfigurationIds.GetCertificatesInstanceId
        };
        var owner = operation == "group" ? UaServerConfigurationIds.DefaultApplicationGroup : UaServerConfigurationIds.InstanceId;
        var outputId = operation == "group" ? UaServerConfigurationIds.InstanceGetRejectedListOutputId
            : operation == "root" ? UaServerConfigurationIds.GetRejectedListOutputInstanceId : UaServerConfigurationIds.GetCertificatesOutputInstanceId;
        var reference = new UaModelReference(method, UaNodeIds.HasProperty, outputId); var checks = 0; var allowed = true;
        UaAuthorizationContext? context = null;
        context = new(server.AddressSpace, new UaAuthorizationPolicy(new()
        {
            ResolveRoles = _ =>
            {
                if (Interlocked.Increment(ref checks) == 2)
                {
                    if (fault == "retired") context!.Retire();
                    else if (fault == "cancelled") cancellation.Cancel();
                    else if (fault == "revoked") allowed = false;
                    else server.AddressSpace.ApplyUpdate(new(removedReferences: new[] { reference }));
                }
                return allowed ? new[] { UaRoleIds.SecurityAdmin } : Array.Empty<UaNodeId>();
            }
        }), new(UserTokenType.UserName, "admin", SecurityHandshakeFixture.ClientUri, new("configuration-read-session", 1)),
            MessageSecurityMode.SignAndEncrypt, server.TimeProvider, managedUser: proof);
        var request = new CallMethodRequest
        {
            ObjectId = owner,
            MethodId = method,
            InputArguments = operation == "certificates"
            ? new[] { new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)) } : Array.Empty<UaVariant>()
        };
        if (fault == "cancelled")
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await server.AddressSpace.CallAuthorizedAsync(request, context, cancellation.Token));
        else
        {
            var rejected = await server.AddressSpace.CallAuthorizedAsync(request, context, cancellation.Token);
            var expected = fault switch { "retired" => UaStatusCodes.BadSessionClosed, "revoked" => UaStatusCodes.BadUserAccessDenied, _ => UaStatusCodes.BadNodeIdUnknown };
            Assert.That(rejected.StatusCode, Is.EqualTo(expected)); Assert.That(rejected.OutputArguments, Is.Null.Or.Empty);
        }
        Assert.That(checks, Is.GreaterThanOrEqualTo(2));
        if (fault == "model") server.AddressSpace.ApplyUpdate(new(addedReferences: new[] { reference }));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
        var successor = await server.AddressSpace.CallAuthorizedAsync(request, UserManagementTests.Context(server, UserManagementTests.Proof(users, "admin")), default);
        Assert.That(successor.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        if (operation == "certificates") Assert.That((byte[][])successor.OutputArguments![1].Value!, Is.EqualTo(new[] { fixture.ServerCertificate.RawData }));
        else Assert.That((byte[][])successor.OutputArguments!.Single().Value!, Is.Empty);
    }

    /// <summary>远端可使用业务命名空间的证书组与方法身份；客户端沿标准浏览名定位且每次返回独占正文。</summary>
    [Test]
    public async Task GroupReadResolvesARealCustomGroupAndMethodWithoutUsingTheDefaultApplicationIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture); ConfigureUsers(server);
        var group = new UaNodeId("custom-certificate-group", 1); var method = new UaNodeId("custom-group-rejected", 1);
        server.AddressSpace.AddNode(new(group, NodeClass.Object, new(1, "CustomCertificateGroup"), default));
        var signature = new UaMethod(Array.Empty<Argument>(), UaServerConfigurationDeclarations.RejectedListMethod.Outputs,
            (context, token) =>
            {
                token.ThrowIfCancellationRequested();
                Assert.That(context.ObjectId, Is.EqualTo(group)); Assert.That(context.MethodId, Is.EqualTo(method));
                return ValueTask.FromResult(new CallMethodResult
                {
                    OutputArguments = new[] {
                    new UaVariant(UaBuiltInType.ByteString, new[] { fixture.ClientCertificate.RawData }, true) }
                });
            });
        server.AddressSpace.AddMethod(group, new(method, NodeClass.Method, new(0, "GetRejectedList"), default, method: signature),
            outputArgumentsId: new UaNodeId("custom-group-rejected/OutputArguments", 1));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = ServerConfigurationTests.Client(fixture); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(client); var first = await remote.GetCertificateGroupRejectedListAsync(group, timeout.Token);
        Assert.That(first, Is.EqualTo(new[] { fixture.ClientCertificate.RawData })); first[0][0] ^= 1;
        Assert.That(await remote.GetCertificateGroupRejectedListAsync(group, timeout.Token), Is.EqualTo(new[] { fixture.ClientCertificate.RawData }));
    }

    /// <summary>仅演示账户显式授予标准安全管理员，服务本身不创建任何部署默认凭据。</summary>
    private static void ConfigureUsers(UaServer server)
    {
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
    }

    /// <summary>陌生CA签发的完整客户端链在真实OPN被拒绝，客户端仍严格验证合法服务器而不关闭证书检查。</summary>
    private static async Task Reject(SecurityHandshakeFixture trusted, CertificateFixture rejected, string endpoint, CancellationToken token)
    {
        await using var client = new UaClient
        {
            ApplicationUri = CertificateFixture.ApplicationUri,
            TimeProvider = trusted.Clock,
            Security = new()
            {
                ApplicationCertificate = rejected.Application,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(rejected.Application, rejected.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(trusted.ServerCertificate, trusted.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = trusted.Validator,
                SecurityMode = MessageSecurityMode.SignAndEncrypt,
                SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256
            }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ConnectAsync(endpoint, token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
    }

    /// <summary>原始Call检查完整服务头与唯一结果，失败测试不借助高层方法替换协议错误。</summary>
    private static async Task<CallMethodResult> Call(UaClient client, UaNodeId owner, UaNodeId method, UaVariant[] arguments, CancellationToken token)
    {
        var response = await client.CallAsync(new() { MethodsToCall = new[] { new CallMethodRequest { ObjectId = owner, MethodId = method, InputArguments = arguments } } }, token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(response.Results, Has.Length.EqualTo(1)); return response.Results![0];
    }
}
