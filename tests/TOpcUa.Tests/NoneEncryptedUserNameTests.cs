using System;
using System.Buffers.Binary;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>None通道的加密用户名仍核对接收证书、密码、当前挑战及会话恢复。</summary>
public sealed class NoneEncryptedUserNameTests
{
    /// <summary>全部连接共享签发来源，各测试服务器和逻辑会话分别拥有资源。</summary>
    private SecurityHandshakeFixture _fixture = null!;
    /// <summary>真实读值用于确认已激活会话的业务访问。</summary>
    private static readonly UaNodeId ValueId = new("none-encrypted-user", 1);

    /// <summary>在网络请求前签发受信服务器证书与独立接收约束。</summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new();
    /// <summary>所有测试连接释放后归还本类证书句柄。</summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() => _fixture.Dispose();

    /// <summary>密码在None通道独立加密，跨新连接恢复同一会话后仍读到准确业务值。</summary>
    [Test]
    public async Task EncryptedUserCanReadAndReconnect()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = Server();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, budget.Token);
        await using var client = Client();
        await client.ConnectAsync(endpoint, budget.Token);
        await client.OpenSessionAsync(budget.Token);
        await ReadAsync(client, budget.Token);
        await using var recovered = await client.ReconnectAsync(budget.Token);
        await ReadAsync(recovered, budget.Token);
        var description = (await recovered.GetEndpointsAsync(new(), budget.Token)).Endpoints!.Single();
        Assert.That(description.SecurityMode, Is.EqualTo(MessageSecurityMode.None));
        Assert.That(description.ServerCertificate, Is.Not.Empty);
        Assert.That(description.UserIdentityTokens!.Single().SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.Basic256Sha256));
    }

    /// <summary>没有显式信任、链不受信或接收叶不匹配时，密码不能到达业务验证器。</summary>
    [TestCase("missing")]
    [TestCase("untrusted")]
    [TestCase("different-leaf")]
    public async Task RecipientConstraintsRejectBeforePasswordValidation(string kind)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var calls = 0;
        await using var server = Server((_, _) => { calls++; return true; });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, budget.Token);
        await using var client = new UaClient
        {
            TimeProvider = _fixture.Clock,
            UserIdentity = new() { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() },
            AllowUnsecuredUserName = kind == "missing",
            UserNameTokenSecurity = kind == "missing" ? null : new()
            {
                ServerCertificate = CertificateFixture.EncodeChain(kind == "different-leaf" ? _fixture.ClientCertificate
                    : _fixture.ServerCertificate, _fixture.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = kind != "untrusted" ? _fixture.Validator : new(new()
                {
                    IssuerCertificates = [_fixture.Certificates.Root],
                    RevocationLists = [CertificateFixture.CreateCrl(_fixture.Certificates.Root),
                        CertificateFixture.CreateCrl(_fixture.Certificates.Issuer)],
                    TimeProvider = _fixture.Clock
                })
            }
        };
        await client.ConnectAsync(endpoint, budget.Token);
        var failure = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(budget.Token));
        Assert.That(failure!.StatusCode, Is.EqualTo(kind == "missing" ? UaStatusCodes.BadSecurityPolicyRejected
            : kind == "untrusted" ? UaStatusCodes.BadCertificateUntrusted : UaStatusCodes.BadCertificateInvalid));
        Assert.That(calls, Is.Zero);
    }

    /// <summary>BCL独立构造密码密文，明文、旧挑战及错误密码分别拒绝，后继合法激活仍正常。</summary>
    [Test]
    public async Task PlaintextReplayAndWrongPasswordCannotActivate()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var calls = 0;
        await using var server = Server((name, password) => { calls++; return name == "operator" && password.SequenceEqual("password"u8); });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, budget.Token);
        await using var client = new UaClient { TimeProvider = _fixture.Clock };
        await client.ConnectAsync(endpoint, budget.Token);
        var created = await client.CreateSessionAsync(new()
        {
            RequestedSessionTimeout = 60000,
            ClientDescription = new() { ApplicationUri = SecurityHandshakeFixture.ClientUri }
        }, budget.Token);
        var plain = new UserNameIdentityToken { PolicyId = "username", UserName = "operator", Password = "password"u8.ToArray() };
        await RejectAsync(client, created.AuthenticationToken, plain, UaStatusCodes.BadIdentityTokenInvalid, budget.Token);
        Assert.That(calls, Is.Zero);
        var wrong = Token(created.ServerNonce!, "wrong"u8);
        await RejectAsync(client, created.AuthenticationToken, wrong, UaStatusCodes.BadUserAccessDenied, budget.Token);
        Assert.That(calls, Is.EqualTo(1));
        var valid = Token(created.ServerNonce!, "password"u8);
        var response = await client.InvokeChannelSessionAsync(new ActivateSessionRequest
        { UserIdentityToken = UaMessageEncoding.EncodeExtension(valid) }, UaProtocolCodec.ReadActivateSessionResponse,
            (IClientChannel)client.Channel!, created.AuthenticationToken, budget.Token);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(2));
        await RejectAsync(client, created.AuthenticationToken, valid, UaStatusCodes.BadIdentityTokenInvalid, budget.Token);
        Assert.That(calls, Is.EqualTo(2));
        var read = await client.InvokeChannelSessionAsync(new ReadRequest
        { NodesToRead = [new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value }] }, UaProtocolCodec.ReadReadResponse,
            (IClientChannel)client.Channel!, created.AuthenticationToken, budget.Token);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results![0].Value!.Value.GetInt32(), Is.EqualTo(37));
    }

    /// <summary>只配置接收证书而未启用用户目录时，原生请求也必须按身份策略拒绝。</summary>
    [Test]
    public async Task RecipientWithoutUserValidatorRejectsRawIdentity()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            UserNameTokenSecurity = new()
            {
                ApplicationCertificate = _fixture.ServerCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer)
            }
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, budget.Token);
        await using var client = new UaClient { TimeProvider = _fixture.Clock };
        await client.ConnectAsync(endpoint, budget.Token);
        var created = await client.CreateSessionAsync(new()
        {
            RequestedSessionTimeout = 60000,
            ClientDescription = new() { ApplicationUri = SecurityHandshakeFixture.ClientUri }
        }, budget.Token);
        await RejectAsync(client, created.AuthenticationToken, Token(created.ServerNonce!, "password"u8),
            UaStatusCodes.BadIdentityTokenInvalid, budget.Token);
    }

    /// <summary>服务器只接受加密用户名，证书链由夹具提供，原生值保持可读取。</summary>
    private UaServer Server(UaUserNameValidator? validator = null)
    {
        var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            AllowAnonymous = false,
            UserNameTokenSecurity = new()
            {
                ApplicationCertificate = _fixture.ServerCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer)
            },
            UserNameValidator = validator ?? (static (name, password) => name == "operator" && password.SequenceEqual("password"u8))
        };
        server.AddressSpace.AddNode(new(ValueId, NodeClass.Variable, new(1, "Value"), new("Value"),
            UaNodeIds.Int32, new(UaVariant.FromInt32(37))));
        return server;
    }

    /// <summary>客户端固定受信叶及应用URI，不以广告的证书正文授予信任。</summary>
    private UaClient Client() => new()
    {
        TimeProvider = _fixture.Clock,
        UserIdentity = new() { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() },
        UserNameTokenSecurity = new()
        {
            ServerCertificate = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer),
            ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
            CertificateValidator = _fixture.Validator
        }
    };

    /// <summary>独立BCL RSA-OAEP编码正文长度和当前挑战，不借用产品密码编码器。</summary>
    private UserNameIdentityToken Token(byte[] nonce, ReadOnlySpan<byte> password)
    {
        var plain = new byte[4 + password.Length + nonce.Length];
        BinaryPrimitives.WriteInt32LittleEndian(plain, password.Length + nonce.Length);
        password.CopyTo(plain.AsSpan(4)); nonce.CopyTo(plain.AsSpan(4 + password.Length));
        using var key = _fixture.ServerCertificate.GetRSAPublicKey()!;
        try
        {
            return new()
            {
                PolicyId = "username",
                UserName = "operator",
                Password = key.Encrypt(plain, RSAEncryptionPadding.OaepSHA1),
                EncryptionAlgorithm = "http://www.w3.org/2001/04/xmlenc#rsa-oaep"
            };
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>服务错误必须保留精确状态，未激活会话不能被客户端自动换成其他身份。</summary>
    private static async Task RejectAsync(UaClient client, UaNodeId session, UserNameIdentityToken token, uint status, CancellationToken cancellation)
    {
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.InvokeChannelSessionAsync(new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(token)
        }, UaProtocolCodec.ReadActivateSessionResponse, (IClientChannel)client.Channel!, session, cancellation));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
    }

    /// <summary>会话成功后核对读取状态和正文，避免仅以连接标志判定通过。</summary>
    private static async Task ReadAsync(UaClient client, CancellationToken cancellation)
    {
        var read = await client.ReadAsync(new() { NodesToRead = [new() { NodeId = ValueId, AttributeId = UaAttributeIds.Value }] }, cancellation);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.EqualTo(37));
    }
}
