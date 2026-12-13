using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 独立RSA和AEAD线字节验证有限域增强通道，覆盖可变签名宽度、请求绑定及三种会话角色。
/// </summary>
public sealed class RsaDhProtectionTests
{
    /// <summary>
    /// 固定的测试通道、Token和请求身份用于观察逐字段认证，不使用随机协议编号。
    /// </summary>
    private const uint ChannelId = 7, TokenId = 11, RequestId = 17, PreviousSequence = 257;

    /// <summary>
    /// 标准AEAD的96位nonce与128位tag，各自独立于RSA签名及DH公开值宽度。
    /// </summary>
    private const int NonceLength = 12, TagLength = 16;

    /// <summary>
    /// 当前组拥有的独立CA，不修改系统信任或复用产品证书生成器。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 证书仅在本测试组生存，应用叶及其私钥逐用例释放。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 全部协议句柄退场后关闭本组签发者。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>
    /// 独立BinaryWriter及BCL PKCS1完整构造OPN，较强远端证书不能改变本地签名尺寸。
    /// </summary>
    [TestCase(2048, MessageSecurityMode.Sign)]
    [TestCase(2048, MessageSecurityMode.SignAndEncrypt)]
    [TestCase(3072, MessageSecurityMode.Sign)]
    [TestCase(3072, MessageSecurityMode.SignAndEncrypt)]
    [TestCase(4096, MessageSecurityMode.Sign)]
    [TestCase(4096, MessageSecurityMode.SignAndEncrypt)]
    public void RsaOpeningMatchesIndependentBytesAndBindsTheRequest(int keySize, MessageSecurityMode mode)
    {
        var policy = UaRsaDhSecurityPolicies.RSA_DH_AesGcm;
        if (!policy.IsSupported)
        {
            Assert.That(!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() || !AesGcm.IsSupported, Is.True);
            return;
        }
        using var local = _issuer.CreateApplication(keySize: keySize, usage: X509KeyUsageFlags.DigitalSignature);
        using var peer = _issuer.CreateApplication(keySize: keySize == 2048 ? 3072 : 2048, usage: X509KeyUsageFlags.DigitalSignature);
        using var localKey = local.GetRSAPrivateKey()!;
        using var peerKey = peer.GetRSAPrivateKey()!;
        var client = new UaSecureConversation(64 * 1024, policy.CreateProtection(mode, local, peer, default, default));
        var server = new UaSecureConversation(64 * 1024, policy.CreateProtection(mode, peer, local, default, default));
        try
        {
            var body = "independent RSA-DH opening body"u8.ToArray();
            var request = client.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            var expected = IndependentOpening(policy.Uri, local, peer, localKey, 0, 0, body);
            Assert.That(request, Is.EqualTo(expected));
            var wrongSequence = IndependentOpening(policy.Uri, local, peer, localKey, 0, 1, body);
            Assert.That(Assert.Throws<UaException>(() => server.DecodeChunk(Frame(wrongSequence)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSequenceNumberInvalid));
            Assert.That(server.ChannelThumbprint.IsEmpty, Is.True);
            Assert.That(server.DecodeChunk(Frame(request)).Body!.Value.ToArray(), Is.EqualTo(body));
            server.ChannelId = ChannelId;
            var response = server.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            var requestSignature = request.AsSpan(request.Length - localKey.KeySize / 8).ToArray();
            var expectedResponse = IndependentOpening(policy.Uri, peer, local, peerKey, ChannelId, 0, body, requestSignature);
            Assert.That(response, Is.EqualTo(expectedResponse));
            var unbound = IndependentOpening(policy.Uri, peer, local, peerKey, ChannelId, 0, body);
            Assert.That(Assert.Throws<UaException>(() => client.DecodeChunk(Frame(unbound)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
            Assert.That(client.ChannelThumbprint.IsEmpty, Is.True);
            Assert.That(client.DecodeChunk(Frame(response)).Body!.Value.ToArray(), Is.EqualTo(body));
            var responseSignature = response.AsSpan(response.Length - peerKey.KeySize / 8).ToArray();
            Assert.That(client.ChannelThumbprint.ToArray(), Is.EqualTo(responseSignature));
            Assert.That(server.ChannelThumbprint.ToArray(), Is.EqualTo(responseSignature));
            client.ChannelId = ChannelId;
            var renewed = client.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            Assert.That(renewed, Is.EqualTo(IndependentOpening(policy.Uri, local, peer, localKey, ChannelId, 1, body)));
            server.DecodeChunk(Frame(renewed));
            var renewedResponse = server.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            Assert.That(renewedResponse, Is.EqualTo(IndependentOpening(policy.Uri, peer, local, peerKey, ChannelId, 1, body)));
            client.DecodeChunk(Frame(renewedResponse));
            Assert.That(client.ChannelThumbprint.ToArray(), Is.EqualTo(responseSignature));
            Assert.That(server.ChannelThumbprint.ToArray(), Is.EqualTo(responseSignature));
        }
        finally
        {
            client.Clear();
            server.Clear();
        }
    }

    /// <summary>
    /// 独立nonce掩码和空/整块邻界正文生成完整预期，认证失败不修改输入并允许同实例恢复。
    /// </summary>
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, MessageSecurityMode.Sign, 16)]
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, MessageSecurityMode.SignAndEncrypt, 16)]
    [TestCase(UaSecurityPolicies.RSA_DH_ChaChaPoly, MessageSecurityMode.Sign, 32)]
    [TestCase(UaSecurityPolicies.RSA_DH_ChaChaPoly, MessageSecurityMode.SignAndEncrypt, 32)]
    public void SymmetricWireMatchesIndependentAeadAndRejectsChanges(string uri, MessageSecurityMode mode, int keyLength)
    {
        var policy = UaRsaDhSecurityPolicies.Get(uri)!;
        using var local = _issuer.CreateApplication();
        using var peer = _issuer.CreateApplication();
        if (!policy.IsSupported)
        {
            Assert.That(!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()
                || policy.UsesChaCha && !ChaCha20Poly1305.IsSupported, Is.True);
            Assert.That(Assert.Throws<UaException>(() => policy.CreateProtection(mode, local, peer, default, default))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            return;
        }
        using var protection = policy.CreateProtection(mode, local, peer, default, default);
        var keys = Enumerable.Range(1, keyLength + NonceLength).Select(value => (byte)value).ToArray();
        var originalKeys = keys.ToArray();
        using var sendKeys = new UaSymmetricKeys(keys.ToArray(), policy, mode, false);
        using var receiveKeys = new UaSymmetricKeys(keys.ToArray(), policy, mode, true);
        foreach (var length in new[] { 0, 1, 15, 16, 17, 4097 })
        {
            var body = RandomNumberGenerator.GetBytes(length);
            var expected = IndependentMessage(uri, mode, keys, keyLength, body);
            var actual = protection.Encode(UaTcpMessageType.Message, (byte)'F', ChannelId, TokenId,
                PreviousSequence + 1, RequestId, body, expected.Length, sendKeys, PreviousSequence);
            Assert.That(actual, Is.EqualTo(expected));
            using var buffer = UaMessageEncoding.CreateBuffer();
            buffer.Write(body);
            buffer.SeekToEnd();
            buffer.GetMemory(expected.Length - body.Length);
            var borrowed = protection.EncodeToBuffer(UaTcpMessageType.Message, (byte)'F', ChannelId, TokenId,
                PreviousSequence + 1, RequestId, buffer.Span, expected.Length, buffer, sendKeys, PreviousSequence);
            Assert.That(borrowed.ToArray(), Is.EqualTo(expected));
            Assert.That(borrowed.Span.Overlaps(buffer.TotalMemory.Span), Is.True);
            Assert.That(buffer.Length, Is.EqualTo(expected.Length));
            using var receiveBuffer = UaMessageEncoding.CreateBuffer();
            var received = protection.DecodeToBuffer(Frame(expected), receiveBuffer, receiveKeys, PreviousSequence);
            Assert.That(received.Content.Span[UaSecureConversation.SequenceHeaderLength..].ToArray(), Is.EqualTo(body));
            Assert.That(received.Content.Span.Overlaps(receiveBuffer.TotalMemory.Span), Is.EqualTo(mode == MessageSecurityMode.SignAndEncrypt));
            Assert.That(received.Plaintext, Is.Null);
            Assert.That(protection.PayloadCapacity(UaTcpMessageType.Message, expected.Length), Is.EqualTo(length));
            Assert.That(Assert.Throws<UaException>(() => protection.Encode(UaTcpMessageType.Message, (byte)'F', ChannelId,
                TokenId, PreviousSequence + 1, RequestId, body, expected.Length - 1, sendKeys, PreviousSequence))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
            foreach (var offset in new[] { UaSecureConversation.TcpHeaderLength, UaSecureConversation.BaseHeaderLength,
                UaSecureConversation.SymmetricHeaderLength, expected.Length - 1 })
            {
                var changed = expected.ToArray();
                changed[offset] ^= 1;
                var before = changed.ToArray();
                Assert.That(Assert.Throws<UaException>(() => protection.Decode(Frame(changed), receiveKeys, PreviousSequence))!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
                using var rejected = UaMessageEncoding.CreateBuffer();
                rejected.GetMemory(length + UaSecureConversation.SequenceHeaderLength);
                rejected.TotalMemory.Span.Fill(byte.MaxValue);
                Assert.That(Assert.Throws<UaException>(() => protection.DecodeToBuffer(Frame(changed), rejected, receiveKeys, PreviousSequence))!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
                var decryptedLength = mode == MessageSecurityMode.SignAndEncrypt ? length + UaSecureConversation.SequenceHeaderLength : 0;
                Assert.That(rejected.TotalMemory.Span[..decryptedLength].IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
                Assert.That(rejected.TotalMemory.Span[decryptedLength..].IndexOfAnyExcept(byte.MaxValue), Is.EqualTo(-1));
                var returned = rejected.TotalMemory;
                rejected.Dispose();
                Assert.That(returned.Span.IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
                Assert.That(changed, Is.EqualTo(before));
            }
            Assert.That(Assert.Throws<UaException>(() => protection.Decode(Frame(expected), receiveKeys, PreviousSequence + 1))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
            var decoded = protection.Decode(Frame(expected), receiveKeys, PreviousSequence);
            try
            {
                Assert.That(decoded.Content.Span[UaSecureConversation.SequenceHeaderLength..].ToArray(), Is.EqualTo(body));
                Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(decoded.Content.Span), Is.EqualTo(PreviousSequence + 1));
                Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(decoded.Content.Span[sizeof(uint)..]), Is.EqualTo(RequestId));
                Assert.That(decoded.Plaintext == null, Is.EqualTo(mode == MessageSecurityMode.Sign));
            }
            finally
            {
                if (decoded.Plaintext != null) CryptographicOperations.ZeroMemory(decoded.Plaintext);
            }
            Assert.That(expected, Is.EqualTo(actual));
            Assert.That(keys, Is.EqualTo(originalKeys));
        }
    }

    /// <summary>
    /// Server、Client和User三角色独立拼接SHA256叶摘要并用BCL验证，不能由DH公钥长度推算摘要。
    /// </summary>
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm)]
    [TestCase(UaSecurityPolicies.RSA_DH_ChaChaPoly)]
    public void SessionRolesMatchIndependentSha256AndRsaSignatures(string uri)
    {
        var policy = UaRsaDhSecurityPolicies.Get(uri)!;
        using var local = _issuer.CreateApplication(usage: X509KeyUsageFlags.DigitalSignature);
        using var peer = _issuer.CreateApplication(usage: X509KeyUsageFlags.DigitalSignature);
        using var verifier = local.GetRSAPublicKey()!;
        var localNonce = RandomNumberGenerator.GetBytes(32);
        var peerNonce = RandomNumberGenerator.GetBytes(32);
        var binding = RandomNumberGenerator.GetBytes(verifier.KeySize / 8);
        var localHash = SHA256.HashData(local.RawData);
        var peerHash = SHA256.HashData(peer.RawData);
        foreach (var role in new[] { "Server", "Client", "User" })
        {
            var server = role == "Server";
            var proof = UaSessionSignatureData.Create(policy, server, role == "User", binding,
                local.RawDataMemory, peer.RawDataMemory, localNonce, peerNonce);
            var expected = binding.Concat(server ? localNonce : peerNonce);
            if (!server) expected = expected.Concat(peerHash);
            expected = expected.Concat(peerHash);
            if (role == "User") expected = expected.Concat(localHash);
            var prefix = expected.Concat(localHash).ToArray();
            var challenge = server ? peerNonce : localNonce;
            Assert.That(proof.Prefix.ToArray(), Is.EqualTo(prefix));
            Assert.That(proof.Nonce.ToArray(), Is.EqualTo(challenge));
            var signature = policy.SignApplication(local, proof.Prefix.Span, proof.Nonce.Span);
            Assert.That(verifier.VerifyData(prefix.Concat(challenge).ToArray(), signature.Signature!, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1), Is.True);
            var changed = prefix.ToArray();
            changed[^1] ^= 1;
            Assert.That(Assert.Throws<UaException>(() => policy.VerifyApplication(local, signature, changed, challenge))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
            policy.VerifyApplication(local, signature, prefix, challenge);
        }
    }

    /// <summary>
    /// 实际密钥族、最小强度、匹配私钥和会话挑战独立验证，错误身份不能在生成签名后才被发现。
    /// </summary>
    [Test]
    public void SignatureIdentitiesRejectWrongFamilyWeakKeysAndInvalidChallenges()
    {
        var policy = UaRsaDhSecurityPolicies.RSA_DH_AesGcm;
        using var elliptic = _issuer.CreateEllipticApplication(ECCurve.NamedCurves.nistP256);
        using var weak = _issuer.CreateApplication(keySize: 1024);
        using var local = _issuer.CreateApplication(usage: X509KeyUsageFlags.DigitalSignature);
        using var other = _issuer.CreateApplication(usage: X509KeyUsageFlags.DigitalSignature);
        foreach (var invalid in new[] { elliptic, weak })
            Assert.That(Assert.Throws<UaException>(() => policy.ValidateCertificateKey(invalid))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadCertificateUseNotAllowed));
        foreach (var invalidNonce in new[] { new byte[32], RandomNumberGenerator.GetBytes(31), RandomNumberGenerator.GetBytes(1025) })
            Assert.That(Assert.Throws<UaException>(() => policy.SignApplication(local, other.RawData, invalidNonce))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadNonceInvalid));
        var nonce = RandomNumberGenerator.GetBytes(32);
        var signature = policy.SignApplication(local, other.RawData, nonce);
        using var key = local.GetRSAPublicKey()!;
        Assert.That(key.VerifyData(other.RawData.Concat(nonce).ToArray(), signature.Signature!, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1), Is.True);
        var wrongAlgorithm = new SignatureData
        {
            Algorithm = UaAes256_Sha256_RsaPssParameters.AsymmetricSignatureUri,
            Signature = signature.Signature
        };
        Assert.That(Assert.Throws<UaException>(() => policy.VerifyApplication(local, wrongAlgorithm, other.RawData, nonce))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        if (policy.IsSupported)
        {
            using var publicOther = X509CertificateLoader.LoadCertificate(other.RawData);
            Assert.That(Assert.Throws<UaException>(() => policy.CreateIdentity(local, publicOther))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            using var publicLocal = X509CertificateLoader.LoadCertificate(local.RawData);
            using var owned = policy.CreateIdentity(local, publicLocal);
            using var signing = owned.GetRSAPrivateKey()!;
            Assert.That(key.VerifyData(nonce, signing.SignData(nonce, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        }
    }

    /// <summary>
    /// 独立写入UA定宽字段和长度前缀，最后仅用BCL RSA对全部线上字节及可选请求证明签名。
    /// </summary>
    private static byte[] IndependentOpening(string uri, X509Certificate2 sender, X509Certificate2 receiver,
        RSA key, uint channel, uint sequence, byte[] body, byte[]? requestSignature = null)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write("OPNF"u8);
        writer.Write(0);
        writer.Write(channel);
        var encodedUri = Encoding.UTF8.GetBytes(uri);
        writer.Write(encodedUri.Length);
        writer.Write(encodedUri);
        writer.Write(sender.RawData.Length);
        writer.Write(sender.RawData);
        var thumbprint = SHA1.HashData(receiver.RawData);
        writer.Write(thumbprint.Length);
        writer.Write(thumbprint);
        writer.Write(sequence);
        writer.Write(RequestId);
        writer.Write(body);
        writer.Flush();
        var signed = stream.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(signed.AsSpan(sizeof(uint)), signed.Length + key.KeySize / 8);
        var signature = key.SignData(requestSignature == null ? signed : signed.Concat(requestSignature).ToArray(),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signed.Concat(signature).ToArray();
    }

    /// <summary>
    /// 独立构造MSG认证范围，Sign使用整帧AAD，加密模式仅使用固定对称头作为AAD。
    /// </summary>
    private static byte[] IndependentMessage(string uri, MessageSecurityMode mode, byte[] keys, int keyLength, byte[] body)
    {
        var signedLength = UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength + body.Length;
        var result = new byte[signedLength + TagLength];
        "MSGF"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(sizeof(uint)), result.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(UaSecureConversation.TcpHeaderLength), ChannelId);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(UaSecureConversation.BaseHeaderLength), TokenId);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(UaSecureConversation.SymmetricHeaderLength), PreviousSequence + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(UaSecureConversation.SymmetricHeaderLength + sizeof(uint)), RequestId);
        body.CopyTo(result, UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength);
        var nonce = keys[keyLength..];
        for (var index = 0; index < sizeof(uint); index++)
        {
            nonce[index] ^= (byte)(TokenId >> (index * 8));
            nonce[index + sizeof(uint)] ^= (byte)(PreviousSequence >> (index * 8));
        }
        var signOnly = mode == MessageSecurityMode.Sign;
        var payload = result.AsSpan(UaSecureConversation.SymmetricHeaderLength, signedLength - UaSecureConversation.SymmetricHeaderLength);
        var aad = result.AsSpan(0, signOnly ? signedLength : UaSecureConversation.SymmetricHeaderLength);
        if (uri == UaSecurityPolicies.RSA_DH_ChaChaPoly)
        {
            using var cipher = new ChaCha20Poly1305(keys.AsSpan(0, keyLength));
            cipher.Encrypt(nonce, signOnly ? default : payload, signOnly ? default : payload, result.AsSpan(signedLength), aad);
        }
        else
        {
            using var cipher = new AesGcm(keys.AsSpan(0, keyLength), TagLength);
            cipher.Encrypt(nonce, signOnly ? default : payload, signOnly ? default : payload, result.AsSpan(signedLength), aad);
        }
        return result;
    }

    /// <summary>
    /// 只解析外层帧身份，保持独立生成的认证字节不被产品编码器重新规范化。
    /// </summary>
    private static UaTcpMessage Frame(byte[] bytes) => new(UaTcpHeader.Read(bytes, int.MaxValue), bytes);
}
