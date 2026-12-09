using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 真实 TCP 验证陌生证书的独立配置、会话及信任更新，不以直接调用验证器代替网络行为。
/// </summary>
public sealed class UntrustedCertificateNetworkTests
{
    /// <summary>读写同一业务变量证明会话实际激活，不只完成通道握手。</summary>
    private static readonly UaNodeId ValueId = new("UntrustedCertificateValue", 1);

    /// <summary>双向开启的陌生完整链可完成会话、读写、续期与同身份重新连接。</summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task ExplicitApplicationChoiceSupportsSessionReadWriteRenewalAndReconnect(MessageSecurityMode mode)
    {
        using var fixture = new SecurityHandshakeFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = CreateServer(fixture, mode, accept: true);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        for (var round = 0; round < 2; round++)
        {
            await using var client = CreateClient(fixture, mode, accept: true);
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            Assert.That(client.AuthenticationToken.IsNull, Is.False);
            await client.RenewSecureChannelAsync(timeout.Token);
            var expected = round + 10;
            var written = await client.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(UaVariant.FromInt32(expected)) } }
            }, timeout.Token);
            Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            await RequireValue(client, expected, timeout.Token);
        }
        Assert.That(server.CertificateValidator.ExportTrustList().TrustedCertificates, Is.Empty);
    }

    /// <summary>客户端拒绝和服务端拒绝分别覆盖默认关闭，失败后显式开启的连接仍能正常工作。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task DefaultChoiceRejectsUnknownPeerWithoutAffectingOtherInstances(bool rejectAtClient)
    {
        using var fixture = new SecurityHandshakeFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = CreateServer(fixture, MessageSecurityMode.SignAndEncrypt, accept: rejectAtClient);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var rejected = CreateClient(fixture, MessageSecurityMode.SignAndEncrypt, accept: !rejectAtClient);
        var error = await Assert.ThrowsAsync<UaException>(async () => await rejected.ConnectAsync(endpoint, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(rejectAtClient ? UaStatusCodes.BadCertificateUntrusted : UaStatusCodes.BadSecureChannelClosed));
        Assert.That(rejected.AuthenticationToken.IsNull, Is.True);
        await using var recovery = CreateClient(fixture, MessageSecurityMode.SignAndEncrypt, accept: true);
        if (rejectAtClient)
        {
            await recovery.ConnectAsync(endpoint, timeout.Token);
            await recovery.OpenSessionAsync(timeout.Token);
            await RequireValue(recovery, 0, timeout.Token);
        }
        else
        {
            await using var accepting = CreateServer(fixture, MessageSecurityMode.SignAndEncrypt, accept: true);
            var acceptingEndpoint = SecurityHandshakeFixture.AllocateEndpoint();
            await accepting.StartAsync(acceptingEndpoint, timeout.Token);
            await recovery.ConnectAsync(acceptingEndpoint, timeout.Token);
            await recovery.OpenSessionAsync(timeout.Token);
            await RequireValue(recovery, 0, timeout.Token);
        }
    }

    /// <summary>应用接纳不会隐式接纳陌生证书用户；用户选择开启后还必须通过账户授权。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task UserCertificateChoiceRemainsIndependentDuringRealActivation(bool acceptUser)
    {
        using var fixture = new SecurityHandshakeFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var user = fixture.Certificates.CreateApplication(uri: null, usage: X509KeyUsageFlags.DigitalSignature,
            server: false, selfSigned: true);
        var authorizations = 0;
        await using var server = CreateServer(fixture, MessageSecurityMode.SignAndEncrypt, accept: true,
            new UaUserCertificateAuthentication
            {
                CertificateValidator = CreateValidator(fixture, acceptUser),
                Validator = certificate =>
                {
                    Interlocked.Increment(ref authorizations);
                    return certificate.RawDataMemory.Span.SequenceEqual(user.RawDataMemory.Span);
                }
            });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = CreateClient(fixture, MessageSecurityMode.SignAndEncrypt, accept: true, user);
        await client.ConnectAsync(endpoint, timeout.Token);
        if (acceptUser)
        {
            await client.OpenSessionAsync(timeout.Token);
            await RequireValue(client, 0, timeout.Token);
            await client.RenewSecureChannelAsync(timeout.Token);
            await RequireValue(client, 0, timeout.Token);
            Assert.That(authorizations, Is.EqualTo(1));
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
            Assert.That(authorizations, Is.Zero);
        }
    }

    /// <summary>在线目录更新保留开启选择；后续新撤销仍使已有通道重新验证失败并拒绝新连接。</summary>
    [Test]
    public async Task OnlineTrustUpdatesPreserveChoiceAndStillRetireRevokedChannels()
    {
        using var fixture = new SecurityHandshakeFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = CreateServer(fixture, MessageSecurityMode.SignAndEncrypt, accept: true);
        var configuration = server.EnableServerConfiguration(new UaServerConfigurationOptions());
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = CreateClient(fixture, MessageSecurityMode.SignAndEncrypt, accept: true);
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var closed = client.Channel!.ClosedToken;
        configuration.TrustList.Update(new TrustListDataType
        {
            SpecifiedLists = (uint)TrustListMasks.TrustedCrls,
            TrustedCrls = new[] { CertificateFixture.CreateCrl(fixture.Certificates.Issuer, number: 2),
                CertificateFixture.CreateCrl(fixture.Certificates.Root, number: 2) }
        });
        configuration.ApplyChanges();
        await client.RenewSecureChannelAsync(timeout.Token);
        await RequireValue(client, 0, timeout.Token);
        await using (var fresh = CreateClient(fixture, MessageSecurityMode.SignAndEncrypt, accept: true))
        {
            await fresh.ConnectAsync(endpoint, timeout.Token);
            await fresh.OpenSessionAsync(timeout.Token);
            await RequireValue(fresh, 0, timeout.Token);
        }
        Assert.That(closed.IsCancellationRequested, Is.False);
        configuration.TrustList.Update(new TrustListDataType
        {
            SpecifiedLists = (uint)TrustListMasks.TrustedCrls,
            TrustedCrls = new[] { CertificateFixture.CreateCrl(fixture.Certificates.Issuer, fixture.ClientCertificate, number: 3),
                CertificateFixture.CreateCrl(fixture.Certificates.Root, number: 3) }
        });
        configuration.ApplyChanges();
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = closed.Register(() => retired.TrySetResult());
        await retired.Task.WaitAsync(timeout.Token);
        await using var rejected = CreateClient(fixture, MessageSecurityMode.SignAndEncrypt, accept: true);
        var error = await Assert.ThrowsAsync<UaException>(async () => await rejected.ConnectAsync(endpoint, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
        Assert.That(configuration.GetRejectedList(), Has.Length.EqualTo(1));
    }

    /// <summary>应用与用户目录一同更新时，二者各自的选择必须保留而不能互相覆盖。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task OnlineApplicationAndUserSnapshotsKeepIndependentChoices(bool acceptUser)
    {
        using var fixture = new SecurityHandshakeFixture();
        using var user = fixture.Certificates.CreateApplication(uri: null, usage: X509KeyUsageFlags.DigitalSignature,
            server: false, selfSigned: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = CreateServer(fixture, MessageSecurityMode.SignAndEncrypt, accept: true,
            new UaUserCertificateAuthentication { CertificateValidator = CreateValidator(fixture, acceptUser), Validator = static _ => true });
        var configuration = server.EnableServerConfiguration(new UaServerConfigurationOptions { EnableUserTokenGroup = true });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        configuration.TrustList.Update(configuration.TrustList.Read());
        configuration.UserTokenTrustList!.Update(configuration.UserTokenTrustList.Read());
        configuration.ApplyChanges();
        await using var client = CreateClient(fixture, MessageSecurityMode.SignAndEncrypt, accept: true, user);
        await client.ConnectAsync(endpoint, timeout.Token);
        if (acceptUser)
        {
            await client.OpenSessionAsync(timeout.Token);
            await RequireValue(client, 0, timeout.Token);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        }
    }

    /// <summary>完整签发者与 CRL 是实例输入；未开启的分支保持原默认值。</summary>
    private static UaCertificateValidator CreateValidator(SecurityHandshakeFixture fixture, bool accept)
        => new(new UaCertificateValidationOptions
        {
            AcceptUntrustedCertificates = accept,
            IssuerCertificates = new[] { fixture.Certificates.Issuer, fixture.Certificates.Root },
            RevocationLists = new ReadOnlyMemory<byte>[] { CertificateFixture.CreateCrl(fixture.Certificates.Issuer),
                CertificateFixture.CreateCrl(fixture.Certificates.Root) },
            TimeProvider = fixture.Clock
        });

    /// <summary>服务器仅接纳当前明确配置的证书类型，测试变量保留真实可写属性。</summary>
    private static UaServer CreateServer(SecurityHandshakeFixture fixture, MessageSecurityMode mode, bool accept,
        UaUserCertificateAuthentication? user = null)
    {
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = new UaServerSecurityOptions
            {
                SecurityMode = mode,
                ApplicationCertificate = fixture.ServerCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(fixture.ServerCertificate, fixture.Certificates.Issuer),
                CertificateValidator = CreateValidator(fixture, accept)
            },
            UserCertificateAuthentication = user
        };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "UntrustedCertificateValue"),
            new UaLocalizedText("UntrustedCertificateValue"), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0)), true));
        return server;
    }

    /// <summary>客户端单独配置对端验证器，重新连接时继续使用同一明确选择。</summary>
    private static UaClient CreateClient(SecurityHandshakeFixture fixture, MessageSecurityMode mode, bool accept,
        X509Certificate2? user = null)
        => new()
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = new UaClientSecurityOptions
            {
                SecurityMode = mode,
                ApplicationCertificate = fixture.ClientCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(fixture.ClientCertificate, fixture.Certificates.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(fixture.ServerCertificate, fixture.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = CreateValidator(fixture, accept)
            },
            CertificateIdentity = user == null ? null : new UaUserCertificateIdentity { Certificate = user }
        };

    /// <summary>单值读取检查服务状态及实际内容，避免把未激活会话算作成功。</summary>
    private static async Task RequireValue(UaClient client, int expected, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Assert.That(read.Results, Has.Length.EqualTo(1));
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.EqualTo(expected));
    }
}
