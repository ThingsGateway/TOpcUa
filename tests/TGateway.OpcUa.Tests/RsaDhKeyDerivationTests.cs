using System;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 原生FFDHE与增强HKDF的独立预期测试，覆盖完整384字节IKM、方向、失败恢复及输出所有权。
/// </summary>
public sealed class RsaDhKeyDerivationTests
{
    /// <summary>
    /// 调用方缓冲边界的哨兵，用于证明拒绝及定长写入不触及外部内容。
    /// </summary>
    private const byte Guard = 0xA5;

    /// <summary>
    /// 独立预期采用标准96位AEAD基础nonce，不从产品计划构造期望长度。
    /// </summary>
    private const int AeadNonceLength = 12;

    /// <summary>
    /// 双方向在连续三代异或完整前代IKM后独立展开，改变秘密尾部必须影响派生结果。
    /// </summary>
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, MessageSecurityMode.Sign, 16)]
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, MessageSecurityMode.SignAndEncrypt, 16)]
    [TestCase(UaSecurityPolicies.RSA_DH_ChaChaPoly, MessageSecurityMode.Sign, 32)]
    [TestCase(UaSecurityPolicies.RSA_DH_ChaChaPoly, MessageSecurityMode.SignAndEncrypt, 32)]
    public void FullWidthRenewalAndDirectionalKeysMatchIndependentArithmetic(string uri, MessageSecurityMode mode, int keyLength)
    {
        var policy = UaRsaDhSecurityPolicies.Get(uri)!;
        if (RejectUnavailable(policy)) return;
        var peer = RsaDhTestOracle.PeerPublicKey;
        var length = keyLength + AeadNonceLength;
        foreach (var isClient in new[] { true, false })
        {
            var previous = Array.Empty<byte>();
            try
            {
                for (var generation = 0; generation < 3; generation++)
                {
                    using var exchange = policy.CreateExchange();
                    var local = exchange.PublicKey.ToArray();
                    var secret = RsaDhTestOracle.SharedSecret(local);
                    for (var index = 0; index < previous.Length; index++) secret[index] ^= previous[index];
                    var clientNonce = isClient ? local : peer;
                    var serverNonce = isClient ? peer : local;
                    var expectedClient = RsaDhTestOracle.Derive(secret, "opcua-client"u8, clientNonce, serverNonce, length);
                    var expectedServer = RsaDhTestOracle.Derive(secret, "opcua-server"u8, serverNonce, clientNonce, length);
                    var client = Enumerable.Repeat(Guard, length + 2).ToArray();
                    var server = Enumerable.Repeat(Guard, length + 2).ToArray();
                    var before = previous.ToArray();
                    try
                    {
                        foreach (var wrongLength in new[] { 31, 32, RsaDhTestOracle.PublicKeyLength - 1, RsaDhTestOracle.PublicKeyLength + 1 })
                            Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(peer, client.AsSpan(1, length),
                                server.AsSpan(1, length), isClient, mode, new byte[wrongLength]));
                        Assert.That(client, Is.All.EqualTo(Guard));
                        Assert.That(server, Is.All.EqualTo(Guard));
                        var retained = exchange.DeriveKeys(peer, client.AsSpan(1, length), server.AsSpan(1, length), isClient, mode, previous);
                        Assert.That(retained, Is.EqualTo(secret));
                        Assert.That(retained, Has.Length.EqualTo(RsaDhTestOracle.PublicKeyLength));
                        Assert.That(client[1..^1], Is.EqualTo(expectedClient));
                        Assert.That(server[1..^1], Is.EqualTo(expectedServer));
                        Assert.That(client[1..^1], Is.Not.EqualTo(server[1..^1]));
                        Assert.That(new[] { client[0], client[^1], server[0], server[^1] }, Is.All.EqualTo(Guard));
                        Assert.That(previous, Is.EqualTo(before));
                        Assert.That(exchange.PublicKey.ToArray(), Is.EqualTo(local));
                        var changed = before.Length == 0 ? new byte[RsaDhTestOracle.PublicKeyLength] : before.ToArray();
                        changed[^1] ^= 1;
                        var alternate = exchange.DeriveKeys(peer, client.AsSpan(1, length), server.AsSpan(1, length), isClient, mode, changed);
                        Assert.That(client[1..^1], Is.Not.EqualTo(expectedClient));
                        Assert.That(server[1..^1], Is.Not.EqualTo(expectedServer));
                        CryptographicOperations.ZeroMemory(changed);
                        CryptographicOperations.ZeroMemory(alternate!);
                        CryptographicOperations.ZeroMemory(previous);
                        previous = retained!;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(secret);
                        CryptographicOperations.ZeroMemory(expectedClient);
                        CryptographicOperations.ZeroMemory(expectedServer);
                        CryptographicOperations.ZeroMemory(client);
                        CryptographicOperations.ZeroMemory(server);
                    }
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(previous);
            }
        }
    }

    /// <summary>
    /// 错误公开值、容量、重叠与关闭后的调用都不能改变输出，拒绝后仍能进行正确的同一交换派生。
    /// </summary>
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm)]
    [TestCase(UaSecurityPolicies.RSA_DH_ChaChaPoly)]
    public void InvalidInputsPreserveBuffersAndAllowRecovery(string uri)
    {
        var policy = UaRsaDhSecurityPolicies.Get(uri)!;
        if (RejectUnavailable(policy)) return;
        using var exchange = policy.CreateExchange();
        var peer = RsaDhTestOracle.PeerPublicKey;
        var length = policy.KeyMaterialLength(MessageSecurityMode.SignAndEncrypt);
        var client = Enumerable.Repeat(Guard, length).ToArray();
        var server = Enumerable.Repeat(Guard, length).ToArray();
        var invalid = new[] { BigInteger.Zero, BigInteger.One, RsaDhTestOracle.Prime - 1,
            RsaDhTestOracle.Prime, RsaDhTestOracle.Prime + 1 }.Select(RsaDhTestOracle.Encode)
            .Concat(new[] { peer[..^1], new byte[peer.Length + 1], exchange.PublicKey.ToArray() });
        foreach (var value in invalid)
        {
            Assert.That(Assert.Throws<UaException>(() => exchange.DeriveKeys(value, client, server, true,
                MessageSecurityMode.SignAndEncrypt))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid));
            Assert.That(client, Is.All.EqualTo(Guard));
            Assert.That(server, Is.All.EqualTo(Guard));
        }
        Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(peer, client.AsSpan(1), server, true, MessageSecurityMode.SignAndEncrypt));
        Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(peer, client, client, true, MessageSecurityMode.SignAndEncrypt));
        Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(peer, peer.AsSpan(0, length), server, true, MessageSecurityMode.SignAndEncrypt));
        var previous = Enumerable.Repeat(Guard, RsaDhTestOracle.PublicKeyLength).ToArray();
        Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(peer, previous.AsSpan(previous.Length - length), server,
            true, MessageSecurityMode.SignAndEncrypt, previous));
        Assert.That(previous, Is.All.EqualTo(Guard));
        Assert.That(Assert.Throws<UaException>(() => exchange.DeriveKeys(peer, client, server, true, MessageSecurityMode.None))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSecurityModeRejected));
        var secret = RsaDhTestOracle.SharedSecret(exchange.PublicKey.Span);
        var expected = RsaDhTestOracle.Derive(secret, "opcua-client"u8,
            exchange.PublicKey.Span, peer, length);
        var retained = exchange.DeriveKeys(peer, client, server, true, MessageSecurityMode.SignAndEncrypt);
        Assert.That(client, Is.EqualTo(expected));
        CryptographicOperations.ZeroMemory(retained!);
        Array.Fill(client, Guard);
        Array.Fill(server, Guard);
        exchange.Dispose();
        Assert.Throws<ObjectDisposedException>(() => exchange.DeriveKeys(peer, client, server, true, MessageSecurityMode.SignAndEncrypt));
        Assert.That(client, Is.All.EqualTo(Guard));
        Assert.That(server, Is.All.EqualTo(Guard));
        CryptographicOperations.ZeroMemory(expected);
        CryptographicOperations.ZeroMemory(secret);
    }

    /// <summary>
    /// 密码封装分别验证发送和接收上下文，独立opcua-secret标签不能被通道方向标签代替。
    /// </summary>
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, 16)]
    [TestCase(UaSecurityPolicies.RSA_DH_ChaChaPoly, 32)]
    public void SecretKeysMatchIndependentArithmeticAndOwnership(string uri, int keyLength)
    {
        var policy = UaRsaDhSecurityPolicies.Get(uri)!;
        if (RejectUnavailable(policy)) return;
        foreach (var decrypting in new[] { false, true })
        {
            using var exchange = policy.CreateExchange();
            var local = exchange.PublicKey.ToArray();
            var peer = RsaDhTestOracle.PeerPublicKey;
            var secret = RsaDhTestOracle.SharedSecret(local);
            var length = keyLength + AeadNonceLength;
            var expected = RsaDhTestOracle.Derive(secret, "opcua-secret"u8, decrypting ? peer : local, decrypting ? local : peer, length);
            var output = Enumerable.Repeat(Guard, length + 2).ToArray();
            try
            {
                Assert.Throws<ArgumentException>(() => exchange.DeriveSecretKey(peer, output.AsSpan(1, length - 1), decrypting));
                Assert.Throws<ArgumentException>(() => exchange.DeriveSecretKey(peer, peer.AsSpan(0, length), decrypting));
                Assert.That(Assert.Throws<UaException>(() => exchange.DeriveSecretKey(local, output.AsSpan(1, length), decrypting))!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadNonceInvalid));
                Assert.That(output, Is.All.EqualTo(Guard));
                exchange.DeriveSecretKey(peer, output.AsSpan(1, length), decrypting);
                Assert.That(output[1..^1], Is.EqualTo(expected));
                Assert.That(new[] { output[0], output[^1] }, Is.All.EqualTo(Guard));
                Assert.That(exchange.PublicKey.ToArray(), Is.EqualTo(local));
                Array.Fill(output, Guard);
                exchange.Dispose();
                Assert.Throws<ObjectDisposedException>(() => exchange.DeriveSecretKey(peer, output.AsSpan(1, length), decrypting));
                Assert.That(output, Is.All.EqualTo(Guard));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
                CryptographicOperations.ZeroMemory(expected);
                CryptographicOperations.ZeroMemory(output);
            }
        }
    }

    /// <summary>
    /// 能力缺失时验证准确拒绝而非跳过；Windows与Linux必须具有已实现的原生DH提供程序。
    /// </summary>
    private static bool RejectUnavailable(UaRsaDhSecurityPolicy policy)
    {
        if (policy.IsSupported) return false;
        Assert.That(!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()
            || policy.UsesChaCha && !ChaCha20Poly1305.IsSupported || !AesGcm.IsSupported, Is.True);
        Assert.That(Assert.Throws<UaException>(() => policy.CreateExchange())!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        return true;
    }
}
