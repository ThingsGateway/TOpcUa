using System;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>
/// 证书与完整 CRL 共用的静态签名验证；只接受 SHA256 及以上的 RSA PKCS1 或 ECDSA。
/// </summary>
internal static class UaCertificateSignature
{
    /// <summary>
    /// 解析算法及其完整参数，不通过字符串反射创建密码实现。
    /// </summary>
    internal static string ReadAlgorithm(ReadOnlyMemory<byte> encoded)
    {
        var document = new AsnReader(encoded, AsnEncodingRules.DER);
        var algorithm = document.ReadSequence();
        var oid = algorithm.ReadObjectIdentifier();
        var rsa = oid is UaCertificateOids.RsaSha256 or UaCertificateOids.RsaSha384 or UaCertificateOids.RsaSha512;
        if (!rsa && oid is not (UaCertificateOids.EcdsaSha256 or UaCertificateOids.EcdsaSha384 or UaCertificateOids.EcdsaSha512))
        {
            throw new CryptographicException("The certificate or CRL signature algorithm is unsupported.");
        }
        if (rsa && algorithm.HasData)
        {
            algorithm.ReadNull();
        }
        algorithm.ThrowIfNotEmpty();
        document.ThrowIfNotEmpty();
        return oid;
    }

    /// <summary>
    /// 使用实际签发证书的公钥验证原始认证字节；ECDSA 按 X.509 的 DER 签名格式处理。
    /// </summary>
    internal static bool Verify(X509Certificate2 issuer, ReadOnlySpan<byte> signedData, string algorithm, ReadOnlySpan<byte> signature)
    {
        var hash = algorithm switch
        {
            UaCertificateOids.RsaSha256 or UaCertificateOids.EcdsaSha256 => HashAlgorithmName.SHA256,
            UaCertificateOids.RsaSha384 or UaCertificateOids.EcdsaSha384 => HashAlgorithmName.SHA384,
            UaCertificateOids.RsaSha512 or UaCertificateOids.EcdsaSha512 => HashAlgorithmName.SHA512,
            _ => throw new CryptographicException("The certificate or CRL signature algorithm is unsupported.")
        };
        if (algorithm is UaCertificateOids.RsaSha256 or UaCertificateOids.RsaSha384 or UaCertificateOids.RsaSha512)
        {
            using var key = issuer.GetRSAPublicKey();
            return key != null && key.VerifyData(signedData, signature, hash, RSASignaturePadding.Pkcs1);
        }
        using var elliptic = issuer.GetECDsaPublicKey();
        return elliptic != null && elliptic.VerifyData(signedData, signature, hash, DSASignatureFormat.Rfc3279DerSequence);
    }

    /// <summary>
    /// 显式验证包括信任根在内的每份证书签名，不依赖平台是否省略根的自签检查。
    /// </summary>
    internal static bool VerifyCertificate(X509Certificate2 certificate, X509Certificate2 issuer)
    {
        var document = new AsnReader(certificate.RawDataMemory, AsnEncodingRules.DER);
        var outer = document.ReadSequence();
        document.ThrowIfNotEmpty();
        var signedData = outer.ReadEncodedValue();
        var encodedAlgorithm = outer.ReadEncodedValue();
        var algorithm = ReadAlgorithm(encodedAlgorithm);
        var signature = outer.ReadBitString(out var unused);
        outer.ThrowIfNotEmpty();
        if (unused != 0)
        {
            return false;
        }
        var data = new AsnReader(signedData, AsnEncodingRules.DER).ReadSequence();
        var version = new Asn1Tag(TagClass.ContextSpecific, 0, true);
        if (data.PeekTag().HasSameClassAndValue(version))
        {
            data.ReadEncodedValue();
        }
        data.ReadIntegerBytes();
        return data.ReadEncodedValue().Span.SequenceEqual(encodedAlgorithm.Span)
            && Verify(issuer, signedData.Span, algorithm, signature);
    }
}
