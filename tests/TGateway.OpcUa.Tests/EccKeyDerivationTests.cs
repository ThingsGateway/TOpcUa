using System;
using System.Buffers.Binary;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 以独立有限域倍点和手工RFC5869展开核对ECC派生，不读取待测私钥或以同库往返产生期望。
/// </summary>
public sealed class EccKeyDerivationTests
{
    /// <summary>
    /// 密钥输出前后的固定哨兵用于核对容量拒绝和成功写入的所有权边界。
    /// </summary>
    private const byte Guard = 0xA5;

    /// <summary>
    /// 增强策略的派生IV为96位，L仍以字节计量，Sign和加密模式完全相同。
    /// </summary>
    private const int AeadNonceLength = 12;

    /// <summary>
    /// 原始共享X与前代IKM逐字节异或后参与HKDF，两模式和两方向均使用独立数学预期。
    /// </summary>
    [TestCaseSource(typeof(EccAeadTests), nameof(EccAeadTests.Policies))]
    public void EnhancedRenewalChainsIndependentInputKeyMaterial(string uri, MessageSecurityMode mode, int keyLength)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        if (!policy.IsSupported)
        {
            Assert.That(uri.EndsWith("_ChaChaPoly", StringComparison.Ordinal) && !ChaCha20Poly1305.IsSupported, Is.True);
            Assert.That(Assert.Throws<UaException>(() => new UaEccKeyExchange(policy))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            return;
        }
        var basis = uri[..uri.LastIndexOf('_')];
        var curve = ExplicitCurve(basis);
        var peer = DoublePoint(EncodePoint(curve.G.X!, curve.G.Y!), curve);
        var strong = basis is UaSecurityPolicies.ECC_nistP384 or UaSecurityPolicies.ECC_brainpoolP384r1;
        var hash = strong ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        var length = keyLength + AeadNonceLength;
        foreach (var isClient in new[] { true, false })
        {
            var previous = Array.Empty<byte>();
            for (var generation = 0; generation < 3; generation++)
            {
                using var exchange = new UaEccKeyExchange(policy);
                var local = exchange.PublicKey.ToArray();
                var point = DoublePoint(local, curve);
                var secret = point[..(point.Length / 2)];
                for (var index = 0; index < previous.Length; index++)
                    secret[index] ^= previous[index];
                var clientNonce = isClient ? local : peer;
                var serverNonce = isClient ? peer : local;
                var expectedClient = Hkdf(secret, Context(length, "opcua-client"u8.ToArray(), clientNonce, serverNonce), length, hash);
                var expectedServer = Hkdf(secret, Context(length, "opcua-server"u8.ToArray(), serverNonce, clientNonce), length, hash);
                var client = Enumerable.Repeat(Guard, length).ToArray();
                var server = Enumerable.Repeat(Guard, length).ToArray();
                Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(peer, client, server, isClient, mode,
                    new byte[strong ? 47 : 31]));
                Assert.That(client, Is.All.EqualTo(Guard));
                Assert.That(server, Is.All.EqualTo(Guard));
                var before = previous.ToArray();
                var retained = exchange.DeriveKeys(peer, client, server, isClient, mode, previous);
                Assert.That(retained, Is.EqualTo(secret));
                Assert.That(client, Is.EqualTo(expectedClient));
                Assert.That(server, Is.EqualTo(expectedServer));
                Assert.That(previous, Is.EqualTo(before));
                CryptographicOperations.ZeroMemory(previous);
                previous = retained!;
                CryptographicOperations.ZeroMemory(secret);
                CryptographicOperations.ZeroMemory(expectedClient);
                CryptographicOperations.ZeroMemory(expectedServer);
                CryptographicOperations.ZeroMemory(client);
                CryptographicOperations.ZeroMemory(server);
            }
            CryptographicOperations.ZeroMemory(previous);
        }
    }

    /// <summary>
    /// 所有曲线各验证Sign与加密模式，远端标量固定为2，期望共享X由独立倍点计算。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, MessageSecurityMode.Sign, TestName = "EccHkdf_Nist256_Sign")]
    [TestCase(UaSecurityPolicies.ECC_nistP256, MessageSecurityMode.SignAndEncrypt, TestName = "EccHkdf_Nist256_Encrypt")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, MessageSecurityMode.Sign, TestName = "EccHkdf_Nist384_Sign")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, MessageSecurityMode.SignAndEncrypt, TestName = "EccHkdf_Nist384_Encrypt")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, MessageSecurityMode.Sign, TestName = "EccHkdf_Brainpool256_Sign")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, MessageSecurityMode.SignAndEncrypt, TestName = "EccHkdf_Brainpool256_Encrypt")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, MessageSecurityMode.Sign, TestName = "EccHkdf_Brainpool384_Sign")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, MessageSecurityMode.SignAndEncrypt, TestName = "EccHkdf_Brainpool384_Encrypt")]
    public void EcdhAndBothDirectionalKeysMatchIndependentArithmetic(string uri, MessageSecurityMode mode)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        var curve = ExplicitCurve(uri);
        var peer = DoublePoint(EncodePoint(curve.G.X!, curve.G.Y!), curve);
        var highStrength = uri is UaSecurityPolicies.ECC_nistP384 or UaSecurityPolicies.ECC_brainpoolP384r1;
        var hash = highStrength ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        var expectedLength = mode == MessageSecurityMode.Sign ? highStrength ? 48 : 32 : highStrength ? 96 : 64;
        foreach (var isClient in new[] { true, false })
        {
            using var exchange = new UaEccKeyExchange(policy);
            var local = exchange.PublicKey.ToArray();
            var localBefore = local.ToArray();
            var peerBefore = peer.ToArray();
            var doubled = DoublePoint(local, curve);
            var secret = doubled[..(doubled.Length / 2)];
            var clientNonce = isClient ? local : peer;
            var serverNonce = isClient ? peer : local;
            var expectedClient = Hkdf(secret, Context(expectedLength, "opcua-client"u8.ToArray(), clientNonce, serverNonce), expectedLength, hash);
            var expectedServer = Hkdf(secret, Context(expectedLength, "opcua-server"u8.ToArray(), serverNonce, clientNonce), expectedLength, hash);
            var client = Enumerable.Repeat(Guard, expectedLength + 2).ToArray();
            var server = Enumerable.Repeat(Guard, expectedLength + 2).ToArray();
            exchange.DeriveKeys(peer, client.AsSpan(1, expectedLength), server.AsSpan(1, expectedLength), isClient, mode);
            Assert.That(client[1..^1], Is.EqualTo(expectedClient));
            Assert.That(server[1..^1], Is.EqualTo(expectedServer));
            Assert.That(client[1..^1], Is.Not.EqualTo(server[1..^1]));
            Assert.That(new[] { client[0], client[^1], server[0], server[^1] }, Is.All.EqualTo(Guard));
            Assert.That(peer, Is.EqualTo(peerBefore));
            Assert.That(exchange.PublicKey.ToArray(), Is.EqualTo(localBefore));
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(expectedClient);
            CryptographicOperations.ZeroMemory(expectedServer);
            CryptographicOperations.ZeroMemory(client);
            CryptographicOperations.ZeroMemory(server);
        }
    }

    /// <summary>
    /// 非法点、短长nonce及本地公钥重放必须在输出写入前拒绝，之后相同握手仍能合法派生。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "EccHkdf_Nist256_BadPoints")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccHkdf_Nist384_BadPoints")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, TestName = "EccHkdf_Brainpool256_BadPoints")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, TestName = "EccHkdf_Brainpool384_BadPoints")]
    public void InvalidPublicPointsPreserveOutputsAndAllowLaterValidDerivation(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var exchange = new UaEccKeyExchange(policy);
        var curve = ExplicitCurve(uri);
        var peer = DoublePoint(EncodePoint(curve.G.X!, curve.G.Y!), curve);
        var length = policy.KeyMaterialLength(MessageSecurityMode.SignAndEncrypt);
        var client = Enumerable.Repeat(Guard, length).ToArray();
        var server = Enumerable.Repeat(Guard, length).ToArray();
        foreach (var bad in new[] { peer[..^1], peer.Concat(new byte[] { 0 }).ToArray(), new byte[peer.Length],
            Enumerable.Repeat(byte.MaxValue, peer.Length).ToArray(), exchange.PublicKey.ToArray() })
        {
            var rejected = Assert.Throws<UaException>(() => exchange.DeriveKeys(bad, client, server, true, MessageSecurityMode.SignAndEncrypt));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadNonceInvalid));
            Assert.That(client, Is.All.EqualTo(Guard));
            Assert.That(server, Is.All.EqualTo(Guard));
        }
        exchange.DeriveKeys(peer, client, server, true, MessageSecurityMode.SignAndEncrypt);
        Assert.That(client, Is.Not.All.EqualTo(Guard));
        Assert.That(server, Is.Not.EqualTo(client));
    }

    /// <summary>
    /// 输出短一字节、跨方向重叠或覆盖nonce都拒绝；释放后的迟到派生不能改写调用方缓冲。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "EccHkdf_Nist256_Ownership")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccHkdf_Nist384_Ownership")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, TestName = "EccHkdf_Brainpool256_Ownership")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, TestName = "EccHkdf_Brainpool384_Ownership")]
    public void BufferOwnershipAndDisposalAreCheckedBeforeDerivation(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var exchange = new UaEccKeyExchange(policy);
        var curve = ExplicitCurve(uri);
        var peer = DoublePoint(EncodePoint(curve.G.X!, curve.G.Y!), curve);
        var length = policy.KeyMaterialLength(MessageSecurityMode.SignAndEncrypt);
        var buffer = Enumerable.Repeat(Guard, length * 3).ToArray();
        Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(peer, buffer.AsSpan(0, length - 1), buffer.AsSpan(length, length), true, MessageSecurityMode.SignAndEncrypt));
        Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(peer, buffer.AsSpan(0, length), buffer.AsSpan(1, length), true, MessageSecurityMode.SignAndEncrypt));
        Assert.Throws<ArgumentException>(() => exchange.DeriveKeys(buffer.AsSpan(0, peer.Length), buffer.AsSpan(0, length), buffer.AsSpan(length, length), true, MessageSecurityMode.SignAndEncrypt));
        var rejected = Assert.Throws<UaException>(() => exchange.DeriveKeys(peer, buffer.AsSpan(0, length), buffer.AsSpan(length, length), true, MessageSecurityMode.None));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityModeRejected));
        exchange.Dispose();
        Assert.Throws<ObjectDisposedException>(() => exchange.DeriveKeys(peer, buffer.AsSpan(0, length), buffer.AsSpan(length, length), true, MessageSecurityMode.SignAndEncrypt));
        Assert.That(buffer, Is.All.EqualTo(Guard));
    }

    /// <summary>
    /// 用户封装独立使用opcua-secret及AES和IV长度，双角色结果由固定远端标量2和手工HMAC推导。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "EccSecretHkdf_Nist256")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccSecretHkdf_Nist384")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, TestName = "EccSecretHkdf_Brainpool256")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, TestName = "EccSecretHkdf_Brainpool384")]
    public void SecretKeysMatchIndependentArithmeticInBothRoles(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        var curve = ExplicitCurve(uri);
        var peer = DoublePoint(EncodePoint(curve.G.X!, curve.G.Y!), curve);
        var strong = uri is UaSecurityPolicies.ECC_nistP384 or UaSecurityPolicies.ECC_brainpoolP384r1;
        var length = strong ? 48 : 32;
        foreach (var forDecryption in new[] { false, true })
        {
            using var exchange = new UaEccKeyExchange(policy);
            var local = exchange.PublicKey.ToArray();
            var doubled = DoublePoint(local, curve);
            var secret = doubled[..(doubled.Length / 2)];
            var expected = Hkdf(secret, Context(length, "opcua-secret"u8.ToArray(), forDecryption ? peer : local,
                forDecryption ? local : peer), length, strong ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256);
            var output = Enumerable.Repeat(Guard, length + 2).ToArray();
            exchange.DeriveSecretKey(peer, output.AsSpan(1, length), forDecryption);
            Assert.That(output[1..^1], Is.EqualTo(expected));
            Assert.That(new[] { output[0], output[^1] }, Is.All.EqualTo(Guard));
            Assert.That(exchange.PublicKey.ToArray(), Is.EqualTo(local));
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(expected);
            CryptographicOperations.ZeroMemory(output);
        }
    }

    /// <summary>
    /// 用户封装拒绝错误容量、覆盖公钥、非法点和释放后调用，且失败不能污染独立输出或后继合法派生。
    /// </summary>
    [TestCase(UaSecurityPolicies.ECC_nistP256, TestName = "EccSecretHkdf_Nist256_Ownership")]
    [TestCase(UaSecurityPolicies.ECC_nistP384, TestName = "EccSecretHkdf_Nist384_Ownership")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP256r1, TestName = "EccSecretHkdf_Brainpool256_Ownership")]
    [TestCase(UaSecurityPolicies.ECC_brainpoolP384r1, TestName = "EccSecretHkdf_Brainpool384_Ownership")]
    public void SecretKeyFailuresPreserveCallerBuffersAndExchange(string uri)
    {
        var policy = UaEccSecurityPolicies.Get(uri)!;
        using var exchange = new UaEccKeyExchange(policy);
        using var peer = new UaEccKeyExchange(policy);
        var length = policy.EncryptionKeyLength + policy.InitializationVectorLength;
        var output = Enumerable.Repeat(Guard, length).ToArray();
        Assert.Throws<ArgumentException>(() => exchange.DeriveSecretKey(peer.PublicKey.Span, output.AsSpan(1), false));
        Assert.Throws<ArgumentException>(() => exchange.DeriveSecretKey(peer.PublicKey.Span, new byte[length + 1], false));
        var overlapping = peer.PublicKey.ToArray();
        Assert.Throws<ArgumentException>(() => exchange.DeriveSecretKey(overlapping, overlapping.AsSpan(0, length), false));
        foreach (var invalid in new[] { new byte[policy.NonceLength], peer.PublicKey.ToArray()[..^1], exchange.PublicKey.ToArray() })
        {
            Assert.That(Assert.Throws<UaException>(() => exchange.DeriveSecretKey(invalid, output, false))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadNonceInvalid));
            Assert.That(output, Is.All.EqualTo(Guard));
        }
        exchange.DeriveSecretKey(peer.PublicKey.Span, output, false);
        Assert.That(output, Is.Not.All.EqualTo(Guard));
        Array.Fill(output, Guard);
        exchange.Dispose();
        Assert.Throws<ObjectDisposedException>(() => exchange.DeriveSecretKey(peer.PublicKey.Span, output, false));
        Assert.That(output, Is.All.EqualTo(Guard));
    }

    /// <summary>
    /// 同一握手的并行调用只借用稳定公钥，串行私钥提供程序操作后各调用仍取得独立且一致的方向材料。
    /// </summary>
    [Test]
    public void ConcurrentDerivationKeepsTheExchangeAndOutputOwnershipIndependent()
    {
        var policy = UaEccSecurityPolicies.ECC_nistP256;
        using var exchange = new UaEccKeyExchange(policy);
        using var peer = new UaEccKeyExchange(policy);
        var expectedClient = new byte[64];
        var expectedServer = new byte[64];
        peer.DeriveKeys(exchange.PublicKey.Span, expectedClient, expectedServer, false, MessageSecurityMode.SignAndEncrypt);
        Parallel.For(0, 16, _ =>
        {
            var client = new byte[64];
            var server = new byte[64];
            exchange.DeriveKeys(peer.PublicKey.Span, client, server, true, MessageSecurityMode.SignAndEncrypt);
            Assert.That(client, Is.EqualTo(expectedClient));
            Assert.That(server, Is.EqualTo(expectedServer));
            client[0] ^= 1;
            Assert.That(expectedClient, Is.Not.EqualTo(client));
        });
    }

    /// <summary>
    /// 从独立指定的BCL命名曲线取得公开数学参数，不能从待测策略取摘要或上下文长度作为期望。
    /// </summary>
    private static ECCurve ExplicitCurve(string uri)
    {
        var curve = uri switch
        {
            UaSecurityPolicies.ECC_nistP256 => ECCurve.NamedCurves.nistP256,
            UaSecurityPolicies.ECC_nistP384 => ECCurve.NamedCurves.nistP384,
            UaSecurityPolicies.ECC_brainpoolP256r1 => ECCurve.NamedCurves.brainpoolP256r1,
            UaSecurityPolicies.ECC_brainpoolP384r1 => ECCurve.NamedCurves.brainpoolP384r1,
            _ => throw new ArgumentOutOfRangeException(nameof(uri))
        };
        using var key = ECDiffieHellman.Create(curve);
        return key.ExportExplicitParameters(false).Curve;
    }

    /// <summary>
    /// 仿射Weierstrass倍点公式独立求2P；固定远端标量2的共享秘密等于本地公钥倍点的X。
    /// </summary>
    private static byte[] DoublePoint(byte[] point, ECCurve curve)
    {
        var width = point.Length / 2;
        var x = new BigInteger(point.AsSpan(0, width), true, true);
        var y = new BigInteger(point.AsSpan(width), true, true);
        var prime = new BigInteger(curve.Prime!, true, true);
        var coefficient = new BigInteger(curve.A!, true, true);
        var slope = (3 * x * x + coefficient) * BigInteger.ModPow(2 * y, prime - 2, prime) % prime;
        var doubledX = (slope * slope - 2 * x) % prime;
        if (doubledX.Sign < 0) doubledX += prime;
        var doubledY = (slope * (x - doubledX) - y) % prime;
        if (doubledY.Sign < 0) doubledY += prime;
        var xBytes = doubledX.ToByteArray(true, true);
        var yBytes = doubledY.ToByteArray(true, true);
        var result = new byte[point.Length];
        xBytes.CopyTo(result, width - xBytes.Length);
        yBytes.CopyTo(result, point.Length - yBytes.Length);
        return result;
    }

    /// <summary>
    /// 独立连接公开X、Y坐标，不调用产品nonce格式化函数。
    /// </summary>
    private static byte[] EncodePoint(byte[] x, byte[] y) => x.Concat(y).ToArray();

    /// <summary>
    /// 按规范独立形成带小端L的方向上下文，测试不读取产品方向标签或私有缓存。
    /// </summary>
    private static byte[] Context(int length, byte[] label, byte[] first, byte[] second)
    {
        var prefix = new byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(prefix, checked((ushort)length));
        return prefix.Concat(label).Concat(first).Concat(second).ToArray();
    }

    /// <summary>
    /// 独立实现RFC5869的extract和expand，显式采用上下文作为salt及info，不调用产品或BCL HKDF。
    /// </summary>
    private static byte[] Hkdf(byte[] secret, byte[] context, int length, HashAlgorithmName algorithm)
    {
        using HMAC extract = algorithm == HashAlgorithmName.SHA384 ? new HMACSHA384(context) : new HMACSHA256(context);
        var prk = extract.ComputeHash(secret);
        using HMAC expand = algorithm == HashAlgorithmName.SHA384 ? new HMACSHA384(prk) : new HMACSHA256(prk);
        var output = new byte[length];
        var previous = Array.Empty<byte>();
        byte index = 1;
        var written = 0;
        while (written < length)
        {
            var block = expand.ComputeHash(previous.Concat(context).Append(index++).ToArray());
            var count = Math.Min(block.Length, length - written);
            block.AsSpan(0, count).CopyTo(output.AsSpan(written));
            CryptographicOperations.ZeroMemory(previous);
            previous = block;
            written += count;
        }
        CryptographicOperations.ZeroMemory(prk);
        CryptographicOperations.ZeroMemory(previous);
        return output;
    }
}
