using System;
using System.Buffers.Binary;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 测试独占的原始服务器，在真实受信通道上构造会话身份响应及可选用户策略。
/// </summary>
internal sealed class UaSecureTestServer : IDisposable
{
    /// <summary>
    /// 小缓冲仍能完整容纳双证书握手，拒绝客户端借用未协商大块。
    /// </summary>
    private const int ChunkLength = 8192;

    /// <summary>
    /// 伪服务器当前连接的非零通道身份，与会话字符串身份分别管理。
    /// </summary>
    private const uint ChannelIdentifier = 7;

    /// <summary>
    /// 伪服务器初始对称 Token，所有响应均使用 OPN 中承诺的同一代次。
    /// </summary>
    private const uint TokenIdentifier = 9;

    /// <summary>
    /// 当前原始服务器独占的监听端口，不启动 Foundation 或共享测试服务。
    /// </summary>
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    /// <summary>
    /// 本测试借用的 CA 和双应用身份，释放不会影响所属测试类。
    /// </summary>
    private readonly SecurityHandshakeFixture _fixture;

    /// <summary>
    /// 当前真实 TCP 连接在测试超时或结束时直接释放。
    /// </summary>
    private TcpClient? _connection;

    /// <summary>
    /// 只有服务任务读取和写入此连接，测试不并发修改流状态。
    /// </summary>
    private NetworkStream _stream = null!;

    /// <summary>
    /// 当前服务器端安全保护只用于生成实际线上帧，不用于构造预期签名。
    /// </summary>
    private readonly UaSecureConversation _secure;

    /// <summary>
    /// 每个测试明确固定通道保护模式，用户名策略的可用性必须与真实线上模式一致。
    /// </summary>
    private readonly MessageSecurityMode _mode;

    /// <summary>
    /// 当前通道使用完整生成计划，ECC策略覆盖测试也通过同一真实OPN及消息链路。
    /// </summary>
    private readonly UaSecurityPolicy _policy;

    /// <summary>
    /// 借用测试配置的双应用身份，当前服务器只拥有保护对象中的独立密钥句柄。
    /// </summary>
    private readonly X509Certificate2 _serverCertificate, _clientCertificate;

    /// <summary>
    /// 供公开 UaClient 建立连接的真实地址。
    /// </summary>
    internal string Endpoint { get; }

    /// <summary>
    /// 先占有端口并固定身份，然后允许客户端建立连接。
    /// </summary>
    internal UaSecureTestServer(SecurityHandshakeFixture fixture, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt)
        : this(fixture, mode, UaRsaSecurityPolicies.Basic256Sha256, fixture.ServerCertificate, fixture.ClientCertificate)
    {
    }

    /// <summary>
    /// 显式证书及策略允许测试使用不同通道与用户曲线，借用身份直到当前监听器排空。
    /// </summary>
    internal UaSecureTestServer(SecurityHandshakeFixture fixture, MessageSecurityMode mode, UaSecurityPolicy policy,
        X509Certificate2 serverCertificate, X509Certificate2 clientCertificate)
    {
        _fixture = fixture;
        _mode = mode;
        _policy = policy;
        _serverCertificate = serverCertificate;
        _clientCertificate = clientCertificate;
        _secure = new UaSecureConversation(UaEncodingLimits.Default.MaxMessageLength,
            policy.CreateProtection(mode, serverCertificate, clientCertificate,
                CertificateFixture.EncodeChain(serverCertificate, fixture.Certificates.Issuer),
                CertificateFixture.EncodeChain(clientCertificate, fixture.Certificates.Issuer)))
        { SendChunkLength = ChunkLength };
        _listener.Start();
        Endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/security";
    }

    /// <summary>
    /// 单字段篡改在受保护会话响应内交付；创建阶段拒绝须直接 EOF，激活阶段拒绝须先收到激活请求。
    /// </summary>
    internal async Task ServeRejectedSessionAsync(int corruption, CancellationToken cancellationToken)
    {
        var serverNonce = await AcceptChannelAsync(cancellationToken);
        var creating = await ReadRequestAsync(cancellationToken);
        var create = (CreateSessionRequest)creating.Request;
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var signature = key.SignData(create.ClientCertificate!.Concat(create.ClientNonce!).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (corruption == 0)
            signature[0] ^= 1;
        var certificate = CertificateFixture.EncodeChain(corruption == 2 ? _fixture.ClientCertificate : _fixture.ServerCertificate, _fixture.Certificates.Issuer);
        var sessionNonce = corruption == 3 ? new byte[UaBasic256Sha256Parameters.SecureChannelNonceLength]
            : corruption == 4 ? serverNonce : RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SecureChannelNonceLength);
        await ReplyAsync(UaTcpMessageType.Message, creating.Id, new CreateSessionResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = create.RequestHeader.RequestHandle },
            AuthenticationToken = corruption == 6 ? default : new UaNodeId("InvalidServerAuthentication", 1),
            SessionId = corruption == 7 ? default : new UaNodeId("InvalidServerSession", 1),
            RevisedSessionTimeout = create.RequestedSessionTimeout,
            ServerCertificate = certificate,
            ServerNonce = sessionNonce,
            ServerSignature = new SignatureData
            {
                Algorithm = corruption == 1 ? UaSecurityPolicies.None : UaBasic256Sha256Parameters.AsymmetricSignatureUri,
                Signature = signature
            },
            ServerEndpoints = new[] { new EndpointDescription
            {
                EndpointUrl = Endpoint,
                Server = new ApplicationDescription { ApplicationUri = corruption == 5 ? SecurityHandshakeFixture.ClientUri : SecurityHandshakeFixture.ServerUri },
                ServerCertificate = corruption == 8 ? _fixture.ClientCertificate.RawData : certificate,
                SecurityMode = _mode,
                SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
                UserIdentityTokens = new[] { new UserTokenPolicy { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous } }
            } }
        }, cancellationToken);
        if (corruption == 9)
        {
            var activation = await ReadRequestAsync(cancellationToken);
            Assert.That(activation.Request, Is.TypeOf<ActivateSessionRequest>());
            await ReplyAsync(UaTcpMessageType.Message, activation.Id, new ActivateSessionResponse
            {
                ResponseHeader = new ResponseHeader { RequestHandle = activation.Request.RequestHeader.RequestHandle },
                ServerNonce = sessionNonce
            }, cancellationToken);
        }
        Assert.That(await _stream.ReadAsync(new byte[1], cancellationToken), Is.Zero);
    }

    /// <summary>
    /// 两种会话测试共用真实 HEL/ACK 和 OPN，应用身份、序号与 Token 安装不由测试策略分支改变。
    /// </summary>
    private async Task<byte[]> AcceptChannelAsync(CancellationToken cancellationToken)
    {
        _connection = await _listener.AcceptTcpClientAsync(cancellationToken);
        _stream = _connection.GetStream();
        var hello = await ReadFrameAsync(cancellationToken);
        Assert.That(hello.AsSpan(0, 4).SequenceEqual("HELF"u8), Is.True);
        var acknowledgement = new byte[28];
        new UaTcpHeader(UaTcpMessageType.Acknowledge, (byte)'F', acknowledgement.Length).Write(acknowledgement);
        BinaryPrimitives.WriteUInt32LittleEndian(acknowledgement.AsSpan(12), ChunkLength);
        BinaryPrimitives.WriteUInt32LittleEndian(acknowledgement.AsSpan(16), ChunkLength);
        await _stream.WriteAsync(acknowledgement, cancellationToken);
        var opening = await ReadRequestAsync(cancellationToken);
        var open = (OpenSecureChannelRequest)opening.Request;
        _secure.ChannelId = ChannelIdentifier;
        var serverNonce = _secure.CreateNonce()!;
        await ReplyAsync(UaTcpMessageType.Open, opening.Id, new OpenSecureChannelResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = open.RequestHeader.RequestHandle },
            SecurityToken = new ChannelSecurityToken { ChannelId = _secure.ChannelId, TokenId = TokenIdentifier, RevisedLifetime = 60000 },
            ServerNonce = serverNonce
        }, cancellationToken);
        _secure.InstallToken(TokenIdentifier, 60000, open.ClientNonce, serverNonce, false, _fixture.Clock, _fixture.Clock.GetTimestamp());
        return serverNonce;
    }

    /// <summary>
    /// 公布指定的策略序列，以独立密码解密或用户证书验签检查激活；策略拒绝时必须无激活请求而直接关闭。
    /// </summary>
    internal async Task ServeUserPoliciesAsync(UserTokenPolicy[] policies, string? expectedPolicyId,
        string? expectedPolicyUri, CancellationToken cancellationToken, X509Certificate2? userCertificate = null)
    {
        await AcceptChannelAsync(cancellationToken);
        var certificate = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer);
        var endpoints = new[] { new EndpointDescription
        {
            EndpointUrl = Endpoint,
            Server = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ServerUri },
            ServerCertificate = certificate,
            SecurityMode = _mode,
            SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
            UserIdentityTokens = policies
        } };
        var creating = await ReadRequestAsync(cancellationToken);
        if (creating.Request is GetEndpointsRequest)
        {
            await ReplyAsync(UaTcpMessageType.Message, creating.Id, new GetEndpointsResponse
            {
                ResponseHeader = new ResponseHeader { RequestHandle = creating.Request.RequestHeader.RequestHandle },
                Endpoints = endpoints
            }, cancellationToken);
            if (expectedPolicyId == null)
            {
                Assert.That(await _stream.ReadAsync(new byte[1], cancellationToken), Is.Zero);
                return;
            }
            creating = await ReadRequestAsync(cancellationToken);
        }
        var create = (CreateSessionRequest)creating.Request;
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var signature = key.SignData(create.ClientCertificate!.Concat(create.ClientNonce!).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var sessionNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SecureChannelNonceLength);
        var authentication = new UaNodeId("PolicyAuthentication", 1);
        await ReplyAsync(UaTcpMessageType.Message, creating.Id, new CreateSessionResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = create.RequestHeader.RequestHandle },
            AuthenticationToken = authentication,
            SessionId = new UaNodeId("PolicySession", 1),
            RevisedSessionTimeout = create.RequestedSessionTimeout,
            ServerCertificate = certificate,
            ServerNonce = sessionNonce,
            ServerSignature = new SignatureData { Algorithm = UaBasic256Sha256Parameters.AsymmetricSignatureUri, Signature = signature },
            ServerEndpoints = endpoints
        }, cancellationToken);
        if (expectedPolicyId == null)
        {
            Assert.That(await _stream.ReadAsync(new byte[1], cancellationToken), Is.Zero);
            return;
        }
        var activation = await ReadRequestAsync(cancellationToken);
        var activate = (ActivateSessionRequest)activation.Request;
        if (userCertificate != null)
        {
            var token = (X509IdentityToken)UaMessageEncoding.DecodeExtension(activate.UserIdentityToken)!;
            Assert.That(token.PolicyId, Is.EqualTo(expectedPolicyId));
            Assert.That(token.CertificateData, Is.EqualTo(userCertificate.RawData));
            var pss = expectedPolicyUri == UaSecurityPolicies.Aes256_Sha256_RsaPss;
            Assert.That(activate.UserTokenSignature.Algorithm, Is.EqualTo(pss
                ? "http://opcfoundation.org/UA/security/rsa-pss-sha2-256" : "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256"));
            using var userKey = userCertificate.GetRSAPublicKey()!;
            Assert.That(userKey.VerifyData(certificate.Concat(sessionNonce).ToArray(), activate.UserTokenSignature.Signature!,
                HashAlgorithmName.SHA256, pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1), Is.True);
        }
        else
        {
            var token = (UserNameIdentityToken)UaMessageEncoding.DecodeExtension(activate.UserIdentityToken)!;
            Assert.That(token.PolicyId, Is.EqualTo(expectedPolicyId));
            Assert.That(token.UserName, Is.EqualTo("policy-operator"));
            if (expectedPolicyUri == UaSecurityPolicies.None)
            {
                Assert.That(token.EncryptionAlgorithm, Is.Null.Or.Empty);
                Assert.That(token.Password, Is.EqualTo("policy-password-中文"u8.ToArray()));
            }
            else
            {
                var pss = expectedPolicyUri == UaSecurityPolicies.Aes256_Sha256_RsaPss;
                Assert.That(token.EncryptionAlgorithm, Is.EqualTo(pss
                    ? "http://opcfoundation.org/UA/security/rsa-oaep-sha2-256" : "http://www.w3.org/2001/04/xmlenc#rsa-oaep"));
                var plain = key.Decrypt(token.Password!, pss ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.OaepSHA1);
                try
                {
                    Assert.That(BinaryPrimitives.ReadInt32LittleEndian(plain), Is.EqualTo("policy-password-中文"u8.Length + sessionNonce.Length));
                    Assert.That(plain.AsSpan(sizeof(int), "policy-password-中文"u8.Length).SequenceEqual("policy-password-中文"u8), Is.True);
                    Assert.That(plain.AsSpan(sizeof(int) + "policy-password-中文"u8.Length, sessionNonce.Length).SequenceEqual(sessionNonce), Is.True);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
        }
        using var clientKey = _fixture.ClientCertificate.GetRSAPublicKey()!;
        Assert.That(clientKey.VerifyData(certificate.Concat(sessionNonce).ToArray(), activate.ClientSignature.Signature!,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        Assert.That(activate.RequestHeader.AuthenticationToken, Is.EqualTo(authentication));
        await ReplyAsync(UaTcpMessageType.Message, activation.Id, new ActivateSessionResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = activate.RequestHeader.RequestHandle },
            ServerNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SecureChannelNonceLength)
        }, cancellationToken);
        var reading = await ReadRequestAsync(cancellationToken);
        var read = (ReadRequest)reading.Request;
        Assert.That(read.RequestHeader.AuthenticationToken, Is.EqualTo(authentication));
        Assert.That(read.NodesToRead![0].NodeId, Is.EqualTo(UaNodeIds.ServerState));
        await ReplyAsync(UaTcpMessageType.Message, reading.Id, new ReadResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = read.RequestHeader.RequestHandle },
            Results = new[] { new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue)) }
        }, cancellationToken);
        Assert.That(await _stream.ReadAsync(new byte[1], cancellationToken), Is.Zero);
    }

    /// <summary>
    /// 从发现到创建严格检查用户名覆盖策略，响应策略变化时确认客户端在发送凭据之前关闭。
    /// </summary>
    internal async Task ServeEccUserPolicyAsync(UaEccSecurityPolicy userPolicy, bool changePolicy, CancellationToken cancellationToken)
    {
        await AcceptChannelAsync(cancellationToken);
        var certificate = CertificateFixture.EncodeChain(_serverCertificate, _fixture.Certificates.Issuer);
        var token = new UserTokenPolicy { PolicyId = "ecc-override", TokenType = UserTokenType.UserName, SecurityPolicyUri = userPolicy.Uri };
        var endpoint = new EndpointDescription
        {
            EndpointUrl = Endpoint,
            SecurityMode = _mode,
            SecurityPolicyUri = _policy.Uri,
            ServerCertificate = certificate,
            Server = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ServerUri },
            UserIdentityTokens = new[] { token }
        };
        var discovery = await ReadRequestAsync(cancellationToken);
        Assert.That(discovery.Request, Is.TypeOf<GetEndpointsRequest>());
        await ReplyAsync(UaTcpMessageType.Message, discovery.Id, new GetEndpointsResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = discovery.Request.RequestHeader.RequestHandle },
            Endpoints = new[] { endpoint }
        }, cancellationToken);
        var creating = await ReadRequestAsync(cancellationToken);
        var create = (CreateSessionRequest)creating.Request;
        var requested = ((AdditionalParametersType)UaMessageEncoding.DecodeExtension(create.RequestHeader.AdditionalHeader)!).Parameters!;
        Assert.That(requested, Has.Length.EqualTo(1));
        Assert.That(requested[0].Key, Is.EqualTo(new UaQualifiedName(0, UaEphemeralSessionKey.PolicyParameter)));
        Assert.That(requested[0].Value.Value, Is.EqualTo(userPolicy.Uri));
        using var identity = new UaApplicationIdentity(_mode, _serverCertificate, certificate,
            SecurityHandshakeFixture.ServerUri, null, _fixture.Clock, _policy);
        UaEphemeralSessionKey? sessionKey = null;
        try
        {
            var additional = UaEphemeralSessionKey.Process(create.RequestHeader.AdditionalHeader, identity, ref sessionKey, true, false);
            if (changePolicy) token.SecurityPolicyUri = _policy.Uri;
            var nonce = RandomNumberGenerator.GetBytes(_policy.SessionNonceLength);
            var authentication = new UaNodeId("EccOverrideAuthentication", 1);
            await ReplyAsync(UaTcpMessageType.Message, creating.Id, new CreateSessionResponse
            {
                ResponseHeader = new ResponseHeader { RequestHandle = create.RequestHeader.RequestHandle, AdditionalHeader = additional },
                AuthenticationToken = authentication,
                SessionId = new UaNodeId("EccOverrideSession", 1),
                ServerCertificate = certificate,
                RevisedSessionTimeout = create.RequestedSessionTimeout,
                ServerNonce = nonce,
                ServerEndpoints = new[] { endpoint },
                ServerSignature = _policy.SignApplication(_serverCertificate, create.ClientCertificate, create.ClientNonce)
            }, cancellationToken);
            if (!changePolicy)
            {
                var activation = await ReadRequestAsync(cancellationToken);
                var activate = (ActivateSessionRequest)activation.Request;
                Assert.That(activate.RequestHeader.AuthenticationToken, Is.EqualTo(authentication));
                _policy.VerifyApplication(_clientCertificate, activate.ClientSignature, certificate, nonce);
                var user = (UserNameIdentityToken)UaMessageEncoding.DecodeExtension(activate.UserIdentityToken)!;
                Assert.That(user.PolicyId, Is.EqualTo("ecc-override"));
                var calls = 0;
                UaEccEncryptedSecret.Validate(user, sessionKey!, _clientCertificate, nonce, _fixture.Clock, (name, password) =>
                {
                    calls++;
                    Assert.That(name, Is.EqualTo("policy-operator"));
                    Assert.That(password.ToArray(), Is.EqualTo("policy-password-中文"u8.ToArray()));
                    return true;
                });
                Assert.That(calls, Is.EqualTo(1));
                await ReplyAsync(UaTcpMessageType.Message, activation.Id, new ActivateSessionResponse
                {
                    ResponseHeader = new ResponseHeader { RequestHandle = activate.RequestHeader.RequestHandle },
                    ServerNonce = RandomNumberGenerator.GetBytes(_policy.SessionNonceLength)
                }, cancellationToken);
                var reading = await ReadRequestAsync(cancellationToken);
                Assert.That(reading.Request, Is.TypeOf<ReadRequest>());
                Assert.That(reading.Request.RequestHeader.AuthenticationToken, Is.EqualTo(authentication));
                await ReplyAsync(UaTcpMessageType.Message, reading.Id, new ReadResponse
                {
                    ResponseHeader = new ResponseHeader { RequestHandle = reading.Request.RequestHeader.RequestHandle },
                    Results = new[] { new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue)) }
                }, cancellationToken);
            }
            Assert.That(await _stream.ReadAsync(new byte[1], cancellationToken), Is.Zero);
        }
        finally
        {
            sessionKey?.Dispose();
        }
    }

    /// <summary>
    /// 顺序读取受保护的完整请求，并显式保留线上编号及完整类型身份。
    /// </summary>
    private async Task<(uint Id, IUaServiceRequest Request)> ReadRequestAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var wire = await ReadFrameAsync(cancellationToken);
            var decoded = _secure.DecodeChunk(new UaTcpMessage(UaTcpHeader.Read(wire, ChunkLength), wire));
            if (decoded.Body == null)
                continue;
            var reader = new UaBinaryReader(decoded.Body.Value.Span);
            var id = reader.ReadNodeId();
            var request = (IUaServiceRequest)UaProtocolCodec.Decode(id.NumericIdentifier, ref reader)!;
            reader.EnsureEnd();
            return (decoded.RequestId, request);
        }
    }

    /// <summary>
    /// 按真实容量发送完整响应，测试没有改变保护头、Token 或签名范围来制造拒绝。
    /// </summary>
    private async Task ReplyAsync(UaTcpMessageType type, uint requestId, IUaServiceResponse response, CancellationToken cancellationToken)
    {
        var body = UaMessageEncoding.EncodeMessage(response);
        var capacity = _secure.PayloadCapacity(type);
        for (var offset = 0; offset < body.Length;)
        {
            var length = Math.Min(capacity, body.Length - offset);
            var wire = _secure.EncodeChunk(type, offset + length == body.Length ? (byte)'F' : (byte)'C', requestId, body.AsSpan(offset, length));
            await _stream.WriteAsync(wire, cancellationToken);
            offset += length;
        }
    }

    /// <summary>
    /// 先验证帧长再分配受限数组，真实截断按失败传播。
    /// </summary>
    private async Task<byte[]> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var header = new byte[UaSecureConversation.TcpHeaderLength];
        await _stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        Assert.That(length, Is.InRange(header.Length, ChunkLength));
        var wire = new byte[length];
        header.CopyTo(wire, 0);
        await _stream.ReadExactlyAsync(wire.AsMemory(header.Length), cancellationToken);
        return wire;
    }

    /// <summary>
    /// 只清理当前测试的监听、连接和密钥，不停止用户服务或其它测试实例。
    /// </summary>
    public void Dispose()
    {
        _connection?.Dispose();
        _listener.Dispose();
        _secure.Clear();
    }
}
