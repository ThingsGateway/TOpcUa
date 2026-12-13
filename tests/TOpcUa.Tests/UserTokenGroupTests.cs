using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>用户证书组通过真实加密会话、标准文件方法及重启验证，应用信任与用户信任不得互相授予权限。</summary>
public sealed class UserTokenGroupTests
{
    /// <summary>角色权限数据用于观察信任链更换后的真实授权，避免只断言内部缓存状态。</summary>
    private static readonly UaNodeId ProtectedValue = new("UserGroup.ChainProtectedValue", 1);
    /// <summary>真实应用通道及独立时钟由本测试类独占。</summary>
    private SecurityHandshakeFixture _fixture = null!;
    /// <summary>可被单独撤权的用户只拥有签名用途，不带应用URI。</summary>
    private X509Certificate2 _first = null!;
    /// <summary>另一用户证明撤权不能中断其它主体或应用通道。</summary>
    private X509Certificate2 _second = null!;
    /// <summary>独立应用根用于证明多目录候选及失败回滚，不能充当用户叶。</summary>
    private X509Certificate2 _additional = null!;

    /// <summary>每类签发一次身份，各例仍使用独立服务器、逻辑会话、事务和文件句柄。</summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new();
        _first = _fixture.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false, selfSigned: true);
        _second = _fixture.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false, selfSigned: true);
        _additional = CertificateFixture.CreateAuthority(null, "CN=User Group Application Root");
    }

    /// <summary>全部监听和会话先排空，最后释放本类拥有的私钥及应用链。</summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() { _additional.Dispose(); _second.Dispose(); _first.Dispose(); _fixture.Dispose(); }

    /// <summary>可选实例严格依赖实际认证消费者，声明可浏览但不能借声明执行私钥或目录副作用。</summary>
    [Test]
    public async Task OptionalUserGroupUsesItsStandardLayoutsAndHasNoApplicationKeySlot()
    {
        await using (var disabled = Server())
        {
            var configuration = disabled.EnableServerConfiguration();
            Assert.That(configuration.UserTokenTrustList, Is.Null);
            Assert.That(disabled.AddressSpace.TryGetNode(UaServerConfigurationIds.DefaultUserTokenGroup, out _), Is.False);
            Assert.That(disabled.AddressSpace.TryGetNode(UaTrustListIds.UserInstance, out _), Is.False);
            Assert.That(disabled.AddressSpace.TryGetNode(UaServerConfigurationIds.DefaultUserTokenGroupDeclaration, out _), Is.True);
            Assert.That(disabled.AddressSpace.TryGetNode(UaTrustListIds.UserDeclaration, out _), Is.True);
        }
        await using (var invalid = ServerConfigurationTests.Server(_fixture))
        {
            Assert.Throws<InvalidOperationException>(() => invalid.EnableServerConfiguration(new() { EnableUserTokenGroup = true }));
            Assert.That(invalid.Configuration, Is.Null);
            Assert.That(invalid.AddressSpace.TryGetNode(UaServerConfigurationIds.InstanceId, out _), Is.False);
            Assert.That(invalid.AddressSpace.TryGetNode(UaNodeIds.FileType, out _), Is.False);
        }
        await using var server = Server(); var enabled = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(_fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        var certificates = await new UaServerConfigurationClient(admin).GetCertificatesAsync(UaServerConfigurationIds.DefaultUserTokenGroup, timeout.Token);
        Assert.That(certificates.CertificateTypeIds, Is.Empty); Assert.That(certificates.Certificates, Is.Empty);
        var response = await admin.ReadAsync(new()
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = UaServerConfigurationIds.UserCertificateTypes, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaServerConfigurationIds.UserPurpose, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(response.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results![0].Value!.Value.Value, Is.Empty);
        Assert.That(response.Results[1].Value!.Value.Value, Is.EqualTo(UaServerConfigurationIds.UserCertificateType));
        var declaration = await server.AddressSpace.CallAsync(new()
        {
            ObjectId = UaServerConfigurationIds.DefaultUserTokenGroupDeclaration,
            MethodId = UaServerConfigurationIds.UserDeclarationGetRejectedListId
        }, timeout.Token);
        Assert.That(declaration.StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        Assert.That((await new UaTrustListClient(admin, UaTrustListIds.UserInstance).ReadAsync(cancellationToken: timeout.Token)).TrustedCertificates,
            Is.EquivalentTo(new[] { _first.RawData, _second.RawData }));
        Assert.That(enabled.GetCertificates().Certificates.Single(), Is.EqualTo(_fixture.ServerCertificate.RawData));
    }

    /// <summary>用户组没有应用私钥槽，四个私钥入口不能重定向至默认应用身份。</summary>
    [TestCase("request")]
    [TestCase("update")]
    [TestCase("self-signed")]
    [TestCase("delete")]
    public async Task UserGroupRejectsApplicationPrivateKeyOperations(string operation)
    {
        await using var server = Server(); var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); var group = UaServerConfigurationIds.DefaultUserTokenGroup;
        var error = Assert.Throws<UaException>(() =>
        {
            if (operation == "request") configuration.CreateSigningRequest(group, UaServerConfigurationIds.UserCertificateType);
            else if (operation == "update") configuration.UpdateCertificate(group, UaServerConfigurationIds.UserCertificateType, _first.RawData);
            else if (operation == "self-signed") configuration.CreateSelfSignedCertificate(group, UaServerConfigurationIds.UserCertificateType);
            else configuration.DeleteCertificate(group, UaServerConfigurationIds.UserCertificateType);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(configuration.GetTransactionDiagnostics().HasStarted, Is.False);
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(_fixture.ServerCertificate.RawData));
    }

    /// <summary>暂存、取消和生效分别核对真实验证器，调用方修改快照不能污染目录或原宿主验证器。</summary>
    [Test]
    public async Task UserTrustChangesOnlyAfterApplyAndNeverChangesApplicationTrust()
    {
        await using var server = Server(); var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); var users = configuration.UserTokenTrustList!;
        var application = server.CertificateValidator; var original = server.UserCertificateValidator;
        users.RemoveCertificate(_first.Thumbprint, true);
        Assert.That(users.Read().TrustedCertificates!.Single(), Is.EqualTo(_second.RawData));
        server.UserCertificateValidator.ValidateUserCertificate(_first);
        Assert.That(server.UserCertificateValidator, Is.SameAs(original));
        configuration.CancelChanges();
        Assert.That(users.Read().TrustedCertificates, Has.Length.EqualTo(2));
        users.Update(OnlySecond()); configuration.ApplyChanges();
        var error = Assert.Throws<UaException>(() => server.UserCertificateValidator.ValidateUserCertificate(_first));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUntrusted));
        server.UserCertificateValidator.ValidateUserCertificate(_second);
        original.ValidateUserCertificate(_first);
        Assert.That(server.CertificateValidator, Is.SameAs(application));
        Assert.That(configuration.GetCertificates().Certificates.Single(), Is.EqualTo(_fixture.ServerCertificate.RawData));
        var copy = users.Read(); copy.TrustedCertificates![0]![0] ^= 1;
        Assert.That(users.Read().TrustedCertificates!.Single(), Is.EqualTo(_second.RawData));
    }

    /// <summary>真实会话、后台授权和恢复均使用已提交目录；撤权只影响目标激活，重新添加后仍须重新认证。</summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task NewCertificateSessionsUseOnlyTheCommittedUserDirectory(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var server = Server(mode); var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var first = Client(_first, mode); await ServerConfigurationTests.Open(first, endpoint, timeout.Token);
        await using var second = Client(_second, mode); await ServerConfigurationTests.Open(second, endpoint, timeout.Token);
        using var recovery = first.CaptureSessionRecovery(); var token = first.AuthenticationToken;
        var authorization = server.FindSession(token).Authorization!; var subscription = authorization.ForSubscription();
        configuration.UserTokenTrustList!.Update(OnlySecond());
        await using (var staged = Client(_first, mode)) { await ServerConfigurationTests.Open(staged, endpoint, timeout.Token); await RequireRunning(staged, timeout.Token); }
        configuration.ApplyChanges();
        var denied = await Assert.ThrowsAsync<UaException>(async () => await RequireRunning(first, timeout.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        Assert.That(subscription.Check(UaNodeIds.ServerStatusState, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        Assert.That(first.Channel!.ClosedToken.IsCancellationRequested, Is.False);
        await RequireRunning(second, timeout.Token);
        await using (var rejected = Client(_first, mode))
        {
            await rejected.ConnectAsync(endpoint, timeout.Token);
            denied = await Assert.ThrowsAsync<UaException>(async () => await rejected.OpenSessionAsync(timeout.Token));
            Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        }
        await using var resumed = Client(_first, mode); await resumed.ConnectAsync(endpoint, timeout.Token);
        denied = await Assert.ThrowsAsync<UaException>(async () => await resumed.RecoverSessionAsync(recovery, timeout.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        configuration.UserTokenTrustList.AddCertificate(_first.RawData, true); configuration.ApplyChanges();
        Assert.That(subscription.Check(UaNodeIds.ServerStatusState, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        await resumed.RecoverSessionAsync(recovery, timeout.Token); Assert.That(resumed.AuthenticationToken, Is.EqualTo(token));
        await RequireRunning(resumed, timeout.Token); await RequireRunning(second, timeout.Token);
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates!.Single(), Is.EqualTo(_fixture.Certificates.Root.RawData));
    }

    /// <summary>两组修改共享原Session事务，诊断保留全部真实目标，取消或拥有者关闭均一起释放候选。</summary>
    [Test]
    public async Task BothDirectoriesShareTransactionOwnershipAndCancelTogether()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = Server(); var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var owner = ServerConfigurationTests.Client(_fixture); await ServerConfigurationTests.Open(owner, endpoint, timeout.Token);
        await using var foreign = ServerConfigurationTests.Client(_fixture); await ServerConfigurationTests.Open(foreign, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(owner);
        await new UaTrustListClient(owner, UaTrustListIds.UserInstance).RemoveCertificateAsync(_first.Thumbprint, true, timeout.Token);
        await new UaTrustListClient(owner).AddCertificateAsync(_additional.RawData, true, timeout.Token);
        var diagnostics = await remote.ReadTransactionDiagnosticsAsync(timeout.Token);
        Assert.That(diagnostics.AffectedTrustLists, Is.EqualTo(new[] { UaTrustListIds.UserInstance, UaTrustListIds.Instance }));
        Assert.That(diagnostics.AffectedCertificateGroups, Is.Empty); Assert.That(diagnostics.IsActive, Is.True);
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaTrustListClient(foreign).AddCertificateAsync(_additional.RawData, true, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending));
        error = await Assert.ThrowsAsync<UaException>(async () => await new UaServerConfigurationClient(foreign).ApplyChangesAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        await remote.CancelChangesAsync(timeout.Token);
        Assert.That(configuration.UserTokenTrustList!.Read().TrustedCertificates, Has.Length.EqualTo(2));
        Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(1));
        await new UaTrustListClient(owner, UaTrustListIds.UserInstance).RemoveCertificateAsync(_first.Thumbprint, true, timeout.Token);
        await new UaTrustListClient(owner).AddCertificateAsync(_additional.RawData, true, timeout.Token);
        await owner.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        Assert.That(configuration.GetTransactionDiagnostics().Result, Is.EqualTo(UaStatusCodes.BadRequestCancelledByRequest));
        Assert.That(configuration.UserTokenTrustList.Read().TrustedCertificates, Has.Length.EqualTo(2));
        await new UaTrustListClient(foreign, UaTrustListIds.UserInstance).RemoveCertificateAsync(_first.Thumbprint, true, timeout.Token);
        await new UaServerConfigurationClient(foreign).ApplyChangesAsync(timeout.Token);
        Assert.That(configuration.UserTokenTrustList.Read().TrustedCertificates!.Single(), Is.EqualTo(_second.RawData));
        await RequireRunning(foreign, timeout.Token);
    }

    /// <summary>文件资源按目录和真实Session隔离；用户写者阻止统一提交，失败不能遗留应用目录的准入锁。</summary>
    [Test]
    public async Task UserDirectoryFileHandlesBelongToTheirOriginalSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = Server(); var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true, MaximumTrustListBlockBytes = 97 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var owner = ServerConfigurationTests.Client(_fixture); await ServerConfigurationTests.Open(owner, endpoint, timeout.Token);
        await using var foreign = ServerConfigurationTests.Client(_fixture); await ServerConfigurationTests.Open(foreign, endpoint, timeout.Token);
        var users = new UaTrustListClient(owner, UaTrustListIds.UserInstance, blockSize: 97);
        var app = new UaTrustListClient(owner, blockSize: 97);
        await app.AddCertificateAsync(_additional.RawData, true, timeout.Token);
        var writer = await users.Files.OpenFileAsync(users.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaFileSystemClient(foreign).CloseFileAsync(users.NodeId, writer, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await new UaServerConfigurationClient(owner).ApplyChangesAsync(timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var reader = await app.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token);
        await app.Files.CloseFileAsync(app.NodeId, reader, timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await users.Files.WriteFileAsync(users.NodeId, writer, new byte[98], timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var bytes = UaMessageEncoding.EncodeExtension(OnlySecond()).Body!;
        for (var offset = 0; offset < bytes.Length; offset += users.Files.BlockSize)
            await users.Files.WriteFileAsync(users.NodeId, writer, bytes.AsSpan(offset, Math.Min(users.Files.BlockSize, bytes.Length - offset)).ToArray(), timeout.Token);
        Assert.That(await users.CloseAndUpdateAsync(writer, timeout.Token), Is.True);
        await new UaServerConfigurationClient(owner).ApplyChangesAsync(timeout.Token);
        Assert.That(configuration.UserTokenTrustList!.Read().TrustedCertificates!.Single(), Is.EqualTo(_second.RawData));
        reader = await users.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token);
        await owner.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
        while (configuration.UserTokenTrustList.OpenCount != 0) await Task.Delay(10, timeout.Token);
        Assert.That(configuration.UserTokenTrustList.CloseFailureCount, Is.Zero);
        var survivor = new UaTrustListClient(foreign, UaTrustListIds.UserInstance, blockSize: 97);
        await survivor.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token);
        await server.DisposeAsync();
        Assert.That(configuration.UserTokenTrustList.OpenCount, Is.Zero); Assert.That(configuration.TrustList.OpenCount, Is.Zero);
    }

    /// <summary>文件替换失败不能只发布半份配置；成功重启恢复两目录，缺失用户组消费者时明确拒绝启动恢复。</summary>
    [Test]
    public async Task UserDirectoryPersistsAtomicallyAndRequiresItsConsumerOnRestore()
    {
        var directory = Path.Combine(Path.GetTempPath(), "opcua-user-groups", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "identity.json");
        var options = new UaServerConfigurationOptions { EnableUserTokenGroup = true, CertificateFile = path, CertificatePassword = "group-fixture-password" };
        await using (var server = Server())
        {
            var configuration = server.EnableServerConfiguration(options); await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint());
            var app = server.CertificateValidator; var user = server.UserCertificateValidator;
            configuration.TrustList.AddCertificate(_additional.RawData, true); configuration.UserTokenTrustList!.Update(OnlySecond());
            Directory.CreateDirectory(path);
            var error = Assert.Throws<UaException>(() => configuration.ApplyChanges()); Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
            Assert.That(server.CertificateValidator, Is.SameAs(app)); Assert.That(server.UserCertificateValidator, Is.SameAs(user));
            Assert.That(configuration.TrustList.Read().TrustedCertificates, Has.Length.EqualTo(1)); Assert.That(configuration.UserTokenTrustList.Read().TrustedCertificates, Has.Length.EqualTo(2));
            Assert.That(configuration.GetTransactionDiagnostics().IsActive, Is.False); Assert.That(Directory.GetFiles(directory, "*.tmp"), Is.Empty);
            Directory.Delete(path);
            configuration.TrustList.AddCertificate(_additional.RawData, true); configuration.UserTokenTrustList.Update(OnlySecond()); configuration.ApplyChanges();
        }
        var stored = File.ReadAllBytes(path);
        await using (var invalid = Server())
        {
            Assert.Throws<InvalidDataException>(() => invalid.EnableServerConfiguration(new() { CertificateFile = path, CertificatePassword = options.CertificatePassword }));
            Assert.That(invalid.Configuration, Is.Null); Assert.That(File.ReadAllBytes(path), Is.EqualTo(stored));
        }
        await using var restored = Server(); var recovered = restored.EnableServerConfiguration(options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await restored.StartAsync(endpoint, timeout.Token);
        Assert.That(recovered.TrustList.Read().TrustedCertificates, Is.EquivalentTo(new[] { _fixture.Certificates.Root.RawData, _additional.RawData }));
        Assert.That(recovered.UserTokenTrustList!.Read().TrustedCertificates!.Single(), Is.EqualTo(_second.RawData));
        var rejected = Assert.Throws<UaException>(() => restored.UserCertificateValidator.ValidateUserCertificate(_first));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateUntrusted));
        await using var accepted = Client(_second); await ServerConfigurationTests.Open(accepted, endpoint, timeout.Token); await RequireRunning(accepted, timeout.Token);
        Assert.That(recovered.GetCertificates().Certificates.Single(), Is.EqualTo(_fixture.ServerCertificate.RawData));
    }

    /// <summary>只有解析成功且信任失败的用户叶进入用户组，根聚合去重，应用组不能泄漏用户拒绝材料。</summary>
    [Test]
    public async Task RejectedUserLeavesBelongToTheUserGroup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = Server(); var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        configuration.UserTokenTrustList!.Update(OnlySecond()); configuration.ApplyChanges();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var user = Client(_first); await user.ConnectAsync(endpoint, timeout.Token);
            var error = await Assert.ThrowsAsync<UaException>(async () => await user.OpenSessionAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        }
        await using var admin = ServerConfigurationTests.Client(_fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        var remote = new UaServerConfigurationClient(admin);
        Assert.That((await remote.GetCertificateGroupRejectedListAsync(UaServerConfigurationIds.DefaultApplicationGroup, timeout.Token)), Is.Empty);
        var rejected = await remote.GetCertificateGroupRejectedListAsync(UaServerConfigurationIds.DefaultUserTokenGroup, timeout.Token);
        Assert.That(rejected.Single(), Is.EqualTo(_first.RawData)); Assert.That((await remote.GetRejectedListAsync(timeout.Token)).Single(), Is.EqualTo(_first.RawData));
        rejected[0][0] ^= 1; Assert.That(configuration.GetRejectedList().Single(), Is.EqualTo(_first.RawData));
        Assert.That(configuration.UserTokenTrustList.Read().TrustedCertificates!.Single(), Is.EqualTo(_second.RawData));
        await RequireRunning(admin, timeout.Token);
    }

    /// <summary>用户仍可信而实际根发生变化时，原请求及订阅必须重算CA角色，不能保留旧链缓存的授权。</summary>
    [Test]
    public async Task TrustedSessionRefreshesCertificateAuthorityRolesWhenItsValidatedChainChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var user = _fixture.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
        var issuer = _fixture.Certificates.Issuer;
        var request = new CertificateRequest(issuer.SubjectName, issuer.PublicKey, HashAlgorithmName.SHA256);
        foreach (var extension in issuer.Extensions) request.CertificateExtensions.Add(extension);
        using var signingKey = _additional.GetRSAPrivateKey()!;
        using var crossSigned = request.Create(_additional.SubjectName, X509SignatureGenerator.CreateForRSA(signingKey, RSASignaturePadding.Pkcs1),
            CertificateFixture.Now.AddDays(-1), CertificateFixture.Now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = _fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            UserCertificateAuthentication = new()
            {
                CertificateValidator = new(new()
                {
                    TrustedCertificates = new[] { _fixture.Certificates.Root },
                    IssuerCertificates = new[] { issuer },
                    CheckRevocation = false,
                    TimeProvider = _fixture.Clock
                }),
                Validator = _ => true
            }
        };
        var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var role = server.Roles.AddRole("UserGroupChainReader");
        server.Roles.AddIdentity(role, new() { CriteriaType = IdentityCriteriaType.Thumbprint, Criteria = _fixture.Certificates.Root.Thumbprint });
        server.AddressSpace.AddNode(new(ProtectedValue, NodeClass.Variable, new(1, "ChainProtectedValue"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(42)), options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } } }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = Client(user); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var read = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = ProtectedValue, AttributeId = UaAttributeIds.Value } } };
        Assert.That((await client.ReadAsync(read, timeout.Token)).Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(42));
        var subscription = server.FindSession(client.AuthenticationToken).Authorization!.ForSubscription();
        Assert.That(subscription.Check(ProtectedValue, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        configuration.UserTokenTrustList!.Update(new()
        {
            SpecifiedLists = (uint)TrustListMasks.All,
            TrustedCertificates = new[] { _additional.RawData },
            IssuerCertificates = new[] { crossSigned.RawData },
            TrustedCrls = Array.Empty<byte[]>(),
            IssuerCrls = Array.Empty<byte[]>()
        });
        configuration.ApplyChanges();
        Assert.That((await client.ReadAsync(read, timeout.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(subscription.Check(ProtectedValue, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.Roles.AddIdentity(role, new() { CriteriaType = IdentityCriteriaType.Thumbprint, Criteria = _additional.Thumbprint });
        Assert.That((await client.ReadAsync(read, timeout.Token)).Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(subscription.Check(ProtectedValue, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        await RequireRunning(client, timeout.Token);
    }

    /// <summary>HTTPS正式服务入口复用用户Push目录；撤权失败不消费原挑战，恢复信任后可再激活原Session。</summary>
    [Test]
    public async Task HttpsCertificateSessionUsesTheCommittedUserDirectoryForRequestsAndReactivation()
    {
        await using var fixture = new HttpsCertificateUserFixture();
        var configuration = fixture.Server.Server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var original = configuration.UserTokenTrustList!.Read(); await fixture.StartAsync();
        using var http = new HttpsTestClient(new HttpsBinaryHandler(fixture.Server.SendAsync));
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        var token = fixture.Server.Budget.Token; await client.OpenSessionAsync(token); var session = client.AuthenticationToken;
        configuration.UserTokenTrustList.Update(new() { SpecifiedLists = (uint)TrustListMasks.All }); configuration.ApplyChanges();
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(HttpsServerFixture.ReadValue(), token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        error = await Assert.ThrowsAsync<UaException>(async () => await client.ReactivateSessionAsync(token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        Assert.That(fixture.UserCalls, Is.EqualTo(1));
        configuration.UserTokenTrustList.Update(original); configuration.ApplyChanges();
        await client.ReactivateSessionAsync(token); Assert.That(client.AuthenticationToken, Is.EqualTo(session));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), token)), Is.EqualTo(10));
        Assert.That(fixture.UserCalls, Is.EqualTo(2));
        await client.CloseSessionAsync(token);
    }

    /// <summary>全部配置预留同时锁住两目录；用户写者导致预留失败时，应用目录必须立即接受合法后继。</summary>
    [Test]
    public async Task ConfigurationFileReservationOwnsBothDirectoriesAndReleasesPartialAdmission()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = Server(); var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var admin = ServerConfigurationTests.Client(_fixture); await ServerConfigurationTests.Open(admin, endpoint, timeout.Token);
        var user = new UaTrustListClient(admin, UaTrustListIds.UserInstance); var app = new UaTrustListClient(admin);
        var writer = await user.Files.OpenFileAsync(user.NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, timeout.Token);
        var error = Assert.Throws<UaException>(() => configuration.ReserveConfigurationFile(null, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        var handle = await app.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token);
        await app.Files.CloseFileAsync(app.NodeId, handle, timeout.Token); await user.Files.CloseFileAsync(user.NodeId, writer, timeout.Token);
        var reservation = configuration.ReserveConfigurationFile(null, timeout.Token);
        error = await Assert.ThrowsAsync<UaException>(async () => await user.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        error = await Assert.ThrowsAsync<UaException>(async () => await app.OpenWithMasksAsync((uint)TrustListMasks.All, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        configuration.ReleaseConfigurationFile(new object());
        error = Assert.Throws<UaException>(() => configuration.UserTokenTrustList!.Update(OnlySecond()));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTransactionPending));
        configuration.ReleaseConfigurationFile(reservation);
        Assert.That((await user.ReadAsync(cancellationToken: timeout.Token)).TrustedCertificates, Has.Length.EqualTo(2));
        Assert.That((await app.ReadAsync(cancellationToken: timeout.Token)).TrustedCertificates!.Single(), Is.EqualTo(_fixture.Certificates.Root.RawData));
        configuration.UserTokenTrustList!.Update(OnlySecond()); configuration.CancelChanges();
    }

    /// <summary>空闲会话与后台证明不能保留旧完整信任目录，回收旧目录后仍须准确发现下一次访问的撤权。</summary>
    [Test]
    public async Task IdleCertificateSessionsDoNotRetainRetiredTrustDirectories()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = Server(); var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = Client(_first); await ServerConfigurationTests.Open(client, endpoint, timeout.Token);
        var authorization = server.FindSession(client.AuthenticationToken).Authorization!; var subscription = authorization.ForSubscription();
        var retired = ObserveUserDirectory(server);
        configuration.UserTokenTrustList!.Update(OnlySecond()); configuration.ApplyChanges();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Assert.That(retired.TryGetTarget(out _), Is.False, "An idle activation retained the old complete trust directory.");
        var error = await Assert.ThrowsAsync<UaException>(async () => await RequireRunning(client, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        Assert.That(subscription.Check(UaNodeIds.ServerStatusState, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        await using var successor = Client(_second); await ServerConfigurationTests.Open(successor, endpoint, timeout.Token);
        await RequireRunning(successor, timeout.Token);
        GC.KeepAlive(authorization); GC.KeepAlive(subscription);
    }

    /// <summary>独立调用帧只产生弱引用，验证GC时不让测试自身的局部变量延长目录寿命。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<UaCertificateValidator> ObserveUserDirectory(UaServer server) => new(server.UserCertificateValidator);

    /// <summary>真实服务器仅显式授予测试管理员，两个用户证书目录独立于应用根和应用验证器。</summary>
    private UaServer Server(MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt)
    {
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = _fixture.ServerOptions(mode),
            UserCertificateAuthentication = new() { CertificateValidator = new(new() { TrustedCertificates = new[] { _first, _second }, TimeProvider = _fixture.Clock }), Validator = _ => true }
        };
        server.EnableUserManagement(UserManagementTests.Options()).AddUser("admin", UserManagementTests.InitialPassword);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, RoleManagementTests.Rule("admin"));
        return server;
    }

    /// <summary>每个测试客户端独占物理通道和Session，只借用测试类持有的证书私钥。</summary>
    private UaClient Client(X509Certificate2 user, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        TimeProvider = _fixture.Clock,
        Security = _fixture.ClientOptions(mode),
        CertificateIdentity = new() { Certificate = user }
    };

    /// <summary>部分更新只改变用户受信叶，未选择的CRL及签发者保持原目录。</summary>
    private TrustListDataType OnlySecond() => new() { SpecifiedLists = (uint)TrustListMasks.TrustedCertificates, TrustedCertificates = new[] { _second.RawData } };

    /// <summary>逐项检查真实协议结果，空响应、服务故障或错误类型不能冒充合法后继业务。</summary>
    private static async Task RequireRunning(UaClient client, CancellationToken token)
    {
        var response = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } } }, token);
        Assert.That(response.Results, Has.Length.EqualTo(1)); Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results[0].Value!.Value.GetInt32(), Is.EqualTo((int)ServerState.Running));
    }
}
