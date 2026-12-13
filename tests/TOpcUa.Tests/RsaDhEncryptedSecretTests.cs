using System;
using System.Buffers.Binary;
using System.Collections.Generic;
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
/// 独立已知DH指数、手工HKDF和BCL认证密码核对RSA-DH用户名双方向，错误外层签名不掩盖内层校验。
/// </summary>
public sealed class RsaDhEncryptedSecretTests
{
    /// <summary>
    /// 标准密码封装采用96位AEAD nonce、128位tag及独立的16字节隐藏长度分组。
    /// </summary>
    private const int NonceLength = 12, TagLength = 16, HiddenBlockLength = 16;

    /// <summary>
    /// 标准FourByte NodeId编码含一字节命名空间和UInt16标识，不能与完整Numeric编码混用。
    /// </summary>
    private const byte FourByteNodeIdEncoding = 1;

    /// <summary>
    /// 每组独占真实签发者，RSA应用私钥与临时DH密钥均按用例释放。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 固定合法证书时间便于独立核对签署窗口及相邻拒绝边界。
    /// </summary>
    private readonly TimeProvider _clock = new CertificateClock(CertificateFixture.Now);

    /// <summary>
    /// 测试只在内存创建CA，不修改系统或用户证书存储。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 所有会话交换及证书退场后关闭签发者。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>
    /// 空密码、隐藏分组邻界、传统混合封装边界和上限分别保留稳定报告身份。
    /// </summary>
    public static IEnumerable<TestCaseData> PasswordCases()
    {
        foreach (var uri in new[] { UaSecurityPolicies.RSA_DH_AesGcm, UaSecurityPolicies.RSA_DH_ChaChaPoly })
            foreach (var length in new[] { 0, 1, 15, 16, 17, 64, 65, UaUserNameToken.MaximumPasswordLength })
                yield return new TestCaseData(uri, length).SetName("{m}_" + uri[(uri.IndexOf('#') + 1)..] + "_Bytes" + length
                    + (!UaRsaDhSecurityPolicies.Get(uri)!.IsSupported ? "_PlatformRejection" : string.Empty));
    }

    /// <summary>
    /// 接收方已知指数二，从发送公开值独立平方推导密钥，再逐字节核对产品封装和隐藏长度。
    /// </summary>
    [TestCaseSource(nameof(PasswordCases))]
    public void ProductEnvelopeMatchesIndependentDecoder(string uri, int passwordLength)
    {
        var policy = UaRsaDhSecurityPolicies.Get(uri)!;
        using var sender = _issuer.CreateApplication(usage: X509KeyUsageFlags.DigitalSignature);
        var password = RandomNumberGenerator.GetBytes(passwordLength);
        var challenge = RandomNumberGenerator.GetBytes(32);
        var identity = new UaUserNameIdentity { UserName = "independent-rsa-dh", PasswordUtf8 = password };
        var peer = RsaDhTestOracle.PeerPublicKey;
        if (!policy.IsSupported)
        {
            Assert.That(Assert.Throws<UaException>(() => UaEccEncryptedSecret.Encrypt(identity, "username", policy,
                sender, sender.RawDataMemory, peer, challenge, _clock))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            return;
        }
        var token = UaEccEncryptedSecret.Encrypt(identity, "username", policy, sender, sender.RawDataMemory, peer, challenge, _clock);
        Assert.That(token.EncryptionAlgorithm, Is.Null.Or.Empty);
        var encoded = token.Password!;
        var reader = new UaBinaryReader(encoded);
        Assert.That(reader.ReadNodeId(), Is.EqualTo(new UaNodeId(UaDataTypeIds.EccEncryptedSecret)));
        Assert.That(reader.ReadByte(), Is.EqualTo(UaExtensionObjectEncodings.Binary));
        Assert.That(reader.ReadInt32(), Is.EqualTo(reader.Remaining));
        Assert.That(reader.ReadString(), Is.EqualTo(uri));
        Assert.That(reader.ReadByteString(), Is.EqualTo(sender.RawData));
        Assert.That(reader.ReadDateTime(), Is.EqualTo(CertificateFixture.Now.UtcDateTime));
        Assert.That(reader.ReadUInt16(), Is.EqualTo(RsaDhTestOracle.PublicKeyLength * 2 + sizeof(int) * 2));
        var publicValue = reader.ReadByteString()!;
        Assert.That(publicValue, Has.Length.EqualTo(RsaDhTestOracle.PublicKeyLength));
        Assert.That(reader.ReadByteString(), Is.EqualTo(peer));
        using var verifier = sender.GetRSAPublicKey()!;
        var signatureLength = verifier.KeySize / 8;
        Assert.That(verifier.VerifyData(encoded.AsSpan(0, encoded.Length - signatureLength), encoded.AsSpan(encoded.Length - signatureLength),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        var secret = RsaDhTestOracle.SharedSecret(publicValue);
        var keyLength = uri == UaSecurityPolicies.RSA_DH_ChaChaPoly ? 32 : 16;
        var keys = RsaDhTestOracle.Derive(secret, "opcua-secret"u8, publicValue, peer, keyLength + NonceLength);
        var plaintext = new byte[encoded.Length - reader.Position - signatureLength - TagLength];
        try
        {
            Cipher(uri, keys, encoded.AsSpan(reader.Position, plaintext.Length), plaintext,
                encoded.AsSpan(reader.Position + plaintext.Length, TagLength), encoded.AsSpan(0, reader.Position), true);
            Assert.That(plaintext.Length % HiddenBlockLength, Is.Zero);
            var content = new UaBinaryReader(plaintext);
            Assert.That(content.ReadByteString(), Is.EqualTo(challenge));
            Assert.That(content.ReadByteString(), Is.EqualTo(password));
            var padding = BinaryPrimitives.ReadUInt16LittleEndian(plaintext.AsSpan(plaintext.Length - sizeof(ushort)));
            Assert.That(padding, Is.LessThan(HiddenBlockLength * 2));
            Assert.That(content.ReadRaw(padding).ToArray(), Is.All.EqualTo((byte)padding));
            Assert.That(content.Remaining, Is.EqualTo(sizeof(ushort)));
            Assert.That(password.Length + padding, Is.GreaterThanOrEqualTo(HiddenBlockLength));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(keys);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(password);
        }
    }

    /// <summary>
    /// 完全独立构造的外层头、RSA签名和GCM密文被产品接受，账户只收到一次精确密码且原始密文不变。
    /// </summary>
    [TestCaseSource(nameof(PasswordCases))]
    public void IndependentEnvelopeReachesAccountWithExactPassword(string uri, int passwordLength)
    {
        var policy = UaRsaDhSecurityPolicies.Get(uri)!;
        if (!policy.IsSupported)
        {
            Assert.That(!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()
                || policy.UsesChaCha && !ChaCha20Poly1305.IsSupported, Is.True);
            Assert.That(Assert.Throws<UaException>(() => policy.CreateExchange())!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            return;
        }
        using var server = _issuer.CreateApplication();
        using var sender = _issuer.CreateApplication();
        using var application = new UaApplicationIdentity(MessageSecurityMode.Sign, server, server.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, policy);
        UaEphemeralSessionKey? session = null;
        try
        {
            var response = UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(uri), application, ref session, true, false);
            Assert.That(UaEphemeralSessionKey.ReadResponse(response, policy, server), Is.EqualTo(session!.Exchange.PublicKey.ToArray()));
            var password = RandomNumberGenerator.GetBytes(passwordLength);
            var challenge = RandomNumberGenerator.GetBytes(32);
            var token = IndependentEnvelope(sender, session.Exchange.PublicKey.ToArray(), challenge, password, uri);
            var before = token.Password!.ToArray();
            var calls = 0;
            UaEccEncryptedSecret.Validate(token, session, sender, challenge, _clock, (name, actual) =>
            {
                calls++;
                Assert.That(name, Is.EqualTo("independent-rsa-dh"));
                Assert.That(actual.ToArray(), Is.EqualTo(password));
                return true;
            });
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(token.Password, Is.EqualTo(before));
            CryptographicOperations.ZeroMemory(password);
        }
        finally
        {
            session?.Dispose();
        }
    }

    /// <summary>
    /// 每个内层错误均保留有效外层RSA证明，精准进入对应拒绝路径，随后同一会话可合法恢复。
    /// </summary>
    [TestCase("tag")]
    [TestCase("nonce")]
    [TestCase("padding")]
    [TestCase("paddingCount")]
    [TestCase("senderKey")]
    [TestCase("receiverKey")]
    [TestCase("keyLength")]
    [TestCase("policy")]
    [TestCase("old")]
    [TestCase("future")]
    [TestCase("bodyLength")]
    [TestCase("passwordLength")]
    [TestCase("signature")]
    [TestCase("pss")]
    [TestCase("truncated")]
    [TestCase("algorithm")]
    public void AuthenticatedInvalidEnvelopeNeverCallsAccountAndAllowsRecovery(string fault)
    {
        var policy = UaRsaDhSecurityPolicies.RSA_DH_AesGcm;
        if (!policy.IsSupported)
        {
            Assert.That(!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() || !AesGcm.IsSupported, Is.True);
            return;
        }
        using var server = _issuer.CreateApplication();
        using var sender = _issuer.CreateApplication();
        using var application = new UaApplicationIdentity(MessageSecurityMode.Sign, server, server.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, policy);
        UaEphemeralSessionKey? session = null;
        try
        {
            UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(policy.Uri), application, ref session, true, false);
            var peer = session!.Exchange.PublicKey.ToArray();
            var nonce = RandomNumberGenerator.GetBytes(32);
            var password = "pass-中文"u8.ToArray();
            var invalid = IndependentEnvelope(sender, peer, nonce, password, policy.Uri, fault);
            var before = invalid.Password!.ToArray();
            var calls = 0;
            var rejected = Assert.Throws<UaException>(() => UaEccEncryptedSecret.Validate(invalid, session, sender, nonce,
                _clock, (_, _) => { calls++; return true; }));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
            Assert.That(calls, Is.Zero);
            Assert.That(invalid.Password, Is.EqualTo(before));
            var valid = IndependentEnvelope(sender, peer, nonce, password, policy.Uri);
            UaEccEncryptedSecret.Validate(valid, session, sender, nonce, _clock, (name, actual) =>
            {
                calls++;
                Assert.That(name, Is.EqualTo("independent-rsa-dh"));
                Assert.That(actual.ToArray(), Is.EqualTo(password));
                return true;
            });
            Assert.That(calls, Is.EqualTo(1));
        }
        finally
        {
            session?.Dispose();
        }
    }

    /// <summary>
    /// BinaryWriter独立形成标准外层和密码隐藏填充，已知指数二使接收方公钥平方即可求共享秘密。
    /// </summary>
    private static UserNameIdentityToken IndependentEnvelope(X509Certificate2 certificate, byte[] receiver, byte[] nonce,
        byte[] password, string uri, string? fault = null)
    {
        var sender = RsaDhTestOracle.PeerPublicKey;
        var secret = RsaDhTestOracle.SharedSecret(receiver);
        var keyLength = uri == UaSecurityPolicies.RSA_DH_ChaChaPoly ? 32 : 16;
        var keys = RsaDhTestOracle.Derive(secret, "opcua-secret"u8, sender, receiver, keyLength + NonceLength);
        using var contentStream = new MemoryStream();
        using var content = new BinaryWriter(contentStream, Encoding.UTF8, leaveOpen: true);
        WriteBytes(content, fault == "nonce" ? new byte[nonce.Length] : nonce);
        WriteBytes(content, fault == "passwordLength" ? new byte[UaUserNameToken.MaximumPasswordLength + 1] : password);
        var padding = (HiddenBlockLength - ((int)contentStream.Length + sizeof(ushort)) % HiddenBlockLength) % HiddenBlockLength;
        if (password.Length + padding < HiddenBlockLength) padding += HiddenBlockLength;
        var paddingBytes = Enumerable.Repeat((byte)padding, padding).ToArray();
        if (fault == "padding") paddingBytes[0] ^= 1;
        content.Write(paddingBytes);
        content.Write(checked((ushort)(fault == "paddingCount" ? padding + 1 : padding)));
        content.Flush();
        var plaintext = contentStream.ToArray();
        using var envelopeStream = new MemoryStream();
        using var envelope = new BinaryWriter(envelopeStream, Encoding.UTF8, leaveOpen: true);
        envelope.Write(FourByteNodeIdEncoding);
        envelope.Write((byte)0);
        envelope.Write(checked((ushort)UaDataTypeIds.EccEncryptedSecret));
        envelope.Write((byte)UaExtensionObjectEncodings.Binary);
        var lengthOffset = checked((int)envelopeStream.Position);
        envelope.Write(0);
        WriteBytes(envelope, Encoding.UTF8.GetBytes(fault == "policy" ? UaSecurityPolicies.Basic256Sha256 : uri));
        WriteBytes(envelope, certificate.RawData);
        var time = fault switch
        {
            "old" => CertificateFixture.Now.AddHours(-1).AddTicks(-1),
            "future" => CertificateFixture.Now.AddMinutes(5).AddTicks(1),
            _ => CertificateFixture.Now
        };
        envelope.Write(time.UtcDateTime.ToFileTimeUtc());
        envelope.Write(checked((ushort)(sender.Length + receiver.Length + sizeof(int) * 2 + (fault == "keyLength" ? 1 : 0))));
        WriteBytes(envelope, fault == "senderKey" ? new byte[sender.Length] : sender);
        WriteBytes(envelope, fault == "receiverKey" ? new byte[receiver.Length] : receiver);
        envelope.Flush();
        using var signing = certificate.GetRSAPrivateKey()!;
        var payloadOffset = checked((int)envelopeStream.Length);
        var unsigned = new byte[payloadOffset + plaintext.Length + TagLength];
        envelopeStream.ToArray().CopyTo(unsigned, 0);
        BinaryPrimitives.WriteInt32LittleEndian(unsigned.AsSpan(lengthOffset), unsigned.Length + signing.KeySize / 8
            - lengthOffset - sizeof(int) + (fault == "bodyLength" ? 1 : 0));
        try
        {
            Cipher(uri, keys, plaintext, unsigned.AsSpan(payloadOffset, plaintext.Length),
                unsigned.AsSpan(payloadOffset + plaintext.Length, TagLength), unsigned.AsSpan(0, payloadOffset), false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keys);
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(plaintext);
        }
        if (fault == "tag") unsigned[^1] ^= 1;
        var signature = signing.SignData(unsigned, HashAlgorithmName.SHA256, fault == "pss" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        if (fault == "signature") signature[0] ^= 1;
        var encoded = unsigned.Concat(signature).ToArray();
        return new UserNameIdentityToken
        {
            UserName = "independent-rsa-dh",
            PolicyId = "username",
            Password = fault == "truncated" ? encoded[..^1] : encoded,
            EncryptionAlgorithm = fault == "algorithm" ? UaBasic256Sha256Parameters.AsymmetricEncryptionUri : null
        };
    }

    /// <summary>
    /// 独立编码UA的Int32长度字节串，不借用产品封装函数生成待测输入。
    /// </summary>
    private static void WriteBytes(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    /// <summary>
    /// 直接调用固定BCL类型，密码nonce不混入安全通道的Token和前序号。
    /// </summary>
    private static void Cipher(string uri, byte[] keys, ReadOnlySpan<byte> input, Span<byte> output,
        Span<byte> tag, ReadOnlySpan<byte> aad, bool decrypt)
    {
        var keyLength = keys.Length - NonceLength;
        if (uri == UaSecurityPolicies.RSA_DH_ChaChaPoly)
        {
            using var cipher = new ChaCha20Poly1305(keys.AsSpan(0, keyLength));
            if (decrypt) cipher.Decrypt(keys.AsSpan(keyLength), input, tag, output, aad);
            else cipher.Encrypt(keys.AsSpan(keyLength), input, output, tag, aad);
        }
        else
        {
            using var cipher = new AesGcm(keys.AsSpan(0, keyLength), TagLength);
            if (decrypt) cipher.Decrypt(keys.AsSpan(keyLength), input, tag, output, aad);
            else cipher.Encrypt(keys.AsSpan(keyLength), input, output, tag, aad);
        }
    }
}
