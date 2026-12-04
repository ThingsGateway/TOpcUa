using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// 在真实 JIT 和原生进程内消费生成参数及独立向量，不将原语验收冒充加密通道互操作。
/// </summary>
internal static class SecurityPrimitiveValidation
{
    /// <summary>
    /// 完整核对双方派生、MAC、CBC、UA 填充和独立 RSA 签名/密文，任一差异使宿主非零退出。
    /// </summary>
    internal static void Verify()
    {
        using var vectors = SecurityVectors.Read();
        var derivation = vectors.RootElement.GetProperty("derivation");
        var clientKeys = new byte[UaRsaSha256.KeyMaterialLength];
        var serverKeys = new byte[UaRsaSha256.KeyMaterialLength];
        UaRsaSha256.DeriveKeys(SecurityVectors.Hex(derivation, "clientNonce"), SecurityVectors.Hex(derivation, "serverNonce"), clientKeys, serverKeys);
        Require(clientKeys.AsSpan().SequenceEqual(SecurityVectors.Hex(derivation, "clientKeys"))
            && serverKeys.AsSpan().SequenceEqual(SecurityVectors.Hex(derivation, "serverKeys")), "Independent key derivation mismatch.");
        var longer = vectors.RootElement.GetProperty("longDerivation");
        UaRsaSha256.DeriveKeys(SecurityVectors.Hex(longer, "clientNonce"), SecurityVectors.Hex(longer, "serverNonce"), clientKeys, serverKeys);
        Require(clientKeys.AsSpan().SequenceEqual(SecurityVectors.Hex(longer, "clientKeys"))
            && serverKeys.AsSpan().SequenceEqual(SecurityVectors.Hex(longer, "serverKeys")), "Long nonce key derivation mismatch.");
        var hmac = vectors.RootElement.GetProperty("hmac");
        var signingKey = SecurityVectors.Hex(hmac, "key");
        var data = SecurityVectors.Hex(hmac, "data");
        var signature = new byte[UaBasic256Sha256Parameters.SymmetricSignatureLength];
        UaRsaSha256.Sign(signingKey, data, signature);
        Require(signature.AsSpan().SequenceEqual(SecurityVectors.Hex(hmac, "signature")) && UaRsaSha256.Verify(signingKey, data, signature), "RFC 4231 HMAC mismatch.");
        signature[0] ^= 1;
        Require(!UaRsaSha256.Verify(signingKey, data, signature), "A modified HMAC was accepted.");
        var cbc = vectors.RootElement.GetProperty("cbc");
        var plaintext = SecurityVectors.Hex(cbc, "plaintext");
        var encrypted = new byte[plaintext.Length];
        var key = SecurityVectors.Hex(cbc, "key");
        var iv = SecurityVectors.Hex(cbc, "iv");
        Require(UaRsaSha256.Encrypt(key, iv, plaintext, encrypted) == plaintext.Length
            && encrypted.AsSpan().SequenceEqual(SecurityVectors.Hex(cbc, "ciphertext")), "NIST CBC encryption mismatch.");
        Require(UaRsaSha256.Decrypt(key, iv, encrypted, encrypted) == plaintext.Length
            && encrypted.AsSpan().SequenceEqual(plaintext), "NIST CBC in-place decryption mismatch.");
        var padded = new byte[UaRsaSha256.GetPaddedLength(plaintext.Length)];
        plaintext.CopyTo(padded, 0);
        Require(UaRsaSha256.WritePadding(padded, plaintext.Length) == padded.Length
            && UaRsaSha256.RemovePadding(padded) == plaintext.Length && padded[^1] == 15, "UA padding mismatch.");
        var rsa = vectors.RootElement.GetProperty("rsa");
        using var privateKey = RSA.Create();
        privateKey.ImportFromPem(rsa.GetProperty("privateKeyPem").GetString()!);
        using var publicKey = RSA.Create();
        publicKey.ImportFromPem(rsa.GetProperty("publicKeyPem").GetString()!);
        var rsaData = SecurityVectors.Hex(rsa, "plaintext");
        var rsaSignature = new byte[privateKey.KeySize / 8];
        Require(UaRsaSha256.SignAsymmetric(privateKey, rsaData, rsaSignature) == rsaSignature.Length
            && rsaSignature.AsSpan().SequenceEqual(SecurityVectors.Hex(rsa, "signature"))
            && UaRsaSha256.VerifyAsymmetric(publicKey, rsaData, rsaSignature), "Independent RSA signature mismatch.");
        var rsaPlaintext = new byte[642];
        Require(UaRsaSha256.DecryptAsymmetric(privateKey, SecurityVectors.Hex(rsa, "ciphertext"), rsaPlaintext) == rsaData.Length
            && rsaPlaintext.AsSpan(0, rsaData.Length).SequenceEqual(rsaData), "Independent RSA OAEP decryption mismatch.");
        var invalidCiphertext = SecurityVectors.Hex(rsa, "ciphertext");
        invalidCiphertext.AsSpan(256, 256).Clear();
        try
        {
            UaRsaSha256.DecryptAsymmetric(privateKey, invalidCiphertext, rsaPlaintext);
            throw new InvalidOperationException("Invalid RSA ciphertext was accepted.");
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadSecurityChecksFailed)
        {
            foreach (var value in rsaPlaintext)
                Require(value == 0, "Failed RSA decryption retained plaintext.");
        }
        CryptographicOperations.ZeroMemory(clientKeys);
        CryptographicOperations.ZeroMemory(serverKeys);
        VerifyModernPolicies();
        Console.WriteLine($"PASS: generated Basic256Sha256 parameters and independent primitives; dynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}; dynamicCodeCompiled={RuntimeFeature.IsDynamicCodeCompiled}.");
    }

    /// <summary>
    /// 原生进程实际执行 AES128、64 字节派生与独立 PSS/OAEP-SHA256 输入，算法注册不能仅停留在声明。
    /// </summary>
    private static void VerifyModernPolicies()
    {
        using var vectors = SecurityVectors.ReadRsaPolicies();
        var aes128 = UaRsaSecurityPolicy.Resolve(UaSecurityPolicies.Aes128_Sha256_RsaOaep);
        var derived = vectors.RootElement.GetProperty("derivation");
        var client = new byte[aes128.KeyMaterialLength];
        var server = new byte[aes128.KeyMaterialLength];
        UaRsaSha256.DeriveKeys(SecurityVectors.Hex(derived, "clientNonce"), SecurityVectors.Hex(derived, "serverNonce"), client, server, aes128);
        Require(client.AsSpan().SequenceEqual(SecurityVectors.Hex(derived, "clientKeys"))
            && server.AsSpan().SequenceEqual(SecurityVectors.Hex(derived, "serverKeys")), "Independent AES128 key derivation mismatch.");
        CryptographicOperations.ZeroMemory(client);
        CryptographicOperations.ZeroMemory(server);
        var cbc = vectors.RootElement.GetProperty("cbc");
        var plaintext = SecurityVectors.Hex(cbc, "plaintext");
        var encrypted = new byte[plaintext.Length];
        var key = SecurityVectors.Hex(cbc, "key");
        var iv = SecurityVectors.Hex(cbc, "iv");
        Require(UaRsaSha256.Encrypt(key, iv, plaintext, encrypted, aes128) == plaintext.Length
            && encrypted.AsSpan().SequenceEqual(SecurityVectors.Hex(cbc, "ciphertext")), "NIST AES128 CBC encryption mismatch.");
        Require(UaRsaSha256.Decrypt(key, iv, encrypted, encrypted, aes128) == plaintext.Length
            && encrypted.AsSpan().SequenceEqual(plaintext), "NIST AES128 CBC decryption mismatch.");
        using var basic = SecurityVectors.Read();
        var basicRsa = basic.RootElement.GetProperty("rsa");
        var modernRsa = vectors.RootElement.GetProperty("rsa");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(basicRsa.GetProperty("privateKeyPem").GetString());
        var pss = UaRsaSecurityPolicy.Resolve(UaSecurityPolicies.Aes256_Sha256_RsaPss);
        var data = SecurityVectors.Hex(modernRsa, "plaintext");
        Require(UaRsaSha256.VerifyAsymmetric(rsa, data, SecurityVectors.Hex(modernRsa, "signature"), pss)
            && !UaRsaSha256.VerifyAsymmetric(rsa, data, SecurityVectors.Hex(basicRsa, "signature"), pss), "Independent PSS signature validation mismatch.");
        var decrypted = new byte[570];
        Require(UaRsaSha256.DecryptAsymmetric(rsa, SecurityVectors.Hex(modernRsa, "ciphertext"), decrypted, pss) == data.Length
            && decrypted.AsSpan(0, data.Length).SequenceEqual(data), "Independent OAEP-SHA256 decryption mismatch.");
        Console.WriteLine("PASS: generated AES128/PSS policy plans and independent NIST/OpenSSL primitives.");
    }

    /// <summary>
    /// 所有原生断言使用结构化结果判断，失败继续传播到宿主的非零退出路径。
    /// </summary>
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
