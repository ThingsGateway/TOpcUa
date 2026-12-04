using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立BCL线帧核对ECC的OPN、CBC/HMAC、首号零和Token交叠，不通过反射设置运行状态。
/// </summary>
public sealed class EccChunkTests
{
    /// <summary>
    /// 测试约定的真实线上通道身份，独立构帧和产品实例使用相同配置。
    /// </summary>
    private const uint ChannelId = 7;

    /// <summary>
    /// 当前和续期Token使用两个不同编号，密钥也由两次真实ECDH建立。
    /// </summary>
    private const uint InitialToken = 11, RenewedToken = 12;

    /// <summary>
    /// 单帧关联身份与短生命周期不依赖随机编号或长等待。
    /// </summary>
    private const uint RequestId = 17, Lifetime = 10000;

    /// <summary>
    /// 独立帧预算允许检查多个CBC填充边界，避免无界负载。
    /// </summary>
    private const int MaximumBodyLength = 64 * 1024;

    /// <summary>
    /// 每组拥有独立CA，各行证书及通道均自行释放。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 建立离线证书来源，不依赖系统信任。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 组内通道全部排空后释放CA。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>
    /// 四曲线双模式逐行保留身份，自动名称不包含完整策略URI。
    /// </summary>
    public static IEnumerable<TestCaseData> Policies()
    {
        foreach (var (uri, name) in new[] { (UaSecurityPolicies.ECC_nistP256, "Nist256"),
            (UaSecurityPolicies.ECC_nistP384, "Nist384"), (UaSecurityPolicies.ECC_brainpoolP256r1, "Brainpool256"),
            (UaSecurityPolicies.ECC_brainpoolP384r1, "Brainpool384") })
            foreach (var mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
                yield return new TestCaseData(uri, mode).SetName("{m}_" + name + "_" + mode);
    }

    /// <summary>
    /// OPN正文可直接独立解码且只有P1363尾签名；错误完整签名指纹和错误签名均不消费首号零。
    /// </summary>
    [TestCaseSource(nameof(Policies))]
    public void OpeningUsesSha1ThumbprintPlaintextAndExactP1363Range(string uri, MessageSecurityMode mode)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var clientCertificate = _issuer.CreateEllipticApplication(policy.Curve);
        using var serverCertificate = _issuer.CreateEllipticApplication(policy.Curve);
        var client = Conversation(policy, mode, clientCertificate, serverCertificate);
        var server = Conversation(policy, mode, serverCertificate, clientCertificate);
        try
        {
            var body = RandomNumberGenerator.GetBytes(137);
            var wire = client.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            Assert.That(UaTcpHeader.Read(wire, int.MaxValue).Length, Is.EqualTo(wire.Length));
            var reader = new UaBinaryReader(wire.AsSpan(UaSecureConversation.TcpHeaderLength));
            Assert.That(reader.ReadUInt32(), Is.EqualTo(ChannelId));
            Assert.That(reader.ReadString(), Is.EqualTo(uri));
            Assert.That(reader.ReadByteString(), Is.EqualTo(clientCertificate.RawData));
            var thumbprint = reader.ReadByteString();
            Assert.That(thumbprint, Is.EqualTo(SHA1.HashData(serverCertificate.RawData)));
            var contentOffset = reader.Position + UaSecureConversation.TcpHeaderLength;
            Assert.That(reader.ReadUInt32(), Is.Zero);
            Assert.That(reader.ReadUInt32(), Is.EqualTo(RequestId));
            Assert.That(reader.ReadRaw(body.Length).ToArray(), Is.EqualTo(body));
            using var key = clientCertificate.GetECDsaPrivateKey()!;
            var signatureLength = key.KeySize / 8 * 2;
            Assert.That(reader.Remaining, Is.EqualTo(signatureLength));
            Assert.That(key.VerifyData(wire.AsSpan(0, wire.Length - signatureLength), wire.AsSpan(wire.Length - signatureLength),
                policy.SignatureHash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
            var incorrectThumbprint = wire.ToArray();
            incorrectThumbprint[contentOffset - 1] ^= 1;
            key.SignData(incorrectThumbprint.AsSpan(0, incorrectThumbprint.Length - signatureLength), policy.SignatureHash,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation).CopyTo(incorrectThumbprint, incorrectThumbprint.Length - signatureLength);
            Reject(server, incorrectThumbprint, UaStatusCodes.BadSecurityChecksFailed);
            var incorrectSignature = wire.ToArray();
            incorrectSignature[^1] ^= 1;
            Reject(server, incorrectSignature, UaStatusCodes.BadSecurityChecksFailed);
            var decoded = server.DecodeChunk(Frame(wire));
            Assert.That(decoded.RequestId, Is.EqualTo(RequestId));
            Assert.That(decoded.Body!.Value.ToArray(), Is.EqualTo(body));
            Reject(server, wire, UaStatusCodes.BadSequenceNumberInvalid);
        }
        finally
        {
            client.Clear();
            server.Clear();
        }
    }

    /// <summary>
    /// 独立ECDH/HKDF生成双向密钥和真实帧，坏MAC、间隙与重放不提交序号；产品响应也由独立BCL验证。
    /// </summary>
    [TestCaseSource(nameof(Policies))]
    public void IndependentCbcFramesEnforceSequenceAndRecoverAfterAuthenticatedFaults(string uri, MessageSecurityMode mode)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var clientCertificate = _issuer.CreateEllipticApplication(policy.Curve);
        using var serverCertificate = _issuer.CreateEllipticApplication(policy.Curve);
        using var peer = ECDiffieHellman.Create(policy.Curve);
        var receiver = Conversation(policy, mode, serverCertificate, clientCertificate);
        byte[]? clientKeys = null, serverKeys = null;
        try
        {
            var point = peer.ExportParameters(false).Q;
            var clientNonce = point.X!.Concat(point.Y!).ToArray();
            var serverNonce = receiver.CreateNonce()!;
            clientKeys = Direction(peer, serverNonce, clientNonce, serverNonce, "opcua-client"u8.ToArray(), uri, mode);
            serverKeys = Direction(peer, serverNonce, serverNonce, clientNonce, "opcua-server"u8.ToArray(), uri, mode);
            receiver.InstallToken(InitialToken, Lifetime, clientNonce, serverNonce, false, new HandshakeClock(), 0);
            uint sequence = 0;
            foreach (var length in new[] { 0, 1, 15, 16, 17, 63, 64, 65, 1023 })
            {
                var body = RandomNumberGenerator.GetBytes(length);
                var wire = Encode(clientKeys, sequence, body, uri, mode);
                var bad = wire.ToArray();
                bad[^1] ^= 1;
                Reject(receiver, bad, UaStatusCodes.BadSecurityChecksFailed);
                Reject(receiver, Encode(clientKeys, sequence + 1, body, uri, mode), UaStatusCodes.BadSequenceNumberInvalid);
                Reject(receiver, Encode(clientKeys, uint.MaxValue, body, uri, mode), UaStatusCodes.BadSequenceNumberInvalid);
                Assert.That(receiver.DecodeChunk(Frame(wire)).Body!.Value.ToArray(), Is.EqualTo(body));
                Reject(receiver, wire, UaStatusCodes.BadSequenceNumberInvalid);
                var response = receiver.EncodeChunk(UaTcpMessageType.Message, (byte)'F', RequestId, body);
                Assert.That(Decode(serverKeys, response, sequence, uri, mode), Is.EqualTo(body));
                sequence++;
            }
        }
        finally
        {
            if (clientKeys != null) CryptographicOperations.ZeroMemory(clientKeys);
            if (serverKeys != null) CryptographicOperations.ZeroMemory(serverKeys);
            receiver.Clear();
        }
    }

    /// <summary>
    /// 拒绝重复Token、零期限和非法点不能消费续期私钥，合法换代后坏认证不退役旧代且有效新代可恢复。
    /// </summary>
    [TestCaseSource(nameof(Policies))]
    public void RejectedRenewalsPreserveExchangeAndOnlyAuthenticatedNewTokenRetiresOld(string uri, MessageSecurityMode mode)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var clientCertificate = _issuer.CreateEllipticApplication(policy.Curve);
        using var serverCertificate = _issuer.CreateEllipticApplication(policy.Curve);
        var client = Conversation(policy, mode, clientCertificate, serverCertificate);
        var server = Conversation(policy, mode, serverCertificate, clientCertificate);
        var clock = new HandshakeClock();
        try
        {
            var clientNonce = client.CreateNonce()!;
            var serverNonce = server.CreateNonce()!;
            client.InstallToken(InitialToken, Lifetime, clientNonce, serverNonce, true, clock, 0);
            server.InstallToken(InitialToken, Lifetime, clientNonce, serverNonce, false, clock, 0);
            var body = "ECC-token-generation"u8.ToArray();
            Assert.That(server.DecodeChunk(Frame(client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', RequestId, body))).Body!.Value.ToArray(), Is.EqualTo(body));
            var old = client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', RequestId, body);
            clientNonce = client.CreateNonce()!;
            serverNonce = server.CreateNonce()!;
            Assert.That(Assert.Throws<UaException>(() => server.InstallToken(InitialToken, Lifetime, clientNonce, serverNonce, false, clock, 0))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecureChannelTokenUnknown));
            Assert.That(Assert.Throws<UaException>(() => server.InstallToken(RenewedToken, 0, clientNonce, serverNonce, false, clock, 0))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecureChannelTokenUnknown));
            Assert.That(Assert.Throws<UaException>(() => server.InstallToken(RenewedToken, Lifetime, new byte[clientNonce.Length], serverNonce, false, clock, 0))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadNonceInvalid));
            server.InstallToken(RenewedToken, Lifetime, clientNonce, serverNonce, false, clock, 0);
            client.InstallToken(RenewedToken, Lifetime, clientNonce, serverNonce, true, clock, 0);
            var oldResponse = server.EncodeChunk(UaTcpMessageType.Message, (byte)'F', RequestId, body);
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(oldResponse.AsSpan(UaSecureConversation.BaseHeaderLength)), Is.EqualTo(InitialToken));
            Assert.That(client.DecodeChunk(Frame(oldResponse)).Body!.Value.ToArray(), Is.EqualTo(body));
            var current = client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', RequestId, body);
            var invalid = current.ToArray();
            invalid[^1] ^= 1;
            Reject(server, invalid, UaStatusCodes.BadSecurityChecksFailed);
            Assert.That(server.DecodeChunk(Frame(old)).Body!.Value.ToArray(), Is.EqualTo(body));
            Assert.That(server.DecodeChunk(Frame(current)).Body!.Value.ToArray(), Is.EqualTo(body));
            Reject(server, old, UaStatusCodes.BadSecureChannelTokenUnknown);
            Assert.That(Assert.Throws<UaException>(() => client.InstallToken(RenewedToken + 1, Lifetime, clientNonce, serverNonce, true, clock, 0))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadNonceInvalid));
            Assert.That(server.DecodeChunk(Frame(client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', RequestId, body))).Body!.Value.ToArray(), Is.EqualTo(body));
            client.Clear();
            Assert.Throws<ObjectDisposedException>(() => client.InstallToken(RenewedToken + 1, Lifetime, clientNonce, serverNonce, true, clock, 0));
        }
        finally
        {
            client.Clear();
            server.Clear();
        }
    }

    /// <summary>
    /// 通过既有业务构造连接保护，通道取得句柄所有权，调用方在finally清理。
    /// </summary>
    private static UaSecureConversation Conversation(UaEccSecurityPolicy policy, MessageSecurityMode mode, X509Certificate2 local, X509Certificate2 peer)
        => new(MaximumBodyLength, new UaEphemeralMessageProtection(mode, local, peer, default, default, policy)) { ChannelId = ChannelId };

    /// <summary>
    /// 独立BCL派生单方向材料，规范参数由URI决定，不能将被测的生成计划作为预期算法。
    /// </summary>
    private static byte[] Direction(ECDiffieHellman local, byte[] remote, byte[] first, byte[] second, byte[] label, string uri, MessageSecurityMode mode)
    {
        using var peer = ECDiffieHellman.Create(new ECParameters { Curve = local.ExportParameters(false).Curve,
            Q = new ECPoint { X = remote[..(remote.Length / 2)], Y = remote[(remote.Length / 2)..] } });
        using var publicKey = peer.PublicKey;
        var secret = local.DeriveRawSecretAgreement(publicKey);
        var strong = uri is UaSecurityPolicies.ECC_nistP384 or UaSecurityPolicies.ECC_brainpoolP384r1;
        var length = mode == MessageSecurityMode.Sign ? strong ? 48 : 32 : strong ? 96 : 64;
        var context = new byte[sizeof(ushort)].Concat(label).Concat(first).Concat(second).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(context, checked((ushort)length));
        try
        {
            return HKDF.DeriveKey(strong ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256, secret, length, context, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>
    /// 独立构造完整MSG头、序列、UA填充及MAC，AES只覆盖对称安全头之后的区域。
    /// </summary>
    private static byte[] Encode(byte[] material, uint sequence, byte[] body, string uri, MessageSecurityMode mode)
    {
        var signatureLength = uri is UaSecurityPolicies.ECC_nistP384 or UaSecurityPolicies.ECC_brainpoolP384r1 ? 48 : 32;
        var contentLength = UaSecureConversation.SequenceHeaderLength + body.Length;
        var paddingLength = mode == MessageSecurityMode.Sign ? 0 : 16 - (contentLength + signatureLength) % 16;
        var frame = new byte[UaSecureConversation.SymmetricHeaderLength + contentLength + paddingLength + signatureLength];
        new UaTcpHeader(UaTcpMessageType.Message, (byte)'F', frame.Length).Write(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(UaSecureConversation.TcpHeaderLength), ChannelId);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(UaSecureConversation.BaseHeaderLength), InitialToken);
        var content = frame.AsSpan(UaSecureConversation.SymmetricHeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(content, sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(content[sizeof(uint)..], RequestId);
        body.CopyTo(content[UaSecureConversation.SequenceHeaderLength..]);
        if (paddingLength != 0) content.Slice(contentLength, paddingLength).Fill(checked((byte)(paddingLength - 1)));
        using HMAC mac = signatureLength == 48 ? new HMACSHA384(material[..signatureLength]) : new HMACSHA256(material[..signatureLength]);
        mac.ComputeHash(frame[..^signatureLength]).CopyTo(frame, frame.Length - signatureLength);
        if (mode == MessageSecurityMode.SignAndEncrypt)
        {
            using var aes = Aes.Create();
            aes.Key = material[signatureLength..^16];
            aes.EncryptCbc(content, material.AsSpan(material.Length - 16), content, PaddingMode.None);
        }
        return frame;
    }

    /// <summary>
    /// 独立验证服务器帧的实际HMAC、序号和填充，再提取精确正文。
    /// </summary>
    private static byte[] Decode(byte[] material, byte[] frame, uint sequence, string uri, MessageSecurityMode mode)
    {
        var signatureLength = uri is UaSecurityPolicies.ECC_nistP384 or UaSecurityPolicies.ECC_brainpoolP384r1 ? 48 : 32;
        var plaintext = frame.ToArray();
        try
        {
            if (mode == MessageSecurityMode.SignAndEncrypt)
            {
                using var aes = Aes.Create();
                aes.Key = material[signatureLength..^16];
                var encrypted = plaintext.AsSpan(UaSecureConversation.SymmetricHeaderLength);
                aes.DecryptCbc(encrypted, material.AsSpan(material.Length - 16), encrypted, PaddingMode.None);
            }
            using HMAC mac = signatureLength == 48 ? new HMACSHA384(material[..signatureLength]) : new HMACSHA256(material[..signatureLength]);
            Assert.That(plaintext[^signatureLength..], Is.EqualTo(mac.ComputeHash(plaintext[..^signatureLength])));
            var content = plaintext.AsSpan(UaSecureConversation.SymmetricHeaderLength, plaintext.Length - UaSecureConversation.SymmetricHeaderLength - signatureLength);
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(content), Is.EqualTo(sequence));
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(content[sizeof(uint)..]), Is.EqualTo(RequestId));
            var padding = mode == MessageSecurityMode.Sign ? 0 : content[^1] + 1;
            if (padding != 0) Assert.That(content[^padding..].ToArray(), Is.All.EqualTo((byte)(padding - 1)));
            return content.Slice(UaSecureConversation.SequenceHeaderLength, content.Length - UaSecureConversation.SequenceHeaderLength - padding).ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// 元数据从真实线头取得，防止错误包装替代协议故障。
    /// </summary>
    private static UaTcpMessage Frame(byte[] frame) => new(UaTcpHeader.Read(frame, int.MaxValue), frame);

    /// <summary>
    /// 明确断言协议状态，任意异常不能冒充目标拒绝路径。
    /// </summary>
    private static void Reject(UaSecureConversation receiver, byte[] frame, uint expected)
        => Assert.That(Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(frame)))!.StatusCode, Is.EqualTo(expected));
}
