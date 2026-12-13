using System;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace TOpcUa;

/// <summary>为PKCS10重建独立私钥，将调用方Nonce与服务器密码随机源共同纳入私钥材料。</summary>
internal static class UaCertificateKeyGenerator
{
    /// <summary>RSA固定公共指数及MillerRabin轮数，每个合数误判概率最多为四的负六十四次方。</summary>
    private const int PublicExponent = 65537, PrimalityRounds = 64;
    /// <summary>每份候选独立使用服务器随机种子，调用方Nonce不能控制或取代服务器熵。</summary>
    private const int ServerEntropyBytes = 48;
    /// <summary>候选最高两位及最低奇数位保证RSA模数的实际位数，避免生成降位数私钥。</summary>
    private const byte PrimeHighBits = 192, OddBit = 1;
    /// <summary>小素数预筛避免对显然合数执行大整数模幂，表不包含二因为候选始终为奇数。</summary>
    private static readonly int[] SmallPrimes = { 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37, 41, 43, 47 };

    /// <summary>密钥类别和尺寸沿用现有应用证书，不允许通过CSR改变组支持的算法。</summary>
    internal static AsymmetricAlgorithm Create(X509Certificate2 current, ReadOnlySpan<byte> nonce, CancellationToken token)
    {
        using var rsa = current.GetRSAPublicKey();
        if (rsa != null) return CreateRsa(rsa.KeySize, nonce, token);
        using var ecc = current.GetECDsaPublicKey() ?? throw new UaException(UaStatusCodes.BadNotSupported, "The certificate key cannot be regenerated.");
        var curve = ecc.ExportParameters(false).Curve;
        var order = ecc.ExportExplicitParameters(false).Curve.Order ?? throw new CryptographicException("The elliptic curve order is unavailable.");
        var scalar = new byte[order.Length];
        try
        {
            do { token.ThrowIfCancellationRequested(); Fill(scalar, nonce, "OPC UA PKCS10 EC scalar"u8); }
            while (IsZero(scalar) || scalar.AsSpan().SequenceCompareTo(order) >= 0);
            return ECDsa.Create(new ECParameters { Curve = curve, D = scalar });
        }
        finally { CryptographicOperations.ZeroMemory(scalar); }
    }

    /// <summary>RSA素因子来自混合Nonce的候选，计算完整CRT参数后交由平台私钥句柄接管。</summary>
    private static RSA CreateRsa(int bits, ReadOnlySpan<byte> nonce, CancellationToken token)
    {
        var halfBytes = bits / 16; var p = Prime(halfBytes, nonce, token); BigInteger q;
        do { q = Prime(halfBytes, nonce, token); }
        while (p == q || BigInteger.Abs(p - q).GetBitLength() < bits / 2 - 100);
        if (p < q) (p, q) = (q, p);
        var modulus = p * q; var d = Inverse(PublicExponent, (p - 1) * (q - 1));
        var parameters = new RSAParameters
        {
            Modulus = Bytes(modulus, halfBytes * 2),
            Exponent = Bytes(PublicExponent, 3),
            D = Bytes(d, halfBytes * 2),
            P = Bytes(p, halfBytes),
            Q = Bytes(q, halfBytes),
            DP = Bytes(d % (p - 1), halfBytes),
            DQ = Bytes(d % (q - 1), halfBytes),
            InverseQ = Bytes(Inverse(q, p), halfBytes)
        };
        try { token.ThrowIfCancellationRequested(); return RSA.Create(parameters); }
        finally
        {
            CryptographicOperations.ZeroMemory(parameters.D); CryptographicOperations.ZeroMemory(parameters.P); CryptographicOperations.ZeroMemory(parameters.Q);
            CryptographicOperations.ZeroMemory(parameters.DP); CryptographicOperations.ZeroMemory(parameters.DQ); CryptographicOperations.ZeroMemory(parameters.InverseQ);
        }
    }

    /// <summary>每个候选重新混合独立服务器熵和Nonce；循环响应取消，不复用其它CSR的随机状态。</summary>
    private static BigInteger Prime(int length, ReadOnlySpan<byte> nonce, CancellationToken token)
    {
        var bytes = new byte[length];
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested(); Fill(bytes, nonce, "OPC UA PKCS10 RSA prime"u8); bytes[0] |= PrimeHighBits; bytes[^1] |= OddBit;
                var candidate = new BigInteger(bytes, true, true);
                if ((candidate - 1) % PublicExponent != 0 && ProbablePrime(candidate, bytes, token)) return candidate;
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>独立均匀随机底数执行强伪素数检测，先预筛小因子并在每轮响应取消。</summary>
    private static bool ProbablePrime(BigInteger candidate, Span<byte> random, CancellationToken token)
    {
        foreach (var prime in SmallPrimes) if (candidate % prime == 0) return false;
        var odd = candidate - 1; var shifts = 0;
        while (odd.IsEven) { odd >>= 1; shifts++; }
        for (var round = 0; round < PrimalityRounds; round++)
        {
            token.ThrowIfCancellationRequested(); BigInteger basis;
            do { RandomNumberGenerator.Fill(random); basis = new BigInteger(random, true, true); } while (basis < 2 || basis > candidate - 2);
            var power = BigInteger.ModPow(basis, odd, candidate);
            if (power == 1 || power == candidate - 1) continue;
            var witness = true;
            for (var index = 1; index < shifts; index++)
            {
                power = power * power % candidate;
                if (power == candidate - 1) { witness = false; break; }
            }
            if (witness) return false;
        }
        return true;
    }

    /// <summary>HKDF同时绑定服务器秘密和额外Nonce，使用完成即清理栈种子。</summary>
    private static void Fill(Span<byte> target, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> purpose)
    {
        Span<byte> seed = stackalloc byte[ServerEntropyBytes]; RandomNumberGenerator.Fill(seed);
        try { HKDF.DeriveKey(HashAlgorithmName.SHA256, seed, target, nonce, purpose); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>扩展欧几里得算法计算正模逆，用于RSA私有指数和CRT逆元。</summary>
    private static BigInteger Inverse(BigInteger value, BigInteger modulus)
    {
        var old = modulus; var next = value; var coefficient = BigInteger.Zero; var successor = BigInteger.One;
        while (!next.IsZero)
        {
            var quotient = old / next; (old, next) = (next, old - quotient * next);
            (coefficient, successor) = (successor, coefficient - quotient * successor);
        }
        if (old != BigInteger.One) throw new CryptographicException("The generated RSA parameters have no modular inverse.");
        return coefficient.Sign < 0 ? coefficient + modulus : coefficient;
    }

    /// <summary>导入参数保持标准大端定宽，CRT前导零不能因大整数最短编码丢失。</summary>
    private static byte[] Bytes(BigInteger value, int length)
    {
        var result = new byte[length]; var encoded = value.ToByteArray(true, true);
        try { encoded.CopyTo(result, length - encoded.Length); return result; }
        finally { CryptographicOperations.ZeroMemory(encoded); }
    }

    /// <summary>零标量不能成为EC私钥，不把全零HKDF结果当作默认密钥导入。</summary>
    private static bool IsZero(ReadOnlySpan<byte> value)
    {
        foreach (var item in value) if (item != 0) return false;
        return true;
    }
}
