using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 直接广告分区和真实TCP验证显式端点选择、多地址发现及后继会话，信任仍由客户端独立执行。
/// </summary>
public sealed class EndpointSelectionTests
{
    /// <summary>
    /// 直接选择只检查描述，不将测试广告中的任意证书正文当作受信证书。
    /// </summary>
    private const string DiscoveryUrl = "opc.tcp://127.0.0.1:4840/discovery", AdvertisedUrl = "opc.tcp://advertised.example:4841/service";

    /// <summary>
    /// 用户策略和模式的显式顺序优先于服务端SecurityLevel，完全平局保留原顺序。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ExplicitPolicyAndModePrioritiesSelectDeterministically(bool preferSign)
    {
        var modes = preferSign ? new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt }
            : new[] { MessageSecurityMode.SignAndEncrypt, MessageSecurityMode.Sign };
        var encrypted = Endpoint("opc.tcp://host:4841/encrypted", UaSecurityPolicies.Aes128_Sha256_RsaOaep, MessageSecurityMode.SignAndEncrypt);
        var signed = Endpoint("opc.tcp://host:4841/signed", UaSecurityPolicies.Aes128_Sha256_RsaOaep, MessageSecurityMode.Sign);
        var strongerPreference = new UaEndpointSelectionOptions
        {
            SecurityPolicies = new[] { UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Basic256Sha256 },
            SecurityModes = modes
        };
        var lower = Endpoint("opc.tcp://host:4841/lower", level: byte.MaxValue);
        var selected = UaEndpointSelector.Select(DiscoveryUrl, new[] { lower, encrypted, signed }, strongerPreference)!;
        Assert.That(selected.ConnectUrl.AbsolutePath, Is.EqualTo(preferSign ? "/signed" : "/encrypted"));
        Assert.That(selected.Endpoint.SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.Aes128_Sha256_RsaOaep));
        var equalFirst = Endpoint("opc.tcp://host:4841/first", level: 4);
        var equalSecond = Endpoint("opc.tcp://host:4841/second", level: 4);
        Assert.That(UaEndpointSelector.Select(DiscoveryUrl, new[] { equalFirst, equalSecond })!.ConnectUrl.AbsolutePath, Is.EqualTo("/first"));
        var higher = Endpoint("opc.tcp://host:4841/higher", level: 5);
        Assert.That(UaEndpointSelector.Select(DiscoveryUrl, new[] { equalFirst, higher, equalSecond })!.ConnectUrl.AbsolutePath, Is.EqualTo("/higher"));
    }

    /// <summary>
    /// 安全选择不能接受None、未知策略、错误模式、错误profile或不完整应用和用户声明。
    /// </summary>
    [TestCase("none")]
    [TestCase("unknown-policy")]
    [TestCase("mode")]
    [TestCase("none-with-secure-policy")]
    [TestCase("secure-with-none-policy")]
    [TestCase("empty-certificate")]
    [TestCase("openapi")]
    [TestCase("missing-profile")]
    [TestCase("scheme")]
    [TestCase("missing-port")]
    [TestCase("credentials")]
    [TestCase("query")]
    [TestCase("fragment")]
    [TestCase("missing-application")]
    [TestCase("client-application")]
    [TestCase("wrong-application")]
    [TestCase("empty-tokens")]
    [TestCase("null-token")]
    [TestCase("empty-policy-id")]
    public void IncompatibleOrMalformedAdvertisementsCannotWinSelection(string rejected)
    {
        var source = Endpoint();
        var bad = new EndpointDescription
        {
            EndpointUrl = rejected switch
            {
                "scheme" => "https://host:4840/service",
                "missing-port" => "opc.tcp://host/service",
                "credentials" => "opc.tcp://user@host:4840/service",
                "query" => AdvertisedUrl + "?q",
                "fragment" => AdvertisedUrl + "#f",
                _ => source.EndpointUrl
            },
            Server = rejected switch
            {
                "missing-application" => new ApplicationDescription(),
                "client-application" => new ApplicationDescription { ApplicationUri = "urn:selected:server", ApplicationType = ApplicationType.Client },
                _ => source.Server
            },
            SecurityPolicyUri = rejected switch
            {
                "none" or "secure-with-none-policy" => UaSecurityPolicies.None,
                "unknown-policy" => "urn:unknown:policy",
                _ => source.SecurityPolicyUri
            },
            SecurityMode = rejected is "none" or "none-with-secure-policy" ? MessageSecurityMode.None
                : rejected == "mode" ? MessageSecurityMode.Sign : source.SecurityMode,
            ServerCertificate = rejected == "empty-certificate" ? Array.Empty<byte>() : source.ServerCertificate,
            TransportProfileUri = rejected == "openapi" ? "http://opcfoundation.org/UA-Profile/Transport/https-uajson"
                : rejected == "missing-profile" ? null : source.TransportProfileUri,
            UserIdentityTokens = rejected == "empty-tokens" ? Array.Empty<UserTokenPolicy>()
                : rejected == "null-token" ? new UserTokenPolicy[] { null!, source.UserIdentityTokens![0] }
                : rejected == "empty-policy-id" ? new[] { new UserTokenPolicy { TokenType = UserTokenType.Anonymous } } : source.UserIdentityTokens,
            SecurityLevel = byte.MaxValue
        };
        var options = new UaEndpointSelectionOptions
        {
            ServerApplicationUri = rejected == "wrong-application" ? "urn:different:server" : null,
            SecurityModes = rejected == "none-with-secure-policy" ? new[] { MessageSecurityMode.None } : new[] { MessageSecurityMode.SignAndEncrypt }
        };
        Assert.That(UaEndpointSelector.Select(DiscoveryUrl, new[] { bad }, options), Is.Null);
        Assert.That(UaEndpointSelector.Select(DiscoveryUrl, Array.Empty<EndpointDescription>(), options), Is.Null);
    }

    /// <summary>
    /// None必须同时显式列入模式和策略，返回的匿名策略仍须具有真实PolicyId。
    /// </summary>
    [Test]
    public void NoneRequiresAnExplicitModeAndPolicy()
    {
        var endpoint = Endpoint(policy: UaSecurityPolicies.None, mode: MessageSecurityMode.None);
        Assert.That(UaEndpointSelector.Select(DiscoveryUrl, new[] { endpoint }), Is.Null);
        var result = UaEndpointSelector.Select(DiscoveryUrl, new[] { endpoint }, NoneOptions())!;
        Assert.That(result.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.None));
        Assert.That(result.Endpoint.SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.None));
        Assert.That(result.UserTokenPolicy.TokenType, Is.EqualTo(UserTokenType.Anonymous));
        Assert.That(result.UserTokenPolicy.PolicyId, Is.EqualTo("anonymous"));
    }

    /// <summary>
    /// 即使显式偏好未知策略也必须跳过未实现算法，不能仅按优先级返回无法建立的通道。
    /// </summary>
    [Test]
    public void UnknownPoliciesAreSkippedEvenWhenExplicitlyPreferred()
    {
        var selected = UaEndpointSelector.Select(DiscoveryUrl, new[] { Endpoint(policy: "urn:unknown:policy"), Endpoint() },
            new UaEndpointSelectionOptions { SecurityPolicies = new[] { "urn:unknown:policy", UaSecurityPolicies.Basic256Sha256 } })!;
        Assert.That(selected.Endpoint.SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.Basic256Sha256));
    }

    /// <summary>
    /// 身份策略需能被实际客户端使用，跳过无算法、明文条件不符及不支持的令牌后选择可用项。
    /// </summary>
    [TestCase(UserTokenType.UserName, MessageSecurityMode.Sign, UaSecurityPolicies.None, false)]
    [TestCase(UserTokenType.UserName, MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.None, true)]
    [TestCase(UserTokenType.Certificate, MessageSecurityMode.SignAndEncrypt, UaSecurityPolicies.None, false)]
    [TestCase(UserTokenType.Certificate, MessageSecurityMode.Sign, UaSecurityPolicies.Basic256Sha256, true)]
    [TestCase(UserTokenType.UserName, MessageSecurityMode.SignAndEncrypt, "urn:unsupported:user-policy", false)]
    [TestCase(UserTokenType.UserName, MessageSecurityMode.SignAndEncrypt, "", true)]
    [TestCase(UserTokenType.UserName, MessageSecurityMode.None, UaSecurityPolicies.Basic256Sha256, false)]
    [TestCase(UserTokenType.Certificate, MessageSecurityMode.None, UaSecurityPolicies.Basic256Sha256, false)]
    public void UserTokenSelectionUsesTheActualIdentityPolicy(UserTokenType identity, MessageSecurityMode mode, string userPolicy, bool usable)
    {
        var channelPolicy = mode == MessageSecurityMode.None ? UaSecurityPolicies.None : UaSecurityPolicies.Basic256Sha256;
        var source = Endpoint(policy: channelPolicy, mode: mode);
        var candidate = new EndpointDescription
        {
            EndpointUrl = source.EndpointUrl,
            Server = source.Server,
            SecurityMode = mode,
            SecurityPolicyUri = source.SecurityPolicyUri,
            ServerCertificate = source.ServerCertificate,
            TransportProfileUri = source.TransportProfileUri,
            UserIdentityTokens = new[]
            {
                new UserTokenPolicy { PolicyId = "wrong-type", TokenType = UserTokenType.IssuedToken, SecurityPolicyUri = userPolicy },
                new UserTokenPolicy { PolicyId = "chosen", TokenType = identity, SecurityPolicyUri = userPolicy }
            }
        };
        var selected = UaEndpointSelector.Select(DiscoveryUrl, new[] { candidate }, new UaEndpointSelectionOptions
        {
            UserTokenType = identity,
            SecurityModes = new[] { mode },
            SecurityPolicies = new[] { channelPolicy }
        });
        Assert.That(selected != null, Is.EqualTo(usable));
        if (usable)
        {
            Assert.That(selected!.UserTokenPolicy.PolicyId, Is.EqualTo("chosen"));
            Assert.That(selected.UserTokenPolicy.TokenType, Is.EqualTo(identity));
        }
    }

    /// <summary>
    /// 结果独占证书和各级数组，广告方后继替换名称、发现URL或Token不能改写已选结果。
    /// </summary>
    [Test]
    public void SelectionOwnsItsAdvertisedArraysAndCertificateBytes()
    {
        var source = Endpoint();
        var result = UaEndpointSelector.Select(DiscoveryUrl, new[] { source })!;
        source.ServerCertificate![0] = 99;
        source.Server.DiscoveryUrls![0] = "opc.tcp://mutated:4840/";
        source.UserIdentityTokens![0] = new UserTokenPolicy { PolicyId = "mutated" };
        Assert.That(result.Endpoint.ServerCertificate, Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(result.Endpoint.Server.DiscoveryUrls, Is.EqualTo(new[] { DiscoveryUrl }));
        Assert.That(result.Endpoint.UserIdentityTokens![0].PolicyId, Is.EqualTo("anonymous"));
        Assert.That(result.UserTokenPolicy, Is.SameAs(result.Endpoint.UserIdentityTokens[0]));
        Assert.That(result.Endpoint.Server, Is.Not.SameAs(source.Server));
        Assert.That(result.Endpoint.EndpointUrl, Is.EqualTo(AdvertisedUrl));
    }

    /// <summary>
    /// 主机替换只有显式开启才生效，IPv6同样保留广告端口、转义路径及原始描述。
    /// </summary>
    [TestCase("127.0.0.1")]
    [TestCase("localhost")]
    [TestCase("[::1]")]
    public void DiscoveryHostReplacementIsExplicitAndPreservesTheAdvertisedPortAndPath(string host)
    {
        var discovery = $"opc.tcp://{host}:4840/discovery";
        var source = Endpoint("opc.tcp://advertised.example:4841/ua%20path");
        var original = UaEndpointSelector.Select(discovery, new[] { source })!;
        var replaced = UaEndpointSelector.Select(discovery, new[] { source }, new UaEndpointSelectionOptions { UseDiscoveryHost = true })!;
        Assert.That(original.ConnectUrl.Host, Is.EqualTo("advertised.example"));
        Assert.That(replaced.ConnectUrl.Host, Is.EqualTo(new Uri(discovery).Host));
        Assert.That(replaced.ConnectUrl.Port, Is.EqualTo(4841));
        Assert.That(replaced.ConnectUrl.AbsolutePath, Is.EqualTo("/ua%20path"));
        Assert.That(replaced.Endpoint.EndpointUrl, Is.EqualTo(source.EndpointUrl));
        Assert.That(replaced.DiscoveryUrl.AbsoluteUri, Is.EqualTo(new Uri(discovery).AbsoluteUri));
    }

    /// <summary>
    /// 广告列出但本机无法执行的ChaCha策略不能胜出，其能力来源是独立BCL平台标志。
    /// </summary>
    [Test]
    public void PlatformUnsupportedPoliciesCannotBeSelected()
    {
        var endpoint = Endpoint(policy: UaSecurityPolicies.ECC_nistP256_ChaChaPoly);
        var result = UaEndpointSelector.Select(DiscoveryUrl, new[] { endpoint }, new UaEndpointSelectionOptions
        {
            SecurityPolicies = new[] { UaSecurityPolicies.ECC_nistP256_ChaChaPoly }
        });
        Assert.That(result != null, Is.EqualTo(ChaCha20Poly1305.IsSupported));
    }

    /// <summary>
    /// 真实GetEndpoints发送空Token和固定偏好快照，发现期间修改原选项不影响选择；后继端点可建立业务会话。
    /// </summary>
    [Test]
    public async Task DiscoverySnapshotsOptionsAndReturnsAnEndpointThatCanOpenARealSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = new UaServer("urn:selected:server");
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var policies = new[] { UaSecurityPolicies.None };
        var modes = new[] { MessageSecurityMode.None };
        var locales = new[] { "zh-CN", "en-US" };
        var discovering = UaEndpointSelector.DiscoverAsync(new[] { lds.Endpoint }, new UaEndpointSelectionOptions
        {
            SecurityPolicies = policies,
            SecurityModes = modes,
            LocaleIds = locales
        }, timeout.Token).AsTask();
        var request = await AcceptDiscoveryAsync(lds, timeout.Token);
        policies[0] = "urn:mutated";
        modes[0] = MessageSecurityMode.Invalid;
        locales[0] = "mutated";
        var discovery = (GetEndpointsRequest)request.Request;
        Assert.That(discovery.LocaleIds, Is.EqualTo(new[] { "zh-CN", "en-US" }));
        Assert.That(discovery.ProfileUris, Is.EqualTo(new[] { UaEndpointSelector.TcpBinaryTransportProfile }));
        Assert.That(discovery.EndpointUrl, Is.EqualTo(new Uri(lds.Endpoint).AbsoluteUri));
        await ReplyAsync(lds, request, new[] { server.DescribeEndpoint() }, timeout.Token);
        var result = await discovering.WaitAsync(timeout.Token);
        Assert.That(result.ConnectUrl.AbsoluteUri, Is.EqualTo(new Uri(endpoint).AbsoluteUri));
        Assert.That(await lds.ReadClosureAsync(timeout.Token), Is.Zero);
        await using var client = new UaClient();
        await client.ConnectAsync(result.ConnectUrl.AbsoluteUri, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await AssertRunningAsync(client, timeout.Token);
    }

    /// <summary>
    /// 第一地址只提供不匹配广告时继续无副作用发现，并在返回前排空每个客户端。
    /// </summary>
    [Test]
    public async Task MultipleAddressesContinueAfterIncompatibleAdvertisements()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var first = new UaTcpTestServer();
        using var second = new UaTcpTestServer();
        var pending = UaEndpointSelector.DiscoverAsync(new[] { first.Endpoint, second.Endpoint }, NoneOptions(), timeout.Token).AsTask();
        var rejected = await AcceptDiscoveryAsync(first, timeout.Token);
        await ReplyAsync(first, rejected, new[] { Endpoint() }, timeout.Token);
        Assert.That(await first.ReadClosureAsync(timeout.Token), Is.Zero);
        var accepted = await AcceptDiscoveryAsync(second, timeout.Token);
        await ReplyAsync(second, accepted, new[] { Endpoint(policy: UaSecurityPolicies.None, mode: MessageSecurityMode.None) }, timeout.Token);
        var result = await pending.WaitAsync(timeout.Token);
        Assert.That(result.DiscoveryUrl.AbsoluteUri, Is.EqualTo(new Uri(second.Endpoint).AbsoluteUri));
        Assert.That(result.ConnectUrl.AbsoluteUri, Is.EqualTo(AdvertisedUrl));
        Assert.That(await second.ReadClosureAsync(timeout.Token), Is.Zero);
    }

    /// <summary>
    /// 真实连接断开或请求总超时后，后继地址新建通道且保持原显式策略。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task MultipleAddressesRecoverAfterTransportFailureOrTimeout(bool expire)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var first = new UaTcpTestServer();
        using var second = new UaTcpTestServer();
        var pending = UaEndpointSelector.DiscoverAsync(new[] { first.Endpoint, second.Endpoint }, NoneOptions(operationTimeout: expire ? 300 : 2000), timeout.Token).AsTask();
        await AcceptDiscoveryAsync(first, timeout.Token);
        if (!expire)
            first.CloseConnection();
        else
            Assert.That(await first.ReadClosureAsync(timeout.Token), Is.Zero);
        var accepted = await AcceptDiscoveryAsync(second, timeout.Token);
        await ReplyAsync(second, accepted, new[] { Endpoint(policy: UaSecurityPolicies.None, mode: MessageSecurityMode.None) }, timeout.Token);
        var result = await pending.WaitAsync(timeout.Token);
        Assert.That(result.DiscoveryUrl.AbsoluteUri, Is.EqualTo(new Uri(second.Endpoint).AbsoluteUri));
        Assert.That(result.Endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.None));
    }

    /// <summary>
    /// 全部地址失败保留原服务错误及无匹配分区，不丢失前面地址的真实故障。
    /// </summary>
    [TestCase(UaStatusCodes.BadUserAccessDenied)]
    [TestCase(UaStatusCodes.Uncertain)]
    [TestCase(UaStatusCodes.BadTimeout)]
    public async Task FailedDiscoveryRetainsEveryAddressOutcome(uint firstFailure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var first = new UaTcpTestServer();
        using var second = new UaTcpTestServer();
        var pending = UaEndpointSelector.DiscoverAsync(new[] { first.Endpoint, second.Endpoint },
            NoneOptions(operationTimeout: firstFailure == UaStatusCodes.BadTimeout ? 300 : 1000), timeout.Token).AsTask();
        var denied = await AcceptDiscoveryAsync(first, timeout.Token);
        if (firstFailure == UaStatusCodes.BadTimeout)
            Assert.That(await first.ReadClosureAsync(timeout.Token), Is.Zero);
        else
            await ReplyAsync(first, denied, Array.Empty<EndpointDescription>(), timeout.Token, firstFailure);
        var unmatched = await AcceptDiscoveryAsync(second, timeout.Token);
        await ReplyAsync(second, unmatched, Array.Empty<EndpointDescription>(), timeout.Token);
        var error = (await Assert.ThrowsAsync<AggregateException>(async () => await pending))!;
        Assert.That(error.InnerExceptions, Has.Count.EqualTo(2));
        Assert.That(((UaException)error.InnerExceptions[0]).StatusCode, Is.EqualTo(firstFailure));
        Assert.That(((UaException)error.InnerExceptions[1]).StatusCode, Is.EqualTo(UaStatusCodes.BadNoMatch));
        Assert.That(await second.ReadClosureAsync(timeout.Token), Is.Zero);
    }

    /// <summary>
    /// 调用方取消在途发现后立即收尾所属连接，不能把取消误当失败继续访问下一地址。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationDoesNotStartAnotherDiscoveryAddress(bool beforeStart)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var first = new UaTcpTestServer();
        using var second = new UaTcpTestServer();
        if (beforeStart)
            cancelled.Cancel();
        var pending = UaEndpointSelector.DiscoverAsync(new[] { first.Endpoint, second.Endpoint }, NoneOptions(), cancelled.Token).AsTask();
        if (!beforeStart)
        {
            await AcceptDiscoveryAsync(first, timeout.Token);
            cancelled.Cancel();
        }
        await Assert.ThatAsync(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
        if (!beforeStart)
            Assert.That(await first.ReadClosureAsync(timeout.Token), Is.Zero);
        Assert.That(first.HasPendingConnection, Is.False);
        Assert.That(second.HasPendingConnection, Is.False);
    }

    /// <summary>
    /// 真实保护发现和后继Session使用显式信任，选择结果本身不授予广告证书信任。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task SecureDiscoveryAndSelectedSessionUseTheConfiguredTrust(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(mode) };
        await server.StartAsync(endpoint, timeout.Token);
        var result = await UaEndpointSelector.DiscoverAsync(new[] { endpoint }, new UaEndpointSelectionOptions
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            DiscoverySecurity = fixture.ClientOptions(mode),
            TimeProvider = fixture.Clock,
            SecurityModes = new[] { mode },
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri
        }, timeout.Token);
        Assert.That(result.Endpoint.SecurityMode, Is.EqualTo(mode));
        Assert.That(result.Endpoint.Server.ApplicationUri, Is.EqualTo(SecurityHandshakeFixture.ServerUri));
        Assert.That(result.UserTokenPolicy.TokenType, Is.EqualTo(UserTokenType.Anonymous));
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            Security = fixture.ClientOptions(mode),
            TimeProvider = fixture.Clock
        };
        await client.ConnectAsync(result.ConnectUrl.AbsoluteUri, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        await AssertRunningAsync(client, timeout.Token);
    }

    /// <summary>
    /// 非法调用选项与地址在任何网络请求之前失败，不把本地配置错误当无匹配广告。
    /// </summary>
    [TestCase("null-policies")]
    [TestCase("empty-policies")]
    [TestCase("blank-policy")]
    [TestCase("null-modes")]
    [TestCase("empty-modes")]
    [TestCase("invalid-mode")]
    [TestCase("unsupported-identity")]
    [TestCase("null-locales")]
    [TestCase("null-clock")]
    [TestCase("blank-application")]
    [TestCase("blank-server-application")]
    [TestCase("zero-timeout")]
    [TestCase("negative-timeout")]
    public void InvalidSelectionOptionsFailBeforeReadingAdvertisements(string invalid)
    {
        var options = new UaEndpointSelectionOptions
        {
            SecurityPolicies = invalid == "null-policies" ? null! : invalid == "empty-policies" ? Array.Empty<string>()
                : new[] { invalid == "blank-policy" ? " " : UaSecurityPolicies.Basic256Sha256 },
            SecurityModes = invalid == "null-modes" ? null! : invalid == "empty-modes" ? Array.Empty<MessageSecurityMode>()
                : new[] { invalid == "invalid-mode" ? MessageSecurityMode.Invalid : MessageSecurityMode.SignAndEncrypt },
            UserTokenType = invalid == "unsupported-identity" ? UserTokenType.IssuedToken : UserTokenType.Anonymous,
            LocaleIds = invalid == "null-locales" ? null! : Array.Empty<string>(),
            TimeProvider = invalid == "null-clock" ? null! : TimeProvider.System,
            ApplicationUri = invalid == "blank-application" ? " " : "urn:selected:client",
            ServerApplicationUri = invalid == "blank-server-application" ? " " : null,
            OperationTimeout = invalid == "zero-timeout" ? 0 : invalid == "negative-timeout" ? -1 : 1000
        };
        Assert.That(() => UaEndpointSelector.Select(DiscoveryUrl, Array.Empty<EndpointDescription>(), options), Throws.InstanceOf<ArgumentException>());
    }

    /// <summary>
    /// 先验证完整地址清单，第二地址非法也不得先向第一地址提交请求。
    /// </summary>
    [Test]
    public async Task InvalidOrEmptyDiscoveryListsDoNotPartiallyConnect()
    {
        using var lds = new UaTcpTestServer();
        await Assert.ThatAsync(async () => await UaEndpointSelector.DiscoverAsync(new[] { lds.Endpoint, "https://invalid:4840/" }, NoneOptions()),
            Throws.InstanceOf<ArgumentException>());
        await Assert.ThatAsync(async () => await UaEndpointSelector.DiscoverAsync(Array.Empty<string>(), NoneOptions()), Throws.InstanceOf<ArgumentException>());
        Assert.That(lds.HasPendingConnection, Is.False);
    }

    /// <summary>
    /// 建立标准完整广告；假证书字节只用于纯选择，真实信任另有完整TCP测试。
    /// </summary>
    private static EndpointDescription Endpoint(string url = AdvertisedUrl, string policy = UaSecurityPolicies.Basic256Sha256,
        MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt, byte level = 0) => new()
        {
            EndpointUrl = url,
            Server = new ApplicationDescription
            {
                ApplicationUri = "urn:selected:server",
                ProductUri = "urn:selected:product",
                ApplicationName = new UaLocalizedText("Selected server"),
                ApplicationType = ApplicationType.Server,
                DiscoveryUrls = new[] { DiscoveryUrl }
            },
            SecurityPolicyUri = policy,
            SecurityMode = mode,
            ServerCertificate = new byte[] { 1, 2, 3 },
            TransportProfileUri = UaEndpointSelector.TcpBinaryTransportProfile,
            SecurityLevel = level,
            UserIdentityTokens = new[] { new UserTokenPolicy { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous } }
        };

    /// <summary>
    /// 不改生产默认值，测试显式选择回环None服务并给发现周期设置有限预算。
    /// </summary>
    private static UaEndpointSelectionOptions NoneOptions(int operationTimeout = 1000) => new()
    {
        SecurityPolicies = new[] { UaSecurityPolicies.None },
        SecurityModes = new[] { MessageSecurityMode.None },
        OperationTimeout = operationTimeout
    };

    /// <summary>
    /// 接受原始握手并检查首请求确为无SessionToken的GetEndpoints。
    /// </summary>
    private static async Task<UaTestRequest> AcceptDiscoveryAsync(UaTcpTestServer fixture, CancellationToken cancellationToken)
    {
        await fixture.AcceptAsync(cancellationToken);
        var request = await fixture.ReadRequestAsync(cancellationToken);
        Assert.That(request.Request, Is.TypeOf<GetEndpointsRequest>());
        Assert.That(request.Request.RequestHeader.AuthenticationToken.IsNull, Is.True);
        return request;
    }

    /// <summary>
    /// 回复精确关联身份和独立广告数据，服务错误不伪造为无匹配列表。
    /// </summary>
    private static Task ReplyAsync(UaTcpTestServer fixture, UaTestRequest request, EndpointDescription[] endpoints,
        CancellationToken cancellationToken, uint status = UaStatusCodes.Good) => fixture.SendResponseAsync(UaTcpMessageType.Message,
        request.RequestId, new GetEndpointsResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = request.Request.RequestHeader.RequestHandle, ServiceResult = status },
            Endpoints = endpoints
        }, cancellationToken);

    /// <summary>
    /// 选定地址必须能执行真实业务读，不能只以发现响应成功作为可用会话证据。
    /// </summary>
    private static async Task AssertRunningAsync(UaClient client, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } },
            TimestampsToReturn = TimestampsToReturn.Neither
        }, cancellationToken);
        Assert.That(read.Results, Has.Length.EqualTo(1));
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.EqualTo((int)ServerState.Running));
    }
}
