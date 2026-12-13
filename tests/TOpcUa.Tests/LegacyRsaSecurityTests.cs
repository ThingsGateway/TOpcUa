using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 用独立P_SHA1黄金值和BCL帧认证验证传统RSA策略，不以同库往返作为协议正确性的唯一依据。
/// </summary>
public sealed class LegacyRsaSecurityTests
{
    /// <summary>
    /// Python标准库hmac按TLS P_SHA1定义生成的Basic128双方向材料，不在执行时调用产品派生器算期望。
    /// </summary>
    private const string Rsa15ClientKeys = "2c373fae15d670387ed6201e9c5ba9143e0e10c8394cdda21d92b3dcba2c46a6fa28b95f84d4ea9722af2967d0805761";

    /// <summary>
    /// 同一独立输入交换secret和seed后得到的Basic128服务端方向材料。
    /// </summary>
    private const string Rsa15ServerKeys = "593218badbc5ad10ad733f444f0da4c0335b51052c6220898fbfa5d75357dd2ee607ccecb53e7e15b014f536354db7b1";

    /// <summary>
    /// Python标准库生成的Basic256客户端材料，跨越多个20字节摘要块并包含最后不完整块。
    /// </summary>
    private const string Basic256ClientKeys = "fe820eb991249c252cc689a45fee8eeff8bd830279d51dd19bc615e4abe19abbb2d51cc79bbd62a13e2e36a6cfe883f93aa4450d8b9b1a18649011be218d452407220b7ebd11f271";

    /// <summary>
    /// Basic256服务端方向的独立黄金材料，与客户端材料没有共享可写存储。
    /// </summary>
    private const string Basic256ServerKeys = "2f738c0d36c86c17dc1c0c4578d6a194847b817095b34c840403604f0947ac4c65c6792491c962f86e5e0e6a721bbe089fac625f1bb675de6f7505e6f9f876d13931c23e12b6613d";

    /// <summary>
    /// 输出边界哨兵用于确认容量拒绝和成功操作均不覆盖调用方尾部。
    /// </summary>
    private const byte Guard = 0xA5;

    /// <summary>
    /// 本类独占的线编号仅用于构造测试帧，不混入标准节点或状态编号。
    /// </summary>
    private const uint ChannelId = 17, TokenId = 23, RequestId = 77;

    /// <summary>
    /// 本夹具使用RSA2048，独立帧解析不从待测计划推导RSA密文块大小。
    /// </summary>
    private const int RsaBlockLength = 256;

    /// <summary>
    /// RSA/CBC策略在线上使用16字节AES块及IV。
    /// </summary>
    private const int AesBlockLength = 16;

    /// <summary>
    /// 每个测试创建的连接在其结束时清理，禁止派生材料跨用例驻留。
    /// </summary>
    private readonly List<UaSecureConversation> _conversations = new();

    /// <summary>
    /// 双2048位应用身份符合两种传统策略的上限，不借用4096位现代策略夹具。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 每类签发一次双应用身份，连接、序号和密码材料仍逐用例独占。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new SecurityHandshakeFixture();

    /// <summary>
    /// 不论断言是否成功，都回收连接拥有的私钥句柄和双方向派生材料。
    /// </summary>
    [TearDown]
    public void ClearConversations()
    {
        foreach (var conversation in _conversations)
            conversation.Clear();
        _conversations.Clear();
    }

    /// <summary>
    /// 所有连接清理后释放原始应用证书及签发者。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() => _fixture.Dispose();

    /// <summary>
    /// 双向黄金材料和完整MAC同时核对，签名密钥的16或24字节不能误作20字节摘要长度。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, "797c6c0199fb90d73e4f167c9a51fcad1bf7176c", TestName = "LegacyRsa_Rsa15_Psha1AndFullMac")]
    [TestCase(UaSecurityPolicies.Basic256, "7fc15b955a5a186b405f3a9c6b40b8be8f002270", TestName = "LegacyRsa_Basic256_Psha1AndFullMac")]
    public void DerivationAndMacMatchIndependentPythonVectors(string uri, string expectedMac)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var clientNonce = Nonce(uri, false);
        var serverNonce = Nonce(uri, true);
        var client = Enumerable.Repeat(Guard, policy.KeyMaterialLength + 2).ToArray();
        var server = Enumerable.Repeat(Guard, policy.KeyMaterialLength + 2).ToArray();
        UaRsaSha256.DeriveKeys(clientNonce, serverNonce, client.AsSpan(1, policy.KeyMaterialLength), server.AsSpan(1, policy.KeyMaterialLength), policy);
        Assert.That(client[1..^1], Is.EqualTo(Keys(uri, true)));
        Assert.That(server[1..^1], Is.EqualTo(Keys(uri, false)));
        Assert.That(new[] { client[0], client[^1], server[0], server[^1] }, Is.All.EqualTo(Guard));
        var key = client.AsSpan(1, policy.SignatureKeyLength).ToArray();
        var signature = Enumerable.Repeat(Guard, SHA1.HashSizeInBytes + 2).ToArray();
        UaRsaSha256.Sign(key, "OPC UA legacy policy vector"u8, signature.AsSpan(1), policy);
        Assert.That(signature[1..^1], Is.EqualTo(Convert.FromHexString(expectedMac)));
        Assert.That(new[] { signature[0], signature[^1] }, Is.All.EqualTo(Guard));
        Assert.That(UaRsaSha256.Verify(key, "OPC UA legacy policy vector"u8, signature.AsSpan(1, SHA1.HashSizeInBytes), policy), Is.True);
        Assert.That(UaRsaSha256.Verify(key, "OPC UA legacy policy vector"u8, signature.AsSpan(1, SHA1.HashSizeInBytes - 1), policy), Is.False);
        key[0] ^= 1;
        Assert.That(UaRsaSha256.Verify(key, "OPC UA legacy policy vector"u8, signature.AsSpan(1, SHA1.HashSizeInBytes), policy), Is.False);
        Assert.That(clientNonce, Is.EqualTo(Nonce(uri, false)));
        Assert.That(serverNonce, Is.EqualTo(Nonce(uri, true)));
    }

    /// <summary>
    /// 错误容量、密钥或重叠在写入前失败，不能污染已确认材料或借用的nonce。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, TestName = "LegacyRsa_Rsa15_RejectOverlaps")]
    [TestCase(UaSecurityPolicies.Basic256, TestName = "LegacyRsa_Basic256_RejectOverlaps")]
    public void RejectedBuffersPreserveInputsAndOutputs(string uri)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var bytes = Enumerable.Repeat(Guard, policy.KeyMaterialLength * 3).ToArray();
        var nonce = Nonce(uri, false);
        Assert.That(() => UaRsaSha256.DeriveKeys(nonce, Nonce(uri, true), bytes.AsSpan(0, policy.KeyMaterialLength), bytes.AsSpan(1, policy.KeyMaterialLength), policy), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.DeriveKeys(bytes.AsSpan(0, policy.NonceLength), nonce, bytes.AsSpan(0, policy.KeyMaterialLength), bytes.AsSpan(policy.KeyMaterialLength, policy.KeyMaterialLength), policy), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.DeriveKeys(nonce[..^1], nonce, bytes.AsSpan(0, policy.KeyMaterialLength), bytes.AsSpan(policy.KeyMaterialLength, policy.KeyMaterialLength), policy), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Sign(bytes.AsSpan(0, policy.SignatureKeyLength), nonce, bytes.AsSpan(1), policy), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Sign(new byte[policy.SignatureKeyLength - 1], nonce, bytes, policy), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Sign(Keys(uri, true).AsSpan(0, policy.SignatureKeyLength), bytes, bytes.AsSpan(1), policy), Throws.ArgumentException);
        Assert.That(bytes, Is.All.EqualTo(Guard));
        Assert.That(nonce, Is.EqualTo(Nonce(uri, false)));
    }

    /// <summary>
    /// 20字节MAC使UA填充边界偏移，精确检查零长度、块前一字节及跨块后的全部填充。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, TestName = "LegacyRsa_Rsa15_PaddingBoundaries")]
    [TestCase(UaSecurityPolicies.Basic256, TestName = "LegacyRsa_Basic256_PaddingBoundaries")]
    public void PaddingAccountsForTwentyByteSignatures(string uri)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var cases = new[] { (0, 12), (11, 12), (12, 28), (27, 28), (28, 44) };
        foreach (var (length, expected) in cases)
        {
            var buffer = Enumerable.Repeat(Guard, expected + 2).ToArray();
            Assert.That(UaRsaSha256.GetPaddedLength(length, policy), Is.EqualTo(expected));
            Assert.That(UaRsaSha256.WritePadding(buffer.AsSpan(1, expected), length, policy), Is.EqualTo(expected));
            Assert.That(buffer.AsSpan(1, length).ToArray(), Is.All.EqualTo(Guard));
            Assert.That(buffer.AsSpan(length + 1, expected - length).ToArray(), Is.All.EqualTo((byte)(expected - length - 1)));
            Assert.That(UaRsaSha256.RemovePadding(buffer.AsSpan(1, expected), policy), Is.EqualTo(length));
            Assert.That(new[] { buffer[0], buffer[^1] }, Is.All.EqualTo(Guard));
            buffer[expected] = AesBlockLength;
            Assert.That(() => UaRsaSha256.RemovePadding(buffer.AsSpan(1, expected), policy), Throws.TypeOf<UaException>());
        }
        var malformed = new byte[12];
        malformed.AsSpan().Fill(11);
        malformed[0] ^= 1;
        Assert.That(() => UaRsaSha256.RemovePadding(malformed, policy), Throws.TypeOf<UaException>());
        Assert.That(() => UaRsaSha256.GetPaddedLength(int.MaxValue, policy), Throws.TypeOf<OverflowException>());
    }

    /// <summary>
    /// RSA分块分别用BCL独立解密与签名复核，错填充和非末尾短块清除整份输出且保留哨兵。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, TestName = "LegacyRsa_Rsa15_IndependentRsa")]
    [TestCase(UaSecurityPolicies.Basic256, TestName = "LegacyRsa_Basic256_IndependentRsa")]
    public void RsaBlocksAndSignaturesUseExactLegacyAlgorithms(string uri)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var rsa15 = uri == UaSecurityPolicies.Basic128Rsa15;
        var padding = rsa15 ? RSAEncryptionPadding.Pkcs1 : RSAEncryptionPadding.OaepSHA1;
        var plainBlock = RsaBlockLength - (rsa15 ? 11 : 42);
        var body = Enumerable.Range(0, plainBlock * 2 + 1).Select(value => (byte)value).ToArray();
        var cipher = Enumerable.Repeat(Guard, RsaBlockLength * 3 + 2).ToArray();
        Assert.That(UaRsaSha256.GetEncryptedLength(key, plainBlock, policy), Is.EqualTo(RsaBlockLength));
        Assert.That(UaRsaSha256.GetEncryptedLength(key, plainBlock + 1, policy), Is.EqualTo(RsaBlockLength * 2));
        Assert.That(UaRsaSha256.EncryptAsymmetric(key, body, cipher.AsSpan(1, RsaBlockLength * 3), policy), Is.EqualTo(RsaBlockLength * 3));
        var independent = Enumerable.Range(0, 3).SelectMany(index => key.Decrypt(cipher.AsSpan(1 + index * RsaBlockLength, RsaBlockLength), padding)).ToArray();
        Assert.That(independent, Is.EqualTo(body));
        Assert.That(new[] { cipher[0], cipher[^1] }, Is.All.EqualTo(Guard));
        var output = Enumerable.Repeat(Guard, plainBlock * 3 + 2).ToArray();
        var invalid = key.Encrypt(new byte[plainBlock - 1], padding).Concat(key.Encrypt(new byte[1], padding)).ToArray();
        var rejected = Assert.Throws<UaException>(() => UaRsaSha256.DecryptAsymmetric(key, invalid, output.AsSpan(1, plainBlock * 3), policy));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(output.AsSpan(1, plainBlock * 2).ToArray(), Is.All.Zero);
        Assert.That(output.AsSpan(1 + plainBlock * 2).ToArray(), Is.All.EqualTo(Guard));
        rejected = Assert.Throws<UaException>(() => UaRsaSha256.DecryptAsymmetric(key, InvalidPaddingBlock(key), output.AsSpan(1, plainBlock * 3), policy));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(UaRsaSha256.DecryptAsymmetric(key, cipher.AsSpan(1, RsaBlockLength * 3), output.AsSpan(1, plainBlock * 3), policy), Is.EqualTo(body.Length));
        Assert.That(output.AsSpan(1, body.Length).ToArray(), Is.EqualTo(body));
        Assert.That(new[] { output[0], output[^1] }, Is.All.EqualTo(Guard));
        var signature = new byte[RsaBlockLength];
        UaRsaSha256.SignAsymmetric(key, body, signature, policy);
        Assert.That(key.VerifyData(body, signature, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1), Is.True);
        Assert.That(key.VerifyData(body, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.False);
        Assert.That(UaRsaSha256.VerifyAsymmetric(key, body, key.SignData(body, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1), policy), Is.True);
        Assert.That(UaRsaSha256.VerifyAsymmetric(key, body, key.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), policy), Is.False);
    }

    /// <summary>
    /// 会话挑战与通道随机数分离，精确证书及nonce绑定到SHA1签名，错误算法或挑战不能由后继成功掩盖。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, TestName = "LegacyRsa_Rsa15_SessionProof")]
    [TestCase(UaSecurityPolicies.Basic256, TestName = "LegacyRsa_Basic256_SessionProof")]
    public void SessionProofRequiresFullChallengeAndExactAlgorithm(string uri)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        using var key = _fixture.ClientCertificate.GetRSAPrivateKey()!;
        var certificate = _fixture.ServerCertificate.RawData;
        var nonce = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        var signature = UaApplicationSignature.Sign(key, certificate, nonce, policy);
        Assert.That(signature.Algorithm, Is.EqualTo("http://www.w3.org/2000/09/xmldsig#rsa-sha1"));
        Assert.That(key.VerifyData(certificate.Concat(nonce).ToArray(), signature.Signature!, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1), Is.True);
        var shortChallenge = Assert.Throws<UaException>(() => UaApplicationSignature.Sign(key, certificate, nonce[..16], policy));
        Assert.That(shortChallenge!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid));
        var repeated = Assert.Throws<UaException>(() => UaApplicationSignature.ValidateSessionNonce(nonce, nonce, policy));
        Assert.That(repeated!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid));
        foreach (var mutation in new[] { "algorithm", "nonce", "certificate", "hash" })
        {
            var proof = new SignatureData
            {
                Algorithm = mutation == "algorithm" ? UaBasic256Sha256Parameters.AsymmetricSignatureUri : signature.Algorithm,
                Signature = mutation == "hash" ? key.SignData(certificate.Concat(nonce).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) : signature.Signature
            };
            var alteredNonce = nonce.AsSpan().ToArray();
            if (mutation == "nonce") alteredNonce[0] ^= 1;
            var rejected = Assert.Throws<UaException>(() => UaApplicationSignature.Verify(key, proof,
                mutation == "certificate" ? _fixture.ClientCertificate.RawData : certificate, alteredNonce, policy));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
        }
        Assert.That(() => UaApplicationSignature.Verify(key, signature, certificate, nonce, policy), Throws.Nothing);
    }

    /// <summary>
    /// 用户名短格式与混合封装均拒绝不足32字节的会话挑战，合法挑战随后仍能认证相同精确密码。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 16, TestName = "LegacyRsa_Rsa15_RejectChannelNonceAsSession")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 31, TestName = "LegacyRsa_Rsa15_RejectSessionNonceMinusOne")]
    [TestCase(UaSecurityPolicies.Basic256, 31, TestName = "LegacyRsa_Basic256_RejectSessionNonceMinusOne")]
    public void UserTokensRejectShortSessionChallenges(string uri, int length)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var nonce = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
        var tokenPolicy = new UserTokenPolicy { PolicyId = "legacy-user", TokenType = UserTokenType.UserName };
        foreach (var passwordLength in new[] { 64, 65 })
        {
            var password = Enumerable.Range(0, passwordLength).Select(value => (byte)value).ToArray();
            var identity = new UaUserNameIdentity { UserName = "legacy-operator", PasswordUtf8 = password };
            var rejected = Assert.Throws<UaException>(() => UaUserNameToken.Encrypt(identity, tokenPolicy, policy, key,
                nonce.AsSpan(0, length), MessageSecurityMode.Sign, _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid));
            var token = UaUserNameToken.Encrypt(identity, tokenPolicy, policy, key, nonce, MessageSecurityMode.Sign,
                _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock);
            var calls = 0;
            UaUserNameValidator validator = (name, actual) => { calls++; return name == identity.UserName && actual.SequenceEqual(password); };
            rejected = Assert.Throws<UaException>(() => UaUserNameToken.Validate(token, policy, key, nonce.AsSpan(0, length), validator,
                _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
            Assert.That(calls, Is.Zero);
            UaUserNameToken.Validate(token, policy, key, nonce, validator, _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock);
            Assert.That(calls, Is.EqualTo(1));
        }
    }

    /// <summary>
    /// 双向双模式的完整MSG与独立BCL构包逐字节一致，认证失败不得消耗序号或更改输入帧。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, true, MessageSecurityMode.Sign, TestName = "LegacyRsa_Rsa15_ClientSignFrame")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, true, MessageSecurityMode.SignAndEncrypt, TestName = "LegacyRsa_Rsa15_ClientEncryptFrame")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, false, MessageSecurityMode.Sign, TestName = "LegacyRsa_Rsa15_ServerSignFrame")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, false, MessageSecurityMode.SignAndEncrypt, TestName = "LegacyRsa_Rsa15_ServerEncryptFrame")]
    [TestCase(UaSecurityPolicies.Basic256, true, MessageSecurityMode.Sign, TestName = "LegacyRsa_Basic256_ClientSignFrame")]
    [TestCase(UaSecurityPolicies.Basic256, true, MessageSecurityMode.SignAndEncrypt, TestName = "LegacyRsa_Basic256_ClientEncryptFrame")]
    [TestCase(UaSecurityPolicies.Basic256, false, MessageSecurityMode.Sign, TestName = "LegacyRsa_Basic256_ServerSignFrame")]
    [TestCase(UaSecurityPolicies.Basic256, false, MessageSecurityMode.SignAndEncrypt, TestName = "LegacyRsa_Basic256_ServerEncryptFrame")]
    public void SymmetricFramesMatchIndependentBclBytes(string uri, bool isClient, MessageSecurityMode mode)
    {
        var sender = Create(uri, isClient, mode);
        var receiver = Create(uri, !isClient, mode);
        var body = Enumerable.Range(0, 37).Select(value => (byte)value).ToArray();
        var wire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', RequestId, body);
        var expected = IndependentFrame(uri, isClient, mode, body, false);
        Assert.That(wire, Is.EqualTo(expected));
        var corrupted = wire.AsSpan().ToArray();
        corrupted[^1] ^= 1;
        var rejected = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(corrupted)));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        if (mode == MessageSecurityMode.SignAndEncrypt)
        {
            rejected = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(IndependentFrame(uri, isClient, mode, body, true))));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        }
        Assert.That(receiver.DecodeChunk(Frame(wire)).Body!.Value.ToArray(), Is.EqualTo(body));
        Assert.That(wire, Is.EqualTo(expected));
        Assert.That(() => receiver.DecodeChunk(Frame(wire)), Throws.TypeOf<UaException>());
    }

    /// <summary>
    /// OPN始终RSA签名并加密，BCL独立检查策略头、证书、指纹、逐块填充、序号和正文后再核对接收。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15, true, MessageSecurityMode.Sign, TestName = "LegacyRsa_Rsa15_ClientSignOpen")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, true, MessageSecurityMode.SignAndEncrypt, TestName = "LegacyRsa_Rsa15_ClientEncryptOpen")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, false, MessageSecurityMode.Sign, TestName = "LegacyRsa_Rsa15_ServerSignOpen")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, false, MessageSecurityMode.SignAndEncrypt, TestName = "LegacyRsa_Rsa15_ServerEncryptOpen")]
    [TestCase(UaSecurityPolicies.Basic256, true, MessageSecurityMode.Sign, TestName = "LegacyRsa_Basic256_ClientSignOpen")]
    [TestCase(UaSecurityPolicies.Basic256, true, MessageSecurityMode.SignAndEncrypt, TestName = "LegacyRsa_Basic256_ClientEncryptOpen")]
    [TestCase(UaSecurityPolicies.Basic256, false, MessageSecurityMode.Sign, TestName = "LegacyRsa_Basic256_ServerSignOpen")]
    [TestCase(UaSecurityPolicies.Basic256, false, MessageSecurityMode.SignAndEncrypt, TestName = "LegacyRsa_Basic256_ServerEncryptOpen")]
    public void OpenFramesUseIndependentRsaAuthentication(string uri, bool isClient, MessageSecurityMode mode)
    {
        var sender = Create(uri, isClient, mode);
        var receiver = Create(uri, !isClient, mode);
        sender.SendChunkLength = 4096;
        var capacity = sender.PayloadCapacity(UaTcpMessageType.Open);
        Assert.That(() => sender.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, new byte[capacity + 1]), Throws.TypeOf<UaException>());
        var body = Enumerable.Range(0, capacity).Select(value => (byte)value).ToArray();
        var wire = sender.EncodeChunk(UaTcpMessageType.Open, (byte)'F', RequestId, body);
        Assert.That(wire.Length, Is.LessThanOrEqualTo(sender.SendChunkLength));
        var reader = new UaBinaryReader(wire.AsSpan(UaSecureConversation.BaseHeaderLength));
        Assert.That(reader.ReadString(), Is.EqualTo(uri));
        Assert.That(reader.ReadByteString(), Is.EqualTo(Certificate(isClient).RawData));
        Assert.That(reader.ReadByteString(), Is.EqualTo(SHA1.HashData(Certificate(!isClient).RawData)));
        var offset = UaSecureConversation.BaseHeaderLength + reader.Position;
        using var decryptor = Certificate(!isClient).GetRSAPrivateKey()!;
        using var verifier = Certificate(isClient).GetRSAPublicKey()!;
        var padding = uri == UaSecurityPolicies.Basic128Rsa15 ? RSAEncryptionPadding.Pkcs1 : RSAEncryptionPadding.OaepSHA1;
        var plainBlock = RsaBlockLength - (uri == UaSecurityPolicies.Basic128Rsa15 ? 11 : 42);
        var plaintext = Enumerable.Range(0, (wire.Length - offset) / RsaBlockLength).SelectMany(index =>
        {
            var decoded = decryptor.Decrypt(wire.AsSpan(offset + index * RsaBlockLength, RsaBlockLength), padding);
            Assert.That(decoded, Has.Length.EqualTo(plainBlock));
            return decoded;
        }).ToArray();
        var signed = plaintext.Length - RsaBlockLength;
        Assert.That(verifier.VerifyData(wire[..offset].Concat(plaintext[..signed]).ToArray(), plaintext.AsSpan(signed), HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1), Is.True);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(plaintext), Is.EqualTo(1));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(plaintext.AsSpan(sizeof(uint))), Is.EqualTo(RequestId));
        Assert.That(plaintext.AsSpan(UaSecureConversation.SequenceHeaderLength, body.Length).ToArray(), Is.EqualTo(body));
        var paddingOffset = UaSecureConversation.SequenceHeaderLength + body.Length;
        Assert.That(plaintext.AsSpan(paddingOffset, signed - paddingOffset).ToArray(), Is.All.EqualTo((byte)(signed - paddingOffset - 1)));
        var corrupted = wire.AsSpan().ToArray();
        corrupted[^1] ^= 1;
        var rejected = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(corrupted)));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(receiver.DecodeChunk(Frame(wire)).Body!.Value.ToArray(), Is.EqualTo(body));
    }

    /// <summary>
    /// 直接构造首字节非法的RSA编码块，公钥运算保留确定输入，避免随机密文偶然符合另一种填充。
    /// </summary>
    private static byte[] InvalidPaddingBlock(RSA key)
    {
        var parameters = key.ExportParameters(false);
        var encoded = new byte[parameters.Modulus!.Length];
        encoded[0] = 1;
        encoded[^1] = 1;
        var message = new BigInteger(encoded, isUnsigned: true, isBigEndian: true);
        var modulus = new BigInteger(parameters.Modulus, isUnsigned: true, isBigEndian: true);
        var exponent = new BigInteger(parameters.Exponent!, isUnsigned: true, isBigEndian: true);
        var ciphertext = BigInteger.ModPow(message, exponent, modulus).ToByteArray(isUnsigned: true, isBigEndian: true);
        var result = new byte[encoded.Length];
        ciphertext.CopyTo(result, result.Length - ciphertext.Length);
        return result;
    }

    /// <summary>
    /// 独立构建MSG头及受保护区，使用黄金派生材料和BCL密码，不调用产品构包或填充函数。
    /// </summary>
    private static byte[] IndependentFrame(string uri, bool isClient, MessageSecurityMode mode, byte[] body, bool invalidPadding)
    {
        var rsa15 = uri == UaSecurityPolicies.Basic128Rsa15;
        var keys = Keys(uri, isClient);
        var signingLength = rsa15 ? 16 : 24;
        var encryptionLength = rsa15 ? 16 : 32;
        var dataLength = UaSecureConversation.SequenceHeaderLength + body.Length;
        var paddingLength = mode == MessageSecurityMode.Sign ? 0 : AesBlockLength - (dataLength + SHA1.HashSizeInBytes) % AesBlockLength;
        var signedLength = UaSecureConversation.SymmetricHeaderLength + dataLength + paddingLength;
        var wire = new byte[signedLength + SHA1.HashSizeInBytes];
        "MSGF"u8.CopyTo(wire);
        BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(sizeof(uint)), wire.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.TcpHeaderLength), ChannelId);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.BaseHeaderLength), TokenId);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.SymmetricHeaderLength), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.SymmetricHeaderLength + sizeof(uint)), RequestId);
        body.CopyTo(wire, UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength);
        if (paddingLength != 0)
            wire.AsSpan(signedLength - paddingLength, paddingLength).Fill((byte)(paddingLength - 1));
        if (invalidPadding)
            wire[signedLength - paddingLength] ^= 1;
        HMACSHA1.HashData(keys.AsSpan(0, signingLength), wire.AsSpan(0, signedLength), wire.AsSpan(signedLength));
        if (mode == MessageSecurityMode.SignAndEncrypt)
        {
            using var aes = Aes.Create();
            aes.SetKey(keys.AsSpan(signingLength, encryptionLength));
            var content = wire.AsSpan(UaSecureConversation.SymmetricHeaderLength);
            aes.EncryptCbc(content, keys.AsSpan(signingLength + encryptionLength, AesBlockLength), content, PaddingMode.None);
        }
        return wire;
    }

    /// <summary>
    /// 通过既有业务通道入口安装测试nonce，注册后由每用例收尾统一清理。
    /// </summary>
    private UaSecureConversation Create(string uri, bool isClient, MessageSecurityMode mode)
    {
        var protection = new UaRsaSha256Protection(mode, Certificate(isClient), Certificate(!isClient), policy: UaRsaSecurityPolicy.Resolve(uri));
        var conversation = new UaSecureConversation(1024 * 1024, protection) { ChannelId = ChannelId, TokenId = TokenId };
        _conversations.Add(conversation);
        conversation.InstallKeys(Nonce(uri, false), Nonce(uri, true), isClient);
        return conversation;
    }

    /// <summary>
    /// 仅借用本类原始应用身份，调用方释放从中获取的独占RSA句柄。
    /// </summary>
    private X509Certificate2 Certificate(bool isClient) => isClient ? _fixture.ClientCertificate : _fixture.ServerCertificate;

    /// <summary>
    /// 固定客户端输入从零开始，固定服务端输入从128开始；长度独立写明以捕获计划错误。
    /// </summary>
    private static byte[] Nonce(string uri, bool server) => Enumerable.Range(server ? 128 : 0, uri == UaSecurityPolicies.Basic128Rsa15 ? 16 : 32).Select(value => (byte)value).ToArray();

    /// <summary>
    /// 每次解码独立黄金材料，允许负向测试改写自有存储而不污染其它用例。
    /// </summary>
    private static byte[] Keys(string uri, bool isClient) => Convert.FromHexString(uri == UaSecurityPolicies.Basic128Rsa15
        ? isClient ? Rsa15ClientKeys : Rsa15ServerKeys : isClient ? Basic256ClientKeys : Basic256ServerKeys);

    /// <summary>
    /// 接收测试仍通过生产TCP头边界，不能把任意正文直接作为已认证分块。
    /// </summary>
    private static UaTcpMessage Frame(byte[] bytes) => new(UaTcpHeader.Read(bytes, int.MaxValue), bytes);
}
