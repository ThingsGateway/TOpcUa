using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过 TCP 发现端核对注册正文、续租失败后的恢复以及停机时的注销顺序。
/// </summary>
public sealed class DiscoveryRegistrationTests
{
    /// <summary>
    /// 测试之间以真实监听器分配端口，服务器注册使用固定且可区分的应用 URI。
    /// </summary>
    private const string ApplicationUri = "urn:topcua:discovery:registration";

    /// <summary>
    /// 原始握手先读取固定 TCP 头，再按已经校验的完整长度接收正文。
    /// </summary>
    private const int TcpHeaderLength = 8;

    /// <summary>多路径和多端口共用一次在线注册与注销，正文必须包含完整的实际地址快照。</summary>
    [Test]
    public async Task MultipleListenerAddressesShareOneRegistrationLifecycle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds);
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        var alias = new UriBuilder(first) { Path = "/other" }.Uri.AbsoluteUri;
        string second;
        using (var reservation = new TcpListener(IPAddress.Loopback, new Uri(first).Port))
        {
            reservation.Start(); second = SecurityHandshakeFixture.AllocateEndpoint();
        }
        var expected = new[] { first, alias, second };
        await server.StartAsync(expected, timeout.Token);
        var online = await AcceptAsync(lds, timeout.Token);
        Assert.That(((RegisterServer2Request)online.Request).Server.DiscoveryUrls, Is.EqualTo(expected));
        Assert.That(((RegisterServer2Request)online.Request).Server.IsOnline, Is.True);
        await ReplyAsync(lds, online, timeout.Token);
        await WaitAsync(server, static status => status.NextAttemptDelay != null, timeout.Token);
        var stopping = server.DisposeAsync().AsTask();
        var offline = await AcceptAsync(lds, timeout.Token);
        Assert.That(((RegisterServer2Request)offline.Request).Server.DiscoveryUrls, Is.EqualTo(expected));
        Assert.That(((RegisterServer2Request)offline.Request).Server.IsOnline, Is.False);
        await ReplyAsync(lds, offline, timeout.Token);
        await stopping.WaitAsync(timeout.Token);
        AssertStopped(server, false);
        Assert.That(server.DiscoveryRegistrationStatus!.RegistrationAttempts, Is.EqualTo(1));
    }

    /// <summary>
    /// 在线、续租和离线均须保留真实端点、应用身份及启动时复制的本地化和 mDNS 配置。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RegistrationRenewsAndUnregistersTheExactStartedEndpoint(bool mdns)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var lds = new UaTcpTestServer();
        var names = new[] { new UaLocalizedText("采集服务", "zh-CN"), new UaLocalizedText("Collector", "en-US") };
        var capabilities = new[] { "DA", "HA" };
        await using var server = new UaServer(ApplicationUri)
        {
            DiscoveryRegistration = new UaDiscoveryRegistrationOptions
            {
                EndpointUrl = lds.Endpoint,
                RegistrationInterval = 200,
                OperationTimeout = 1000,
                ServerNames = names,
                MdnsServerName = mdns ? "Collector" : null,
                ServerCapabilities = mdns ? capabilities : Array.Empty<string>()
            }
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, startup.Token);
        startup.Cancel();
        names[0] = new UaLocalizedText("mutated");
        capabilities[0] = "mutated";
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var request = await AcceptAsync(lds, timeout.Token);
            AssertRegistration(request, ApplicationUri, endpoint, true, mdns);
            await ReplyAsync(lds, request, timeout.Token);
            var status = await WaitAsync(server, value => value.RegistrationAttempts == attempt && value.NextAttemptDelay != null, timeout.Token);
            Assert.That(status.RegistrationMayExist, Is.True);
            Assert.That(status.LastConfirmedOnline, Is.True);
            Assert.That(status.LastServiceResult, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(status.LastConfigurationResult, mdns ? Is.EqualTo(UaStatusCodes.Good) : Is.Null);
            Assert.That(status.LastError, Is.Null);
            Assert.That(status.ConsecutiveFailures, Is.Zero);
            Assert.That(status.NextAttemptDelay, Is.EqualTo(200));
            Assert.That(status.LastRegistrationTime, Is.Not.Null);
        }
        var stopping = server.DisposeAsync().AsTask();
        var offline = await AcceptAsync(lds, timeout.Token);
        AssertRegistration(offline, ApplicationUri, endpoint, false, mdns);
        Assert.That(stopping.IsCompleted, Is.False, "Disposal must wait for the independent offline response.");
        await ReplyAsync(lds, offline, timeout.Token);
        await stopping.WaitAsync(timeout.Token);
        AssertStopped(server, false);
        Assert.That(server.DiscoveryRegistrationStatus!.RegistrationAttempts, Is.EqualTo(2));
    }

    /// <summary>
    /// 只有服务级明确不支持才同通道回退，后继续租及注销保持已确认的基础服务选择。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task UnsupportedServiceFallsBackAndRemembersTheLegacyProtocol(bool faultEnvelope)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, interval: 200);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var request = await AcceptAsync(lds, timeout.Token);
        Assert.That(request.Request, Is.TypeOf<RegisterServer2Request>());
        await ReplyAsync(lds, request, timeout.Token, UaStatusCodes.BadServiceUnsupported, faultEnvelope: faultEnvelope);
        var fallback = await lds.ReadRequestAsync(timeout.Token);
        Assert.That(fallback.Request, Is.TypeOf<RegisterServerRequest>());
        Assert.That(fallback.Request.RequestHeader.AuthenticationToken.IsNull, Is.True);
        Assert.That(((RegisterServerRequest)fallback.Request).Server.IsOnline, Is.True);
        await ReplyAsync(lds, fallback, timeout.Token);
        await WaitAsync(server, value => value.UsesLegacyService && value.NextAttemptDelay != null, timeout.Token);
        var renewal = await AcceptAsync(lds, timeout.Token);
        Assert.That(renewal.Request, Is.TypeOf<RegisterServerRequest>());
        await ReplyAsync(lds, renewal, timeout.Token);
        await WaitAsync(server, value => value.RegistrationAttempts == 2 && value.NextAttemptDelay != null, timeout.Token);
        await StopAsync(server, lds, timeout.Token, legacy: true);
        AssertStopped(server, true);
    }

    /// <summary>
    /// 认证、普通操作和配置单项错误均不证明服务缺失，不能通过降级隐藏真实失败。
    /// </summary>
    [TestCase(UaStatusCodes.BadUserAccessDenied, false)]
    [TestCase(UaStatusCodes.BadSecurityChecksFailed, false)]
    [TestCase(UaStatusCodes.BadNotSupported, false)]
    [TestCase(UaStatusCodes.BadServiceUnsupported, true)]
    public async Task OtherFailuresNeverDowngradeAndCanRecover(uint rejected, bool configurationFailure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, retry: 200, mdns: true);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var request = await AcceptAsync(lds, timeout.Token);
        await ReplyAsync(lds, request, timeout.Token, configurationFailure ? UaStatusCodes.Good : rejected,
            configurationFailure ? rejected : UaStatusCodes.Good);
        var failed = await WaitAsync(server, value => value.ConsecutiveFailures == 1 && value.NextAttemptDelay != null, timeout.Token);
        Assert.That(failed.UsesLegacyService, Is.False);
        Assert.That(failed.LastServiceResult, Is.EqualTo(configurationFailure ? UaStatusCodes.Good : rejected));
        Assert.That(failed.LastConfigurationResult, configurationFailure ? Is.EqualTo(rejected) : Is.Null);
        Assert.That(failed.LastError, Is.Not.Null.And.Not.Empty);
        Assert.That(failed.NextAttemptDelay, Is.EqualTo(200));
        var retry = await AcceptAsync(lds, timeout.Token);
        Assert.That(retry.Request, Is.TypeOf<RegisterServer2Request>(), "A new attempt must retain the non-downgraded protocol.");
        await ReplyAsync(lds, retry, timeout.Token);
        var recovered = await WaitAsync(server, value => value.RegistrationAttempts == 2 && value.NextAttemptDelay != null, timeout.Token);
        Assert.That(recovered.ConsecutiveFailures, Is.Zero);
        Assert.That(recovered.LastError, Is.Null);
        Assert.That(recovered.NextAttemptDelay, Is.EqualTo(60000));
        await StopAsync(server, lds, timeout.Token);
    }

    /// <summary>
    /// 缺少或多出配置结果不算成功，必须保留已成功的服务状态并用同协议重试。
    /// </summary>
    [TestCase(0)]
    [TestCase(2)]
    public async Task ConfigurationResultCardinalityMustMatchTheSubmittedConfiguration(int resultCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, retry: 200, mdns: true);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var request = await AcceptAsync(lds, timeout.Token);
        await lds.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, new RegisterServer2Response
        {
            ResponseHeader = Header(request),
            ConfigurationResults = new uint[resultCount]
        }, timeout.Token);
        var failed = await WaitAsync(server, value => value.ConsecutiveFailures == 1 && value.NextAttemptDelay != null, timeout.Token);
        Assert.That(failed.LastServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(failed.LastConfigurationResult, Is.Null);
        Assert.That(failed.UsesLegacyService, Is.False);
        Assert.That(failed.LastRegistrationTime, Is.Null);
        Assert.That(failed.LastConfirmedOnline, Is.True, "Service acceptance and configuration validity have different outcomes.");
        await StopAsync(server, lds, timeout.Token);
    }

    /// <summary>
    /// 非 Good 的服务质量不能确认注册成功，也不能把未知结果伪报为完整成功的续租。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task UncertainServiceResponsesDoNotConfirmARegistration(bool legacy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, retry: 500);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var request = await AcceptAsync(lds, timeout.Token);
        if (legacy)
        {
            await ReplyAsync(lds, request, timeout.Token, UaStatusCodes.BadServiceUnsupported);
            request = await lds.ReadRequestAsync(timeout.Token);
            Assert.That(request.Request, Is.TypeOf<RegisterServerRequest>());
        }
        await ReplyAsync(lds, request, timeout.Token, UaStatusCodes.Uncertain);
        var status = await WaitAsync(server, value => value.NextAttemptDelay != null, timeout.Token);
        Assert.That(status.LastServiceResult, Is.EqualTo(UaStatusCodes.Uncertain));
        Assert.That(status.LastConfirmedOnline, Is.False);
        Assert.That(status.LastRegistrationTime, Is.Null);
        Assert.That(status.ConsecutiveFailures, Is.EqualTo(1));
        Assert.That(status.NextAttemptDelay, Is.EqualTo(500));
        await StopAsync(server, lds, timeout.Token, legacy);
    }

    /// <summary>
    /// 每次失败精确推进二倍退避并封顶，成功恢复续租节奏，后继失败重新从首次延迟开始。
    /// </summary>
    [Test]
    public async Task RetryBackoffCapsAndResetsAfterSuccess()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, interval: 150, retry: 100, maximumRetry: 250);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var delays = new[] { 100, 200, 250, 150, 100 };
        for (var index = 0; index < delays.Length; index++)
        {
            var request = await AcceptAsync(lds, timeout.Token);
            Assert.That(request.Request, Is.TypeOf<RegisterServer2Request>());
            await ReplyAsync(lds, request, timeout.Token, index == 3 ? UaStatusCodes.Good : UaStatusCodes.BadInternalError);
            var status = await WaitAsync(server, value => value.RegistrationAttempts == index + 1 && value.NextAttemptDelay != null, timeout.Token);
            Assert.That(status.NextAttemptDelay, Is.EqualTo(delays[index]));
            Assert.That(status.ConsecutiveFailures, Is.EqualTo(index < 3 ? index + 1 : index == 3 ? 0 : 1));
        }
        await StopAsync(server, lds, timeout.Token);
    }

    /// <summary>
    /// 最大合法毫秒延迟在二倍计算时不能溢出为负数或立即重排。
    /// </summary>
    [Test]
    public async Task MaximumRetryDelayDoesNotOverflowWhenDoubled()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, interval: int.MaxValue, retry: int.MaxValue, maximumRetry: int.MaxValue);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var request = await AcceptAsync(lds, timeout.Token);
        await ReplyAsync(lds, request, timeout.Token, UaStatusCodes.BadInternalError);
        var failed = await WaitAsync(server, value => value.NextAttemptDelay != null, timeout.Token);
        Assert.That(failed.NextAttemptDelay, Is.EqualTo(int.MaxValue));
        Assert.That(failed.RegistrationAttempts, Is.EqualTo(1));
        Assert.That(failed.LastServiceResult, Is.EqualTo(UaStatusCodes.BadInternalError));
        await StopAsync(server, lds, timeout.Token);
    }

    /// <summary>
    /// 外部发现连接故障不能撤销已就绪业务监听，恢复时必须新建通道并继续可用服务。
    /// </summary>
    [Test]
    public async Task DiscoveryTransportFailureKeepsTheBusinessServerAvailableAndRetries()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, retry: 300);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await AcceptAsync(lds, timeout.Token);
        lds.CloseConnection();
        var failed = await WaitAsync(server, value => value.ConsecutiveFailures == 1 && value.NextAttemptDelay != null, timeout.Token);
        Assert.That(failed.LastServiceResult, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(failed.UsesLegacyService, Is.False);
        await using (var client = new UaClient())
        {
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            var read = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } },
                TimestampsToReturn = TimestampsToReturn.Neither
            }, timeout.Token);
            Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.Zero);
        }
        var retry = await AcceptAsync(lds, timeout.Token);
        Assert.That(retry.Request, Is.TypeOf<RegisterServer2Request>());
        await ReplyAsync(lds, retry, timeout.Token);
        await WaitAsync(server, value => value.RegistrationAttempts == 2 && value.NextAttemptDelay != null, timeout.Token);
        await StopAsync(server, lds, timeout.Token);
    }

    /// <summary>
    /// 在线超时仍可能已被远端接受；离线使用新的独立预算，失败必须保留远端状态不确定。
    /// </summary>
    [Test]
    public async Task TimeoutsAreBoundedAndFailedUnregistrationRemainsObservable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, retry: 500, operationTimeout: 300);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await AcceptAsync(lds, timeout.Token);
        var failed = await WaitAsync(server, value => value.ConsecutiveFailures == 1 && value.NextAttemptDelay != null, timeout.Token);
        Assert.That(failed.LastServiceResult, Is.EqualTo(UaStatusCodes.BadTimeout));
        Assert.That(failed.RegistrationMayExist, Is.True);
        Assert.That(await lds.ReadClosureAsync(timeout.Token), Is.Zero);
        var elapsed = Stopwatch.StartNew();
        var stopping = server.DisposeAsync().AsTask();
        var offline = await AcceptAsync(lds, timeout.Token);
        Assert.That(((RegisterServer2Request)offline.Request).Server.IsOnline, Is.False);
        await stopping.WaitAsync(timeout.Token);
        var status = server.DiscoveryRegistrationStatus!;
        Assert.That(status.IsStopped, Is.True);
        Assert.That(status.UnregistrationAttempted, Is.True);
        Assert.That(status.RegistrationMayExist, Is.True);
        Assert.That(status.LastServiceResult, Is.EqualTo(UaStatusCodes.BadTimeout));
        Assert.That(status.LastError, Is.Not.Null.And.Not.Empty);
        Assert.That(status.NextAttemptDelay, Is.Null);
        Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        Assert.That(await lds.ReadClosureAsync(timeout.Token), Is.Zero);
    }

    /// <summary>
    /// 停机先取消并排空已发送的在线请求，再提交离线，不能用已取消令牌跳过撤销。
    /// </summary>
    [Test]
    public async Task StopDrainsTheInFlightOnlineAttemptBeforeSendingOffline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lds = new UaTcpTestServer();
        await using var server = CreateServer(lds, interval: 10);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var online = await AcceptAsync(lds, timeout.Token);
        Assert.That(((RegisterServer2Request)online.Request).Server.IsOnline, Is.True);
        await StopAsync(server, lds, timeout.Token, pendingOnline: true);
        AssertStopped(server, false);
        Assert.That(server.DiscoveryRegistrationStatus!.RegistrationAttempts, Is.EqualTo(1));
    }

    /// <summary>
    /// 尚未完成 HEL 的连接没有提交在线写入，停机取消握手后无需另发离线请求。
    /// </summary>
    [Test]
    public async Task StopDuringHandshakeClosesTheOwnedClientWithoutInventingARegistration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lds = new TcpListener(IPAddress.Loopback, 0);
        lds.Start();
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)lds.LocalEndpoint).Port}/handshake";
        await using var server = new UaServer(ApplicationUri)
        {
            DiscoveryRegistration = new UaDiscoveryRegistrationOptions { EndpointUrl = endpoint, OperationTimeout = 1000 }
        };
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        using var connection = await lds.AcceptTcpClientAsync(timeout.Token);
        var stream = connection.GetStream();
        var header = new byte[TcpHeaderLength];
        await stream.ReadExactlyAsync(header, timeout.Token);
        Assert.That(header.AsSpan(0, 4).SequenceEqual("HELF"u8), Is.True);
        var length = UaTcpHeader.Read(header, UaEncodingLimits.Default.MaxMessageLength).Length;
        var body = new byte[length - header.Length];
        await stream.ReadExactlyAsync(body, timeout.Token);
        await server.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        var status = server.DiscoveryRegistrationStatus!;
        Assert.That(status.IsStopped, Is.True);
        Assert.That(status.RegistrationAttempts, Is.EqualTo(1));
        Assert.That(status.RegistrationMayExist, Is.False);
        Assert.That(status.UnregistrationAttempted, Is.False);
        Assert.That(status.LastConfirmedOnline, Is.False);
        Assert.That(status.NextAttemptDelay, Is.Null);
        Assert.That(await stream.ReadAsync(new byte[1], timeout.Token), Is.Zero);
        Assert.That(lds.Pending(), Is.False);
    }

    /// <summary>
    /// 在已收到续租请求时停止各实例，核对其在线通道关闭与离线确认。另一个实例的定时续租独立继续。
    /// </summary>
    [Test]
    public async Task RegistrationStateAndTimersBelongToEachServerInstance()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var firstLds = new UaTcpTestServer();
        using var secondLds = new UaTcpTestServer();
        await using var first = CreateServer(firstLds, interval: 50);
        await using var second = CreateServer(secondLds, interval: 100);
        await first.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await second.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var firstRequest = await AcceptAsync(firstLds, timeout.Token);
        var secondRequest = await AcceptAsync(secondLds, timeout.Token);
        await ReplyAsync(firstLds, firstRequest, timeout.Token);
        await ReplyAsync(secondLds, secondRequest, timeout.Token);
        var firstRenewal = await AcceptAsync(firstLds, timeout.Token);
        Assert.That(((RegisterServer2Request)firstRenewal.Request).Server.IsOnline, Is.True);
        await StopAsync(first, firstLds, timeout.Token, pendingOnline: true);
        AssertStopped(first, false);
        var stopped = first.DiscoveryRegistrationStatus!;
        for (var index = 0; index < 3; index++)
        {
            var renewal = await AcceptAsync(secondLds, timeout.Token);
            Assert.That(((RegisterServer2Request)renewal.Request).Server.IsOnline, Is.True);
            if (index < 2) await ReplyAsync(secondLds, renewal, timeout.Token);
        }
        Assert.That(firstLds.HasPendingConnection, Is.False);
        Assert.That(first.DiscoveryRegistrationStatus, Is.SameAs(stopped));
        Assert.That(second.DiscoveryRegistrationStatus!.IsStopping, Is.False);
        Assert.That(second.DiscoveryRegistrationStatus!.RegistrationAttempts, Is.EqualTo(4));
        await StopAsync(second, secondLds, timeout.Token, pendingOnline: true);
        AssertStopped(second, false);
    }

    /// <summary>
    /// 配置错误先于业务监听及任何注册发送暴露，失败不占用端口或私钥生命周期。
    /// </summary>
    [TestCase("endpoint-scheme")]
    [TestCase("endpoint-port")]
    [TestCase("endpoint-user")]
    [TestCase("endpoint-query")]
    [TestCase("endpoint-fragment")]
    [TestCase("interval")]
    [TestCase("negative-interval")]
    [TestCase("retry")]
    [TestCase("negative-retry")]
    [TestCase("maximum-retry")]
    [TestCase("timeout")]
    [TestCase("negative-timeout")]
    [TestCase("empty-names")]
    [TestCase("blank-name")]
    [TestCase("empty-mdns")]
    [TestCase("long-mdns")]
    [TestCase("long-unicode-mdns")]
    [TestCase("null-capabilities")]
    [TestCase("blank-capability")]
    [TestCase("duplicate-capability")]
    [TestCase("capabilities-without-mdns")]
    public async Task InvalidRegistrationOptionsAreRejectedBeforeListening(string invalid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lds = new UaTcpTestServer();
        await using var server = new UaServer(ApplicationUri)
        {
            DiscoveryRegistration = new UaDiscoveryRegistrationOptions
            {
                EndpointUrl = invalid switch
                {
                    "endpoint-scheme" => "https://localhost:4840/",
                    "endpoint-port" => "opc.tcp://localhost/",
                    "endpoint-user" => "opc.tcp://user@localhost:4840/",
                    "endpoint-query" => lds.Endpoint + "?query",
                    "endpoint-fragment" => lds.Endpoint + "#fragment",
                    _ => lds.Endpoint
                },
                RegistrationInterval = invalid == "interval" ? 0 : invalid == "negative-interval" ? -1 : 60000,
                InitialRetryDelay = invalid == "retry" ? 0 : invalid == "negative-retry" ? -1 : 10,
                MaximumRetryDelay = invalid == "maximum-retry" ? 9 : 100,
                OperationTimeout = invalid == "timeout" ? 0 : invalid == "negative-timeout" ? -1 : 1000,
                ServerNames = invalid == "empty-names" ? Array.Empty<UaLocalizedText>()
                    : invalid == "blank-name" ? new[] { new UaLocalizedText(" ") } : null,
                MdnsServerName = invalid switch
                {
                    "empty-mdns" => "",
                    "long-mdns" => new string('a', 64),
                    "long-unicode-mdns" => new string('中', 22),
                    "capabilities-without-mdns" => null,
                    _ => "Collector"
                },
                ServerCapabilities = invalid switch
                {
                    "null-capabilities" => null!,
                    "blank-capability" => new[] { " " },
                    "duplicate-capability" => new[] { "DA", "DA" },
                    _ => new[] { "DA" }
                }
            }
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        Exception? error = null;
        try { await server.StartAsync(endpoint, timeout.Token); }
        catch (Exception exception) { error = exception; }
        Assert.That(error, Is.InstanceOf<ArgumentException>());
        Assert.That(server.Endpoint, Is.Null);
        Assert.That(server.Identity, Is.Null);
        Assert.That(lds.HasPendingConnection, Is.False);
        using var listener = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port);
        listener.Start();
    }

    /// <summary>
    /// UTF-8 单标签的最后两个合法边界仍须在线提交原文，不能把多字节字符当 ASCII 计数。
    /// </summary>
    [TestCase(false, 62)]
    [TestCase(false, 63)]
    [TestCase(true, 63)]
    public async Task MdnsNameByteBoundariesRemainUsable(bool unicode, int bytes)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lds = new UaTcpTestServer();
        var name = unicode ? new string('中', bytes / 3) : new string('a', bytes);
        await using var server = new UaServer(ApplicationUri)
        {
            DiscoveryRegistration = new UaDiscoveryRegistrationOptions { EndpointUrl = lds.Endpoint, MdnsServerName = name, OperationTimeout = 1000 }
        };
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var request = await AcceptAsync(lds, timeout.Token);
        var configuration = ((RegisterServer2Request)request.Request).DiscoveryConfiguration![0];
        var reader = new UaBinaryReader(configuration.Body!);
        var value = UaProtocolCodec.ReadMdnsDiscoveryConfiguration(ref reader);
        reader.EnsureEnd();
        Assert.That(value.MdnsServerName, Is.EqualTo(name));
        await ReplyAsync(lds, request, timeout.Token);
        await WaitAsync(server, status => status.NextAttemptDelay != null, timeout.Token);
        await StopAsync(server, lds, timeout.Token);
    }

    /// <summary>
    /// 业务端口启动失败不得安排任何在线注册，释放后的状态可证明没有需要撤销的写入。
    /// </summary>
    [Test]
    public async Task FailedListenerStartupDoesNotAdvertiseAnOnlineServer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lds = new UaTcpTestServer();
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        await using var server = CreateServer(lds);
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)blocker.LocalEndpoint).Port}/blocked";
        Exception? error = null;
        try { await server.StartAsync(endpoint, timeout.Token); }
        catch (Exception exception) { error = exception; }
        Assert.That(error, Is.Not.Null);
        var status = server.DiscoveryRegistrationStatus!;
        Assert.That(status.IsStopped, Is.True);
        Assert.That(status.RegistrationAttempts, Is.Zero);
        Assert.That(status.UnregistrationAttempted, Is.False);
        Assert.That(lds.HasPendingConnection, Is.False);
        Assert.That(server.Endpoint, Is.Null);
        blocker.Stop();
        await server.StartAsync(endpoint, timeout.Token);
        var online = await AcceptAsync(lds, timeout.Token);
        Assert.That(((RegisterServer2Request)online.Request).Server.IsOnline, Is.True);
        await ReplyAsync(lds, online, timeout.Token);
        await WaitAsync(server, value => value.NextAttemptDelay != null, timeout.Token);
        await StopAsync(server, lds, timeout.Token);
    }

    /// <summary>
    /// 普通服务器不是 LDS，但会话外发现请求必须准确返回服务不支持而非会话无效。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task OrdinaryServerRejectsSessionlessRegistrationWithTheCorrectServiceStatus(bool version2)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new UaServer(ApplicationUri);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        var discovery = await client.FindServersAsync(new FindServersRequest(), timeout.Token);
        Assert.That(discovery.Servers, Has.Length.EqualTo(1));
        Assert.That(discovery.Servers![0].ApplicationUri, Is.EqualTo(ApplicationUri));
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(endpoints.Endpoints![0].EndpointUrl, Is.EqualTo(new Uri(endpoint).AbsoluteUri));
        UaException? failure = null;
        try
        {
            if (version2)
                await client.RegisterServer2Async(new RegisterServer2Request(), timeout.Token);
            else
                await client.RegisterServerAsync(new RegisterServerRequest(), timeout.Token);
        }
        catch (UaException exception) { failure = exception; }
        Assert.That(failure?.StatusCode, Is.EqualTo(UaStatusCodes.BadServiceUnsupported));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(server.DiscoveryRegistrationStatus, Is.Null);
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(client.AuthenticationToken.IsNull, Is.False);
    }

    /// <summary>
    /// 安全发现连接在调用方释放证书并修改公共链之后仍可重试，证明启动时持有独占快照。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task SecureRegistrationOwnsItsIdentityAndDoesNotDowngradeTheSecurityMode(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        var ldsEndpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var lds = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(mode) };
        await lds.StartAsync(ldsEndpoint, timeout.Token);
        var supplied = fixture.ClientOptions(mode);
        var localChain = supplied.ApplicationCertificateChain.ToArray();
        var remoteChain = supplied.ServerCertificate.ToArray();
        await using var server = new UaServer(SecurityHandshakeFixture.ClientUri, fixture.Clock)
        {
            DiscoveryRegistration = new UaDiscoveryRegistrationOptions
            {
                EndpointUrl = ldsEndpoint,
                InitialRetryDelay = 100,
                MaximumRetryDelay = 100,
                OperationTimeout = 2000,
                Security = new UaClientSecurityOptions
                {
                    SecurityMode = supplied.SecurityMode,
                    SecurityPolicyUri = supplied.SecurityPolicyUri,
                    ApplicationCertificate = supplied.ApplicationCertificate,
                    ApplicationCertificateChain = localChain,
                    ServerCertificate = remoteChain,
                    ServerApplicationUri = supplied.ServerApplicationUri,
                    CertificateValidator = supplied.CertificateValidator
                }
            }
        };
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        fixture.ClientCertificate.Dispose();
        Array.Clear(localChain);
        Array.Clear(remoteChain);
        var failed = await WaitAsync(server, value => value.RegistrationAttempts >= 2 && value.NextAttemptDelay != null, timeout.Token);
        Assert.That(failed.UsesLegacyService, Is.True);
        Assert.That(failed.LastServiceResult, Is.EqualTo(UaStatusCodes.BadServiceUnsupported), "The remote service status proves that a protected channel was actually established.");
        Assert.That(failed.ConsecutiveFailures, Is.GreaterThanOrEqualTo(2));
        await server.DisposeAsync();
        Assert.That(server.DiscoveryRegistrationStatus!.IsStopped, Is.True);
        Assert.That(server.DiscoveryRegistrationStatus.LastServiceResult, Is.EqualTo(UaStatusCodes.BadServiceUnsupported));
        Assert.That(server.DiscoveryRegistrationStatus.LastError, Is.Not.Null);
    }

    /// <summary>
    /// 构造只启用当前测试所需发现行为的服务器，等待期限和重试节奏分别控制。
    /// </summary>
    private static UaServer CreateServer(UaTcpTestServer lds, int interval = 60000, int retry = 100,
        int maximumRetry = 500, int operationTimeout = 1000, bool mdns = false)
    {
        return new UaServer(ApplicationUri)
        {
            DiscoveryRegistration = new UaDiscoveryRegistrationOptions
            {
                EndpointUrl = lds.Endpoint,
                RegistrationInterval = interval,
                InitialRetryDelay = retry,
                MaximumRetryDelay = maximumRetry,
                OperationTimeout = operationTimeout,
                MdnsServerName = mdns ? "Collector" : null,
                ServerCapabilities = mdns ? new[] { "DA" } : Array.Empty<string>()
            }
        };
    }

    /// <summary>
    /// 接受实际 HEL/OPN 后直接读取第一个请求，任何隐式 Session 创建都会立即使断言失败。
    /// </summary>
    private static async Task<UaTestRequest> AcceptAsync(UaTcpTestServer lds, CancellationToken cancellationToken)
    {
        await lds.AcceptAsync(cancellationToken);
        var request = await lds.ReadRequestAsync(cancellationToken);
        Assert.That(request.Request, Is.InstanceOf<RegisterServer2Request>().Or.InstanceOf<RegisterServerRequest>());
        Assert.That(request.Request.RequestHeader.AuthenticationToken.IsNull, Is.True);
        Assert.That(request.Request.RequestHeader.TimeoutHint, Is.GreaterThan(0));
        return request;
    }

    /// <summary>
    /// 独立期望值核对线上注册，不以产品请求的自身字段反推期望身份和数组。
    /// </summary>
    private static void AssertRegistration(UaTestRequest received, string uri, string endpoint, bool online, bool mdns)
    {
        Assert.That(received.Request, Is.TypeOf<RegisterServer2Request>());
        var request = (RegisterServer2Request)received.Request;
        var server = request.Server;
        Assert.That(server.ServerUri, Is.EqualTo(uri));
        Assert.That(server.ProductUri, Is.EqualTo("urn:TOpcUa"));
        Assert.That(server.ServerType, Is.EqualTo(ApplicationType.Server));
        Assert.That(server.DiscoveryUrls, Is.EqualTo(new[] { new Uri(endpoint).AbsoluteUri }));
        Assert.That(server.ServerNames, Is.EqualTo(new[] { new UaLocalizedText("采集服务", "zh-CN"), new UaLocalizedText("Collector", "en-US") }));
        Assert.That(server.GatewayServerUri, Is.Null);
        Assert.That(server.SemaphoreFilePath, Is.Null);
        Assert.That(server.IsOnline, Is.EqualTo(online));
        Assert.That(request.DiscoveryConfiguration, Has.Length.EqualTo(mdns ? 1 : 0));
        if (mdns)
        {
            var configuration = request.DiscoveryConfiguration![0];
            Assert.That(configuration.EncodingId, Is.EqualTo(new UaNodeId(UaBinaryEncodingIds.MdnsDiscoveryConfiguration)));
            Assert.That(configuration.Encoding, Is.EqualTo((byte)UaExtensionObjectEncodings.Binary));
            var reader = new UaBinaryReader(configuration.Body!);
            var value = UaProtocolCodec.ReadMdnsDiscoveryConfiguration(ref reader);
            reader.EnsureEnd();
            Assert.That(value.MdnsServerName, Is.EqualTo("Collector"));
            Assert.That(value.ServerCapabilities, Is.EqualTo(new[] { "DA", "HA" }));
        }
    }

    /// <summary>
    /// 回复真实请求身份，故障可用标准 ServiceFault 或具体服务响应承载。
    /// </summary>
    private static Task ReplyAsync(UaTcpTestServer lds, UaTestRequest request, CancellationToken cancellationToken,
        uint serviceResult = UaStatusCodes.Good, uint configurationResult = UaStatusCodes.Good, bool faultEnvelope = false)
    {
        IUaServiceResponse response = faultEnvelope ? new ServiceFault { ResponseHeader = Header(request, serviceResult) }
            : request.Request is RegisterServer2Request registration ? new RegisterServer2Response
            {
                ResponseHeader = Header(request, serviceResult),
                ConfigurationResults = registration.DiscoveryConfiguration is { Length: > 0 } ? new[] { configurationResult } : Array.Empty<uint>()
            } : new RegisterServerResponse { ResponseHeader = Header(request, serviceResult) };
        return lds.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, response, cancellationToken);
    }

    /// <summary>
    /// 生成具有真实请求关联身份的回复头，不借用产品侧等待池。
    /// </summary>
    private static ResponseHeader Header(UaTestRequest request, uint status = UaStatusCodes.Good) => new()
    {
        RequestHandle = request.Request.RequestHeader.RequestHandle,
        ServiceResult = status,
        Timestamp = DateTime.UtcNow
    };

    /// <summary>
    /// 只观察公开业务快照等待回调完成，测试期限到达时保留真实取消失败而不伪报成功。
    /// </summary>
    private static async Task<UaDiscoveryRegistrationStatus> WaitAsync(UaServer server, Func<UaDiscoveryRegistrationStatus, bool> ready,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = server.DiscoveryRegistrationStatus;
            if (status != null && ready(status))
                return status;
            await Task.Delay(5, cancellationToken);
        }
    }

    /// <summary>
    /// 完成真实离线握手并等待服务器释放，而不是只停止测试监听器来结束运行。
    /// </summary>
    /// <remarks>发现端已接到在途续租时，先核对其通道关闭，再接受注销连接。</remarks>
    private static async Task StopAsync(UaServer server, UaTcpTestServer lds, CancellationToken cancellationToken, bool legacy = false, bool pendingOnline = false)
    {
        var stopping = server.DisposeAsync().AsTask();
        if (pendingOnline)
            Assert.That(await lds.ReadClosureAsync(cancellationToken), Is.Zero, "The online client must drain before the offline registration.");
        var offline = await AcceptAsync(lds, cancellationToken);
        Assert.That(offline.Request, legacy ? Is.TypeOf<RegisterServerRequest>() : Is.TypeOf<RegisterServer2Request>());
        var registered = offline.Request is RegisterServerRequest request ? request.Server : ((RegisterServer2Request)offline.Request).Server;
        Assert.That(registered.IsOnline, Is.False);
        Assert.That(stopping.IsCompleted, Is.False);
        await ReplyAsync(lds, offline, cancellationToken);
        await stopping.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// 核对远端成功确认后的最终状态，不能只凭 Dispose 完成推断远端已撤销。
    /// </summary>
    private static void AssertStopped(UaServer server, bool legacy)
    {
        var status = server.DiscoveryRegistrationStatus!;
        Assert.That(status.IsStopping, Is.True);
        Assert.That(status.IsStopped, Is.True);
        Assert.That(status.RegistrationMayExist, Is.False);
        Assert.That(status.LastConfirmedOnline, Is.False);
        Assert.That(status.UnregistrationAttempted, Is.True);
        Assert.That(status.UsesLegacyService, Is.EqualTo(legacy));
        Assert.That(status.LastError, Is.Null);
        Assert.That(status.NextAttemptDelay, Is.Null);
        Assert.That(server.Endpoint, Is.Null);
    }
}
