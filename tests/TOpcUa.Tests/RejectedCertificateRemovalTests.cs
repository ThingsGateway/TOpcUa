using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

using TouchSocket.Http;

namespace TOpcUa.Tests;

/// <summary>精确删除拒绝记录后仍保留真实网络拒绝、重复登记、来源隔离与并发目录的完整行为。</summary>
public sealed class RejectedCertificateRemovalTests
{
    /// <summary>应用握手失败形成的叶证书可删除并再次记录，其他拒绝项和活动服务器保持可用。</summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task ApplicationHandshakeCanBeRemovedAndRecordedAgain(MessageSecurityMode mode)
    {
        using var fixture = new SecurityHandshakeFixture();
        using var first = new CertificateFixture();
        using var other = new CertificateFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock) { Security = fixture.ServerOptions(mode) };
        var configuration = server.EnableServerConfiguration(new() { MaximumRejectedCertificates = 2 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await RejectApplication(fixture, first, endpoint, mode, timeout.Token);
        await RejectApplication(fixture, other, endpoint, mode, timeout.Token);
        var snapshot = configuration.GetRejectedList();
        Assert.That(snapshot, Is.EqualTo(new[] { first.Application.RawData, other.Application.RawData }));
        snapshot[0][0] ^= 1;
        Assert.That(configuration.RemoveRejectedCertificate(first.Application.Thumbprint.ToLowerInvariant()), Is.True);
        Assert.That(configuration.RemoveRejectedCertificate(first.Application.Thumbprint), Is.False);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { other.Application.RawData }));
        await RejectApplication(fixture, first, endpoint, mode, timeout.Token);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { other.Application.RawData, first.Application.RawData }));
        await using var trusted = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(mode)
        };
        await trusted.ConnectAsync(endpoint, timeout.Token);
        await trusted.OpenSessionAsync(timeout.Token);
        await RequireRunning(trusted, timeout.Token);
    }

    /// <summary>用户身份的真实激活拒绝可独立删除，再激活仍按原信任规则失败并重新出现。</summary>
    [Test]
    public async Task UserActivationCanBeRemovedAndRecordedAgain()
    {
        using var fixture = new SecurityHandshakeFixture();
        using var user = fixture.Certificates.CreateApplication(uri: null, selfSigned: true, server: false,
            usage: X509KeyUsageFlags.DigitalSignature);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var authorizationCalls = 0;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            UserCertificateAuthentication = new()
            {
                CertificateValidator = new(new() { TimeProvider = fixture.Clock, CheckRevocation = false }),
                Validator = _ => { Interlocked.Increment(ref authorizationCalls); return true; }
            }
        };
        var configuration = server.EnableServerConfiguration(new() { EnableUserTokenGroup = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await RejectUser(fixture, user, endpoint, timeout.Token);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { user.RawData }));
        Assert.That(configuration.RemoveRejectedCertificate(user.Thumbprint), Is.True);
        Assert.That(configuration.GetRejectedList(), Is.Empty);
        await RejectUser(fixture, user, endpoint, timeout.Token);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { user.RawData }));
        Assert.That(authorizationCalls, Is.Zero);
        await using var trusted = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt)
        };
        await trusted.ConnectAsync(endpoint, timeout.Token);
        await trusted.OpenSessionAsync(timeout.Token);
        await RequireRunning(trusted, timeout.Token);
    }

    /// <summary>真实TouchSocket双向TLS拒绝在删除后重新登记，删除动作不改变TLS信任或其他可用连接。</summary>
    [Test]
    public async Task HttpsHandshakeCanBeRemovedAndRecordedAgain()
    {
        using var fixture = new HttpsCertificateGroupFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var server = fixture.CreateServer();
        var configuration = server.EnableServerConfiguration(fixture.Options(requestClient: true));
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        configuration.HttpsTrustList!.RemoveCertificate(fixture.FirstClient.Thumbprint, true);
        configuration.ApplyChanges(timeout.Token);
        await using var host = new HttpsTlsHost(configuration);
        host.Run(static (_, context) => context.Response.SetContent("ready").AnswerAsync());
        await host.StartAsync(timeout.Token);
        await RejectHttps(host.Address, fixture.Initial, fixture.FirstClient, timeout.Token);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { fixture.FirstClient.RawData }));
        Assert.That(configuration.RemoveRejectedCertificate(fixture.FirstClient.Thumbprint), Is.True);
        Assert.That(configuration.GetRejectedList(), Is.Empty);
        await RejectHttps(host.Address, fixture.Initial, fixture.FirstClient, timeout.Token);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { fixture.FirstClient.RawData }));
        await using var trusted = new HttpsWireConnection();
        await trusted.ConnectAsync(host.Address, fixture.Initial, timeout.Token, fixture.SecondClient);
        await SendHttps(trusted, host.Address, timeout.Token);
        var response = await trusted.ReadResponseAsync(timeout.Token);
        Assert.That(response.Header, Does.StartWith("HTTP/1.1 200"));
        Assert.That(System.Text.Encoding.UTF8.GetString(response.Body), Is.EqualTo("ready"));
    }

    /// <summary>相同叶在三个来源的记录一次删除，其他证书、另一个实例与原先导出的独占副本不受影响。</summary>
    [Test]
    public async Task RemovalCoversEverySourceAndPreservesOtherInstances()
    {
        using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture);
        await using var other = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { MaximumRejectedCertificates = 2 });
        var independent = other.EnableServerConfiguration();
        var target = fixture.ClientCertificate.RawData;
        var retained = fixture.ServerCertificate.RawData;
        configuration.RecordRejected(target);
        configuration.RecordRejected(target, userToken: true);
        configuration.RecordRejected(target, https: true);
        configuration.RecordRejected(retained);
        configuration.RecordRejected(retained, userToken: true);
        configuration.RecordRejected(retained, https: true);
        independent.RecordRejected(target);
        var snapshot = configuration.GetRejectedList();
        Assert.That(configuration.RemoveRejectedCertificate(fixture.ClientCertificate.Thumbprint), Is.True);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { retained }));
        Assert.That(independent.GetRejectedList(), Is.EqualTo(new[] { target }));
        Assert.That(snapshot, Is.EqualTo(new[] { target, retained }));
        Assert.That(configuration.RemoveRejectedCertificate(fixture.ClientCertificate.Thumbprint), Is.False);
        configuration.RecordRejected(target, https: true);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { retained, target }));
        Assert.That(configuration.RemoveRejectedCertificate(fixture.ClientCertificate.Thumbprint), Is.True);
    }

    /// <summary>无效或不存在的指纹不删除任何记录，SHA-256和带分隔符字符串不冒充约定的SHA-1身份。</summary>
    [Test]
    public async Task InvalidAndMissingThumbprintsPreserveTheDirectory()
    {
        using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration();
        configuration.RecordRejected(fixture.ClientCertificate.RawData);
        var invalid = new[] { null, string.Empty, "xyz", new string('g', SHA1.HashSizeInBytes * 2),
            Convert.ToHexString(SHA256.HashData(fixture.ClientCertificate.RawData)), fixture.ClientCertificate.Thumbprint + " " };
        foreach (var thumbprint in invalid)
        {
            var error = Assert.Throws<UaException>(() => configuration.RemoveRejectedCertificate(thumbprint!));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
            Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { fixture.ClientCertificate.RawData }));
        }
        Assert.That(configuration.RemoveRejectedCertificate(fixture.ServerCertificate.Thumbprint), Is.False);
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { fixture.ClientCertificate.RawData }));
    }

    /// <summary>记录功能关闭时合法删除返回false；已停止配置仍保持原生命周期拒绝。</summary>
    [Test]
    public async Task DisabledAndStoppedDirectoriesKeepTheirExistingContract()
    {
        using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { MaximumRejectedCertificates = 0 });
        configuration.RecordRejected(fixture.ClientCertificate.RawData);
        Assert.That(configuration.RemoveRejectedCertificate(fixture.ClientCertificate.Thumbprint), Is.False);
        Assert.That(configuration.GetRejectedList(), Is.Empty);
        await server.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => configuration.RemoveRejectedCertificate(fixture.ClientCertificate.Thumbprint));
    }

    /// <summary>删除服从配置模型的实际所有权，原引用撤销时不可再修改隐藏的目录。</summary>
    [Test]
    public async Task RemovalRequiresTheInstalledConfigurationModel()
    {
        using var fixture = new SecurityHandshakeFixture();
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration();
        configuration.RecordRejected(fixture.ClientCertificate.RawData);
        var reference = new UaModelReference(UaServerConfigurationIds.CertificateGroups, UaNodeIds.HasComponent,
            UaServerConfigurationIds.DefaultApplicationGroup);
        server.AddressSpace.ApplyUpdate(new(removedReferences: new[] { reference }));
        var error = Assert.Throws<UaException>(() => configuration.RemoveRejectedCertificate(fixture.ClientCertificate.Thumbprint));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        server.AddressSpace.ApplyUpdate(new(addedReferences: new[] { reference }));
        Assert.That(configuration.GetRejectedList(), Is.EqualTo(new[] { fixture.ClientCertificate.RawData }));
        Assert.That(configuration.RemoveRejectedCertificate(fixture.ClientCertificate.Thumbprint), Is.True);
    }

    /// <summary>并发真实拒绝、删除及导出保留另一证书，全部工作完成后后继失败仍可登记。</summary>
    [Test]
    public async Task ConcurrentHandshakesRemovalAndEnumerationPreserveOtherRecords()
    {
        using var fixture = new SecurityHandshakeFixture();
        using var target = new CertificateFixture();
        using var retained = new CertificateFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var server = ServerConfigurationTests.Server(fixture);
        var configuration = server.EnableServerConfiguration(new() { MaximumRejectedCertificates = 2 });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await RejectApplication(fixture, retained, endpoint, MessageSecurityMode.SignAndEncrypt, timeout.Token);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = Task.Run(async () =>
        {
            await start.Task.WaitAsync(timeout.Token);
            for (var index = 0; index < 4; index++)
                await RejectApplication(fixture, target, endpoint, MessageSecurityMode.SignAndEncrypt, timeout.Token);
        }, timeout.Token);
        var retention = Task.Run(async () =>
        {
            await start.Task.WaitAsync(timeout.Token);
            for (var index = 0; index < 4; index++)
                await RejectApplication(fixture, retained, endpoint, MessageSecurityMode.SignAndEncrypt, timeout.Token);
        }, timeout.Token);
        var network = Task.WhenAll(producer, retention);
        var consumer = Task.Run(async () =>
        {
            await start.Task.WaitAsync(timeout.Token);
            var passes = 0;
            do
            {
                timeout.Token.ThrowIfCancellationRequested();
                configuration.RemoveRejectedCertificate(target.Application.Thumbprint);
                var snapshot = configuration.GetRejectedList();
                Assert.That(snapshot.Length, Is.InRange(1, 2));
                Assert.That(snapshot.Count(item => item.AsSpan().SequenceEqual(retained.Application.RawDataMemory.Span)), Is.EqualTo(1));
                if (snapshot.Length > 0) snapshot[0][0] ^= 1;
                passes++;
                await Task.Delay(1, timeout.Token);
            } while (!network.IsCompleted || passes < 64);
        }, timeout.Token);
        start.SetResult();
        await Task.WhenAll(network, consumer).WaitAsync(timeout.Token);
        await RejectApplication(fixture, target, endpoint, MessageSecurityMode.SignAndEncrypt, timeout.Token);
        var final = configuration.GetRejectedList();
        Assert.That(final, Has.Length.EqualTo(2));
        Assert.That(final.Any(item => item.AsSpan().SequenceEqual(retained.Application.RawDataMemory.Span)), Is.True);
        Assert.That(final.Any(item => item.AsSpan().SequenceEqual(target.Application.RawDataMemory.Span)), Is.True);
    }

    /// <summary>新客户端在真实OPN提交陌生完整链，服务器拒绝不能被客户端跳过验证替代。</summary>
    private static async Task RejectApplication(SecurityHandshakeFixture trusted, CertificateFixture rejected, string endpoint,
        MessageSecurityMode mode, CancellationToken token)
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
                SecurityMode = mode,
                SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256
            }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ConnectAsync(endpoint, token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
    }

    /// <summary>应用通道先正常建立，陌生用户的激活错误必须来自用户信任检查。</summary>
    private static async Task RejectUser(SecurityHandshakeFixture fixture, X509Certificate2 user, string endpoint, CancellationToken token)
    {
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt),
            CertificateIdentity = new() { Certificate = user }
        };
        await client.ConnectAsync(endpoint, token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
    }

    /// <summary>平台TLS可能在握手或首个读取报告拒绝，超时和业务断言失败仍直接向外传播。</summary>
    private static async Task RejectHttps(Uri endpoint, X509Certificate2 server, X509Certificate2 client, CancellationToken token)
    {
        await using var connection = new HttpsWireConnection();
        Exception? rejected = null;
        try
        {
            await connection.ConnectAsync(endpoint, server, token, client);
            await SendHttps(connection, endpoint, token);
            await connection.ReadResponseAsync(token);
        }
        catch (Exception error) when (error is IOException or AuthenticationException or SocketException) { rejected = error; }
        Assert.That(rejected, Is.Not.Null);
    }

    /// <summary>HTTP请求由真实TLS连接送达，后继可信客户端应获得完整可验证响应。</summary>
    private static ValueTask SendHttps(HttpsWireConnection connection, Uri endpoint, CancellationToken token)
        => connection.SendAsync("GET /rejected-test HTTP/1.1\r\nHost: " + endpoint.Authority + "\r\nContent-Length: 0\r\n\r\n", token);

    /// <summary>可信会话完成实际服务读取，证明删除无需停止或重建服务器。</summary>
    private static async Task RequireRunning(UaClient client, CancellationToken token)
    {
        var response = await client.ReadAsync(new()
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } }
        }, token);
        Assert.That(response.Results, Has.Length.EqualTo(1));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results[0].Value!.Value.GetInt32(), Is.EqualTo((int)ServerState.Running));
    }
}
