using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实 TCP 请求核对客户端实例会话配置、修订期限与恢复生命周期。</summary>
public sealed class ClientSessionOptionsTests
{
    /// <summary>独立原始对端直接读取创建报文，默认值、明确名称和空名称分别保留。</summary>
    [TestCase(false, null)]
    [TestCase(true, null)]
    [TestCase(true, "factory session")]
    [TestCase(true, "")]
    public async Task WireCreationUsesOnlyCurrentInstanceConfiguration(bool configured, string? name)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = configured ? new UaClient
        {
            ApplicationUri = "urn:factory:configured",
            ApplicationName = "工厂客户端",
            ProductUri = "https://factory.example/products/opcua",
            SessionName = name,
            RequestedSessionTimeout = 600000
        } : new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var opening = client.OpenSessionAsync(timeout.Token).AsTask();
        var create = await CompleteCreationAsync(peer, 12345, timeout.Token);
        await opening;
        Assert.That(create.ClientDescription.ApplicationUri, Is.EqualTo(client.ApplicationUri));
        Assert.That(create.ClientDescription.ApplicationName.Text, Is.EqualTo(configured ? "工厂客户端" : "TOpcUa"));
        Assert.That(create.ClientDescription.ProductUri, Is.EqualTo(configured ? "https://factory.example/products/opcua" : "urn:TOpcUa"));
        Assert.That(create.SessionName, Is.EqualTo(name ?? client.ApplicationUri));
        Assert.That(create.RequestedSessionTimeout, Is.EqualTo(configured ? 600000 : 60000));
        Assert.That(client.RevisedSessionTimeout, Is.EqualTo(12345));
        using var recovery = client.CaptureSessionRecovery();
        using var clone = recovery.Clone();
        Assert.That(clone.Metadata.RevisedSessionTimeout, Is.EqualTo(12345));
    }

    /// <summary>两个实例通过各自报文同时创建，不从全局静态配置读取对方的应用或期限。</summary>
    [Test]
    public async Task ParallelInstancesKeepIndependentWireDescriptions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var firstPeer = new UaTcpTestServer();
        using var secondPeer = new UaTcpTestServer();
        await using var first = new UaClient
        {
            ApplicationUri = "urn:first",
            ApplicationName = "first app",
            ProductUri = "urn:first:product",
            SessionName = "first session",
            RequestedSessionTimeout = 1234
        };
        await using var second = new UaClient
        {
            ApplicationUri = "urn:second",
            ApplicationName = "second app",
            ProductUri = "urn:second:product",
            SessionName = "second session",
            RequestedSessionTimeout = 5678
        };
        await Task.WhenAll(firstPeer.ConnectAsync(first, timeout.Token), secondPeer.ConnectAsync(second, timeout.Token));
        var firstOpen = first.OpenSessionAsync(timeout.Token).AsTask();
        var secondOpen = second.OpenSessionAsync(timeout.Token).AsTask();
        var requests = await Task.WhenAll(CompleteCreationAsync(firstPeer, 1234, timeout.Token), CompleteCreationAsync(secondPeer, 5678, timeout.Token));
        await Task.WhenAll(firstOpen, secondOpen);
        Assert.That(requests[0].ClientDescription.ApplicationName.Text, Is.EqualTo("first app"));
        Assert.That(requests[1].ClientDescription.ApplicationName.Text, Is.EqualTo("second app"));
        Assert.That(requests[0].ClientDescription.ProductUri, Is.EqualTo("urn:first:product"));
        Assert.That(requests[1].ClientDescription.ProductUri, Is.EqualTo("urn:second:product"));
        Assert.That(requests[0].SessionName, Is.EqualTo("first session"));
        Assert.That(requests[1].SessionName, Is.EqualTo("second session"));
        Assert.That(requests[0].RequestedSessionTimeout, Is.EqualTo(1234));
        Assert.That(requests[1].RequestedSessionTimeout, Is.EqualTo(5678));
        Assert.That(first.RevisedSessionTimeout, Is.EqualTo(1234));
        Assert.That(second.RevisedSessionTimeout, Is.EqualTo(5678));
    }

    /// <summary>请求可被真实服务器修订；原期限随会话恢复，重连实例继续使用原配置创建后续新会话。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RecoveryPreservesRevisedTimeoutAndReconnectOptions(bool secure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var certificates = new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, certificates.Clock)
        {
            Security = secure ? certificates.ServerOptions(MessageSecurityMode.SignAndEncrypt) : null
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var first = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            ApplicationName = "configured app",
            ProductUri = "urn:configured:product",
            SessionName = "configured session",
            RequestedSessionTimeout = 500,
            Security = secure ? certificates.ClientOptions(MessageSecurityMode.SignAndEncrypt) : null,
            TimeProvider = certificates.Clock
        };
        await first.ConnectAsync(endpoint, timeout.Token);
        await first.OpenSessionAsync(timeout.Token);
        Assert.That(first.RevisedSessionTimeout, Is.EqualTo(1000));
        var original = first.AuthenticationToken;
        await using var next = await first.ReconnectAsync(timeout.Token);
        Assert.That(next.AuthenticationToken, Is.EqualTo(original));
        Assert.That(next.RevisedSessionTimeout, Is.EqualTo(1000));
        Assert.That(next.ApplicationName, Is.EqualTo(first.ApplicationName));
        Assert.That(next.ProductUri, Is.EqualTo(first.ProductUri));
        Assert.That(next.SessionName, Is.EqualTo(first.SessionName));
        Assert.That(next.RequestedSessionTimeout, Is.EqualTo(first.RequestedSessionTimeout));
        await next.CloseSessionAsync(new(), timeout.Token);
        Assert.That(next.RevisedSessionTimeout, Is.Zero);
        await next.OpenSessionAsync(timeout.Token);
        var diagnostic = server.FindSession(next.AuthenticationToken).Diagnostics!.Capture();
        Assert.That(diagnostic.ClientDescription.ApplicationName.Text, Is.EqualTo("configured app"));
        Assert.That(diagnostic.ClientDescription.ProductUri, Is.EqualTo("urn:configured:product"));
        Assert.That(diagnostic.SessionName, Is.EqualTo("configured session"));
        Assert.That(diagnostic.ActualSessionTimeout, Is.EqualTo(next.RevisedSessionTimeout));
    }

    /// <summary>离线恢复只重新激活原会话，不用新实例的申请期限覆盖服务器已修订的期限。</summary>
    [Test]
    public async Task OfflineRecoveryKeepsOriginalTimeoutAndDescription()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var first = new UaClient
        {
            ApplicationName = "original app",
            ProductUri = "urn:original:product",
            SessionName = "original session",
            RequestedSessionTimeout = 12000
        };
        await first.ConnectAsync(endpoint, timeout.Token);
        await first.OpenSessionAsync(timeout.Token);
        using var recovery = first.CaptureSessionRecovery();
        var originalToken = first.AuthenticationToken;
        await first.DisposeAsync();
        await using var next = new UaClient();
        await next.ConnectAsync(endpoint, timeout.Token);
        await next.RecoverSessionAsync(recovery, timeout.Token);
        Assert.That(next.AuthenticationToken, Is.EqualTo(originalToken));
        Assert.That(next.RevisedSessionTimeout, Is.EqualTo(12000));
        var diagnostic = server.FindSession(next.AuthenticationToken).Diagnostics!.Capture();
        Assert.That(diagnostic.ClientDescription.ApplicationName.Text, Is.EqualTo("original app"));
        Assert.That(diagnostic.ClientDescription.ProductUri, Is.EqualTo("urn:original:product"));
        Assert.That(diagnostic.SessionName, Is.EqualTo("original session"));
        await next.CloseSessionAsync(new(), timeout.Token);
        Assert.That(next.RevisedSessionTimeout, Is.Zero);
    }

    /// <summary>非法实例选项在创建报文提交前拒绝，连接仍能执行正常发现服务。</summary>
    [TestCase("empty-name")]
    [TestCase("blank-name")]
    [TestCase("null-name")]
    [TestCase("relative-product")]
    [TestCase("null-product")]
    [TestCase("zero-timeout")]
    [TestCase("negative-timeout")]
    [TestCase("nan-timeout")]
    [TestCase("infinite-timeout")]
    public async Task InvalidConfigurationIsRejectedBeforeCreateSession(string failure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient
        {
            ApplicationName = failure switch { "empty-name" => "", "blank-name" => "  ", "null-name" => null!, _ => "valid" },
            ProductUri = failure switch { "relative-product" => "relative", "null-product" => null!, _ => "urn:valid" },
            RequestedSessionTimeout = failure switch
            {
                "zero-timeout" => 0,
                "negative-timeout" => -1,
                "nan-timeout" => double.NaN,
                "infinite-timeout" => double.PositiveInfinity,
                _ => 10000
            }
        };
        await peer.ConnectAsync(client, timeout.Token);
        await Assert.ThrowsAsync<ArgumentException>(async () => await client.OpenSessionAsync(timeout.Token));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(client.RevisedSessionTimeout, Is.Zero);
        var discovery = client.GetEndpointsAsync(new(), timeout.Token).AsTask();
        var received = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(received.Request, Is.TypeOf<GetEndpointsRequest>());
        await peer.ReplyEndpointsAsync(received, timeout.Token);
        await discovery;
    }

    /// <summary>无效修订期限不能作为已激活会话发布，异常响应后原连接仍可发现端点。</summary>
    [TestCase("zero")]
    [TestCase("negative")]
    [TestCase("nan")]
    [TestCase("infinite")]
    public async Task InvalidServerTimeoutDoesNotPublishSession(string failure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var opening = client.OpenSessionAsync(timeout.Token).AsTask();
        var request = await peer.ReadRequestAsync(timeout.Token);
        var revised = failure switch { "zero" => 0, "negative" => -1, "nan" => double.NaN, _ => double.PositiveInfinity };
        await ReplyAsync(peer, request, CreateResponse(peer.Endpoint, revised), timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await opening);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(client.RevisedSessionTimeout, Is.Zero);
        var discovery = client.GetEndpointsAsync(new(), timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        await discovery;
    }

    /// <summary>原始服务端捕获真实创建字段，再通过标准激活响应完成客户端的正常生命周期。</summary>
    private static async Task<CreateSessionRequest> CompleteCreationAsync(UaTcpTestServer peer, double revised, CancellationToken token)
    {
        var received = await peer.ReadRequestAsync(token);
        Assert.That(received.Request, Is.TypeOf<CreateSessionRequest>());
        var created = (CreateSessionRequest)received.Request;
        var response = CreateResponse(peer.Endpoint, revised);
        await ReplyAsync(peer, received, response, token);
        var activation = await peer.ReadRequestAsync(token);
        Assert.That(activation.Request, Is.TypeOf<ActivateSessionRequest>());
        Assert.That(activation.Request.RequestHeader.AuthenticationToken, Is.EqualTo(response.AuthenticationToken));
        await ReplyAsync(peer, activation, new ActivateSessionResponse(), token);
        return created;
    }

    /// <summary>夹具固定匿名 None 端点，仅期限来自被测场景，不使用产品内部会话字段。</summary>
    private static CreateSessionResponse CreateResponse(string endpoint, double revised) => new()
    {
        SessionId = new UaNodeId("configured-session", 1),
        AuthenticationToken = new UaNodeId("configured-token", 1),
        RevisedSessionTimeout = revised,
        ServerEndpoints = new[] { new EndpointDescription { EndpointUrl = endpoint, SecurityMode = MessageSecurityMode.None,
            SecurityPolicyUri = UaSecurityPolicies.None, UserIdentityTokens = new[] { new UserTokenPolicy
                { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous } } } }
    };

    /// <summary>响应通过正常编解码和关联头交付，保持真实 TCP 接收路径。</summary>
    private static Task ReplyAsync(UaTcpTestServer peer, UaTestRequest request, IUaServiceResponse response, CancellationToken token)
    {
        response.ResponseHeader ??= new();
        response.ResponseHeader.RequestHandle = request.Request.RequestHeader.RequestHandle;
        return peer.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, response, token);
    }
}
