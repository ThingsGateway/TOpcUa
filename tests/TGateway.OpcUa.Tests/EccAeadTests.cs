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
/// 独立BCL帧验证AEAD的AAD、前序号掩码、tag和所有权；平台不支持时核对准确拒绝。
/// </summary>
public sealed class EccAeadTests
{
    /// <summary>
    /// 固定测试通道、Token和请求身份，不以随机协议编号模糊认证边界。
    /// </summary>
    private const uint ChannelId = 7, TokenId = 11, RequestId = 17;

    /// <summary>
    /// 测试使用不为零的前序号，能捕获误用本帧序号或完全漏掩码。
    /// </summary>
    private const uint PreviousSequence = 257;

    /// <summary>
    /// BCL独立预期使用标准96位nonce和128位tag，不读取产品参数作为期望。
    /// </summary>
    private const int NonceLength = 12, TagLength = 16;

    /// <summary>
    /// 每组独占签发者，所有临时证书和保护句柄逐例释放。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 离线CA只服务本测试组，不进入系统证书库。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 等全部分块和证书释放后关闭本组签发者。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>热态发送只写预分配帧；已导入的本代 AES 密钥应能连续保护不同序号而不分配新句柄。</summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public void ReusesImportedKeyForConsecutiveFrames(MessageSecurityMode mode)
    {
        var policy = UaEccSecurityPolicies.Get(UaSecurityPolicies.ECC_nistP256_AesGcm)!;
        using var local = _issuer.CreateEllipticApplication(policy.Curve);
        using var peer = _issuer.CreateEllipticApplication(policy.Curve);
        using var protection = policy.CreateProtection(mode, local, peer, default, default);
        var material = RandomNumberGenerator.GetBytes(policy.KeyMaterialLength(mode));
        using var sendKeys = new UaSymmetricKeys(material, policy, mode, false);
        using var buffer = UaMessageEncoding.CreateBuffer();
        var body = new byte[64];
        uint previous = 0;
        for (; previous < 256; previous++)
            protection.EncodeToBuffer(UaTcpMessageType.Message, (byte)'F', ChannelId, TokenId, previous + 1,
                RequestId, body, 104, buffer, sendKeys, previous);
        var start = GC.GetAllocatedBytesForCurrentThread();
        ReadOnlyMemory<byte> last = default;
        for (; previous < 4352; previous++)
            last = protection.EncodeToBuffer(UaTcpMessageType.Message, (byte)'F', ChannelId, TokenId, previous + 1,
                RequestId, body, 104, buffer, sendKeys, previous);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        using var receiveKeys = new UaSymmetricKeys(material.ToArray(), policy, mode, true);
        using var frame = Frame(last.ToArray());
        var decoded = protection.Decode(frame, receiveKeys, previous - 1);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(decoded.Content.Span), Is.EqualTo(previous));
        Assert.That(decoded.Content.Span[UaSecureConversation.SequenceHeaderLength..].SequenceEqual(body), Is.True);
        Assert.That(allocated, Is.LessThanOrEqualTo(4096L));
        sendKeys.Dispose();
        Assert.That(material.All(static b => b == 0), Is.True);
        Assert.That(() => protection.EncodeToBuffer(UaTcpMessageType.Message, (byte)'F', ChannelId, TokenId, previous + 1,
            RequestId, body, 104, buffer, sendKeys, previous), Throws.TypeOf<ObjectDisposedException>());
    }

    /// <summary>
    /// 八个算法/曲线和两种模式完整保留身份，独立列出预期密钥尺寸。
    /// </summary>
    public static IEnumerable<TestCaseData> Policies()
    {
        foreach (var (uri, keyLength) in new[] { (UaSecurityPolicies.ECC_nistP256_AesGcm, 16),
            (UaSecurityPolicies.ECC_nistP384_AesGcm, 32), (UaSecurityPolicies.ECC_brainpoolP256r1_AesGcm, 16),
            (UaSecurityPolicies.ECC_brainpoolP384r1_AesGcm, 32), (UaSecurityPolicies.ECC_nistP256_ChaChaPoly, 32),
            (UaSecurityPolicies.ECC_nistP384_ChaChaPoly, 32), (UaSecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly, 32),
            (UaSecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly, 32) })
            foreach (var mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
                yield return new TestCaseData(uri, mode, keyLength).SetName("{m}_" + uri[(uri.IndexOf('#') + 1)..] + "_" + mode);
    }

    /// <summary>
    /// 每个正文分区核对完整线上字节，修改AAD、密文或tag均拒绝且不能修改输入或污染后续合法解密。
    /// </summary>
    [TestCaseSource(nameof(Policies))]
    public void WireBytesMatchIndependentCipherAndRejectAuthenticatedFieldChanges(string uri, MessageSecurityMode mode, int keyLength)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var local = _issuer.CreateEllipticApplication(policy.Curve);
        using var peer = _issuer.CreateEllipticApplication(policy.Curve);
        if (!policy.IsSupported)
        {
            Assert.That(uri.EndsWith("_ChaChaPoly", StringComparison.Ordinal) && !ChaCha20Poly1305.IsSupported, Is.True);
            Assert.That(Assert.Throws<UaException>(() => policy.CreateProtection(mode, local, peer, default, default))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            return;
        }
        using var protection = policy.CreateProtection(mode, local, peer, default, default);
        var keys = Enumerable.Range(1, keyLength + NonceLength).Select(value => (byte)value).ToArray();
        var keysBefore = keys.ToArray();
        using var sendKeys = new UaSymmetricKeys(keys.ToArray(), policy, mode, false);
        using var receiveKeys = new UaSymmetricKeys(keys.ToArray(), policy, mode, true);
        foreach (var length in new[] { 0, 1, 15, 16, 17, 255, 4097 })
        {
            var body = RandomNumberGenerator.GetBytes(length);
            var expected = IndependentFrame(uri, mode, keys, keyLength, body);
            var encoded = protection.Encode(UaTcpMessageType.Message, (byte)'F', ChannelId, TokenId,
                PreviousSequence + 1, RequestId, body, expected.Length, sendKeys, PreviousSequence);
            Assert.That(encoded, Is.EqualTo(expected));
            Assert.That(protection.PayloadCapacity(UaTcpMessageType.Message, expected.Length), Is.EqualTo(length));
            Assert.That(Assert.Throws<UaException>(() => protection.Encode(UaTcpMessageType.Message, (byte)'F', ChannelId,
                TokenId, PreviousSequence + 1, RequestId, body, expected.Length - 1, sendKeys, PreviousSequence))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
            foreach (var offset in new[] { UaSecureConversation.TcpHeaderLength, UaSecureConversation.BaseHeaderLength,
                UaSecureConversation.SymmetricHeaderLength, expected.Length - 1 })
            {
                var changed = expected.ToArray();
                changed[offset] ^= 1;
                var original = changed.ToArray();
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
                Assert.That(changed, Is.EqualTo(original));
            }
            Assert.That(Assert.Throws<UaException>(() => protection.Decode(Frame(expected), receiveKeys, PreviousSequence + 1))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
            var decoded = protection.Decode(Frame(expected), receiveKeys, PreviousSequence);
            try
            {
                Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(decoded.Content.Span), Is.EqualTo(PreviousSequence + 1));
                Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(decoded.Content.Span[sizeof(uint)..]), Is.EqualTo(RequestId));
                Assert.That(decoded.Content.Span[UaSecureConversation.SequenceHeaderLength..].ToArray(), Is.EqualTo(body));
                Assert.That(decoded.Plaintext == null, Is.EqualTo(mode == MessageSecurityMode.Sign));
            }
            finally
            {
                if (decoded.Plaintext != null)
                    CryptographicOperations.ZeroMemory(decoded.Plaintext);
            }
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
            Assert.That(expected, Is.EqualTo(encoded));
            Assert.That(keys, Is.EqualTo(keysBefore));
        }
    }

    /// <summary>
    /// 首次回应必须追加请求签名参与认证，错误序列不能抢占通道绑定，续期保留首次回应身份。
    /// </summary>
    [TestCaseSource(nameof(Policies))]
    public void OpeningBindsTheRequestAndCommitsOnlyAfterSequenceValidation(string uri, MessageSecurityMode mode, int keyLength)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var clientCertificate = _issuer.CreateEllipticApplication(policy.Curve);
        using var serverCertificate = _issuer.CreateEllipticApplication(policy.Curve);
        if (!policy.IsSupported)
        {
            Assert.That(Assert.Throws<UaException>(() => policy.CreateProtection(mode, clientCertificate,
                serverCertificate, default, default))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            return;
        }
        var client = new UaSecureConversation(64 * 1024, policy.CreateProtection(mode, clientCertificate, serverCertificate, default, default));
        var server = new UaSecureConversation(64 * 1024, policy.CreateProtection(mode, serverCertificate, clientCertificate, default, default));
        try
        {
            var body = RandomNumberGenerator.GetBytes(keyLength + 1);
            var request = client.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            using var clientKey = clientCertificate.GetECDsaPrivateKey()!;
            using var serverKey = serverCertificate.GetECDsaPrivateKey()!;
            var signatureLength = clientKey.KeySize / 8 * 2;
            var signedLength = request.Length - signatureLength;
            var requestSignature = request[signedLength..];
            var hash = signatureLength == 96 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
            Assert.That(clientKey.VerifyData(request.AsSpan(0, signedLength), requestSignature, hash,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
            var wrongSequence = request.ToArray();
            var reader = new UaBinaryReader(wrongSequence.AsSpan(UaSecureConversation.BaseHeaderLength));
            reader.ReadString();
            reader.ReadByteString();
            reader.ReadByteString();
            BinaryPrimitives.WriteUInt32LittleEndian(wrongSequence.AsSpan(UaSecureConversation.BaseHeaderLength + reader.Position), 1);
            clientKey.SignData(wrongSequence.AsSpan(0, signedLength), hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                .CopyTo(wrongSequence, signedLength);
            Assert.That(Assert.Throws<UaException>(() => server.DecodeChunk(Frame(wrongSequence)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSequenceNumberInvalid));
            Assert.That(server.ChannelThumbprint.IsEmpty, Is.True);
            Assert.That(server.DecodeChunk(Frame(request)).Body!.Value.ToArray(), Is.EqualTo(body));
            server.ChannelId = ChannelId;
            var response = server.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            var responseSignedLength = response.Length - signatureLength;
            var responseSignature = response[responseSignedLength..];
            Assert.That(serverKey.VerifyData(response[..responseSignedLength].Concat(requestSignature).ToArray(), responseSignature,
                hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
            Assert.That(serverKey.VerifyData(response.AsSpan(0, responseSignedLength), responseSignature,
                hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.False);
            var unbound = response.ToArray();
            serverKey.SignData(unbound.AsSpan(0, responseSignedLength), hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                .CopyTo(unbound, responseSignedLength);
            Assert.That(Assert.Throws<UaException>(() => client.DecodeChunk(Frame(unbound)))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
            Assert.That(client.ChannelThumbprint.IsEmpty, Is.True);
            Assert.That(client.DecodeChunk(Frame(response)).Body!.Value.ToArray(), Is.EqualTo(body));
            Assert.That(client.ChannelThumbprint.ToArray(), Is.EqualTo(responseSignature));
            Assert.That(server.ChannelThumbprint.ToArray(), Is.EqualTo(responseSignature));
            client.ChannelId = ChannelId;
            var renewedRequest = client.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            server.DecodeChunk(Frame(renewedRequest));
            var renewedResponse = server.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
            Assert.That(serverKey.VerifyData(renewedResponse.AsSpan(0, renewedResponse.Length - signatureLength),
                renewedResponse.AsSpan(renewedResponse.Length - signatureLength), hash,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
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
    /// 会话三种角色使用独立摘要和精确拼接预期，每个绑定输入变化都必须改变证明字节。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256_AesGcm)]
    [TestCase(UaSecurityPolicies.ECC_nistP384_AesGcm)]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1_AesGcm)]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1_AesGcm)]
    [TestCase(UaSecurityPolicies.ECC_nistP256_ChaChaPoly)]
    [TestCase(UaSecurityPolicies.ECC_nistP384_ChaChaPoly)]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly)]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly)]
    public void SessionProofDataMatchesIndependentRoleAndCertificateHashes(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var client = _issuer.CreateEllipticApplication(policy.Curve);
        using var server = _issuer.CreateEllipticApplication(policy.Curve);
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        using var verifier = client.GetECDsaPublicKey()!;
        var thumbprint = RandomNumberGenerator.GetBytes(verifier.KeySize / 8 * 2);
        var strong = verifier.KeySize == 384;
        var clientHash = strong ? SHA384.HashData(client.RawData) : SHA256.HashData(client.RawData);
        var serverHash = strong ? SHA384.HashData(server.RawData) : SHA256.HashData(server.RawData);
        foreach (var role in new[] { "Server", "Client", "User" })
        {
            var isServer = role == "Server";
            var proof = UaSessionSignatureData.Create(policy, isServer, role == "User", thumbprint,
                client.RawDataMemory, server.RawDataMemory, clientNonce, serverNonce);
            var expected = thumbprint.Concat(isServer ? clientNonce : serverNonce).ToArray();
            if (!isServer) expected = expected.Concat(serverHash).ToArray();
            expected = expected.Concat(serverHash).ToArray();
            if (role == "User") expected = expected.Concat(clientHash).ToArray();
            expected = expected.Concat(clientHash).ToArray();
            Assert.That(proof.Prefix.ToArray(), Is.EqualTo(expected));
            Assert.That(proof.Nonce.ToArray(), Is.EqualTo(isServer ? serverNonce : clientNonce));
            var changed = thumbprint.ToArray();
            changed[0] ^= 1;
            var different = UaSessionSignatureData.Create(policy, isServer, role == "User", changed,
                client.RawDataMemory, server.RawDataMemory, clientNonce, serverNonce);
            Assert.That(different.Prefix.ToArray(), Is.Not.EqualTo(expected));
            var signature = policy.SignApplication(client, proof.Prefix.Span, proof.Nonce.Span);
            Assert.That(verifier.VerifyData(expected.Concat(proof.Nonce.ToArray()).ToArray(), signature.Signature!,
                strong ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
            Assert.That(Assert.Throws<UaException>(() => policy.VerifyApplication(client, signature,
                different.Prefix.Span, different.Nonce.Span))!.StatusCode, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
            Assert.That(Assert.Throws<UaException>(() => UaSessionSignatureData.Create(policy, isServer, role == "User", default,
                client.RawDataMemory, server.RawDataMemory, clientNonce, serverNonce))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        }
    }

    /// <summary>
    /// 独立形成MSG字节和nonce掩码；Sign使用完整消息AAD和空明文，加密模式认证固定16字节头。
    /// </summary>
    private static byte[] IndependentFrame(string uri, MessageSecurityMode mode, byte[] keys, int keyLength, byte[] body)
    {
        var signedLength = UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength + body.Length;
        var wire = new byte[signedLength + TagLength];
        "MSGF"u8.CopyTo(wire);
        BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(sizeof(uint)), wire.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.TcpHeaderLength), ChannelId);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.BaseHeaderLength), TokenId);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.SymmetricHeaderLength), PreviousSequence + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.SymmetricHeaderLength + sizeof(uint)), RequestId);
        body.CopyTo(wire, UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength);
        var nonce = keys[keyLength..];
        for (var index = 0; index < sizeof(uint); index++)
        {
            nonce[index] ^= (byte)(TokenId >> (index * 8));
            nonce[index + sizeof(uint)] ^= (byte)(PreviousSequence >> (index * 8));
        }
        var signOnly = mode == MessageSecurityMode.Sign;
        var payload = wire.AsSpan(UaSecureConversation.SymmetricHeaderLength, signedLength - UaSecureConversation.SymmetricHeaderLength);
        var aad = wire.AsSpan(0, signOnly ? signedLength : UaSecureConversation.SymmetricHeaderLength);
        if (uri.EndsWith("_ChaChaPoly", StringComparison.Ordinal))
        {
            using var cipher = new ChaCha20Poly1305(keys.AsSpan(0, keyLength));
            cipher.Encrypt(nonce, signOnly ? default : payload, signOnly ? default : payload, wire.AsSpan(signedLength), aad);
        }
        else
        {
            using var cipher = new AesGcm(keys.AsSpan(0, keyLength), TagLength);
            cipher.Encrypt(nonce, signOnly ? default : payload, signOnly ? default : payload, wire.AsSpan(signedLength), aad);
        }
        return wire;
    }

    /// <summary>
    /// 只解析独立帧的外层元数据，不重新编码受认证字节。
    /// </summary>
    private static UaTcpMessage Frame(byte[] bytes) => new(UaTcpHeader.Read(bytes, int.MaxValue), bytes);
}
