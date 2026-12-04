using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 对客户端长密码发送路径进行独立 BCL 解密和认证，避免由同库往返掩盖共同格式错误。
/// </summary>
public sealed class UserNameEncryptionTests
{
    /// <summary>
    /// 现代策略独立预期的SHA256签名密钥字节数，不从被测策略计划推导。
    /// </summary>
    private const int SigningKeyLength = 32;

    /// <summary>
    /// 独立 BCL AES-CBC 的完整块及 IV 字节数。
    /// </summary>
    private const int AesBlockLength = 16;

    /// <summary>
    /// 本夹具的 RSA2048 线上密文尺寸，独立核对密钥封装只有一块。
    /// </summary>
    private const int RsaBlockLength = 256;

    /// <summary>
    /// 本类拥有的受信接收方证书在所有封装检查结束后释放。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 签发测试独占证书，不从系统证书库获取默认身份。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new SecurityHandshakeFixture();
    }

    /// <summary>
    /// 回收本类双应用和 CA 身份，不影响其它宿主。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// 长密码和最大挑战的封装必须具有精确标准头、证书指纹、创建时间、密钥长度、完整 MAC 和明文字节。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, 65, 32, TestName = "UserEncryption_Basic_65")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, 1024, 32, TestName = "UserEncryption_Basic_MaximumPassword")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 65, 32, TestName = "UserEncryption_Aes128_65")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 1024, 32, TestName = "UserEncryption_Aes128_MaximumPassword")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 65, 32, TestName = "UserEncryption_Pss_65")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 1024, 32, TestName = "UserEncryption_Pss_MaximumPassword")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, 65, 64, TestName = "UserEncryption_Basic_LongerNonce")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 1024, 1024, TestName = "UserEncryption_Pss_MaximumNonceAndPassword")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 65, 32, TestName = "UserEncryption_Rsa15_65")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 1024, 32, TestName = "UserEncryption_Rsa15_MaximumPassword")]
    [TestCase(UaSecurityPolicies.Basic256, 65, 32, TestName = "UserEncryption_Basic256_65")]
    [TestCase(UaSecurityPolicies.Basic256, 1024, 1024, TestName = "UserEncryption_Basic256_MaximumNonceAndPassword")]
    public void EncryptedSecretsHaveIndependentAuthenticatedLayout(string uri, int passwordLength, int nonceLength)
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var password = RandomNumberGenerator.GetBytes(passwordLength);
        var snapshot = password.AsSpan().ToArray();
        var nonce = RandomNumberGenerator.GetBytes(nonceLength);
        var originalNonce = nonce.AsSpan().ToArray();
        var token = Encrypt(key, uri, password, nonce);
        VerifyEnvelope(token, key, uri, password, nonce);
        Assert.That(password, Is.EqualTo(snapshot));
        Assert.That(nonce, Is.EqualTo(originalNonce));
    }

    /// <summary>
    /// 自动选择以字节长度的六十四与六十五为精确边界，两种输出均独立恢复密码及完整挑战。
    /// </summary>
    [TestCase(64, TestName = "UserEncryption_Threshold64UsesLegacy")]
    [TestCase(65, TestName = "UserEncryption_Threshold65UsesSecret")]
    public void EncryptionChoiceHasAnExactByteThreshold(int passwordLength)
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var password = RandomNumberGenerator.GetBytes(passwordLength);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var token = Encrypt(key, UaSecurityPolicies.Basic256Sha256, password, nonce);
        if (passwordLength == 65)
        {
            VerifyEnvelope(token, key, UaSecurityPolicies.Basic256Sha256, password, nonce);
            return;
        }
        Assert.That(token.EncryptionAlgorithm, Is.EqualTo("http://www.w3.org/2001/04/xmlenc#rsa-oaep"));
        var plain = key.Decrypt(token.Password!, RSAEncryptionPadding.OaepSHA1);
        try
        {
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(plain), Is.EqualTo(password.Length + nonce.Length));
            Assert.That(plain.AsSpan(sizeof(int), password.Length).SequenceEqual(password), Is.True);
            Assert.That(plain.AsSpan(sizeof(int) + password.Length, nonce.Length).SequenceEqual(nonce), Is.True);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// 相同凭据和挑战的两次发送仍使用不同密钥和密文，两个独立封装都必须通过完整认证及解密。
    /// </summary>
    [Test]
    public void EverySecretUsesFreshKeyMaterial()
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var password = RandomNumberGenerator.GetBytes(65);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var first = Encrypt(key, UaSecurityPolicies.Basic256Sha256, password, nonce);
        var second = Encrypt(key, UaSecurityPolicies.Basic256Sha256, password, nonce);
        Assert.That(first.Password, Is.Not.EqualTo(second.Password));
        var firstKeys = VerifyEnvelope(first, key, UaSecurityPolicies.Basic256Sha256, password, nonce);
        var secondKeys = VerifyEnvelope(second, key, UaSecurityPolicies.Basic256Sha256, password, nonce);
        Assert.That(firstKeys, Is.Not.EqualTo(secondKeys));
    }

    /// <summary>
    /// 超量密码及缺少证书的长密码不能生成可提交令牌，精确返回各自的配置或身份错误。
    /// </summary>
    [TestCase(true, TestName = "UserEncryption_RejectPasswordOverflow")]
    [TestCase(false, TestName = "UserEncryption_RejectMissingReceiverCertificate")]
    public void InvalidLongPasswordInputsAreRejected(bool overflow)
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var password = RandomNumberGenerator.GetBytes(overflow ? 1025 : 65);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var certificate = overflow ? _fixture.ServerCertificate.RawDataMemory : ReadOnlyMemory<byte>.Empty;
        var exception = Assert.Throws<UaException>(() => UaUserNameToken.Encrypt(
            new UaUserNameIdentity { UserName = "outbound-operator", PasswordUtf8 = password },
            new UserTokenPolicy { PolicyId = "outbound-user", TokenType = UserTokenType.UserName },
            UaRsaSecurityPolicies.Basic256Sha256, key, nonce, MessageSecurityMode.Sign,
            certificate.Span, _fixture.Clock));
        Assert.That(exception!.StatusCode, Is.EqualTo(overflow ? UaStatusCodes.BadIdentityTokenInvalid : UaStatusCodes.BadCertificateInvalid));
    }

    /// <summary>
    /// 调用实际客户端使用的自动封装入口，接收方身份为已验证的叶证书原文。
    /// </summary>
    private UserNameIdentityToken Encrypt(RSA key, string uri, byte[] password, byte[] nonce)
    {
        return UaUserNameToken.Encrypt(new UaUserNameIdentity { UserName = "outbound-operator", PasswordUtf8 = password },
            new UserTokenPolicy { PolicyId = "outbound-user", TokenType = UserTokenType.UserName, SecurityPolicyUri = uri },
            UaRsaSecurityPolicies.Basic256Sha256, key, nonce, MessageSecurityMode.Sign,
            _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock);
    }

    /// <summary>
    /// 独立 BCL 验证每个受保护区域，返回密钥摘要用于比较随机性；明文材料不离开本方法。
    /// </summary>
    private byte[] VerifyEnvelope(UserNameIdentityToken token, RSA key, string uri, byte[] password, byte[] nonce)
    {
        Assert.That(token.PolicyId, Is.EqualTo("outbound-user"));
        Assert.That(token.UserName, Is.EqualTo("outbound-operator"));
        Assert.That(token.EncryptionAlgorithm, Is.Null.Or.Empty);
        var encoded = token.Password!;
        var reader = new UaBinaryReader(encoded);
        Assert.That(reader.ReadNodeId(), Is.EqualTo(UaNodeIds.RsaEncryptedSecret));
        Assert.That(reader.ReadByte(), Is.EqualTo(1));
        Assert.That(reader.ReadInt32(), Is.EqualTo(reader.Remaining));
        Assert.That(reader.ReadString(), Is.EqualTo(uri));
        Assert.That(reader.ReadByteString(), Is.EqualTo(SHA1.HashData(_fixture.ServerCertificate.RawDataMemory.Span)));
        Assert.That(reader.ReadDateTime(), Is.EqualTo(_fixture.Clock.GetUtcNow().UtcDateTime));
        Assert.That(reader.ReadUInt16(), Is.EqualTo(RsaBlockLength));
        var encryptedKeys = reader.ReadRaw(RsaBlockLength);
        var rsa15 = uri == UaSecurityPolicies.Basic128Rsa15;
        var sha1 = rsa15 || uri == UaSecurityPolicies.Basic256;
        var macLength = sha1 ? SHA1.HashSizeInBytes : SHA256.HashSizeInBytes;
        var signingLength = rsa15 ? 16 : sha1 ? 24 : SigningKeyLength;
        var cipher = reader.ReadRaw(reader.Remaining - macLength);
        var mac = reader.ReadRaw(macLength);
        reader.EnsureEnd();
        var rawKeys = key.Decrypt(encryptedKeys, rsa15 ? RSAEncryptionPadding.Pkcs1
            : uri == UaSecurityPolicies.Aes256_Sha256_RsaPss ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.OaepSHA1);
        byte[]? plain = null;
        try
        {
            var keys = new UaBinaryReader(rawKeys);
            Assert.That(keys.ReadInt32(), Is.EqualTo(signingLength));
            var signing = keys.ReadRaw(signingLength);
            var encryptionLength = rsa15 || uri == UaSecurityPolicies.Aes128_Sha256_RsaOaep ? AesBlockLength : AesBlockLength * 2;
            Assert.That(keys.ReadInt32(), Is.EqualTo(encryptionLength));
            var encryption = keys.ReadRaw(encryptionLength);
            Assert.That(keys.ReadInt32(), Is.EqualTo(AesBlockLength));
            var iv = keys.ReadRaw(AesBlockLength);
            keys.EnsureEnd();
            var expected = sha1 ? HMACSHA1.HashData(signing, encoded.AsSpan(0, encoded.Length - macLength))
                : HMACSHA256.HashData(signing, encoded.AsSpan(0, encoded.Length - macLength));
            Assert.That(expected.AsSpan().SequenceEqual(mac), Is.True);
            using var aes = Aes.Create();
            aes.SetKey(encryption);
            plain = aes.DecryptCbc(cipher, iv, PaddingMode.None);
            var payload = new UaBinaryReader(plain);
            Assert.That(payload.ReadByteString(), Is.EqualTo(nonce));
            Assert.That(payload.ReadByteString(), Is.EqualTo(password));
            var padding = BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(plain.Length - sizeof(ushort)));
            Assert.That(padding, Is.LessThan(AesBlockLength));
            Assert.That(payload.Remaining, Is.EqualTo(padding + sizeof(ushort)));
            Assert.That(payload.ReadRaw(padding).IndexOfAnyExcept((byte)padding), Is.EqualTo(-1));
            Assert.That(payload.ReadUInt16(), Is.EqualTo(padding));
            payload.EnsureEnd();
            return SHA256.HashData(rawKeys);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawKeys);
            if (plain != null)
                CryptographicOperations.ZeroMemory(plain);
        }
    }
}
