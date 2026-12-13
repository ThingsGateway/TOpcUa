using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过实际会话核对 TCP 身份配置、端点广告、密码所有权和恢复时的显式许可。
/// </summary>
public sealed class IdentityConfigurationTests
{
    /// <summary>受认证保护的业务节点，用读回结果证明激活已真正生效。</summary>
    private static readonly UaNodeId ValueId = new("ConfiguredIdentityValue", 1);

    /// <summary>共享签发来源，实际服务器、通道和会话仍由每例独占。</summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>只创建本组所需的应用证书和信任链。</summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new SecurityHandshakeFixture();

    /// <summary>在全部连接释放后回收夹具持有的证书。</summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() => _fixture.Dispose();

    /// <summary>
    /// 发现和创建会话公布同一配置；匿名、用户名和证书实际激活均遵守该列表。
    /// </summary>
    [TestCase(false, false, false, false)]
    [TestCase(false, false, true, false)]
    [TestCase(false, true, false, false)]
    [TestCase(false, true, true, false)]
    [TestCase(false, false, true, true)]
    [TestCase(false, true, true, true)]
    [TestCase(true, false, false, false)]
    [TestCase(true, true, false, false)]
    [TestCase(true, false, false, true)]
    [TestCase(true, true, false, true)]
    public async Task PublishedPoliciesMatchActualActivation(bool secure, bool allowAnonymous, bool allowUnsecured, bool certificates)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = secure ? _fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) : null,
            AllowAnonymous = allowAnonymous,
            AllowUnsecuredUserName = allowUnsecured,
            UserNameValidator = static (name, password) => name == "operator" && password.SequenceEqual("配置密码"u8),
            UserCertificateAuthentication = certificates ? new UaUserCertificateAuthentication
            {
                CertificateValidator = new UaCertificateValidator(_fixture.Certificates.Options()),
                Validator = certificate => certificate.RawDataMemory.Span.SequenceEqual(_fixture.ClientCertificate.RawDataMemory.Span)
            } : null
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = CreateClient(secure);
        await client.ConnectAsync(endpoint, timeout.Token);
        var discovery = await client.GetEndpointsAsync(new(), timeout.Token);
        var expected = (allowAnonymous ? new[] { UserTokenType.Anonymous } : Array.Empty<UserTokenType>())
            .Concat(secure || allowUnsecured ? new[] { UserTokenType.UserName } : Array.Empty<UserTokenType>())
            .Concat(secure && certificates ? new[] { UserTokenType.Certificate } : Array.Empty<UserTokenType>()).ToArray();
        Assert.That(discovery.Endpoints, Has.Length.EqualTo(1));
        var advertised = discovery.Endpoints![0];
        Assert.That(advertised.UserIdentityTokens!.Select(static token => token.TokenType), Is.EqualTo(expected));
        foreach (var policy in advertised.UserIdentityTokens!)
            Assert.That(policy.SecurityPolicyUri, Is.EqualTo(policy.TokenType == UserTokenType.Anonymous || !secure
                ? UaSecurityPolicies.None : UaSecurityPolicies.Basic256Sha256));
        var created = await client.CreateSessionTransport().CreateSessionAsync(new CreateSessionRequest
        {
            ClientDescription = new() { ApplicationUri = SecurityHandshakeFixture.ClientUri },
            EndpointUrl = endpoint,
            ClientCertificate = secure ? _fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt).ApplicationCertificateChain.ToArray() : null,
            ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SessionNonceLength)
        }, timeout.Token);
        Assert.That(created.ServerEndpoints![0].UserIdentityTokens!.Select(static token => token.TokenType), Is.EqualTo(expected));
        await client.CreateSessionTransport(created.AuthenticationToken).CloseSessionAsync(new(), timeout.Token);
        if (allowAnonymous)
        {
            await client.OpenSessionAsync(timeout.Token);
            await RequireValueAsync(client, timeout.Token);
        }
        else
        {
            var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        }
        if (secure || allowUnsecured)
        {
            await using var username = CreateClient(secure, allowUnsecured, new() { UserName = "operator", PasswordUtf8 = "配置密码"u8.ToArray() });
            await username.ConnectAsync(endpoint, timeout.Token);
            await username.OpenSessionAsync(timeout.Token);
            await RequireValueAsync(username, timeout.Token);
        }
        if (certificates)
        {
            await using var certificate = new UaClient
            {
                ApplicationUri = SecurityHandshakeFixture.ClientUri,
                TimeProvider = _fixture.Clock,
                Security = secure ? _fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt) : null,
                AllowUnsecuredUserName = true,
                CertificateIdentity = new() { Certificate = _fixture.ClientCertificate }
            };
            await certificate.ConnectAsync(endpoint, timeout.Token);
            if (secure)
            {
                await certificate.OpenSessionAsync(timeout.Token);
                await RequireValueAsync(certificate, timeout.Token);
            }
            else
            {
                var rejected = await Assert.ThrowsAsync<UaException>(async () => await certificate.OpenSessionAsync(timeout.Token));
                Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            }
        }
    }

    /// <summary>None 用户名只有双方同时开启才可使用，单方许可不改变另一方的默认拒绝。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task UnsecuredUserNameRequiresBothPeersToOptIn(bool serverAllows, bool clientAllows)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var calls = 0;
        await using var server = new UaServer
        {
            AllowAnonymous = false,
            AllowUnsecuredUserName = serverAllows,
            UserNameValidator = (name, password) => { calls++; return name == "operator" && password.SequenceEqual("password"u8); }
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            AllowUnsecuredUserName = clientAllows,
            UserIdentity = new() { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() }
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        if (serverAllows && clientAllows)
        {
            await client.OpenSessionAsync(timeout.Token);
            await RequireValueAsync(client, timeout.Token);
            Assert.That(calls, Is.EqualTo(1));
        }
        else
        {
            var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
            Assert.That(rejected!.StatusCode, Is.EqualTo(!clientAllows ? UaStatusCodes.BadSecurityPolicyRejected : UaStatusCodes.BadIdentityTokenInvalid));
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
            Assert.That(calls, Is.Zero);
        }
    }

    /// <summary>错误令牌不能借用匿名身份或到达密码验证器，拒绝后同一会话仍可正确激活。</summary>
    [TestCase("missing-token")]
    [TestCase("anonymous")]
    [TestCase("anonymous-wrong-policy")]
    [TestCase("anonymous-empty-policy")]
    [TestCase("wrong-policy")]
    [TestCase("empty-policy")]
    [TestCase("missing-password")]
    [TestCase("invalid-utf8")]
    [TestCase("oversized")]
    [TestCase("algorithm")]
    [TestCase("wrong-password")]
    [TestCase("certificate")]
    public async Task InvalidTokensCannotBypassDisabledAnonymous(string failure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var calls = 0;
        await using var server = new UaServer
        {
            AllowAnonymous = false,
            AllowUnsecuredUserName = true,
            UserNameValidator = (name, password) => { calls++; return name == "operator" && password.SequenceEqual("密码\0🔑"u8); }
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        var created = await client.CreateSessionTransport().CreateSessionAsync(new() { EndpointUrl = endpoint }, timeout.Token);
        var session = client.CreateSessionTransport(created.AuthenticationToken);
        var token = new UserNameIdentityToken
        {
            PolicyId = failure == "wrong-policy" ? "anonymous" : failure == "empty-policy" ? "" : "username",
            UserName = "operator",
            Password = failure switch
            {
                "missing-password" => null,
                "invalid-utf8" => new byte[] { 0xc0, 0xaf },
                "oversized" => new byte[UaUserNameToken.MaximumPasswordLength + 1],
                "wrong-password" => "wrong-password"u8.ToArray(),
                _ => "密码\0🔑"u8.ToArray()
            },
            EncryptionAlgorithm = failure == "algorithm" ? UaSecurityPolicies.Basic256Sha256 : null
        };
        var encoded = failure switch
        {
            "missing-token" => default,
            "anonymous" => UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }),
            "anonymous-wrong-policy" => UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "username" }),
            "anonymous-empty-policy" => UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "" }),
            "certificate" => UaMessageEncoding.EncodeExtension(new X509IdentityToken
            {
                PolicyId = "certificate",
                CertificateData = _fixture.ClientCertificate.RawDataMemory.ToArray()
            }),
            _ => UaMessageEncoding.EncodeExtension(token)
        };
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await session.ActivateSessionAsync(new() { UserIdentityToken = encoded }, timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(failure == "wrong-password" ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(calls, Is.EqualTo(failure == "wrong-password" ? 1 : 0));
        var accepted = await session.ActivateSessionAsync(new()
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new UserNameIdentityToken
            { PolicyId = "username", UserName = "operator", Password = "密码\0🔑"u8.ToArray() })
        }, timeout.Token);
        Assert.That(accepted.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        await RequireValueAsync(session, timeout.Token);
        await session.CloseSessionAsync(new(), timeout.Token);
    }

    /// <summary>同一进程的服务端选择互不传播；显式开启的实例不能改变默认实例的广告或认证。</summary>
    [Test]
    public async Task ServerIdentityChoicesAreInstanceScoped()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var configured = new UaServer
        {
            AllowAnonymous = false,
            AllowUnsecuredUserName = true,
            UserNameValidator = static (_, _) => true
        };
        await using var defaults = new UaServer { UserNameValidator = static (_, _) => true };
        var configuredUrl = SecurityHandshakeFixture.AllocateEndpoint();
        var defaultUrl = SecurityHandshakeFixture.AllocateEndpoint();
        await configured.StartAsync(configuredUrl, timeout.Token);
        await defaults.StartAsync(defaultUrl, timeout.Token);
        await using var first = new UaClient();
        await using var second = new UaClient();
        await first.ConnectAsync(configuredUrl, timeout.Token);
        await second.ConnectAsync(defaultUrl, timeout.Token);
        Assert.That((await first.GetEndpointsAsync(new(), timeout.Token)).Endpoints![0].UserIdentityTokens!.Select(static token => token.TokenType),
            Is.EqualTo(new[] { UserTokenType.UserName }));
        Assert.That((await second.GetEndpointsAsync(new(), timeout.Token)).Endpoints![0].UserIdentityTokens!.Select(static token => token.TokenType),
            Is.EqualTo(new[] { UserTokenType.Anonymous }));
        await second.OpenSessionAsync(timeout.Token);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await first.OpenSessionAsync(timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
    }

    /// <summary>只开启 None 用户名开关不能产生虚假的凭据策略，缺少验证器和用户目录时仍拒绝令牌。</summary>
    [Test]
    public async Task UnsecuredOptInWithoutCredentialProviderCannotAuthenticate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer { AllowAnonymous = false, AllowUnsecuredUserName = true };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        Assert.That((await client.GetEndpointsAsync(new(), timeout.Token)).Endpoints![0].UserIdentityTokens, Is.Empty);
        var created = await client.CreateSessionTransport().CreateSessionAsync(new(), timeout.Token);
        var session = client.CreateSessionTransport(created.AuthenticationToken);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await session.ActivateSessionAsync(new()
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new UserNameIdentityToken
            { PolicyId = "username", UserName = "operator", Password = "password"u8.ToArray() })
        }, timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        await session.CloseSessionAsync(new(), timeout.Token);
    }

    /// <summary>恢复仍需本客户端显式允许；快捷重连和离线恢复都保留相同身份及订阅重传。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task UnsecuredSessionRecoveryPreservesOptInAndIdentity(bool offline)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var calls = 0;
        await using var server = new UaServer
        {
            AllowAnonymous = false,
            AllowUnsecuredUserName = true,
            UserNameValidator = (name, password) => { calls++; return (name is "operator" or "other") && password.SequenceEqual("恢复密码"u8); }
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var user = new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = "恢复密码"u8.ToArray() };
        await using var original = new UaClient { AllowUnsecuredUserName = true, UserIdentity = user };
        await original.ConnectAsync(endpoint, timeout.Token);
        await original.OpenSessionAsync(timeout.Token);
        var originalToken = original.AuthenticationToken;
        var subscription = await original.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 10,
            RequestedLifetimeCount = 1000,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, timeout.Token);
        var monitored = await original.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = 7, SamplingInterval = 0, QueueSize = 4, DiscardOldest = true } } }
        }, timeout.Token);
        Assert.That(monitored.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var published = await original.PublishAsync(new(), timeout.Token);
        var originalBody = published.NotificationMessage.NotificationData!.Single().Body!.ToArray();
        using var recovery = original.CaptureSessionRecovery();
        await using var denied = new UaClient { UserIdentity = user };
        await denied.ConnectAsync(endpoint, timeout.Token);
        var missingOptIn = await Assert.ThrowsAsync<UaException>(async () => await denied.RecoverSessionAsync(recovery, timeout.Token));
        Assert.That(missingOptIn!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(denied.AuthenticationToken.IsNull, Is.True);
        Assert.That(calls, Is.EqualTo(1));
        await using var wrongUser = new UaClient
        {
            AllowUnsecuredUserName = true,
            UserIdentity = new() { UserName = "other", PasswordUtf8 = user.PasswordUtf8 }
        };
        await wrongUser.ConnectAsync(endpoint, timeout.Token);
        var identityChange = await Assert.ThrowsAsync<UaException>(async () => await wrongUser.RecoverSessionAsync(recovery, timeout.Token));
        Assert.That(identityChange!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityChangeNotSupported));
        Assert.That(wrongUser.AuthenticationToken.IsNull, Is.True);
        await RequireValueAsync(original, timeout.Token);
        UaClient next;
        if (offline)
        {
            await original.DisposeAsync();
            next = new UaClient { AllowUnsecuredUserName = true, UserIdentity = user };
            await next.ConnectAsync(endpoint, timeout.Token);
            await next.RecoverSessionAsync(recovery, timeout.Token);
        }
        else next = await original.ReconnectAsync(timeout.Token);
        await using (next)
        {
            Assert.That(next.AllowUnsecuredUserName, Is.True);
            Assert.That(next.AuthenticationToken, Is.EqualTo(originalToken));
            await RequireValueAsync(next, timeout.Token);
            var replay = await next.RepublishAsync(new()
            {
                SubscriptionId = subscription.SubscriptionId,
                RetransmitSequenceNumber = published.NotificationMessage.SequenceNumber
            }, timeout.Token);
            Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(originalBody));
        }
        Assert.That(calls, Is.EqualTo(3));
    }

    /// <summary>发现选项快照保留显式 None 用户名选择，证书和非 None 用户策略仍不能借此降级。</summary>
    [TestCase(UserTokenType.UserName, UaSecurityPolicies.None, true, true)]
    [TestCase(UserTokenType.UserName, "", true, true)]
    [TestCase(UserTokenType.UserName, UaSecurityPolicies.None, false, false)]
    [TestCase(UserTokenType.UserName, UaSecurityPolicies.Basic256Sha256, true, false)]
    [TestCase(UserTokenType.Certificate, UaSecurityPolicies.None, true, false)]
    [TestCase(UserTokenType.Certificate, UaSecurityPolicies.Basic256Sha256, true, false)]
    public void EndpointSelectionHonorsUnsecuredOptIn(UserTokenType tokenType, string userPolicy, bool allow, bool accepted)
    {
        const string endpointUrl = "opc.tcp://127.0.0.1:4840/configured";
        var endpoint = new EndpointDescription
        {
            EndpointUrl = endpointUrl,
            SecurityMode = MessageSecurityMode.None,
            SecurityPolicyUri = UaSecurityPolicies.None,
            TransportProfileUri = UaEndpointSelector.TcpBinaryTransportProfile,
            Server = new() { ApplicationType = ApplicationType.Server, ApplicationUri = "urn:configured:server" },
            UserIdentityTokens = new[] { new UserTokenPolicy { PolicyId = "selected", TokenType = tokenType, SecurityPolicyUri = userPolicy } }
        };
        var selected = UaEndpointSelector.Select(endpointUrl, new[] { endpoint }, new()
        {
            SecurityModes = new[] { MessageSecurityMode.None },
            SecurityPolicies = new[] { UaSecurityPolicies.None },
            UserTokenType = tokenType,
            AllowUnsecuredUserName = allow
        });
        Assert.That(selected != null, Is.EqualTo(accepted));
        if (accepted) Assert.That(selected!.UserTokenPolicy.PolicyId, Is.EqualTo("selected"));
    }

    /// <summary>网络发现复制后的选项继续允许用户名选择，随后用同样配置建立真实会话。</summary>
    [Test]
    public async Task DiscoveryKeepsUnsecuredChoiceThroughItsOptionsSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer
        {
            AllowAnonymous = false,
            AllowUnsecuredUserName = true,
            UserNameValidator = static (name, password) => name == "operator" && password.IsEmpty
        };
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var selected = await UaEndpointSelector.DiscoverAsync(new[] { endpoint }, new()
        {
            SecurityPolicies = new[] { UaSecurityPolicies.None },
            SecurityModes = new[] { MessageSecurityMode.None },
            UserTokenType = UserTokenType.UserName,
            AllowUnsecuredUserName = true
        }, timeout.Token);
        await using var client = new UaClient
        {
            AllowUnsecuredUserName = true,
            UserIdentity = new() { UserName = "operator", PasswordUtf8 = ReadOnlyMemory<byte>.Empty }
        };
        await client.ConnectAsync(selected.ConnectUrl.AbsoluteUri, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await RequireValueAsync(client, timeout.Token);
    }

    /// <summary>显式 None 用户名可使用现有用户目录，禁用账户后会话撤销和再认证检查仍然生效。</summary>
    [Test]
    public async Task UnsecuredUserDirectoryKeepsCredentialAndRevocationChecks()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer { AllowAnonymous = false, AllowUnsecuredUserName = true };
        var users = server.EnableUserManagement(UserManagementTests.Options());
        users.AddUser("operator", UserManagementTests.InitialPassword);
        AddValue(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            AllowUnsecuredUserName = true,
            UserIdentity = new()
            { UserName = "operator", PasswordUtf8 = Encoding.UTF8.GetBytes(UserManagementTests.InitialPassword) }
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(client.SessionActivationStatus, Is.EqualTo(UaStatusCodes.Good));
        await RequireValueAsync(client, timeout.Token);
        using var recovery = client.CaptureSessionRecovery();
        users.ModifyUser("operator", false, null, true, UserConfigurationMask.Disabled, false, null);
        await using var next = new UaClient { AllowUnsecuredUserName = true, UserIdentity = client.UserIdentity };
        await next.ConnectAsync(endpoint, timeout.Token);
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await next.OpenSessionAsync(timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(next.AuthenticationToken.IsNull, Is.True);
        Assert.That(server.HasSession(recovery.Metadata.AuthenticationToken), Is.False);
    }

    /// <summary>None 用户密码构造只借用输入，验证成功、拒绝和异常均清理令牌私有副本。</summary>
    [TestCase("accepted")]
    [TestCase("rejected")]
    [TestCase("exception")]
    [TestCase("malformed")]
    public void UnsecuredPasswordCopyIsOwnedAndCleared(string outcome)
    {
        var source = Encoding.UTF8.GetBytes("p\0中文🔑");
        var original = source.ToArray();
        var token = UaUserNameToken.Plaintext(new() { UserName = "operator", PasswordUtf8 = source }, "username", MessageSecurityMode.None, true);
        Assert.That(token.Password, Is.Not.SameAs(source));
        Assert.That(token.Password, Is.EqualTo(original));
        source.AsSpan().Fill((byte)'x');
        if (outcome == "malformed") token.EncryptionAlgorithm = UaSecurityPolicies.Basic256Sha256;
        var calls = 0;
        /// <summary>直接调用业务验证原语，观察验证期间的字节及退出后的清理。</summary>
        void Validate() => UaUserNameToken.ValidateUnsecured(token, (name, password) =>
        {
            calls++;
            Assert.That(name, Is.EqualTo("operator"));
            Assert.That(password.SequenceEqual(original), Is.True);
            if (outcome == "exception") throw new InvalidOperationException("Credential provider failed.");
            return outcome == "accepted";
        });
        if (outcome == "accepted") Validate();
        else if (outcome == "exception") Assert.Throws<InvalidOperationException>(Validate);
        else Assert.That(Assert.Throws<UaException>(Validate)!.StatusCode, Is.EqualTo(outcome == "malformed"
            ? UaStatusCodes.BadIdentityTokenInvalid : UaStatusCodes.BadUserAccessDenied));
        Assert.That(token.Password!.AsSpan().IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
        Assert.That(source, Is.EqualTo(Enumerable.Repeat((byte)'x', source.Length)));
        Assert.That(calls, Is.EqualTo(outcome == "malformed" ? 0 : 1));
    }

    /// <summary>编码或长度不合法在构造密码副本前拒绝，旧的加密通道仍支持原密码字节合同。</summary>
    [Test]
    public void UnsecuredPasswordsRejectInvalidUtf8AndOversizedInput()
    {
        var invalid = new byte[] { 0xc0, 0xaf };
        var user = new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = invalid };
        Assert.That(Assert.Throws<UaException>(() => UaUserNameToken.Plaintext(user, "username", MessageSecurityMode.None, true))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(Assert.Throws<UaException>(() => UaUserNameToken.Plaintext(user, "username", MessageSecurityMode.None))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(Assert.Throws<UaException>(() => UaUserNameToken.Plaintext(user, "username", MessageSecurityMode.Sign, true))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        var encrypted = UaUserNameToken.Plaintext(user, "username", MessageSecurityMode.SignAndEncrypt);
        Assert.That(encrypted.Password, Is.EqualTo(invalid));
        var maximum = new byte[UaUserNameToken.MaximumPasswordLength];
        maximum.AsSpan().Fill((byte)'p');
        var maximumToken = UaUserNameToken.Plaintext(new() { UserName = "operator", PasswordUtf8 = maximum }, "username", MessageSecurityMode.None, true);
        UaUserNameToken.ValidateUnsecured(maximumToken, (_, password) => password.SequenceEqual(maximum));
        Assert.That(maximumToken.Password!.AsSpan().IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
        Assert.That(maximum.AsSpan().IndexOfAnyExcept((byte)'p'), Is.EqualTo(-1));
        var tooLong = new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = new byte[UaUserNameToken.MaximumPasswordLength + 1] };
        Assert.That(Assert.Throws<UaException>(() => UaUserNameToken.Plaintext(tooLong, "username", MessageSecurityMode.None, true))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
    }

    /// <summary>HTTPS 继续消费自身的匿名选项，TCP 配置既不能禁用也不能开启 HTTPS 匿名。</summary>
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task HttpsAnonymousChoiceRemainsIndependent(bool tcpAllows, bool httpsAllows)
    {
        await using var fixture = new HttpsServerFixture(new() { AllowAnonymous = tcpAllows, AllowUnsecuredUserName = false });
        await fixture.StartAsync(new() { AllowAnonymous = httpsAllows });
        var endpoints = (GetEndpointsResponse)await fixture.ExchangeAsync(new GetEndpointsRequest());
        Assert.That(endpoints.Endpoints![0].UserIdentityTokens!.Any(static token => token.TokenType == UserTokenType.Anonymous), Is.EqualTo(httpsAllows));
        var created = (CreateSessionResponse)await fixture.ExchangeAsync(new CreateSessionRequest());
        Assert.That(created.ServerEndpoints![0].UserIdentityTokens!.Any(static token => token.TokenType == UserTokenType.Anonymous), Is.EqualTo(httpsAllows));
        var activated = await fixture.ExchangeAsync(new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, created.AuthenticationToken);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(httpsAllows ? UaStatusCodes.Good : UaStatusCodes.BadIdentityTokenInvalid));
    }

    /// <summary>HTTPS 用户名继续受其受信 TLS 入口约束，不要求启用 TCP 的明文用户名选项。</summary>
    [Test]
    public async Task HttpsUserNameRemainsIndependentOfTcpOptIn()
    {
        await using var fixture = new HttpsServerFixture(new()
        {
            AllowAnonymous = false,
            AllowUnsecuredUserName = false,
            UserNameValidator = static (name, password) => name == "operator" && password.SequenceEqual("https-password"u8)
        });
        await fixture.StartAsync(new() { AllowAnonymous = false });
        var session = await fixture.OpenAsync(new UserNameIdentityToken
        { PolicyId = "username", UserName = "operator", Password = "https-password"u8.ToArray() });
        var read = (ReadResponse)await fixture.ExchangeAsync(HttpsServerFixture.ReadValue(), session);
        Assert.That(read.Results![0].Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>每条连接单独复制安全配置，保持实际通道身份与创建会话声明一致。</summary>
    private UaClient CreateClient(bool secure, bool allowUnsecured = false, UaUserNameIdentity? user = null) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        TimeProvider = _fixture.Clock,
        Security = secure ? _fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt) : null,
        AllowUnsecuredUserName = allowUnsecured,
        UserIdentity = user
    };

    /// <summary>建立可读业务值供会话测试使用，不依赖服务器内部会话字段。</summary>
    private static void AddValue(UaServer server) => server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable,
        new(1, "Value"), new("Value"), UaNodeIds.Int32, new(UaVariant.FromInt32(42))));

    /// <summary>业务读取同时验证服务结果、逐项状态和实际值。</summary>
    private static async Task RequireValueAsync(IUaServiceTransport session, CancellationToken cancellationToken)
    {
        var read = await session.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        Assert.That(read.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.EqualTo(42));
    }
}
