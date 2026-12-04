using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立黄金向量与缓冲边界直接验证密码原语，不把自写自读或 URI 声明当作安全通道支持。
/// </summary>
public sealed class SecurityPrimitivesTests
{
    /// <summary>
    /// 输出两侧保护字节使截断派生和越界写入都能被观察。
    /// </summary>
    private const byte Guard = 0xa5;

    /// <summary>
    /// 双方向黄金值包含第三个 HMAC 块的部分输出，发现 secret/seed 颠倒和截断错误。
    /// </summary>
    [TestCase("derivation", TestName = "KeyDerivation_DefaultNonces")]
    [TestCase("longDerivation", TestName = "KeyDerivation_LongerNonces")]
    public void DerivedKeysMatchIndependentDirections(string vectorName)
    {
        using var vectors = SecurityVectors.Read();
        var section = vectors.RootElement.GetProperty(vectorName);
        var clientNonce = SecurityVectors.Hex(section, "clientNonce");
        var serverNonce = SecurityVectors.Hex(section, "serverNonce");
        var client = Enumerable.Repeat(Guard, 82).ToArray();
        var server = Enumerable.Repeat(Guard, 82).ToArray();
        UaRsaSha256.DeriveKeys(clientNonce, serverNonce, client.AsSpan(1, 80), server.AsSpan(1, 80));
        Assert.That(client[1..81], Is.EqualTo(SecurityVectors.Hex(section, "clientKeys")));
        Assert.That(server[1..81], Is.EqualTo(SecurityVectors.Hex(section, "serverKeys")));
        Assert.That(new[] { client[0], client[^1], server[0], server[^1] }, Is.All.EqualTo(Guard));
        Assert.That(clientNonce, Is.EqualTo(SecurityVectors.Hex(section, "clientNonce")));
        Assert.That(serverNonce, Is.EqualTo(SecurityVectors.Hex(section, "serverNonce")));
    }

    /// <summary>
    /// 首个非法尺寸与所有输出别名都在双方向写入前拒绝，合法的另一方向也不得先被改写。
    /// </summary>
    [TestCase(31, 32, 80, 80, TestName = "KeyDerivation_ShortClientNonce")]
    [TestCase(0, 32, 80, 80, TestName = "KeyDerivation_EmptyClientNonce")]
    [TestCase(32, 31, 80, 80, TestName = "KeyDerivation_ShortServerNonce")]
    [TestCase(32, 0, 80, 80, TestName = "KeyDerivation_EmptyServerNonce")]
    [TestCase(32, 32, 79, 80, TestName = "KeyDerivation_ShortOutput")]
    [TestCase(32, 32, 81, 80, TestName = "KeyDerivation_LongOutput")]
    [TestCase(32, 32, 80, 79, TestName = "KeyDerivation_ShortServerOutput")]
    [TestCase(32, 32, 80, 81, TestName = "KeyDerivation_LongServerOutput")]
    public void InvalidDerivationLengthsPreserveBothOutputs(int clientLength, int serverLength, int clientOutputLength, int serverOutputLength)
    {
        var client = Enumerable.Repeat(Guard, clientOutputLength).ToArray();
        var server = Enumerable.Repeat(Guard, serverOutputLength).ToArray();
        Assert.That(() => UaRsaSha256.DeriveKeys(new byte[clientLength], new byte[serverLength], client, server), Throws.ArgumentException);
        Assert.That(client, Is.All.EqualTo(Guard));
        Assert.That(server, Is.All.EqualTo(Guard));
    }

    /// <summary>
    /// 输出互相重叠及覆盖任一 nonce 均不能改变原有工作区。
    /// </summary>
    [Test]
    public void DerivationRejectsAliasedSecretsBeforeWriting()
    {
        var shared = Enumerable.Repeat(Guard, 160).ToArray();
        var other = Enumerable.Repeat(Guard, 80).ToArray();
        Assert.That(() => UaRsaSha256.DeriveKeys(new byte[32], new byte[32], shared.AsSpan(0, 80), shared.AsSpan(79, 80)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.DeriveKeys(shared.AsSpan(0, 32), new byte[32], shared.AsSpan(0, 80), other), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.DeriveKeys(new byte[32], shared.AsSpan(0, 32), other, shared.AsSpan(0, 80)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.DeriveKeys(shared.AsSpan(0, 32), new byte[32], other, shared.AsSpan(0, 80)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.DeriveKeys(new byte[32], shared.AsSpan(0, 32), shared.AsSpan(0, 80), other), Throws.ArgumentException);
        Assert.That(shared, Is.All.EqualTo(Guard));
        Assert.That(other, Is.All.EqualTo(Guard));
    }

    /// <summary>
    /// RFC4231 密钥零扩展到策略长度后 MAC 不变，签名、数据、密钥和长度的每种变化均独立拒绝。
    /// </summary>
    [Test]
    public void SigningMatchesRfc4231AndRejectsChanges()
    {
        using var vectors = SecurityVectors.Read();
        var section = vectors.RootElement.GetProperty("hmac");
        var key = SecurityVectors.Hex(section, "key");
        var data = SecurityVectors.Hex(section, "data");
        var signature = Enumerable.Repeat(Guard, 34).ToArray();
        UaRsaSha256.Sign(key, data, signature.AsSpan(1));
        var expected = SecurityVectors.Hex(section, "signature");
        Assert.That(signature[1..33], Is.EqualTo(expected));
        Assert.That(new[] { signature[0], signature[^1] }, Is.All.EqualTo(Guard));
        Assert.That(UaRsaSha256.Verify(key, data, expected), Is.True);
        signature[1] ^= 1;
        Assert.That(UaRsaSha256.Verify(key, data, signature.AsSpan(1, 32)), Is.False);
        Assert.That(UaRsaSha256.Verify(key, data, expected.AsSpan(0, 31)), Is.False);
        Assert.That(UaRsaSha256.Verify(key, data, new byte[33]), Is.False);
        data[0] ^= 1;
        Assert.That(UaRsaSha256.Verify(key, data, expected), Is.False);
        data[0] ^= 1;
        key[0] ^= 1;
        Assert.That(UaRsaSha256.Verify(key, data, expected), Is.False);
        var signatureBeforeInvalid = signature.ToArray();
        var keyBeforeInvalid = key.ToArray();
        Assert.That(() => UaRsaSha256.Sign(new byte[31], data, signature), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Sign(key, data, signature.AsSpan(0, 31)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Verify(new byte[33], data, expected), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Sign(key, data, key), Throws.ArgumentException);
        var aliasedData = new byte[32];
        Assert.That(() => UaRsaSha256.Sign(key, aliasedData, aliasedData), Throws.ArgumentException);
        Assert.That(signature, Is.EqualTo(signatureBeforeInvalid));
        Assert.That(key, Is.EqualTo(keyBeforeInvalid));
        Assert.That(aliasedData, Is.All.Zero);
    }

    /// <summary>
    /// 四块 NIST 密文逐字节核对，并验证原位解密与尾部保护，不能由往返一致掩盖错误算法或自动填充。
    /// </summary>
    [Test]
    public void CbcMatchesNistVectorsWithInPlaceOwnership()
    {
        using var vectors = SecurityVectors.Read();
        var section = vectors.RootElement.GetProperty("cbc");
        var key = SecurityVectors.Hex(section, "key");
        var iv = SecurityVectors.Hex(section, "iv");
        var data = SecurityVectors.Hex(section, "plaintext");
        var encrypted = Enumerable.Repeat(Guard, 66).ToArray();
        Assert.That(UaRsaSha256.Encrypt(key, iv, data, encrypted.AsSpan(1)), Is.EqualTo(64));
        Assert.That(encrypted[1..65], Is.EqualTo(SecurityVectors.Hex(section, "ciphertext")));
        Assert.That(UaRsaSha256.Decrypt(key, iv, encrypted.AsSpan(1, 64), encrypted.AsSpan(1)), Is.EqualTo(64));
        Assert.That(encrypted[1..65], Is.EqualTo(data));
        Assert.That(UaRsaSha256.Encrypt(key, iv, encrypted.AsSpan(1, 64), encrypted.AsSpan(1)), Is.EqualTo(64));
        Assert.That(encrypted[1..65], Is.EqualTo(SecurityVectors.Hex(section, "ciphertext")));
        Assert.That(new[] { encrypted[0], encrypted[^1] }, Is.All.EqualTo(Guard));
        Assert.That(key, Is.EqualTo(SecurityVectors.Hex(section, "key")));
        Assert.That(iv, Is.EqualTo(SecurityVectors.Hex(section, "iv")));
        Assert.That(UaRsaSha256.Encrypt(key, iv, Array.Empty<byte>(), Array.Empty<byte>()), Is.Zero);
        Assert.That(UaRsaSha256.Decrypt(key, iv, Array.Empty<byte>(), Array.Empty<byte>()), Is.Zero);
    }

    /// <summary>
    /// CBC 的长度和部分别名错误发生在写入之前，不修改输入密钥或目的缓冲。
    /// </summary>
    [Test]
    public void InvalidCbcBuffersAreRejectedBeforeWriting()
    {
        var key = new byte[32];
        var iv = new byte[16];
        var data = new byte[64];
        var output = Enumerable.Repeat(Guard, 96).ToArray();
        Assert.That(() => UaRsaSha256.Encrypt(new byte[31], iv, data, output), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Encrypt(new byte[33], iv, data, output), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Decrypt(key, new byte[15], data, output), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Decrypt(key, new byte[17], data, output), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Encrypt(key, iv, data.AsSpan(0, 63), output), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Decrypt(key, iv, data, output.AsSpan(0, 63)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Encrypt(key, iv, output.AsSpan(0, 64), output.AsSpan(1)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Encrypt(output.AsSpan(0, 32), iv, data, output), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.Decrypt(key, output.AsSpan(0, 16), data, output), Throws.ArgumentException);
        Assert.That(output, Is.All.EqualTo(Guard));
    }

    /// <summary>
    /// 明确的独立边界表检查 UA PaddingSize 全字节布局，包括刚好对齐时仍需整块填充。
    /// </summary>
    [TestCase(0, 16, 15)]
    [TestCase(1, 16, 14)]
    [TestCase(14, 16, 1)]
    [TestCase(15, 16, 0)]
    [TestCase(16, 32, 15)]
    [TestCase(17, 32, 14)]
    [TestCase(31, 32, 0)]
    [TestCase(32, 48, 15)]
    public void UaPaddingUsesProtocolBytesAtEveryBlockBoundary(int dataLength, int paddedLength, byte paddingSize)
    {
        var plaintext = Enumerable.Repeat(Guard, paddedLength + 1).ToArray();
        Assert.That(UaRsaSha256.GetPaddedLength(dataLength), Is.EqualTo(paddedLength));
        Assert.That(UaRsaSha256.WritePadding(plaintext, dataLength), Is.EqualTo(paddedLength));
        Assert.That(plaintext[..dataLength], Is.All.EqualTo(Guard));
        Assert.That(plaintext[dataLength..paddedLength], Is.All.EqualTo(paddingSize));
        Assert.That(plaintext[^1], Is.EqualTo(Guard));
        Assert.That(UaRsaSha256.RemovePadding(plaintext.AsSpan(0, paddedLength)), Is.EqualTo(dataLength));
    }

    /// <summary>
    /// 无效填充每次都返回相同状态；容量、负长度和溢出也不得改写缓冲。
    /// </summary>
    [Test]
    public void PaddingRejectsMalformedLengthsAndEveryPaddingByte()
    {
        var output = Enumerable.Repeat(Guard, 15).ToArray();
        Assert.That(() => UaRsaSha256.WritePadding(output, 0), Throws.ArgumentException);
        Assert.That(output, Is.All.EqualTo(Guard));
        Assert.That(() => UaRsaSha256.GetPaddedLength(-1), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => UaRsaSha256.GetPaddedLength(int.MaxValue), Throws.TypeOf<OverflowException>());
        Assert.That(() => UaRsaSha256.RemovePadding(Array.Empty<byte>()), Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(() => UaRsaSha256.RemovePadding(output), Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        var padded = Enumerable.Repeat((byte)15, 16).ToArray();
        for (var index = 0; index < padded.Length; index++)
        {
            padded[index] ^= 1;
            Assert.That(() => UaRsaSha256.RemovePadding(padded), Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadSecurityChecksFailed));
            padded[index] ^= 1;
        }
        padded[^1] = 16;
        Assert.That(() => UaRsaSha256.RemovePadding(padded), Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadSecurityChecksFailed));
    }

    /// <summary>
    /// 固定 OpenSSL 签名和三块 OAEP 密文验证两个方向，RSA 加密的随机性不参与黄金字节比较。
    /// </summary>
    [Test]
    public void RsaMatchesIndependentSignatureAndThreeBlockCiphertext()
    {
        using var vectors = SecurityVectors.Read();
        var section = vectors.RootElement.GetProperty("rsa");
        using var privateKey = RSA.Create();
        privateKey.ImportFromPem(section.GetProperty("privateKeyPem").GetString()!);
        using var publicKey = RSA.Create();
        publicKey.ImportFromPem(section.GetProperty("publicKeyPem").GetString()!);
        var data = SecurityVectors.Hex(section, "plaintext");
        var signature = Enumerable.Repeat(Guard, 257).ToArray();
        Assert.That(UaRsaSha256.SignAsymmetric(privateKey, data, signature), Is.EqualTo(256));
        Assert.That(signature[..256], Is.EqualTo(SecurityVectors.Hex(section, "signature")));
        Assert.That(signature[^1], Is.EqualTo(Guard));
        Assert.That(UaRsaSha256.VerifyAsymmetric(publicKey, data, signature.AsSpan(0, 256)), Is.True);
        var ciphertext = SecurityVectors.Hex(section, "ciphertext");
        var plaintext = Enumerable.Repeat(Guard, 644).ToArray();
        Assert.That(UaRsaSha256.DecryptAsymmetric(privateKey, ciphertext, plaintext.AsSpan(1, 642)), Is.EqualTo(435));
        Assert.That(plaintext[1..436], Is.EqualTo(data));
        Assert.That(plaintext[436..], Is.All.EqualTo(Guard));
        Assert.That(plaintext[0], Is.EqualTo(Guard));
        var encrypted = new byte[UaRsaSha256.GetEncryptedLength(publicKey, data.Length)];
        Assert.That(UaRsaSha256.EncryptAsymmetric(publicKey, data, encrypted), Is.EqualTo(768));
        var independentlyDecoded = Enumerable.Range(0, 3).SelectMany(index => privateKey.Decrypt(encrypted.AsSpan(index * 256, 256), RSAEncryptionPadding.OaepSHA1)).ToArray();
        Assert.That(independentlyDecoded, Is.EqualTo(data));
        signature[0] ^= 1;
        Assert.That(UaRsaSha256.VerifyAsymmetric(publicKey, data, signature.AsSpan(0, 256)), Is.False);
        Assert.That(UaRsaSha256.VerifyAsymmetric(publicKey, data, signature.AsSpan(0, 255)), Is.False);
        Assert.That(UaRsaSha256.VerifyAsymmetric(publicKey, data, signature), Is.False);
        signature[0] ^= 1;
        data[0] ^= 1;
        Assert.That(UaRsaSha256.VerifyAsymmetric(publicKey, data, signature.AsSpan(0, 256)), Is.False);
    }

    /// <summary>
    /// 第二块 OAEP 失败、非末尾短块及缺失私钥都清除整段工作区，保护字节和借用的密文仍独立。
    /// </summary>
    [TestCase(false, false, TestName = "RsaDecryption_InvalidSecondBlock")]
    [TestCase(true, false, TestName = "RsaDecryption_ShortNonFinalBlock")]
    [TestCase(false, true, TestName = "RsaDecryption_PublicOnlyKey")]
    public void RsaDecryptionFailureErasesTheWholeWorkspace(bool shortBlock, bool publicOnly)
    {
        using var vectors = SecurityVectors.Read();
        var section = vectors.RootElement.GetProperty("rsa");
        using var key = RSA.Create();
        key.ImportFromPem(section.GetProperty(publicOnly ? "publicKeyPem" : "privateKeyPem").GetString()!);
        var ciphertext = SecurityVectors.Hex(section, shortBlock ? "shortNonFinalCiphertext" : "ciphertext");
        if (!shortBlock && !publicOnly)
            ciphertext.AsSpan(256, 256).Clear();
        var snapshot = ciphertext.ToArray();
        var maximum = shortBlock ? 428 : 642;
        var output = Enumerable.Repeat(Guard, maximum + 2).ToArray();
        Assert.That(() => UaRsaSha256.DecryptAsymmetric(key, ciphertext, output.AsSpan(1, maximum)), Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(output[1..^1], Is.All.Zero);
        Assert.That(new[] { output[0], output[^1] }, Is.All.EqualTo(Guard));
        Assert.That(ciphertext, Is.EqualTo(snapshot));
    }

    /// <summary>
    /// OAEP 的最后合法与首个跨块长度由独立表固定，错误容量、截断和别名不触碰输出。
    /// </summary>
    [Test]
    public void RsaBlockBoundariesAndInvalidBuffersPreserveOutput()
    {
        using var vectors = SecurityVectors.Read();
        var section = vectors.RootElement.GetProperty("rsa");
        using var key = RSA.Create();
        key.ImportFromPem(section.GetProperty("privateKeyPem").GetString()!);
        var lengths = new[] { 0, 1, 213, 214, 215, 428, 429 };
        var expected = new[] { 0, 256, 256, 256, 512, 512, 768 };
        Assert.That(lengths.Select(length => UaRsaSha256.GetEncryptedLength(key, length)), Is.EqualTo(expected));
        Assert.That(() => UaRsaSha256.GetEncryptedLength(key, int.MaxValue), Throws.TypeOf<OverflowException>());
        Assert.That(() => UaRsaSha256.GetEncryptedLength(key, -1), Throws.TypeOf<ArgumentOutOfRangeException>());
        var ciphertext = SecurityVectors.Hex(section, "ciphertext");
        var output = Enumerable.Repeat(Guard, 768).ToArray();
        Assert.That(() => UaRsaSha256.DecryptAsymmetric(key, ciphertext.AsSpan(0, 767), output), Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(() => UaRsaSha256.DecryptAsymmetric(key, ciphertext, output.AsSpan(0, 641)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.DecryptAsymmetric(key, output, output), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.EncryptAsymmetric(key, new byte[215], output.AsSpan(0, 511)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.EncryptAsymmetric(key, output.AsSpan(0, 214), output), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.SignAsymmetric(key, new byte[1], output.AsSpan(0, 255)), Throws.ArgumentException);
        Assert.That(() => UaRsaSha256.SignAsymmetric(key, output.AsSpan(0, 1), output), Throws.ArgumentException);
        Assert.That(UaRsaSha256.EncryptAsymmetric(key, Array.Empty<byte>(), output), Is.Zero);
        Assert.That(UaRsaSha256.DecryptAsymmetric(key, Array.Empty<byte>(), output), Is.Zero);
        Assert.That(output, Is.All.EqualTo(Guard));
        using var tooSmall = RSA.Create(1024);
        Assert.That(() => UaRsaSha256.GetEncryptedLength(tooSmall, 1), Throws.ArgumentException);
        using var tooLarge = RSA.Create(4160);
        Assert.That(() => UaRsaSha256.GetEncryptedLength(tooLarge, 1), Throws.ArgumentException);
    }

    /// <summary>
    /// 实际最大策略位数签名与跨块加密执行成功，输出只使用策略规定的 OAEP-SHA1 预算。
    /// </summary>
    [Test]
    public void MaximumRsaKeySizeCanSignAndEncryptAcrossBlocks()
    {
        using var key = RSA.Create(4096);
        var data = Enumerable.Range(0, 471).Select(index => (byte)index).ToArray();
        var encrypted = new byte[1024];
        var decrypted = new byte[940];
        Assert.That(UaRsaSha256.GetEncryptedLength(key, 470), Is.EqualTo(512));
        Assert.That(UaRsaSha256.GetEncryptedLength(key, 471), Is.EqualTo(1024));
        Assert.That(UaRsaSha256.EncryptAsymmetric(key, data, encrypted), Is.EqualTo(1024));
        Assert.That(UaRsaSha256.DecryptAsymmetric(key, encrypted, decrypted), Is.EqualTo(data.Length));
        Assert.That(decrypted[..data.Length], Is.EqualTo(data));
        var signature = new byte[512];
        Assert.That(UaRsaSha256.SignAsymmetric(key, data, signature), Is.EqualTo(512));
        Assert.That(UaRsaSha256.VerifyAsymmetric(key, data, signature), Is.True);
    }

    /// <summary>
    /// 并行调用固定黄金向量，证明内部无跨实例密钥、MAC 或 CBC 缓冲状态泄漏。
    /// </summary>
    [Test]
    public void ConcurrentPrimitiveCallsKeepKeysAndBuffersIndependent()
    {
        Parallel.For(0, 16, _ =>
        {
            using var vectors = SecurityVectors.Read();
            var section = vectors.RootElement.GetProperty("longDerivation");
            var client = new byte[80];
            var server = new byte[80];
            UaRsaSha256.DeriveKeys(SecurityVectors.Hex(section, "clientNonce"), SecurityVectors.Hex(section, "serverNonce"), client, server);
            Assert.That(client, Is.EqualTo(SecurityVectors.Hex(section, "clientKeys")));
            Assert.That(server, Is.EqualTo(SecurityVectors.Hex(section, "serverKeys")));
            var cbc = vectors.RootElement.GetProperty("cbc");
            var encrypted = new byte[64];
            UaRsaSha256.Encrypt(SecurityVectors.Hex(cbc, "key"), SecurityVectors.Hex(cbc, "iv"), SecurityVectors.Hex(cbc, "plaintext"), encrypted);
            Assert.That(encrypted, Is.EqualTo(SecurityVectors.Hex(cbc, "ciphertext")));
        });
    }
}
