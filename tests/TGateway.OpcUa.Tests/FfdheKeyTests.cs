using System;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 独立公开有限域算术验证原生DH交换；不导出私钥，也不以双方同库往返代替预期共享秘密。
/// </summary>
public sealed class FfdheKeyTests
{
    /// <summary>
    /// 已知远端指数二的公钥为四，共享秘密等于本地公钥平方，能检测大小端、原始输出和错误域。
    /// </summary>
    [Test]
    public void NativeAgreementMatchesIndependentPublicArithmeticAndKeepsOwnership()
    {
        using var key = CreateKey();
        var publicKey = key.PublicKey.ToArray();
        var remote = RsaDhTestOracle.PeerPublicKey;
        var before = remote.ToArray();
        var expected = RsaDhTestOracle.SharedSecret(publicKey);
        var actual = key.Agree(remote);
        try
        {
            Assert.That(actual, Has.Length.EqualTo(RsaDhTestOracle.PublicKeyLength));
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(remote, Is.EqualTo(before));
            Assert.That(key.PublicKey.ToArray(), Is.EqualTo(publicKey));
            Assert.That(actual, Is.Not.EqualTo(publicKey));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    /// <summary>
    /// 零、一和模数邻界以及反射公钥都必须在原生派生前拒绝；拒绝后仍能正常使用并在关闭后停止派生。
    /// </summary>
    [Test]
    public void InvalidPeersCannotConsumeKeyAndDisposedExchangeCannotAgree()
    {
        using var key = CreateKey();
        var local = key.PublicKey.ToArray();
        var prime = RsaDhTestOracle.Prime;
        foreach (var value in new[] { BigInteger.Zero, BigInteger.One, prime - 1, prime, prime + 1 })
        {
            var bytes = new byte[RsaDhTestOracle.PublicKeyLength];
            var encoded = value.ToByteArray(isUnsigned: true, isBigEndian: true);
            encoded.CopyTo(bytes, bytes.Length - encoded.Length);
            Assert.That(Assert.Throws<UaException>(() => key.Agree(bytes))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid));
        }
        foreach (var bytes in new[] { local, local[..^1], new byte[local.Length + 1] })
            Assert.That(Assert.Throws<UaException>(() => key.Agree(bytes))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid));
        var remote = RsaDhTestOracle.PeerPublicKey;
        var first = key.Agree(remote);
        var second = key.Agree(remote);
        try
        {
            Assert.That(first, Is.EqualTo(second));
            Assert.That(ReferenceEquals(first, second), Is.False);
            Assert.That(key.PublicKey.ToArray(), Is.EqualTo(local));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(first);
            CryptographicOperations.ZeroMemory(second);
        }
        key.Dispose();
        Assert.Throws<ObjectDisposedException>(() => key.Agree(remote));
        Assert.That(remote[^1], Is.EqualTo(4));
    }

    /// <summary>
    /// 同一个私钥的并发派生必须串行借用原生句柄，各结果仍由各调用独立拥有。
    /// </summary>
    [Test]
    public void ConcurrentAgreementsKeepIndependentResults()
    {
        using var key = CreateKey();
        var remote = RsaDhTestOracle.PeerPublicKey;
        var expected = key.Agree(remote);
        try
        {
            Parallel.For(0, 8, _ =>
            {
                var actual = key.Agree(remote);
                try
                {
                    Assert.That(actual, Is.EqualTo(expected));
                    actual[0] ^= 1;
                    Assert.That(actual, Is.Not.EqualTo(expected));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(actual);
                }
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    /// <summary>
    /// 独立公开算术选择共享值含前导零的对端，原生结果不能被变长输出或相反字节序截断。
    /// </summary>
    [Test]
    public void RawAgreementPreservesLeadingZeroBytes()
    {
        using var key = CreateKey();
        var local = new BigInteger(key.PublicKey.Span, isUnsigned: true, isBigEndian: true);
        var secret = local;
        var peer = new BigInteger(2);
        const int maximumPublicSteps = 65536;
        var steps = 0;
        do
        {
            peer = peer * 2 % RsaDhTestOracle.Prime;
            secret = secret * local % RsaDhTestOracle.Prime;
            steps++;
        }
        while (secret.GetByteCount(isUnsigned: true) >= RsaDhTestOracle.PublicKeyLength && steps < maximumPublicSteps);
        Assert.That(steps, Is.LessThan(maximumPublicSteps), "No bounded public exponent produced the leading-zero partition.");
        var expected = RsaDhTestOracle.Encode(secret);
        var actual = key.Agree(RsaDhTestOracle.Encode(peer));
        try
        {
            Assert.That(expected[0], Is.Zero);
            Assert.That(actual, Has.Length.EqualTo(RsaDhTestOracle.PublicKeyLength));
            Assert.That(actual, Is.EqualTo(expected));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    /// <summary>
    /// 直接测试实际平台原生提供程序，不能把本应支持的Windows或Linux误判为拒绝路径通过。
    /// </summary>
    private static IUaFfdheKey CreateKey()
    {
        if (OperatingSystem.IsWindows()) return new UaWindowsDhKey();
        if (OperatingSystem.IsLinux()) return new UaOpenSslDhKey();
        throw new PlatformNotSupportedException("Native FFDHE tests require Windows CNG or Linux OpenSSL 3.");
    }
}
