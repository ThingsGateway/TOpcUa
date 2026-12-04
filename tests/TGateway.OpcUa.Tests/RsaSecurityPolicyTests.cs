using System;
using System.Buffers.Binary;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 用独立 NIST/Node/OpenSSL 向量验证现代策略真正改变密码算法、密钥切分和线上分块。
/// </summary>
public sealed class RsaSecurityPolicyTests
{
    /// <summary>
    /// 保护前后哨兵，使缩短材料时的覆盖与错误输出尺寸可观察。
    /// </summary>
    private const byte Guard = 0xa5;

    /// <summary>
    /// 64 字节方向材料与 AES128 四块黄金值分别检查，不以对称往返掩盖错误密钥长度。
    /// </summary>
    [Test]
    public void Aes128UsesIndependentDerivedKeysAndNistCbcBytes()
    {
        using var vectors = SecurityVectors.ReadRsaPolicies();
        var policy = UaRsaSecurityPolicy.Resolve(UaSecurityPolicies.Aes128_Sha256_RsaOaep);
        var derivation = vectors.RootElement.GetProperty("derivation");
        var client = Enumerable.Repeat(Guard, 66).ToArray();
        var server = Enumerable.Repeat(Guard, 66).ToArray();
        UaRsaSha256.DeriveKeys(SecurityVectors.Hex(derivation, "clientNonce"), SecurityVectors.Hex(derivation, "serverNonce"),
            client.AsSpan(1, 64), server.AsSpan(1, 64), policy);
        Assert.That(client[1..65], Is.EqualTo(SecurityVectors.Hex(derivation, "clientKeys")));
        Assert.That(server[1..65], Is.EqualTo(SecurityVectors.Hex(derivation, "serverKeys")));
        Assert.That(new[] { client[0], client[^1], server[0], server[^1] }, Is.All.EqualTo(Guard));
        var cbc = vectors.RootElement.GetProperty("cbc");
        var output = Enumerable.Repeat(Guard, 66).ToArray();
        var key = SecurityVectors.Hex(cbc, "key");
        var iv = SecurityVectors.Hex(cbc, "iv");
        var plaintext = SecurityVectors.Hex(cbc, "plaintext");
        Assert.That(UaRsaSha256.Encrypt(key, iv, plaintext, output.AsSpan(1, 64), policy), Is.EqualTo(64));
        Assert.That(output[1..65], Is.EqualTo(SecurityVectors.Hex(cbc, "ciphertext")));
        Assert.That(UaRsaSha256.Decrypt(key, iv, output.AsSpan(1, 64), output.AsSpan(1, 64), policy), Is.EqualTo(64));
        Assert.That(output[1..65], Is.EqualTo(plaintext));
        Assert.That(new[] { output[0], output[^1] }, Is.All.EqualTo(Guard));
        Assert.That(() => UaRsaSha256.Encrypt(new byte[32], iv, plaintext, output, policy), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Decrypt(new byte[32], iv, plaintext, output, policy), Throws.ArgumentException);
        Assert.That(output[1..65], Is.EqualTo(plaintext));
        Assert.That(() => UaRsaSha256.DeriveKeys(new byte[32], new byte[32], client.AsSpan(0, 65), server.AsSpan(0, 64), policy), Throws.ArgumentException);
        Assert.That(client[1..65], Is.EqualTo(SecurityVectors.Hex(derivation, "clientKeys")));
        Assert.That(server[1..65], Is.EqualTo(SecurityVectors.Hex(derivation, "serverKeys")));
    }

    /// <summary>
    /// PSS 和 OAEP-SHA256 同时消费独立固定输入并接受 BCL 复核，错误 Basic 算法不能混入。
    /// </summary>
    [Test]
    public void PssAndOaepSha256AcceptIndependentVectorsAndRejectBasicPadding()
    {
        using var vectors = SecurityVectors.ReadRsaPolicies();
        using var basic = SecurityVectors.Read();
        var rsa = vectors.RootElement.GetProperty("rsa");
        var basicRsa = basic.RootElement.GetProperty("rsa");
        using var key = RSA.Create();
        key.ImportFromPem(basicRsa.GetProperty("privateKeyPem").GetString());
        var policy = UaRsaSecurityPolicy.Resolve(UaSecurityPolicies.Aes256_Sha256_RsaPss);
        var plaintext = SecurityVectors.Hex(rsa, "plaintext");
        Assert.That(UaRsaSha256.VerifyAsymmetric(key, plaintext, SecurityVectors.Hex(rsa, "signature"), policy), Is.True);
        Assert.That(UaRsaSha256.VerifyAsymmetric(key, plaintext, SecurityVectors.Hex(basicRsa, "signature"), policy), Is.False);
        Assert.That(UaRsaSha256.VerifyAsymmetric(key, plaintext, SecurityVectors.Hex(rsa, "signature")), Is.False);
        var signature = new byte[256];
        Assert.That(UaRsaSha256.SignAsymmetric(key, plaintext, signature, policy), Is.EqualTo(256));
        Assert.That(key.VerifyData(plaintext, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), Is.True);
        Assert.That(key.VerifyData(plaintext, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.False);
        var output = Enumerable.Repeat(Guard, 572).ToArray();
        var ciphertext = SecurityVectors.Hex(rsa, "ciphertext");
        Assert.That(UaRsaSha256.GetEncryptedLength(key, 190, policy), Is.EqualTo(256));
        Assert.That(UaRsaSha256.GetEncryptedLength(key, 191, policy), Is.EqualTo(512));
        Assert.That(UaRsaSha256.DecryptAsymmetric(key, ciphertext, output.AsSpan(1, 570), policy), Is.EqualTo(plaintext.Length));
        Assert.That(output.AsSpan(1, plaintext.Length).ToArray(), Is.EqualTo(plaintext));
        Assert.That(new[] { output[0], output[^1] }, Is.All.EqualTo(Guard));
        var rejected = Assert.Throws<UaException>(() => UaRsaSha256.DecryptAsymmetric(key, SecurityVectors.Hex(basicRsa, "ciphertext"), output.AsSpan(1, 570), policy));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(output[1..571], Is.All.Zero);
        Assert.That(new[] { output[0], output[^1] }, Is.All.EqualTo(Guard));
        var encrypted = new byte[UaRsaSha256.GetEncryptedLength(key, plaintext.Length, policy)];
        UaRsaSha256.EncryptAsymmetric(key, plaintext, encrypted, policy);
        var recovered = Enumerable.Range(0, encrypted.Length / 256)
            .SelectMany(index => key.Decrypt(encrypted.AsSpan(index * 256, 256).ToArray(), RSAEncryptionPadding.OaepSHA256)).ToArray();
        Assert.That(recovered, Is.EqualTo(plaintext));
    }

    /// <summary>
    /// 真实生成计划参与分块；独立八帧逐字节比较覆盖双方向、双模式及两种派生材料长度。
    /// </summary>
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, true, MessageSecurityMode.Sign, "signClient", TestName = "Aes128_Wire_ClientSign")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, true, MessageSecurityMode.SignAndEncrypt, "encryptClient", TestName = "Aes128_Wire_ClientEncrypt")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, false, MessageSecurityMode.Sign, "signServer", TestName = "Aes128_Wire_ServerSign")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, false, MessageSecurityMode.SignAndEncrypt, "encryptServer", TestName = "Aes128_Wire_ServerEncrypt")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, true, MessageSecurityMode.Sign, "signClient", TestName = "Pss_Wire_ClientSign")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, true, MessageSecurityMode.SignAndEncrypt, "encryptClient", TestName = "Pss_Wire_ClientEncrypt")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, false, MessageSecurityMode.Sign, "signServer", TestName = "Pss_Wire_ServerSign")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, false, MessageSecurityMode.SignAndEncrypt, "encryptServer", TestName = "Pss_Wire_ServerEncrypt")]
    public void ModernSymmetricFramesMatchIndependentWireBytes(string uri, bool isClient, MessageSecurityMode mode, string name)
    {
        using var vectors = SecurityVectors.ReadRsaPolicies();
        using var fixture = new SecureChunkFixture();
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var section = vectors.RootElement.GetProperty("policies").GetProperty(uri[(uri.IndexOf('#') + 1)..]).GetProperty(name);
        var sender = fixture.Create(isClient, mode, policy: policy);
        var receiver = fixture.Create(!isClient, mode, policy: policy);
        var body = SecurityVectors.Hex(section, "body");
        var golden = SecurityVectors.Hex(section, "frame");
        var wire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 77, body);
        Assert.That(wire, Is.EqualTo(golden));
        Assert.That(receiver.DecodeChunk(Frame(golden)).Body!.Value.ToArray(), Is.EqualTo(body));
    }

    /// <summary>
    /// 非等长 RSA OPN 输入先独立认证，再验证容量与自有输出；填充失败不能消耗接收序号。
    /// </summary>
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, true, TestName = "Aes128_Open_To4096")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, false, TestName = "Aes128_Open_To2048")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, true, TestName = "Pss_Open_To4096")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, false, TestName = "Pss_Open_To2048")]
    public void ModernOpenUsesTheSelectedRsaAlgorithmsAndCapacity(string uri, bool isClient)
    {
        using var vectors = SecurityVectors.ReadRsaPolicies();
        using var fixture = new SecureChunkFixture();
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var section = vectors.RootElement.GetProperty("policies").GetProperty(uri[(uri.IndexOf('#') + 1)..]);
        var golden = section.GetProperty(isClient ? "openClient" : "openServer");
        var receiver = fixture.Create(!isClient, MessageSecurityMode.SignAndEncrypt, policy: policy);
        if (isClient)
        {
            var rejected = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(SecurityVectors.Hex(section.GetProperty("badOpenPadding"), "frame"))));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        }
        Assert.That(receiver.DecodeChunk(Frame(SecurityVectors.Hex(golden, "frame"))).Body!.Value.ToArray(), Is.EqualTo(SecurityVectors.Hex(golden, "body")));
        var sender = fixture.Create(isClient, MessageSecurityMode.Sign, policy: policy);
        sender.SendChunkLength = 4096;
        var capacity = sender.PayloadCapacity(UaTcpMessageType.Open);
        var rejectedCapacity = Assert.Throws<UaException>(() => sender.EncodeChunk(UaTcpMessageType.Open, (byte)'F', 77, new byte[capacity + 1]));
        Assert.That(rejectedCapacity!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
        var body = Enumerable.Range(0, capacity).Select(value => (byte)value).ToArray();
        var wire = sender.EncodeChunk(UaTcpMessageType.Open, (byte)'F', 77, body);
        Assert.That(wire.Length, Is.LessThanOrEqualTo(4096));
        var reader = new UaBinaryReader(wire.AsSpan(UaSecureConversation.BaseHeaderLength));
        Assert.That(reader.ReadString(), Is.EqualTo(uri));
        Assert.That(reader.ReadByteString(), Is.EqualTo(fixture.Certificate(isClient).RawData));
        Assert.That(reader.ReadByteString(), Is.EqualTo(SHA1.HashData(fixture.Certificate(!isClient).RawData)));
        var headerLength = UaSecureConversation.BaseHeaderLength + reader.Position;
        using var decryptor = fixture.Certificate(!isClient).GetRSAPrivateKey()!;
        using var verifier = fixture.Certificate(isClient).GetRSAPublicKey()!;
        var cipherBlock = decryptor.KeySize / 8;
        var pss = uri == UaSecurityPolicies.Aes256_Sha256_RsaPss;
        var plain = Enumerable.Range(0, (wire.Length - headerLength) / cipherBlock)
            .SelectMany(index => decryptor.Decrypt(wire.AsSpan(headerLength + index * cipherBlock, cipherBlock).ToArray(),
                pss ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.OaepSHA1)).ToArray();
        var signedLength = plain.Length - verifier.KeySize / 8;
        Assert.That(verifier.VerifyData(wire[..headerLength].Concat(plain[..signedLength]).ToArray(), plain.AsSpan(signedLength),
            HashAlgorithmName.SHA256, pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1), Is.True);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(plain), Is.EqualTo(1));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(sizeof(uint))), Is.EqualTo(77));
        Assert.That(plain.AsSpan(UaSecureConversation.SequenceHeaderLength, body.Length).ToArray(), Is.EqualTo(body));
        var freshReceiver = fixture.Create(!isClient, MessageSecurityMode.Sign, policy: policy);
        Assert.That(freshReceiver.DecodeChunk(Frame(wire)).Body!.Value.ToArray(), Is.EqualTo(body));
        var otherPolicyReceiver = fixture.Create(!isClient, MessageSecurityMode.Sign);
        var rejectedPolicy = Assert.Throws<UaException>(() => otherPolicyReceiver.DecodeChunk(Frame(wire)));
        Assert.That(rejectedPolicy!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
    }

    /// <summary>
    /// PSS 会话签名使用标准算法 URI 和独立 BCL 验证，PKCS1 签名不能只换 URI 后被接受。
    /// </summary>
    [Test]
    public void PssApplicationSignaturesBindAlgorithmCertificateAndNonce()
    {
        using var fixture = new SecureChunkFixture();
        using var key = fixture.Certificate(true).GetRSAPrivateKey()!;
        var certificate = fixture.Certificate(false).RawData;
        var nonce = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        var policy = UaRsaSecurityPolicy.Resolve(UaSecurityPolicies.Aes256_Sha256_RsaPss);
        var signature = UaApplicationSignature.Sign(key, certificate, nonce, policy);
        Assert.That(signature.Algorithm, Is.EqualTo("http://opcfoundation.org/UA/security/rsa-pss-sha2-256"));
        Assert.That(key.VerifyData(certificate.Concat(nonce).ToArray(), signature.Signature!, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), Is.True);
        var basic = UaApplicationSignature.Sign(key, certificate, nonce);
        basic.Algorithm = signature.Algorithm;
        var rejected = Assert.Throws<UaException>(() => UaApplicationSignature.Verify(key, basic, certificate, nonce, policy));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        nonce[0] ^= 1;
        rejected = Assert.Throws<UaException>(() => UaApplicationSignature.Verify(key, signature, certificate, nonce, policy));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        nonce[0] ^= 1;
        Assert.That(() => UaApplicationSignature.Verify(key, signature, certificate, nonce, policy), Throws.Nothing);
    }

    /// <summary>
    /// 真实帧头经过生产入口解析，避免绕过 TCP 帧身份或长度规则。
    /// </summary>
    private static UaTcpMessage Frame(byte[] wire)
    {
        return new UaTcpMessage(UaTcpHeader.Read(wire, int.MaxValue), wire);
    }
}
