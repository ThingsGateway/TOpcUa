using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>
/// 拥有线上拼接 DER 证书链及其临时句柄；只解析身份，不授予任何信任。
/// </summary>
internal sealed class UaCertificateChain : IDisposable
{
    /// <summary>
    /// 线上身份链的层数预算包含应用叶，不能通过附加未使用证书绕过。
    /// </summary>
    internal const int MaximumCertificates = 16;

    /// <summary>
    /// 每份证书保持与独立验证器相同的编码上限。
    /// </summary>
    internal const int MaximumCertificateLength = 64 * 1024;

    /// <summary>
    /// 拼接身份总字节预算在复制和加载原生句柄之前核对。
    /// </summary>
    internal const int MaximumEncodedLength = MaximumCertificates * MaximumCertificateLength;

    /// <summary>
    /// 按叶到根排列的独占证书句柄，不将可修改数组暴露给使用者。
    /// </summary>
    private readonly X509Certificate2[] _certificates;

    /// <summary>
    /// 已消费的完整线上身份快照，用于将后续 OPN 绑定到同一发送者链。
    /// </summary>
    internal ReadOnlyMemory<byte> Encoded { get; }

    /// <summary>
    /// 第一份应用叶身份，所有权属于当前链实例。
    /// </summary>
    internal X509Certificate2 Certificate => _certificates[0];

    /// <summary>
    /// 仅用于当前验证建链的附带签发者，不隐含加入信任集合。
    /// </summary>
    internal ReadOnlySpan<X509Certificate2> Issuers => _certificates.AsSpan(1);

    /// <summary>
    /// 只接收已经完整解析的身份与独占句柄，解析失败不会发布半份对象。
    /// </summary>
    private UaCertificateChain(byte[] encoded, X509Certificate2[] certificates)
    {
        Encoded = encoded;
        _certificates = certificates;
    }

    /// <summary>
    /// 严格消费整个拼接 DER，拒绝缺叶、重复、错序、非证书尾部和超过预算的输入。
    /// </summary>
    internal static UaCertificateChain Read(ReadOnlyMemory<byte> encoded)
    {
        if (encoded.IsEmpty || encoded.Length > MaximumEncodedLength)
        {
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate chain exceeds its encoding limits.");
        }
        var certificates = new List<X509Certificate2>();
        try
        {
            var snapshot = encoded.ToArray();
            var reader = new AsnReader(snapshot, AsnEncodingRules.DER);
            while (reader.HasData)
            {
                if (certificates.Count == MaximumCertificates || !reader.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence))
                {
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate chain has invalid or excessive members.");
                }
                var data = reader.ReadEncodedValue();
                if (data.Length > MaximumCertificateLength)
                {
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "An application certificate exceeds its encoding limit.");
                }
                foreach (var previous in certificates)
                {
                    if (previous.RawDataMemory.Span.SequenceEqual(data.Span))
                    {
                        throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate chain contains duplicate members.");
                    }
                }
                var certificate = X509CertificateLoader.LoadCertificate(data.Span);
                certificates.Add(certificate);
                if (!certificate.RawDataMemory.Span.SequenceEqual(data.Span))
                {
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "An application certificate was not consumed exactly.");
                }
                if (certificates.Count > 1
                    && !certificates[^2].IssuerName.RawData.AsSpan().SequenceEqual(certificate.SubjectName.RawData))
                {
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate chain is not ordered from leaf to issuer.");
                }
            }
            return new UaCertificateChain(snapshot, certificates.ToArray());
        }
        catch (Exception exception)
        {
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }
            if (exception is AsnContentException or CryptographicException)
            {
                throw new UaException(UaStatusCodes.BadCertificateInvalid, "The encoded application certificate chain is invalid.", exception);
            }
            throw;
        }
    }

    /// <summary>
    /// 初始 OPN 尚无应用描述，必须从叶 SAN 提取唯一绝对 URI，后续会话再次核对相同身份。
    /// </summary>
    internal string ReadApplicationUri()
    {
        try
        {
            var extension = Certificate.Extensions[UaCertificateOids.SubjectAlternativeName]
                ?? throw new UaException(UaStatusCodes.BadCertificateUriInvalid, "The application certificate has no SAN URI.");
            var reader = new AsnReader(extension.RawData, AsnEncodingRules.DER);
            var names = reader.ReadSequence();
            reader.ThrowIfNotEmpty();
            string? applicationUri = null;
            var uriTag = new Asn1Tag(TagClass.ContextSpecific, 6);
            while (names.HasData)
            {
                if (!names.PeekTag().HasSameClassAndValue(uriTag))
                {
                    names.ReadEncodedValue();
                    continue;
                }
                var value = names.ReadCharacterString(UniversalTagNumber.IA5String, uriTag);
                if (applicationUri != null || string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out _))
                {
                    throw new UaException(UaStatusCodes.BadCertificateUriInvalid, "The application certificate must identify exactly one absolute SAN URI.");
                }
                applicationUri = value;
            }
            return applicationUri ?? throw new UaException(UaStatusCodes.BadCertificateUriInvalid, "The application certificate has no SAN URI.");
        }
        catch (AsnContentException exception)
        {
            throw new UaException(UaStatusCodes.BadCertificateUriInvalid, "The application certificate SAN is invalid.", exception);
        }
    }

    /// <summary>
    /// 释放当前解析拥有的所有句柄，不影响原始证书对象或验证器信任快照。
    /// </summary>
    public void Dispose()
    {
        foreach (var certificate in _certificates)
        {
            certificate.Dispose();
        }
    }
}
