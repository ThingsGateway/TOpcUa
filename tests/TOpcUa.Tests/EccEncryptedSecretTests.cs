using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 独立BCL ECDH、手工HKDF及AES验证用户名封装双方向，拒绝路径均保留正确签名以进入目标校验。
/// </summary>
public sealed class EccEncryptedSecretTests
{
    /// <summary>
    /// AEAD固定nonce与tag尺寸独立于CBC块长，也不从被测计划读取预期。
    /// </summary>
    private const int AeadNonceLength = 12, AeadTagLength = 16;

    /// <summary>
    /// 每组独占签发者，应用证书和临时ECDH按测试独立创建。
    /// </summary>
    private CertificateFixture _issuer = null!;

    /// <summary>
    /// 固定时间让签署窗口的相邻边界不依赖机器时钟。
    /// </summary>
    private readonly TimeProvider _clock = new CertificateClock(CertificateFixture.Now);

    /// <summary>
    /// 独立建立证书来源，不访问操作系统信任存储。
    /// </summary>
    [OneTimeSetUp]
    public void CreateIssuer() => _issuer = new CertificateFixture();

    /// <summary>
    /// 所有测试私钥排空后释放签发者。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseIssuer() => _issuer.Dispose();

    /// <summary>
    /// 空密码、隐藏块前后、CBC边界及密码上限分别保留稳定参数行身份。
    /// </summary>
    public static IEnumerable<TestCaseData> PasswordCases()
    {
        foreach (var (uri, name) in new[] { (UaSecurityPolicies.ECC_nistP256, "Nist256"),
            (UaSecurityPolicies.ECC_nistP384, "Nist384"), (UaSecurityPolicies.ECC_brainpoolP256r1, "Brainpool256"),
            (UaSecurityPolicies.ECC_brainpoolP384r1, "Brainpool384") })
            foreach (var length in new[] { 0, 1, 15, 16, 17, 64, 65, UaUserNameToken.MaximumPasswordLength })
                yield return new TestCaseData(uri, length).SetName("{m}_" + name + "_Bytes" + length);
    }

    /// <summary>
    /// AEAD用户名另行验证128位隐藏填充和认证tag，当前平台不可用的密码算法由专门拒绝矩阵覆盖。
    /// </summary>
    public static IEnumerable<TestCaseData> AeadPasswordCases()
    {
        foreach (var uri in new[] { UaSecurityPolicies.ECC_nistP256_AesGcm, UaSecurityPolicies.ECC_nistP384_AesGcm,
            UaSecurityPolicies.ECC_brainpoolP256r1_AesGcm, UaSecurityPolicies.ECC_brainpoolP384r1_AesGcm,
            UaSecurityPolicies.ECC_nistP256_ChaChaPoly, UaSecurityPolicies.ECC_nistP384_ChaChaPoly,
            UaSecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly, UaSecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly })
        {
            if (uri.EndsWith("_ChaChaPoly", StringComparison.Ordinal) && !ChaCha20Poly1305.IsSupported)
                continue;
            foreach (var length in new[] { 0, 1, 15, 16, 17, 64, 65, UaUserNameToken.MaximumPasswordLength })
                yield return new TestCaseData(uri, length).SetName("{m}_" + uri[(uri.IndexOf('#') + 1)..] + "_Bytes" + length);
        }
    }

    /// <summary>
    /// 解开产品输出时只使用独立接收私钥及BCL密码学，精确断言签名范围、头、两段秘密和隐藏填充。
    /// </summary>
    [TestCaseSource(nameof(PasswordCases))]
    [TestCaseSource(nameof(AeadPasswordCases))]
    public void ProductEnvelopeMatchesIndependentDecoder(string uri, int passwordLength)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var certificate = _issuer.CreateEllipticApplication(Curve(uri));
        using var receiver = ECDiffieHellman.Create(Curve(uri));
        var receiverPoint = Point(receiver);
        var password = RandomNumberGenerator.GetBytes(passwordLength);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var token = UaEccEncryptedSecret.Encrypt(new UaUserNameIdentity { UserName = "independent-user", PasswordUtf8 = password },
            "username", policy, certificate, certificate.RawDataMemory, receiverPoint, nonce, _clock);
        Assert.That(token.EncryptionAlgorithm, Is.Null.Or.Empty);
        var encoded = token.Password!;
        var reader = new UaBinaryReader(encoded);
        Assert.That(reader.ReadNodeId(), Is.EqualTo(new UaNodeId(UaDataTypeIds.EccEncryptedSecret)));
        Assert.That(reader.ReadByte(), Is.EqualTo(UaExtensionObjectEncodings.Binary));
        Assert.That(reader.ReadInt32(), Is.EqualTo(reader.Remaining));
        Assert.That(reader.ReadString(), Is.EqualTo(uri));
        Assert.That(reader.ReadByteString(), Is.EqualTo(certificate.RawData));
        Assert.That(reader.ReadDateTime(), Is.EqualTo(CertificateFixture.Now.UtcDateTime));
        Assert.That(reader.ReadUInt16(), Is.EqualTo(receiverPoint.Length * 2 + sizeof(int) * 2));
        var senderPoint = reader.ReadByteString()!;
        Assert.That(reader.ReadByteString(), Is.EqualTo(receiverPoint));
        using var verifier = certificate.GetECDsaPublicKey()!;
        var signatureLength = verifier.KeySize / 8 * 2;
        Assert.That(verifier.VerifyData(encoded.AsSpan(0, encoded.Length - signatureLength), encoded.AsSpan(encoded.Length - signatureLength),
            Hash(uri), DSASignatureFormat.IeeeP1363FixedFieldConcatenation), Is.True);
        var material = Derive(receiver, senderPoint, senderPoint, receiverPoint, uri);
        using var aes = Aes.Create();
        byte[] plaintext;
        if (IsAead(uri))
        {
            var ciphertextLength = encoded.Length - signatureLength - reader.Position - aes.BlockSize / 8;
            plaintext = new byte[ciphertextLength];
            Cipher(uri, material, encoded.AsSpan(reader.Position, ciphertextLength), plaintext,
                encoded.AsSpan(reader.Position + ciphertextLength, aes.BlockSize / 8), encoded.AsSpan(0, reader.Position), true);
        }
        else
        {
            aes.Key = material[..(material.Length - aes.BlockSize / 8)];
            plaintext = aes.DecryptCbc(encoded.AsSpan(reader.Position, encoded.Length - signatureLength - reader.Position),
                material.AsSpan(material.Length - aes.BlockSize / 8), PaddingMode.None);
        }
        try
        {
            var secretReader = new UaBinaryReader(plaintext);
            Assert.That(secretReader.ReadByteString(), Is.EqualTo(nonce));
            Assert.That(secretReader.ReadByteString(), Is.EqualTo(password));
            var padding = BinaryPrimitives.ReadUInt16LittleEndian(plaintext.AsSpan(plaintext.Length - sizeof(ushort)));
            Assert.That(padding, Is.LessThan(aes.BlockSize / 8 * 2));
            Assert.That(secretReader.ReadRaw(padding).ToArray(), Is.All.EqualTo((byte)padding));
            Assert.That(secretReader.Remaining, Is.EqualTo(sizeof(ushort)));
            Assert.That(password.Length + padding, Is.GreaterThanOrEqualTo(aes.BlockSize / 8));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(password);
        }
    }

    /// <summary>
    /// 独立封装输入可被产品验证，账户回调只收到一次精确UTF8字节，产品不能修改原始密文。
    /// </summary>
    [TestCaseSource(nameof(PasswordCases))]
    [TestCaseSource(nameof(AeadPasswordCases))]
    public void IndependentEnvelopeReachesAccountWithExactPassword(string uri, int passwordLength)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var server = _issuer.CreateEllipticApplication(Curve(uri));
        using var sender = _issuer.CreateEllipticApplication(Curve(uri));
        using var identity = new UaApplicationIdentity(MessageSecurityMode.Sign, server, server.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, policy);
        UaEphemeralSessionKey? sessionKey = null;
        try
        {
            UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(uri), identity, ref sessionKey, true, false);
            var nonce = RandomNumberGenerator.GetBytes(32);
            var password = RandomNumberGenerator.GetBytes(passwordLength);
            var token = Encode(sender, sessionKey!.Exchange.PublicKey.ToArray(), nonce, password, uri);
            var before = token.Password!.ToArray();
            var calls = 0;
            UaEccEncryptedSecret.Validate(token, sessionKey, sender, nonce, _clock, (name, actual) =>
            {
                calls++;
                Assert.That(name, Is.EqualTo("independent-user"));
                Assert.That(actual.ToArray(), Is.EqualTo(password));
                return true;
            });
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(token.Password, Is.EqualTo(before));
            CryptographicOperations.ZeroMemory(password);
        }
        finally
        {
            sessionKey?.Dispose();
        }
    }

    /// <summary>
    /// 每个错误封装重新签名，避免早期验签失败掩盖挑战、填充、公钥和时间校验；失败后有效封装仍可恢复。
    /// </summary>
    [TestCase("nonce", TestName = "EccSecretReject_Challenge")]
    [TestCase("padding", TestName = "EccSecretReject_PaddingBytes")]
    [TestCase("paddingCount", TestName = "EccSecretReject_PaddingCount")]
    [TestCase("senderPoint", TestName = "EccSecretReject_InvalidPoint")]
    [TestCase("receiverPoint", TestName = "EccSecretReject_ReceiverPoint")]
    [TestCase("keyLength", TestName = "EccSecretReject_KeyDataLength")]
    [TestCase("policy", TestName = "EccSecretReject_Policy")]
    [TestCase("certificate", TestName = "EccSecretReject_SenderCertificate")]
    [TestCase("old", TestName = "EccSecretReject_Expired")]
    [TestCase("future", TestName = "EccSecretReject_Future")]
    [TestCase("passwordLength", TestName = "EccSecretReject_PasswordBudget")]
    [TestCase("signature", TestName = "EccSecretReject_Signature")]
    [TestCase("truncated", TestName = "EccSecretReject_Truncated")]
    [TestCase("bodyLength", TestName = "EccSecretReject_BodyLength")]
    [TestCase("algorithm", TestName = "EccSecretReject_Algorithm")]
    [TestCase("tag", UaSecurityPolicies.ECC_nistP256_AesGcm, TestName = "EccAeadSecretReject_Nist256_Tag")]
    [TestCase("tag", UaSecurityPolicies.ECC_nistP384_AesGcm, TestName = "EccAeadSecretReject_Nist384_Tag")]
    [TestCase("tag", UaSecurityPolicies.ECC_brainpoolP256r1_AesGcm, TestName = "EccAeadSecretReject_Brainpool256_Tag")]
    [TestCase("tag", UaSecurityPolicies.ECC_brainpoolP384r1_AesGcm, TestName = "EccAeadSecretReject_Brainpool384_Tag")]
    [TestCase("nonce", UaSecurityPolicies.ECC_nistP256_AesGcm, TestName = "EccAeadSecretReject_Challenge")]
    [TestCase("padding", UaSecurityPolicies.ECC_nistP256_AesGcm, TestName = "EccAeadSecretReject_PaddingBytes")]
    [TestCase("paddingCount", UaSecurityPolicies.ECC_nistP256_AesGcm, TestName = "EccAeadSecretReject_PaddingCount")]
    [TestCase("passwordLength", UaSecurityPolicies.ECC_nistP256_AesGcm, TestName = "EccAeadSecretReject_PasswordBudget")]
    public void AuthenticatedInvalidEnvelopeNeverCallsAccountAndAllowsRecovery(string fault, string uri = UaSecurityPolicies.ECC_nistP256)
    {
        using var server = _issuer.CreateEllipticApplication(Curve(uri));
        using var sender = _issuer.CreateEllipticApplication(Curve(uri));
        using var identity = new UaApplicationIdentity(MessageSecurityMode.Sign, server, server.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, UaEccSecurityPolicies.Get(uri)!);
        UaEphemeralSessionKey? sessionKey = null;
        try
        {
            UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(uri), identity, ref sessionKey, true, false);
            var nonce = RandomNumberGenerator.GetBytes(32);
            var password = "协议密码-独立验证"u8.ToArray();
            var calls = 0;
            UaUserNameValidator validator = (_, actual) => { calls++; return actual.SequenceEqual(password); };
            var token = Encode(sender, sessionKey!.Exchange.PublicKey.ToArray(), nonce, password, uri, fault);
            Assert.That(Assert.Throws<UaException>(() => UaEccEncryptedSecret.Validate(token, sessionKey, sender, nonce, _clock, validator))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
            Assert.That(calls, Is.Zero);
            var valid = Encode(sender, sessionKey.Exchange.PublicKey.ToArray(), nonce, password, uri);
            UaEccEncryptedSecret.Validate(valid, sessionKey, sender, nonce, _clock, validator);
            Assert.That(calls, Is.EqualTo(1));
            var nextNonce = RandomNumberGenerator.GetBytes(nonce.Length);
            Assert.That(Assert.Throws<UaException>(() => UaEccEncryptedSecret.Validate(valid, sessionKey, sender, nextNonce, _clock, validator))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
            Assert.That(calls, Is.EqualTo(1));
        }
        finally
        {
            sessionKey?.Dispose();
        }
    }

    /// <summary>
    /// 发送证书可省略，签署窗口端点均包含在有效范围，账户拒绝保留BadUserAccessDenied且不污染输入。
    /// </summary>
    [TestCase("noCertificate", TestName = "EccSecretAccept_OmittedCertificate")]
    [TestCase("emptyCertificate", TestName = "EccSecretAccept_EmptyCertificate")]
    [TestCase("oldBoundary", TestName = "EccSecretAccept_OldBoundary")]
    [TestCase("futureBoundary", TestName = "EccSecretAccept_FutureBoundary")]
    public void OptionalIdentityAndTimeBoundariesPreserveAccountRejection(string option)
    {
        const string uri = UaSecurityPolicies.ECC_nistP256;
        using var server = _issuer.CreateEllipticApplication(Curve(uri));
        using var sender = _issuer.CreateEllipticApplication(Curve(uri));
        using var identity = new UaApplicationIdentity(MessageSecurityMode.Sign, server, server.RawDataMemory,
            CertificateFixture.ApplicationUri, null, _clock, UaEccSecurityPolicies.ECC_nistP256);
        UaEphemeralSessionKey? sessionKey = null;
        try
        {
            UaEphemeralSessionKey.Process(UaEphemeralSessionKey.Request(uri), identity, ref sessionKey, true, false);
            var nonce = RandomNumberGenerator.GetBytes(32);
            var token = Encode(sender, sessionKey!.Exchange.PublicKey.ToArray(), nonce, Array.Empty<byte>(), uri, option);
            var before = token.Password!.ToArray();
            var calls = 0;
            Assert.That(Assert.Throws<UaException>(() => UaEccEncryptedSecret.Validate(token, sessionKey, sender, nonce, _clock,
                (_, actual) => { calls++; Assert.That(actual.Length, Is.Zero); return false; }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(token.Password, Is.EqualTo(before));
        }
        finally
        {
            sessionKey?.Dispose();
        }
    }

    /// <summary>
    /// 独立编码规范头及密文，错误选项只改变目标字段，除故意损坏签名外均用独立ECDSA重新签名。
    /// </summary>
    private static UserNameIdentityToken Encode(X509Certificate2 certificate, byte[] receiver, byte[] nonce, byte[] password, string uri, string fault = "")
    {
        using var exchange = ECDiffieHellman.Create(Curve(uri));
        var sender = Point(exchange);
        var material = Derive(exchange, receiver, sender, receiver, uri);
        using var aes = Aes.Create();
        var blockLength = aes.BlockSize / 8;
        if (!IsAead(uri))
            aes.Key = material[..(material.Length - blockLength)];
        var plaintextBuffer = new ArrayBufferWriter<byte>();
        var plaintextWriter = new UaBinaryWriter(plaintextBuffer);
        plaintextWriter.WriteByteString(fault == "nonce" ? new byte[nonce.Length] : nonce);
        plaintextWriter.WriteByteString(fault == "passwordLength" ? new byte[UaUserNameToken.MaximumPasswordLength + 1] : password);
        var count = (blockLength - (plaintextWriter.WrittenCount + sizeof(ushort)) % blockLength) % blockLength;
        if (password.Length + count < blockLength) count += blockLength;
        var padding = Enumerable.Repeat((byte)count, count).ToArray();
        if (fault == "padding" && padding.Length != 0) padding[0] ^= 1;
        plaintextWriter.WriteRaw(padding);
        plaintextWriter.WriteUInt16(checked((ushort)(fault == "paddingCount" ? count + 1 : count)));
        var plaintext = plaintextBuffer.WrittenSpan.ToArray();
        var frame = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(frame);
        writer.WriteNodeId(new UaNodeId(UaDataTypeIds.EccEncryptedSecret));
        writer.WriteByte((byte)UaExtensionObjectEncodings.Binary);
        var lengthOffset = writer.WrittenCount;
        writer.WriteInt32(0);
        writer.WriteString(fault == "policy" ? UaSecurityPolicies.ECC_nistP384 : uri);
        writer.WriteByteString(fault switch
        {
            "noCertificate" => null,
            "emptyCertificate" => Array.Empty<byte>(),
            "certificate" => new byte[] { 1, 2, 3 },
            _ => certificate.RawData
        });
        var time = fault switch
        {
            "old" => CertificateFixture.Now.AddHours(-1).AddTicks(-1),
            "oldBoundary" => CertificateFixture.Now.AddHours(-1),
            "future" => CertificateFixture.Now.AddMinutes(5).AddTicks(1),
            "futureBoundary" => CertificateFixture.Now.AddMinutes(5),
            _ => CertificateFixture.Now
        };
        writer.WriteDateTime(time.UtcDateTime);
        writer.WriteUInt16(checked((ushort)(sender.Length + receiver.Length + sizeof(int) * 2 + (fault == "keyLength" ? 1 : 0))));
        writer.WriteByteString(fault == "senderPoint" ? new byte[sender.Length] : sender);
        writer.WriteByteString(fault == "receiverPoint" ? new byte[receiver.Length] : receiver);
        var payloadOffset = writer.WrittenCount;
        writer.WriteRaw(new byte[plaintext.Length + (IsAead(uri) ? blockLength : 0)]);
        using var signing = certificate.GetECDsaPrivateKey()!;
        var unsigned = frame.WrittenSpan.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(unsigned.AsSpan(lengthOffset), unsigned.Length - lengthOffset - sizeof(int) + signing.KeySize / 8 * 2
            + (fault == "bodyLength" ? 1 : 0));
        try
        {
            if (IsAead(uri))
                Cipher(uri, material, plaintext, unsigned.AsSpan(payloadOffset, plaintext.Length), unsigned.AsSpan(payloadOffset + plaintext.Length),
                    unsigned.AsSpan(0, payloadOffset), false);
            else
                aes.EncryptCbc(plaintext, material.AsSpan(material.Length - blockLength), unsigned.AsSpan(payloadOffset), PaddingMode.None);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(plaintext);
        }
        if (fault == "tag") unsigned[^1] ^= 1;
        var signature = signing.SignData(unsigned, Hash(uri), DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        if (fault == "signature") signature[0] ^= 1;
        var encoded = unsigned.Concat(signature).ToArray();
        if (fault == "truncated") encoded = encoded[..^1];
        return new UserNameIdentityToken
        {
            UserName = "independent-user",
            PolicyId = "username",
            Password = encoded,
            EncryptionAlgorithm = fault == "algorithm" ? UaRsaSecurityPolicies.Basic256Sha256.EncryptionUri : null
        };
    }

    /// <summary>
    /// 独立ECDH原始共享X与RFC5869 extract/expand，不调用产品派生或BCL HKDF产生预期。
    /// </summary>
    private static byte[] Derive(ECDiffieHellman local, byte[] remote, byte[] sender, byte[] receiver, string uri)
    {
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = Curve(uri),
            Q = new ECPoint
            { X = remote[..(remote.Length / 2)], Y = remote[(remote.Length / 2)..] }
        });
        using var publicKey = peer.PublicKey;
        var secret = local.DeriveRawSecretAgreement(publicKey);
        var length = IsAead(uri) ? (Hash(uri) == HashAlgorithmName.SHA384 || uri.EndsWith("_ChaChaPoly", StringComparison.Ordinal) ? 32 : 16) + AeadNonceLength
            : Hash(uri) == HashAlgorithmName.SHA384 ? 48 : 32;
        var context = new byte[sizeof(ushort)].Concat("opcua-secret"u8.ToArray()).Concat(sender).Concat(receiver).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(context, checked((ushort)length));
        using HMAC extract = Hash(uri) == HashAlgorithmName.SHA384 ? new HMACSHA384(context) : new HMACSHA256(context);
        var prk = extract.ComputeHash(secret);
        try
        {
            using HMAC expand = Hash(uri) == HashAlgorithmName.SHA384 ? new HMACSHA384(prk) : new HMACSHA256(prk);
            var output = new byte[length];
            var previous = Array.Empty<byte>();
            var written = 0;
            byte counter = 1;
            while (written < length)
            {
                var block = expand.ComputeHash(previous.Concat(context).Append(counter++).ToArray());
                var count = Math.Min(block.Length, length - written);
                block.AsSpan(0, count).CopyTo(output.AsSpan(written));
                CryptographicOperations.ZeroMemory(previous);
                previous = block;
                written += count;
            }
            CryptographicOperations.ZeroMemory(previous);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prk);
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>
    /// 仅从独立BCL公钥编码固定宽度X||Y，不借用产品点转换。
    /// </summary>
    private static byte[] Point(ECDiffieHellman key)
    {
        var parameters = key.ExportParameters(false);
        return parameters.Q.X!.Concat(parameters.Q.Y!).ToArray();
    }

    /// <summary>
    /// 预期摘要按规范固定，不从被测策略读取摘要选择。
    /// </summary>
    private static HashAlgorithmName Hash(string uri) => Basis(uri) is UaSecurityPolicies.ECC_nistP384 or UaSecurityPolicies.ECC_brainpoolP384r1
        ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;

    /// <summary>
    /// 曲线选择独立于产品源生成计划，防止产品和期望同时选错同一曲线。
    /// </summary>
    private static ECCurve Curve(string uri) => Basis(uri) switch
    {
        UaSecurityPolicies.ECC_nistP256 => ECCurve.NamedCurves.nistP256,
        UaSecurityPolicies.ECC_nistP384 => ECCurve.NamedCurves.nistP384,
        UaSecurityPolicies.ECC_brainpoolP256r1 => ECCurve.NamedCurves.brainpoolP256r1,
        UaSecurityPolicies.ECC_brainpoolP384r1 => ECCurve.NamedCurves.brainpoolP384r1,
        _ => throw new ArgumentOutOfRangeException(nameof(uri))
    };

    /// <summary>
    /// 输入目录只允许两种标准AEAD后缀，预期算法选择不调用产品策略解析器。
    /// </summary>
    private static bool IsAead(string uri) => uri.EndsWith("_AesGcm", StringComparison.Ordinal) || uri.EndsWith("_ChaChaPoly", StringComparison.Ordinal);

    /// <summary>
    /// 从固定策略名取得数学曲线，不改变用于签署头和派生上下文的完整策略URI。
    /// </summary>
    private static string Basis(string uri) => IsAead(uri) ? uri[..uri.LastIndexOf('_')] : uri;

    /// <summary>
    /// 用户封装独立BCL AEAD，AAD为外层完整头，nonce直接使用opcua-secret派生IV，不混入通道序号。
    /// </summary>
    private static void Cipher(string uri, byte[] material, ReadOnlySpan<byte> input, Span<byte> output,
        Span<byte> tag, ReadOnlySpan<byte> aad, bool decrypt)
    {
        var keyLength = material.Length - AeadNonceLength;
        if (uri.EndsWith("_ChaChaPoly", StringComparison.Ordinal))
        {
            using var cipher = new ChaCha20Poly1305(material.AsSpan(0, keyLength));
            if (decrypt) cipher.Decrypt(material.AsSpan(keyLength), input, tag, output, aad);
            else cipher.Encrypt(material.AsSpan(keyLength), input, output, tag, aad);
        }
        else
        {
            using var cipher = new AesGcm(material.AsSpan(0, keyLength), AeadTagLength);
            if (decrypt) cipher.Decrypt(material.AsSpan(keyLength), input, tag, output, aad);
            else cipher.Encrypt(material.AsSpan(keyLength), input, output, tag, aad);
        }
    }
}
