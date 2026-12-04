using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 使用 BCL 独立产生 RSAEncryptedSecret 封装，验证长密码、认证失败及认证后明文边界。
/// </summary>
public sealed class UserNameSecretTests
{
    /// <summary>
    /// 本类持有独立签发身份，避免测试借用系统证书存储。
    /// </summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>
    /// 固定预热次数，避免把密码提供者首次初始化算入稳定验证的分配预算。
    /// </summary>
    private const int AllocationWarmupCount = 16;

    /// <summary>
    /// 对实际完整验证重复采样，每次仍独立取得并释放接收方私钥句柄。
    /// </summary>
    private const int AllocationSampleCount = 64;

    /// <summary>
    /// 每次完整长密码验证的托管分配上限，禁止重新引入随受保护正文长度增长的数组。
    /// </summary>
    private const int MaximumValidationAllocation = 1024;

    /// <summary>
    /// 为独立 RSA 封装生成真实接收方证书。
    /// </summary>
    [OneTimeSetUp]
    public void CreateCertificates()
    {
        _fixture = new SecurityHandshakeFixture();
    }

    /// <summary>
    /// 所有密码操作完成后释放接收方私钥。
    /// </summary>
    [OneTimeTearDown]
    public void ReleaseCertificates()
    {
        _fixture.Dispose();
    }

    /// <summary>
    /// 五种RSA策略必须接受单次RSA封装，原始密码精确交付且不改变调用方缓冲。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, 65, TestName = "UserSecret_Basic_LongFormatBoundary")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, 1024, TestName = "UserSecret_Basic_Maximum")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 65, TestName = "UserSecret_Aes128_LongFormatBoundary")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 1024, TestName = "UserSecret_Aes128_Maximum")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 65, TestName = "UserSecret_Pss_LongFormatBoundary")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 1024, TestName = "UserSecret_Pss_Maximum")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 65, TestName = "UserSecret_Rsa15_LongFormatBoundary")]
    [TestCase(UaSecurityPolicies.Basic128Rsa15, 1024, TestName = "UserSecret_Rsa15_Maximum")]
    [TestCase(UaSecurityPolicies.Basic256, 65, TestName = "UserSecret_Basic256_LongFormatBoundary")]
    [TestCase(UaSecurityPolicies.Basic256, 1024, TestName = "UserSecret_Basic256_Maximum")]
    public void IndependentEncryptedSecretsPreservePasswordBytes(string uri, int passwordLength)
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var password = RandomNumberGenerator.GetBytes(passwordLength);
        var original = password.AsSpan().ToArray();
        var token = CreateToken(key, uri, nonce, password);
        var calls = 0;
        UaUserNameToken.Validate(token, UaRsaSecurityPolicy.Resolve(uri), key, nonce, (name, bytes) =>
        {
            calls++;
            Assert.That(name, Is.EqualTo("operator"));
            Assert.That(bytes.SequenceEqual(original), Is.True);
            return true;
        }, _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(password, Is.EqualTo(original));
    }

    /// <summary>
    /// 三策略在短和最大挑战下都精确认证最大密码，同时约束生产验证和私钥句柄的累计托管分配。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256, 32, TestName = "UserSecret_Allocation_Basic_ShortNonce")]
    [TestCase(UaSecurityPolicies.Basic256Sha256, 1024, TestName = "UserSecret_Allocation_Basic_MaximumNonce")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 32, TestName = "UserSecret_Allocation_Aes128_ShortNonce")]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep, 1024, TestName = "UserSecret_Allocation_Aes128_MaximumNonce")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 32, TestName = "UserSecret_Allocation_Pss_ShortNonce")]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss, 1024, TestName = "UserSecret_Allocation_Pss_MaximumNonce")]
    public void SecretValidationUsesBoundedManagedStorage(string uri, int nonceLength)
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var nonce = RandomNumberGenerator.GetBytes(nonceLength);
        var password = RandomNumberGenerator.GetBytes(UaUserNameToken.MaximumPasswordLength);
        var token = CreateToken(key, uri, nonce, password);
        var snapshot = token.Password!.AsSpan().ToArray();
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var calls = 0;
        UaUserNameValidator validator = (name, bytes) =>
        {
            calls++;
            return name == "operator" && bytes.SequenceEqual(password);
        };
        var started = 0L;
        for (var index = 0; index < AllocationWarmupCount + AllocationSampleCount; index++)
        {
            if (index == AllocationWarmupCount)
                started = GC.GetAllocatedBytesForCurrentThread();
            using var receiverKey = _fixture.ServerCertificate.GetRSAPrivateKey()!;
            UaUserNameToken.Validate(token, policy, receiverKey, nonce, validator,
                _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - started;
        Assert.That(calls, Is.EqualTo(AllocationWarmupCount + AllocationSampleCount));
        Assert.That(token.Password, Is.EqualTo(snapshot));
        TestContext.WriteLine($"ManagedAllocation: {allocated / (double)AllocationSampleCount:F3} B/op; {AllocationSampleCount} complete validations.");
        Assert.That(allocated, Is.LessThanOrEqualTo((long)MaximumValidationAllocation * AllocationSampleCount));
    }

    /// <summary>
    /// 可选接收证书指纹的 null 与空编码均表示不指定指纹，仍须通过完整封装认证及会话挑战。
    /// </summary>
    [TestCase("nullHash", TestName = "UserSecret_NullReceiverHash")]
    [TestCase("emptyHash", TestName = "UserSecret_EmptyReceiverHash")]
    public void OptionalReceiverHashDoesNotBypassSecretAuthentication(string encoding)
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var token = CreateToken(key, UaSecurityPolicies.Basic256Sha256, nonce, "credential"u8, encoding);
        var calls = 0;
        UaUserNameToken.Validate(token, UaRsaSecurityPolicies.Basic256Sha256, key, nonce, (name, bytes) =>
        {
            calls++;
            return name == "operator" && bytes.SequenceEqual("credential"u8);
        }, _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock);
        Assert.That(calls, Is.EqualTo(1));
        token.Password![^1] ^= 1;
        var rejected = Assert.Throws<UaException>(() => UaUserNameToken.Validate(token, UaRsaSecurityPolicies.Basic256Sha256,
            key, nonce, (_, _) => { calls++; return true; }, _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 损坏公开头、RSA 材料、认证、挑战和填充均不能调用凭据验证器；合法后继仍可认证。
    /// </summary>
    [TestCase("bodyLength", TestName = "UserSecret_RejectBodyLength")]
    [TestCase("certificate", TestName = "UserSecret_RejectReceiver")]
    [TestCase("past", TestName = "UserSecret_RejectOldTimestamp")]
    [TestCase("future", TestName = "UserSecret_RejectFutureTimestamp")]
    [TestCase("keyLength", TestName = "UserSecret_RejectRsaKeyBudget")]
    [TestCase("keyData", TestName = "UserSecret_RejectMalformedKeyData")]
    [TestCase("rsa", TestName = "UserSecret_RejectCorruptRsa")]
    [TestCase("mac", TestName = "UserSecret_RejectCorruptMac")]
    [TestCase("nonce", TestName = "UserSecret_RejectWrongChallenge")]
    [TestCase("padding", TestName = "UserSecret_RejectAuthenticatedBadPadding")]
    [TestCase("paddingByte", TestName = "UserSecret_RejectAuthenticatedWrongPaddingByte")]
    [TestCase("oversized", TestName = "UserSecret_RejectAuthenticatedOversizedPassword")]
    [TestCase("trailing", TestName = "UserSecret_RejectTrailingBytes")]
    public void InvalidEncryptedSecretsNeverReachCredentials(string mutation)
    {
        using var key = _fixture.ServerCertificate.GetRSAPrivateKey()!;
        var nonce = RandomNumberGenerator.GetBytes(32);
        var password = RandomNumberGenerator.GetBytes(mutation == "oversized" ? 1025 : 65);
        var token = CreateToken(key, UaSecurityPolicies.Basic256Sha256, nonce, password, mutation);
        var calls = 0;
        var rejected = Assert.Throws<UaException>(() => UaUserNameToken.Validate(token, UaRsaSecurityPolicies.Basic256Sha256,
            key, nonce, (_, _) => { calls++; return true; }, _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
        Assert.That(calls, Is.Zero);
        UaUserNameToken.Validate(CreateToken(key, UaSecurityPolicies.Basic256Sha256, nonce, "next"u8), UaRsaSecurityPolicies.Basic256Sha256,
            key, nonce, (_, bytes) => { calls++; return bytes.SequenceEqual("next"u8); }, _fixture.ServerCertificate.RawDataMemory.Span, _fixture.Clock);
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 按独立的密码封装规则组合公开头与 BCL RSA、AES-CBC、HMAC，不调用产品的 RSA 封装实现。
    /// </summary>
    private UserNameIdentityToken CreateToken(RSA key, string uri, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> password, string mutation = "")
    {
        var rsa15 = uri == UaSecurityPolicies.Basic128Rsa15;
        var sha1 = rsa15 || uri == UaSecurityPolicies.Basic256;
        var signing = RandomNumberGenerator.GetBytes(rsa15 ? 16 : sha1 ? 24 : 32);
        var encryption = RandomNumberGenerator.GetBytes(rsa15 || uri == UaSecurityPolicies.Aes128_Sha256_RsaOaep ? 16 : 32);
        var iv = RandomNumberGenerator.GetBytes(16);
        var keyBuffer = new ArrayBufferWriter<byte>();
        var keyWriter = new UaBinaryWriter(keyBuffer);
        keyWriter.WriteByteString(signing);
        keyWriter.WriteByteString(encryption);
        keyWriter.WriteByteString(iv);
        var rawKeys = keyBuffer.WrittenSpan.ToArray();
        if (mutation == "keyData")
            BinaryPrimitives.WriteInt32LittleEndian(rawKeys, signing.Length - 1);
        var encryptedKeys = key.Encrypt(rawKeys, rsa15 ? RSAEncryptionPadding.Pkcs1
            : uri == UaSecurityPolicies.Aes256_Sha256_RsaPss ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.OaepSHA1);
        if (mutation == "rsa")
            encryptedKeys[0] ^= 1;
        var payloadBuffer = new ArrayBufferWriter<byte>();
        var payloadWriter = new UaBinaryWriter(payloadBuffer);
        var challenge = nonce.ToArray();
        if (mutation == "nonce")
            challenge[0] ^= 1;
        payloadWriter.WriteByteString(challenge);
        payloadWriter.WriteInt32(password.Length);
        payloadWriter.WriteRaw(password);
        var padding = (iv.Length - (payloadBuffer.WrittenCount + sizeof(ushort)) % iv.Length) % iv.Length;
        var payload = new byte[payloadBuffer.WrittenCount + padding + sizeof(ushort)];
        payloadBuffer.WrittenSpan.CopyTo(payload);
        payload.AsSpan(payloadBuffer.WrittenCount, padding).Fill((byte)padding);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(payload.Length - sizeof(ushort)), (ushort)padding);
        if (mutation == "padding")
            payload[^1] = 1;
        if (mutation == "paddingByte")
            payload[payloadBuffer.WrittenCount] ^= 1;
        using var aes = Aes.Create();
        aes.SetKey(encryption);
        aes.EncryptCbc(payload, iv, payload, PaddingMode.None);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(UaNodeIds.RsaEncryptedSecret);
        writer.WriteByte(1);
        var lengthOffset = buffer.WrittenCount;
        writer.WriteInt32(0);
        writer.WriteString(uri);
        var hash = SHA1.HashData(_fixture.ServerCertificate.RawDataMemory.Span);
        if (mutation == "certificate")
            hash[0] ^= 1;
        writer.WriteByteString(mutation == "nullHash" ? null : mutation == "emptyHash" ? Array.Empty<byte>() : hash);
        var time = _fixture.Clock.GetUtcNow().UtcDateTime;
        writer.WriteDateTime(mutation == "past" ? time.AddHours(-2) : mutation == "future" ? time.AddMinutes(6) : time);
        writer.WriteUInt16((ushort)(mutation == "keyLength" ? encryptedKeys.Length - 1 : encryptedKeys.Length));
        writer.WriteRaw(encryptedKeys);
        writer.WriteRaw(payload);
        var macLength = sha1 ? SHA1.HashSizeInBytes : SHA256.HashSizeInBytes;
        writer.WriteRaw(new byte[macLength]);
        var encoded = buffer.WrittenSpan.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(lengthOffset), encoded.Length - lengthOffset - sizeof(int));
        if (sha1)
            HMACSHA1.HashData(signing, encoded.AsSpan(0, encoded.Length - macLength), encoded.AsSpan(encoded.Length - macLength));
        else
            HMACSHA256.HashData(signing, encoded.AsSpan(0, encoded.Length - macLength), encoded.AsSpan(encoded.Length - macLength));
        if (mutation == "mac")
            encoded[^1] ^= 1;
        if (mutation == "bodyLength")
            BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(lengthOffset), int.MaxValue);
        if (mutation == "trailing")
            Array.Resize(ref encoded, encoded.Length + 1);
        return new UserNameIdentityToken { PolicyId = "username", UserName = "operator", Password = encoded };
    }
}
