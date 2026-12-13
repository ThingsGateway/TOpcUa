using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实 TCP 通道验证逻辑会话迁移、挑战轮换、订阅保留和失败后原通道的业务完整性。
/// </summary>
public sealed class SessionRecoveryTests
{
    /// <summary>
    /// 测试变量使用业务字符串身份，标准属性与协议状态仍使用生成常量。
    /// </summary>
    private static readonly UaNodeId ValueId = new("RecoveryValue", 1);

    /// <summary>
    /// 全组共享离线签发者，应用和用户私钥由每个用例独立释放。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 在 TCP 测试之前创建不依赖系统证书存储的签发者。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 全部监听器和客户端退出后释放签发者。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>
    /// 传统 RSA、PSS、ECC CBC、ECC AEAD 和 RSA-DH 分别覆盖活通道迁移与真实断线后的恢复。
    /// </summary>
    public static IEnumerable<TestCaseData> RecoveryCases()
    {
        foreach (var policy in new[] { UaSecurityPolicies.Basic256Sha256, UaSecurityPolicies.Aes256_Sha256_RsaPss,
            UaSecurityPolicies.ECC_nistP256, UaSecurityPolicies.ECC_nistP256_AesGcm, UaSecurityPolicies.RSA_DH_AesGcm })
            foreach (var mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
                foreach (var identity in new[] { UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.Certificate })
                    foreach (var offline in new[] { false, true })
                        yield return new TestCaseData(policy, mode, identity, offline).SetName("SessionRecovery_"
                            + policy[(policy.IndexOf('#') + 1)..] + "_" + mode + "_" + identity + (offline ? "_Disconnected" : "_Live"));
    }

    /// <summary>
    /// 合法迁移保持认证、监控项和重传；匿名Sign准确拒绝且不破坏原订阅，目标通道仍可新建会话。
    /// </summary>
    [TestCaseSource(nameof(RecoveryCases))]
    public async Task RecoveredSessionPreservesIdentitySubscriptionsAndReplay(string policy, MessageSecurityMode mode, UserTokenType identity, bool offline)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var serverCertificate = CreateCertificate(policy, SecurityHandshakeFixture.ServerUri);
        using var clientCertificate = CreateCertificate(policy, SecurityHandshakeFixture.ClientUri);
        using var userCertificate = CreateCertificate(policy, null);
        var validator = new UaCertificateValidator(_issuer.Options());
        var clock = new CertificateClock(CertificateFixture.Now);
        var password = "恢复密码-中文-123"u8.ToArray();
        var calls = 0;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = new UaServerSecurityOptions
            {
                ApplicationCertificate = serverCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(serverCertificate, _issuer.Issuer),
                CertificateValidator = validator,
                SecurityMode = mode,
                SecurityPolicyUri = policy
            },
            UserNameValidator = (name, value) =>
            {
                Interlocked.Increment(ref calls);
                return name == "recovery-user" && value.SequenceEqual(password);
            },
            UserCertificateAuthentication = new UaUserCertificateAuthentication
            {
                CertificateValidator = validator,
                Validator = certificate =>
                {
                    Interlocked.Increment(ref calls);
                    return certificate.RawDataMemory.Span.SequenceEqual(userCertificate.RawDataMemory.Span);
                }
            }
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var security = new UaClientSecurityOptions
        {
            ApplicationCertificate = clientCertificate,
            ApplicationCertificateChain = CertificateFixture.EncodeChain(clientCertificate, _issuer.Issuer),
            ServerCertificate = CertificateFixture.EncodeChain(serverCertificate, _issuer.Issuer),
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
            CertificateValidator = validator,
            SecurityMode = mode,
            SecurityPolicyUri = policy
        };
        var user = identity == UserTokenType.UserName ? new UaUserNameIdentity { UserName = "recovery-user", PasswordUtf8 = password } : null;
        var certificateIdentity = identity == UserTokenType.Certificate ? new UaUserCertificateIdentity { Certificate = userCertificate } : null;
        await using var original = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Security = security,
            UserIdentity = user,
            CertificateIdentity = certificateIdentity,
            TimeProvider = clock
        };
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        var token = original.AuthenticationToken;
        var subscription = await original.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, timeout.Token);
        var item = await original.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 7, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true } } }
        }, timeout.Token);
        Assert.That(item.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var initial = await original.PublishAsync(new PublishRequest(), timeout.Token);
        var body = initial.NotificationMessage.NotificationData!.Single().Body!.AsSpan().ToArray();
        using var recovery = original.CaptureSessionRecovery();
        if (identity == UserTokenType.Anonymous && mode == MessageSecurityMode.Sign)
        {
            if (offline) await original.DisposeAsync();
            await using var denied = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, Security = security, TimeProvider = clock };
            await denied.ConnectAsync(endpoint, timeout.Token);
            var failure = await Assert.ThrowsAsync<UaException>(async () => await denied.RecoverSessionAsync(recovery, timeout.Token));
            Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityChangeNotSupported));
            Assert.That(denied.AuthenticationToken.IsNull, Is.True);
            if (!offline)
            {
                Assert.That(original.AuthenticationToken, Is.EqualTo(token));
                var replay = await original.RepublishAsync(new()
                {
                    SubscriptionId = subscription.SubscriptionId,
                    RetransmitSequenceNumber = initial.NotificationMessage.SequenceNumber
                }, timeout.Token);
                Assert.That(replay.NotificationMessage.SequenceNumber, Is.EqualTo(initial.NotificationMessage.SequenceNumber));
                Assert.That(replay.NotificationMessage.PublishTime, Is.EqualTo(initial.NotificationMessage.PublishTime));
                Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(body));
                var write = await original.WriteAsync(new()
                {
                    NodesToWrite = new[] { new WriteValue { NodeId = ValueId,
                    AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromUInt64(ulong.MaxValue - 1)) } }
                }, timeout.Token);
                Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
                var changed = await original.PublishAsync(new(), timeout.Token);
                for (var attempt = 0; changed.NotificationMessage.NotificationData is not { Length: > 0 } && attempt < 8; attempt++)
                {
                    Assert.That(changed.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
                    Assert.That(changed.SubscriptionId, Is.EqualTo(subscription.SubscriptionId));
                    changed = await original.PublishAsync(new(), timeout.Token);
                }
                Assert.That(changed.SubscriptionId, Is.EqualTo(subscription.SubscriptionId));
                Assert.That(changed.NotificationMessage.SequenceNumber, Is.EqualTo(initial.NotificationMessage.SequenceNumber + 1));
                Assert.That(changed.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
                var change = (DataChangeNotification)UaMessageEncoding.DecodeExtension(changed.NotificationMessage.NotificationData!.Single())!;
                Assert.That(change.MonitoredItems!.Single().ClientHandle, Is.EqualTo(7));
                Assert.That(change.MonitoredItems!.Single().Value.Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue - 1));
                await RequireValueAsync(original, ulong.MaxValue - 1, timeout.Token);
                await original.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
            }
            await denied.OpenSessionAsync(timeout.Token);
            Assert.That(denied.AuthenticationToken, Is.Not.EqualTo(token));
            await RequireValueAsync(denied, offline ? ulong.MaxValue : ulong.MaxValue - 1, timeout.Token);
            await denied.CloseSessionAsync(new() { DeleteSubscriptions = true }, timeout.Token);
            Assert.That(calls, Is.Zero);
            CryptographicOperations.ZeroMemory(password);
            return;
        }
        UaClient next;
        if (offline)
        {
            await original.DisposeAsync();
            next = new UaClient
            {
                ApplicationUri = SecurityHandshakeFixture.ClientUri,
                Security = security,
                UserIdentity = user,
                CertificateIdentity = certificateIdentity,
                TimeProvider = clock
            };
            await next.ConnectAsync(endpoint, timeout.Token);
            await next.RecoverSessionAsync(recovery, timeout.Token);
        }
        else next = await original.ReconnectAsync(timeout.Token);
        await using (next)
        {
            Assert.That(next.AuthenticationToken, Is.EqualTo(token));
            var replay = await next.RepublishAsync(new RepublishRequest
            {
                SubscriptionId = subscription.SubscriptionId,
                RetransmitSequenceNumber = initial.NotificationMessage.SequenceNumber
            }, timeout.Token);
            Assert.That(replay.NotificationMessage.SequenceNumber, Is.EqualTo(initial.NotificationMessage.SequenceNumber));
            Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(body));
            await RequireValueAsync(next, ulong.MaxValue, timeout.Token);
            var write = await next.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[] { new WriteValue { NodeId = ValueId,
                AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue - 1)) } }
            }, timeout.Token);
            Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            await RequireValueAsync(next, ulong.MaxValue - 1, timeout.Token);
            if (!offline)
            {
                var rejected = await Assert.ThrowsAsync<UaException>(async () => await original.ReadAsync(ReadValue(), timeout.Token));
                Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelIdInvalid));
                Assert.That(original.AuthenticationToken.IsNull, Is.True);
            }
            await using var third = await next.ReconnectAsync(timeout.Token);
            Assert.That(third.AuthenticationToken, Is.EqualTo(token));
            await RequireValueAsync(third, ulong.MaxValue - 1, timeout.Token);
            await third.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
            Assert.That(() => third.CaptureSessionRecovery(), Throws.InvalidOperationException);
        }
        Assert.That(calls, Is.EqualTo(identity == UserTokenType.Anonymous ? 0 : 3));
        CryptographicOperations.ZeroMemory(password);
    }

    /// <summary>
    /// 同一应用的新通道必须证明最新挑战；旧快照重放失败后不能破坏当前通道或消耗正确挑战。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, TestName = "SessionRecovery_StaleChallengeSign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, TestName = "SessionRecovery_StaleChallengeEncrypt")]
    public async Task StaleRecoveryCannotDisplaceTheCurrentChannel(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        var user = new UaUserNameIdentity { UserName = "challenge-user", PasswordUtf8 = "challenge-password"u8.ToArray() };
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(mode),
            UserNameValidator = (name, password) => name == "challenge-user" && password.SequenceEqual("challenge-password"u8)
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var original = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(mode),
            UserIdentity = user
        };
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        using var stale = original.CaptureSessionRecovery();
        await using var current = await original.ReconnectAsync(timeout.Token);
        await using var rejected = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(mode),
            UserIdentity = user
        };
        await rejected.ConnectAsync(endpoint, timeout.Token);
        var failure = await Assert.ThrowsAsync<UaException>(async () => await rejected.RecoverSessionAsync(stale, timeout.Token));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        Assert.That(rejected.AuthenticationToken.IsNull, Is.True);
        await RequireValueAsync(current, ulong.MaxValue, timeout.Token);
        using var fresh = current.CaptureSessionRecovery();
        await rejected.RecoverSessionAsync(fresh, timeout.Token);
        Assert.That(rejected.AuthenticationToken, Is.EqualTo(current.AuthenticationToken));
        await RequireValueAsync(rejected, ulong.MaxValue, timeout.Token);
    }

    /// <summary>
    /// 两个真实有效账户也不能在新通道上互换会话身份，拒绝不刷新或消费原会话挑战。
    /// </summary>
    [TestCase(UserTokenType.UserName, TestName = "SessionRecovery_RejectDifferentUserName")]
    [TestCase(UserTokenType.Certificate, TestName = "SessionRecovery_RejectDifferentUserCertificate")]
    public async Task DifferentAuthenticatedUserCannotMoveTheSession(UserTokenType type)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        using var firstUser = fixture.Certificates.CreateApplication(null);
        using var secondUser = fixture.Certificates.CreateApplication(null);
        var userValidator = new UaCertificateValidator(fixture.Certificates.Options());
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        var password = "recovery-password"u8.ToArray();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(mode),
            UserNameValidator = (name, actual) => (name == "first" || name == "second") && actual.SequenceEqual(password),
            UserCertificateAuthentication = new UaUserCertificateAuthentication
            {
                CertificateValidator = userValidator,
                Validator = certificate => certificate.RawDataMemory.Span.SequenceEqual(firstUser.RawDataMemory.Span)
                    || certificate.RawDataMemory.Span.SequenceEqual(secondUser.RawDataMemory.Span)
            }
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var original = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(mode),
            UserIdentity = type == UserTokenType.UserName ? new UaUserNameIdentity { UserName = "first", PasswordUtf8 = password } : null,
            CertificateIdentity = type == UserTokenType.Certificate ? new UaUserCertificateIdentity { Certificate = firstUser } : null
        };
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        using var recovery = original.CaptureSessionRecovery();
        await using var second = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(mode),
            UserIdentity = type == UserTokenType.UserName ? new UaUserNameIdentity { UserName = "second", PasswordUtf8 = password } : null,
            CertificateIdentity = type == UserTokenType.Certificate ? new UaUserCertificateIdentity { Certificate = secondUser } : null
        };
        await second.ConnectAsync(endpoint, timeout.Token);
        var denied = await Assert.ThrowsAsync<UaException>(async () => await second.RecoverSessionAsync(recovery, timeout.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityChangeNotSupported));
        Assert.That(second.AuthenticationToken.IsNull, Is.True);
        await RequireValueAsync(original, ulong.MaxValue, timeout.Token);
        await using var correct = await original.ReconnectAsync(timeout.Token);
        await RequireValueAsync(correct, ulong.MaxValue, timeout.Token);
        CryptographicOperations.ZeroMemory(password);
    }

    /// <summary>
    /// 服务端独立核对创建证书，知道 Token 且具有同 URI 的另一受信应用私钥仍不能盗用会话。
    /// </summary>
    [Test]
    public async Task AnotherTrustedApplicationCannotStealARecordedSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        using var otherCertificate = fixture.Certificates.CreateApplication(SecurityHandshakeFixture.ClientUri);
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(mode) };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var original = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock, Security = fixture.ClientOptions(mode) };
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        using var recovery = original.CaptureSessionRecovery();
        var protection = UaSecurityPolicy.Resolve(UaSecurityPolicies.Basic256Sha256).CreateProtection(mode,
            otherCertificate, fixture.ServerCertificate, CertificateFixture.EncodeChain(otherCertificate, fixture.Certificates.Issuer),
            CertificateFixture.EncodeChain(fixture.ServerCertificate, fixture.Certificates.Issuer));
        using var attacker = new UaSecureTestPeer(protection, mode, fixture.Clock);
        await attacker.ConnectAsync(endpoint, timeout.Token);
        attacker.AuthenticationToken = recovery.Metadata.AuthenticationToken;
        using var key = otherCertificate.GetRSAPrivateKey()!;
        var proof = key.SignData(recovery.Metadata.ServerCertificate!.Concat(recovery.Metadata.ServerNonce!).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var denied = await attacker.RequestAsync(new ActivateSessionRequest
        {
            ClientSignature = new SignatureData
            {
                Algorithm = UaBasic256Sha256Parameters.AsymmetricSignatureUri,
                Signature = proof
            },
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, timeout.Token);
        Assert.That(denied.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadCertificateInvalid));
        await RequireValueAsync(original, ulong.MaxValue, timeout.Token);
        await using var correct = await original.ReconnectAsync(timeout.Token);
        await RequireValueAsync(correct, ulong.MaxValue, timeout.Token);
    }

    /// <summary>
    /// 两个并行恢复竞争同一最新挑战，只能有一个成功绑定；失败通道仍可创建自己的新会话。
    /// </summary>
    [Test]
    public async Task ConcurrentRecoveryHasOneWinnerAndTheLoserCanCreateANewSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(mode) };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var original = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock, Security = fixture.ClientOptions(mode) };
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        using var recovery = original.CaptureSessionRecovery();
        await using var first = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock, Security = fixture.ClientOptions(mode) };
        await using var second = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock, Security = fixture.ClientOptions(mode) };
        await first.ConnectAsync(endpoint, timeout.Token);
        await second.ConnectAsync(endpoint, timeout.Token);
        var outcomes = await Task.WhenAll(TryRecoveryAsync(first, recovery, timeout.Token), TryRecoveryAsync(second, recovery, timeout.Token));
        Assert.That(outcomes.Count(value => value == UaStatusCodes.Good), Is.EqualTo(1));
        Assert.That(outcomes.Count(value => value == UaStatusCodes.BadApplicationSignatureInvalid), Is.EqualTo(1));
        var winner = outcomes[0] == UaStatusCodes.Good ? first : second;
        var loser = ReferenceEquals(winner, first) ? second : first;
        Assert.That(winner.AuthenticationToken, Is.EqualTo(original.AuthenticationToken));
        Assert.That(loser.AuthenticationToken.IsNull, Is.True);
        await RequireValueAsync(winner, ulong.MaxValue, timeout.Token);
        await loser.OpenSessionAsync(timeout.Token);
        Assert.That(loser.AuthenticationToken, Is.Not.EqualTo(winner.AuthenticationToken));
        await RequireValueAsync(loser, ulong.MaxValue, timeout.Token);
    }

    /// <summary>
    /// 离线会话仍计入容量，过期后创建入口主动归还名额；过期快照不能取代新会话。
    /// </summary>
    [Test]
    public async Task OfflineSessionsRemainBoundedAndExpirationReclaimsAdmission()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock) { MaximumSessions = 1 };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var original = new UaClient { TimeProvider = clock };
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        using var expired = original.CaptureSessionRecovery();
        var oldToken = original.AuthenticationToken;
        await original.DisposeAsync();
        await using var next = new UaClient { TimeProvider = clock };
        await next.ConnectAsync(endpoint, timeout.Token);
        var denied = await Assert.ThrowsAsync<UaException>(async () => await next.OpenSessionAsync(timeout.Token));
        Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySessions));
        clock.Advance(TimeSpan.FromMinutes(1));
        await next.OpenSessionAsync(timeout.Token);
        Assert.That(next.AuthenticationToken, Is.Not.EqualTo(oldToken));
        await RequireValueAsync(next, ulong.MaxValue, timeout.Token);
        await using var stale = new UaClient { TimeProvider = clock };
        await stale.ConnectAsync(endpoint, timeout.Token);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await stale.RecoverSessionAsync(expired, timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        await RequireValueAsync(next, ulong.MaxValue, timeout.Token);
    }

    /// <summary>
    /// 精确闲置边界退役会话和本地恢复输入，旧快照不能复活，当前通道仍可建立新的逻辑会话。
    /// </summary>
    [Test]
    public async Task ExactExpirationRetiresRecoveryAndAllowsAnotherSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { TimeProvider = clock };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var first = client.AuthenticationToken;
        clock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        await using var recovered = await client.ReconnectAsync(timeout.Token);
        Assert.That(recovered.AuthenticationToken, Is.EqualTo(first));
        clock.Advance(TimeSpan.FromMinutes(1));
        var expired = await Assert.ThrowsAsync<UaException>(async () => await recovered.ReadAsync(ReadValue(), timeout.Token));
        Assert.That(expired!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(() => recovered.CaptureSessionRecovery(), Throws.InvalidOperationException);
        await recovered.OpenSessionAsync(timeout.Token);
        Assert.That(recovered.AuthenticationToken, Is.Not.EqualTo(first));
        await RequireValueAsync(recovered, ulong.MaxValue, timeout.Token);
    }

    /// <summary>
    /// 调用前取消及已释放输入都不消费服务器挑战，合法快照在同一目标通道继续可用。
    /// </summary>
    [Test]
    public async Task CancelledOrDisposedRecoveryLeavesTheOriginalSessionUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new UaServer();
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var original = new UaClient();
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        using var recovery = original.CaptureSessionRecovery();
        using var disposed = original.CaptureSessionRecovery();
        disposed.Dispose();
        await using var target = new UaClient();
        await target.ConnectAsync(endpoint, timeout.Token);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await target.RecoverSessionAsync(recovery, cancellation.Token));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await target.RecoverSessionAsync(disposed, timeout.Token));
        Assert.That(target.AuthenticationToken.IsNull, Is.True);
        await RequireValueAsync(original, ulong.MaxValue, timeout.Token);
        await target.RecoverSessionAsync(recovery, timeout.Token);
        Assert.That(target.AuthenticationToken, Is.EqualTo(original.AuthenticationToken));
        await RequireValueAsync(target, ulong.MaxValue, timeout.Token);
    }

    /// <summary>
    /// 同一用户迁移后保留浏览和历史空闲续点，旧连接释放不清理新绑定，游标消费后名额准确归还。
    /// </summary>
    [Test]
    public async Task BrowseAndHistoryContinuationsSurviveChannelMigration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var store = new UaMemoryHistoryStore();
        await using var server = new UaServer
        {
            HistoryStore = store,
            HistoryOptions = new UaHistoryOptions { PageSize = 1, MaximumContinuationPoints = 1 }
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "RecoveryHistory"),
            new UaLocalizedText("RecoveryHistory"), UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(0)), options: new UaNodeOptions
            { AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite, Historizing = true }));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, ValueId);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var original = new UaClient();
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        var origin = DateTime.UtcNow.AddMinutes(-1);
        var inserted = await original.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
        {
            UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = ValueId, PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = Enumerable.Range(1, 3).Select(index => new UaDataValue(UaVariant.FromUInt64((ulong)index), SourceTimestamp: origin.AddSeconds(index))).ToArray() })
        }
        }, timeout.Token);
        Assert.That(inserted.Results!.Single().OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good }));
        var history = new HistoryReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Source,
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadRawModifiedDetails { StartTime = origin, EndTime = origin.AddSeconds(4) }),
            NodesToRead = new[] { new HistoryReadValueId { NodeId = ValueId } }
        };
        var firstHistory = (await original.HistoryReadAsync(history, timeout.Token)).Results!.Single();
        Assert.That(firstHistory.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(firstHistory.ContinuationPoint, Has.Length.EqualTo(16));
        Assert.That(((HistoryData)UaMessageEncoding.DecodeExtension(firstHistory.HistoryData)!).DataValues!.Single().Value!.Value.GetUInt64(), Is.EqualTo(1));
        var browse = new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription { NodeId = UaNodeIds.ObjectsFolder,
            BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, ResultMask = UaBrowseResultMasks.All } }
        };
        var full = (await original.BrowseAsync(browse, timeout.Token)).Results!.Single().References!;
        Assert.That(full.Length, Is.GreaterThan(1));
        browse.RequestedMaxReferencesPerNode = 1;
        var firstBrowse = (await original.BrowseAsync(browse, timeout.Token)).Results!.Single();
        Assert.That(firstBrowse.ContinuationPoint, Has.Length.EqualTo(16));
        await using var next = await original.ReconnectAsync(timeout.Token);
        await original.DisposeAsync();
        var references = new List<ReferenceDescription>(firstBrowse.References!);
        var continuation = firstBrowse.ContinuationPoint;
        while (continuation is { Length: > 0 })
        {
            Assert.That(references.Count, Is.LessThan(full.Length));
            var page = (await next.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation } }, timeout.Token)).Results!.Single();
            Assert.That(page.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            references.AddRange(page.References!);
            continuation = page.ContinuationPoint;
        }
        Assert.That(references.Select(item => item.NodeId), Is.EqualTo(full.Select(item => item.NodeId)));
        var historyToken = firstHistory.ContinuationPoint;
        var values = new List<ulong> { 1 };
        while (historyToken is { Length: > 0 })
        {
            Assert.That(values.Count, Is.LessThan(3));
            history.NodesToRead![0].ContinuationPoint = historyToken;
            var page = (await next.HistoryReadAsync(history, timeout.Token)).Results!.Single();
            Assert.That(page.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            values.AddRange(((HistoryData)UaMessageEncoding.DecodeExtension(page.HistoryData)!).DataValues!.Select(item => item.Value!.Value.GetUInt64()));
            historyToken = page.ContinuationPoint;
        }
        Assert.That(values, Is.EqualTo(new ulong[] { 1, 2, 3 }));
        history.NodesToRead![0].ContinuationPoint = firstHistory.ContinuationPoint;
        Assert.That((await next.HistoryReadAsync(history, timeout.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        history.NodesToRead[0].ContinuationPoint = null;
        Assert.That((await next.HistoryReadAsync(history, timeout.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 显式生成 ActivateSession 服务在原通道重认证后也要更新恢复输入，不能继续持有已消费的旧挑战。
    /// </summary>
    [Test]
    public async Task DirectReactivationRefreshesTheRecoverableChallenge()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = new SecurityHandshakeFixture();
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(mode) };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock, Security = fixture.ClientOptions(mode) };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var before = client.CaptureSessionRecovery();
        using var key = fixture.ClientCertificate.GetRSAPrivateKey()!;
        var signature = key.SignData(before.Metadata.ServerCertificate!.Concat(before.Metadata.ServerNonce!).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        await client.ActivateSessionAsync(new ActivateSessionRequest
        {
            ClientSignature = new SignatureData
            {
                Algorithm = UaBasic256Sha256Parameters.AsymmetricSignatureUri,
                Signature = signature
            },
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, timeout.Token);
        await using var recovered = await client.ReconnectAsync(timeout.Token);
        Assert.That(recovered.AuthenticationToken, Is.EqualTo(client.AuthenticationToken));
        await RequireValueAsync(recovered, ulong.MaxValue, timeout.Token);
    }

    /// <summary>
    /// 尚未首次激活的会话只能在创建通道完成认证，即使新通道持有正确应用密钥和挑战也不得迁移。
    /// </summary>
    [Test]
    public async Task UnactivatedSessionsCannotLeaveTheCreatingChannel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = new SecurityHandshakeFixture();
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(mode) };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var first = new UaSecureTestPeer(fixture, mode);
        using var second = new UaSecureTestPeer(fixture, mode);
        await first.ConnectAsync(endpoint, timeout.Token);
        await second.ConnectAsync(endpoint, timeout.Token);
        var created = (CreateSessionResponse)await first.RequestAsync(new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ClientUri },
            ClientCertificate = fixture.ClientOptions(mode).ApplicationCertificateChain.ToArray(),
            ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SessionNonceLength),
            RequestedSessionTimeout = 60000
        }, timeout.Token);
        first.AuthenticationToken = created.AuthenticationToken;
        second.AuthenticationToken = created.AuthenticationToken;
        using var key = fixture.ClientCertificate.GetRSAPrivateKey()!;
        var signature = key.SignData(created.ServerCertificate!.Concat(created.ServerNonce!).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var activate = new ActivateSessionRequest
        {
            ClientSignature = new SignatureData
            {
                Algorithm = UaBasic256Sha256Parameters.AsymmetricSignatureUri,
                Signature = signature
            },
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        };
        Assert.That((await second.RequestAsync(activate, timeout.Token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        Assert.That((await first.RequestAsync(activate, timeout.Token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var read = (ReadResponse)await first.RequestAsync(ReadValue(), timeout.Token);
        Assert.That(read.Results!.Single().Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 并行竞争只捕获可观察的协议结果，非协议异常继续使测试失败。
    /// </summary>
    private static async Task<uint> TryRecoveryAsync(UaClient client, UaSessionRecovery recovery, CancellationToken cancellationToken)
    {
        try
        {
            await client.RecoverSessionAsync(recovery, cancellationToken);
            return UaStatusCodes.Good;
        }
        catch (UaException exception) { return exception.StatusCode; }
    }

    /// <summary>
    /// 密码计划决定应用与用户签名的密钥族；测试只选定已列出的 P256 或 RSA 策略。
    /// </summary>
    private X509Certificate2 CreateCertificate(string policy, string? uri)
        => policy.Contains("ECC_", StringComparison.Ordinal) ? _issuer.CreateEllipticApplication(ECCurve.NamedCurves.nistP256, uri)
            : _issuer.CreateApplication(uri);

    /// <summary>使用登记过的发布流重连。核对保留、转移和重建的编号，并从替代流接收真实设备值。</summary>
    [TestCase("reactivate")]
    [TestCase("missing")]
    [TestCase("transfer")]
    [TestCase("new")]
    [TestCase("gap")]
    [TestCase("transfer-gap")]
    public async Task RegisteredSubscriptionsFollowReconnectedClient(string scenario)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = budget.Token;
        using var identity = new SecurityHandshakeFixture();
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, identity.Clock) { Security = identity.ServerOptions(mode) };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, token);
        await using var original = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = identity.Clock,
            Security = identity.ClientOptions(mode)
        };
        await original.ConnectAsync(endpoint, token);
        await original.OpenSessionAsync(token);
        var stream = new UaPublishStream(original.CaptureSession());
        var group = await RegisterValueAsync(stream, 71, token);
        var removed = await RegisterValueAsync(stream, 71, token);
        await stream.RemoveSubscriptionAsync(removed.SubscriptionId, token);
        if (scenario == "missing")
            await original.DeleteSubscriptionsAsync(new() { SubscriptionIds = [group.SubscriptionId] }, token);
        if (scenario is "gap" or "transfer-gap")
        {
            var first = await original.PublishAsync(new(), token);
            Assert.That(first.NotificationMessage.SequenceNumber, Is.EqualTo(1u));
            await original.WriteAsync(new()
            {
                NodesToWrite = [new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                Value = new(UaVariant.FromUInt64(80)) }]
            }, token);
            var acknowledged = await original.PublishAsync(new()
            {
                SubscriptionAcknowledgements =
                [new() { SubscriptionId = group.SubscriptionId, SequenceNumber = 1 }]
            }, token);
            Assert.That(acknowledged.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            await original.WriteAsync(new()
            {
                NodesToWrite = [new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                Value = new(UaVariant.FromUInt64(81)) }]
            }, token);
            await using var reader = stream.ReadAllAsync(token).GetAsyncEnumerator();
            var gap = await Assert.ThrowsAsync<UaException>(async () => await reader.MoveNextAsync());
            Assert.That(gap!.StatusCode, Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
            Assert.That(stream.UnrecoverableSubscriptionId, Is.EqualTo(group.SubscriptionId));
        }
        if (scenario is "new" or "transfer" or "transfer-gap")
            await original.CloseSessionAsync(new() { DeleteSubscriptions = scenario == "new" }, token);
        var recovered = await original.ReconnectSubscriptionsAsync(stream, token);
        await using var current = recovered.Client;
        Assert.That(recovered.Reactivated, Is.EqualTo(scenario is "reactivate" or "missing" or "gap"));
        Assert.That(recovered.Subscriptions.Keys, Is.EquivalentTo(new[] { group.SubscriptionId }));
        var active = recovered.Subscriptions[group.SubscriptionId];
        Assert.That(ReferenceEquals(group, active), Is.EqualTo(scenario is "reactivate" or "transfer"));
        Assert.That(active.SubscriptionId == group.SubscriptionId, Is.EqualTo(scenario is "reactivate" or "transfer"));
        Assert.That((await new UaSubscriptionClient(current).GetMonitoredItemsAsync(active.SubscriptionId, token)).ClientHandles.ToArray(),
            Is.EqualTo(new uint[] { 71 }));
        var write = await current.WriteAsync(new()
        {
            NodesToWrite = [new() { NodeId = ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromUInt64(83)) }]
        }, token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await using (var reader = recovered.Stream.ReadAllAsync(token).GetAsyncEnumerator())
        {
            bool observed;
            do
            {
                Assert.That(await reader.MoveNextAsync(), Is.True);
                Assert.That(reader.Current.SubscriptionId, Is.EqualTo(active.SubscriptionId));
                observed = reader.Current.Message.NotificationData!.Select(static body => UaMessageEncoding.DecodeExtension(body))
                    .OfType<DataChangeNotification>().SelectMany(static change => change.MonitoredItems!)
                    .Any(static item => item.ClientHandle == 71 && item.Value.Value!.Value.GetUInt64() == 83);
            } while (!observed);
        }
        await recovered.Stream.RemoveSubscriptionAsync(active.SubscriptionId, token);
        Assert.That(server.Diagnostics.Summary.CurrentSubscriptionCount, Is.Zero);
    }

    /// <summary>多组恢复触及服务端配额时撤销本轮新建的组；释放名额后重试可沿用保留组的编号、句柄和游标。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task PartialRecoveryCleansNewGroupsAndRetainsExistingOnRetry(bool closeSession)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = budget.Token;
        using var identity = new SecurityHandshakeFixture();
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, identity.Clock)
        {
            Security = identity.ServerOptions(mode),
            SubscriptionOptions = new() { MaximumSubscriptions = 3, MaximumSubscriptionsPerSession = 3 }
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, token);
        await using var original = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = identity.Clock,
            Security = identity.ClientOptions(mode)
        };
        await original.ConnectAsync(endpoint, token);
        await original.OpenSessionAsync(token);
        var stream = new UaPublishStream(original.CaptureSession());
        var retained = await RegisterValueAsync(stream, 71, token);
        var missing = await RegisterValueAsync(stream, 72, token);
        var last = await RegisterValueAsync(stream, 73, token);
        stream.Track(retained.SubscriptionId, 17);
        stream.Track(missing.SubscriptionId, 8);
        var removed = await original.DeleteSubscriptionsAsync(new() { SubscriptionIds = [missing.SubscriptionId, last.SubscriptionId] }, token);
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        if (closeSession) await original.CloseSessionAsync(new() { DeleteSubscriptions = false }, token);

        await using var other = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = identity.Clock,
            Security = identity.ClientOptions(mode)
        };
        await other.ConnectAsync(endpoint, token);
        await other.OpenSessionAsync(token);
        var otherStream = new UaPublishStream(other.CaptureSession());
        var occupied = await RegisterValueAsync(otherStream, 90, token);
        var before = server.Diagnostics.Summary;
        Assert.That(before.CurrentSubscriptionCount, Is.EqualTo(2u));
        var error = await Assert.ThrowsAsync<UaException>(async () => await original.ReconnectSubscriptionsAsync(stream, token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySubscriptions));
        var after = server.Diagnostics.Summary;
        Assert.That(after.CumulatedSubscriptionCount, Is.EqualTo(before.CumulatedSubscriptionCount + 1));
        Assert.That(after.CurrentSubscriptionCount, Is.EqualTo(2u));
        await otherStream.RemoveSubscriptionAsync(occupied.SubscriptionId, token);

        var recovered = await original.ReconnectSubscriptionsAsync(stream, token);
        await using var current = recovered.Client;
        Assert.That(recovered.Reactivated, Is.EqualTo(!closeSession));
        Assert.That(recovered.Subscriptions.Count, Is.EqualTo(3));
        var handles = new UaSubscriptionClient(current);
        foreach (var (group, handle) in new[] { (retained, 71u), (missing, 72u), (last, 73u) })
        {
            var id = recovered.Subscriptions[group.SubscriptionId].SubscriptionId;
            Assert.That(id == group.SubscriptionId, Is.EqualTo(group == retained));
            Assert.That(recovered.Stream.GetNextSequence(id), Is.EqualTo(group == retained ? 17u : 1u));
            Assert.That((await handles.GetMonitoredItemsAsync(id, token)).ClientHandles.ToArray(), Is.EqualTo(new[] { handle }));
            await recovered.Stream.RemoveSubscriptionAsync(id, token);
        }
        Assert.That(server.Diagnostics.Summary.CurrentSubscriptionCount, Is.Zero);
    }

    /// <summary>为可写的恢复测试节点登记一个立即采样的监视项，以客户端句柄区分组的实际绑定。</summary>
    private static Task<UaRecoverableSubscription> RegisterValueAsync(UaPublishStream stream, uint handle, CancellationToken token)
        => stream.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 20,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, [new() { ItemToMonitor = new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = handle, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true } }],
            cancellationToken: token);

    /// <summary>
    /// 每台服务器都有独立可写的精确整数，迁移或失败不能通过共享数据伪造结果。
    /// </summary>
    private static void AddValue(UaServer server)
        => server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "RecoveryValue"),
            new UaLocalizedText("RecoveryValue"), UaNodeIds.UInt64, new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue)), true));

    /// <summary>
    /// 服务请求固定读取实际业务属性，不能只检查连接或会话 Token。
    /// </summary>
    private static ReadRequest ReadValue() => new() { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } };

    /// <summary>
    /// 业务结果同时校验服务、逐项状态、线类型与完整精度。
    /// </summary>
    private static async Task RequireValueAsync(UaClient client, ulong expected, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(ReadValue(), cancellationToken);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var value = response.Results!.Single();
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(value.Value.Value.GetUInt64(), Is.EqualTo(expected));
    }
}
