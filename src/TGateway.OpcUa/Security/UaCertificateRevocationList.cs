using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>
/// 不可变的离线完整 CRL；解析一次，使用前仍验证真实签发者、签名和当前时间。
/// </summary>
internal sealed class UaCertificateRevocationList
{
    /// <summary>同一独占原文供验证和信任目录导出复用，调用方不得修改底层存储。</summary>
    internal ReadOnlyMemory<byte> Encoded { get; }
    /// <summary>
    /// 单个配置列表的最大 DER 字节数，限制签名检查前的内存规模。
    /// </summary>
    internal const int MaximumEncodedLength = 4 * 1024 * 1024;

    /// <summary>
    /// 单个完整列表最多保存的撤销条目，重复序列号同样计入解析预算。
    /// </summary>
    private const int MaximumEntries = 100000;

    /// <summary>
    /// CRL v2 的 ASN.1 版本值，比显示版本号少一。
    /// </summary>
    private const int VersionTwo = 1;

    /// <summary>
    /// ASN.1 INTEGER 最高位为符号位，序列号不得编码为负整数。
    /// </summary>
    private const byte IntegerSignMask = 128;

    /// <summary>
    /// CRL 扩展的显式上下文标签。
    /// </summary>
    private static readonly Asn1Tag ExtensionsTag = new(TagClass.ContextSpecific, 0, true);

    /// <summary>
    /// AKI 中原始密钥标识的隐式上下文标签。
    /// </summary>
    private static readonly Asn1Tag KeyIdentifierTag = new(TagClass.ContextSpecific, 0);

    /// <summary>
    /// AKI 中签发者 GeneralNames 与证书序列号的隐式标签，必须成对提供。
    /// </summary>
    private static readonly Asn1Tag AuthorityIssuerTag = new(TagClass.ContextSpecific, 1, true);

    /// <summary>
    /// AKI 的签发证书序列号为正整数，不能与 CRL 条目序列号混淆。
    /// </summary>
    private static readonly Asn1Tag AuthoritySerialTag = new(TagClass.ContextSpecific, 2);

    /// <summary>
    /// 签名覆盖的原始 TBSCertList 字节，不重编码以免改变认证范围。
    /// </summary>
    private readonly ReadOnlyMemory<byte> _signedData;

    /// <summary>
    /// 从原始 BIT STRING 取得的完整签名，无尾部未用位。
    /// </summary>
    private readonly byte[] _signature;

    /// <summary>
    /// 经过白名单验证的签名算法，运行时不创建反射算法工厂。
    /// </summary>
    private readonly string _algorithm;

    /// <summary>
    /// 完整 CRL 的签发者名称，必须匹配实际链中的签发证书。
    /// </summary>
    private readonly ReadOnlyMemory<byte> _issuer;

    /// <summary>
    /// 可选 AKI 身份，密钥标识与签发证书名称/序列号均参与认证。
    /// </summary>
    private readonly X509AuthorityKeyIdentifierExtension? _authorityKeyIdentifier;

    /// <summary>
    /// 归一化的正整数序列号集合，查询不再次遍历全部撤销条目。
    /// </summary>
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);

    /// <summary>
    /// 当前完整列表的签发时刻，不能使用尚未生效的列表。
    /// </summary>
    internal DateTimeOffset ThisUpdate { get; }

    /// <summary>
    /// 下次更新时间为严格截止时刻，到达该时刻后撤销状态未知。
    /// </summary>
    internal DateTimeOffset NextUpdate { get; }

    /// <summary>
    /// 完整列表编号；同签发者优先使用编号更高的有效列表。
    /// </summary>
    internal BigInteger Number { get; }

    /// <summary>
    /// 复制配置字节并严格解析 DER，未知关键扩展和不能代表完整状态的列表立即拒绝。
    /// </summary>
    internal UaCertificateRevocationList(ReadOnlyMemory<byte> encoded)
    {
        if (encoded.IsEmpty || encoded.Length > MaximumEncodedLength)
        {
            throw new ArgumentException("The complete CRL exceeds the configured encoding limit.", nameof(encoded));
        }
        Encoded = encoded.ToArray();
        var document = new AsnReader(Encoded, AsnEncodingRules.DER);
        var outer = document.ReadSequence();
        document.ThrowIfNotEmpty();
        _signedData = outer.ReadEncodedValue();
        var algorithm = outer.ReadEncodedValue();
        _algorithm = UaCertificateSignature.ReadAlgorithm(algorithm);
        _signature = outer.ReadBitString(out var unused);
        outer.ThrowIfNotEmpty();
        if (unused != 0 || _signature.Length == 0)
        {
            throw new CryptographicException("The CRL signature bit string is invalid.");
        }
        var signed = new AsnReader(_signedData, AsnEncodingRules.DER);
        var content = signed.ReadSequence();
        signed.ThrowIfNotEmpty();
        var version = BigInteger.Zero;
        if (content.PeekTag().HasSameClassAndValue(Asn1Tag.Integer))
        {
            version = content.ReadInteger();
            if (version != VersionTwo)
            {
                throw new CryptographicException("The CRL version is unsupported.");
            }
        }
        if (!content.ReadEncodedValue().Span.SequenceEqual(algorithm.Span))
        {
            throw new CryptographicException("The CRL signature algorithm identifiers differ.");
        }
        _issuer = content.ReadEncodedValue();
        _ = new X500DistinguishedName(_issuer.Span);
        ThisUpdate = ReadTime(content);
        NextUpdate = ReadTime(content);
        if (NextUpdate <= ThisUpdate)
        {
            throw new CryptographicException("The complete CRL has no valid update interval.");
        }
        if (content.HasData && content.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence))
        {
            ReadEntries(content.ReadSequence(), version == VersionTwo);
        }
        if (content.HasData)
        {
            if (version != VersionTwo)
            {
                throw new CryptographicException("CRL extensions require version two.");
            }
            var wrapper = content.ReadSequence(ExtensionsTag);
            var extensions = wrapper.ReadSequence();
            wrapper.ThrowIfNotEmpty();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (extensions.HasData)
            {
                var extension = ReadExtension(extensions, seen);
                switch (extension.Oid)
                {
                    case UaCertificateOids.CrlNumber:
                        var number = new AsnReader(extension.Value, AsnEncodingRules.DER);
                        Number = number.ReadInteger();
                        number.ThrowIfNotEmpty();
                        if (Number.Sign < 0)
                        {
                            throw new CryptographicException("The CRL number is negative.");
                        }
                        break;
                    case UaCertificateOids.AuthorityKeyIdentifier:
                        var identifier = new AsnReader(extension.Value, AsnEncodingRules.DER);
                        var fields = identifier.ReadSequence();
                        identifier.ThrowIfNotEmpty();
                        if (fields.HasData && fields.PeekTag().HasSameClassAndValue(KeyIdentifierTag))
                        {
                            if (fields.ReadOctetString(KeyIdentifierTag).Length == 0)
                            {
                                throw new CryptographicException("The CRL authority key identifier is empty.");
                            }
                        }
                        if (fields.HasData && fields.PeekTag().HasSameClassAndValue(AuthorityIssuerTag))
                        {
                            var names = fields.ReadSequence(AuthorityIssuerTag);
                            if (!names.HasData)
                            {
                                throw new CryptographicException("The CRL authority issuer is empty.");
                            }
                            while (names.HasData)
                            {
                                names.ReadEncodedValue();
                            }
                            if (fields.ReadInteger(AuthoritySerialTag).Sign <= 0)
                            {
                                throw new CryptographicException("The CRL authority serial number is invalid.");
                            }
                        }
                        fields.ThrowIfNotEmpty();
                        _authorityKeyIdentifier = new X509AuthorityKeyIdentifierExtension(extension.Value.Span);
                        break;
                    case UaCertificateOids.DeltaCrlIndicator:
                    case UaCertificateOids.IssuingDistributionPoint:
                        throw new CryptographicException("Delta, indirect and scoped CRLs are unsupported.");
                    default:
                        if (extension.Critical)
                        {
                            throw new CryptographicException("The CRL contains an unknown critical extension.");
                        }
                        break;
                }
            }
        }
        content.ThrowIfNotEmpty();
    }

    /// <summary>
    /// 读取有界撤销条目，拒绝负序列号、重复条目、间接签发者及增量列表移除语义。
    /// </summary>
    private void ReadEntries(AsnReader entries, bool versionTwo)
    {
        var count = 0;
        while (entries.HasData)
        {
            if (++count > MaximumEntries)
            {
                throw new CryptographicException("The CRL entry limit was exceeded.");
            }
            var entry = entries.ReadSequence();
            var serial = entry.ReadIntegerBytes().Span;
            if (serial.IsEmpty || (serial[0] & IntegerSignMask) != 0 || !_revoked.Add(NormalizeSerial(serial)))
            {
                throw new CryptographicException("The CRL contains an invalid or duplicate serial number.");
            }
            if (ReadTime(entry) > ThisUpdate)
            {
                throw new CryptographicException("A CRL entry has a future revocation time.");
            }
            if (entry.HasData)
            {
                if (!versionTwo)
                {
                    throw new CryptographicException("CRL entry extensions require version two.");
                }
                var extensions = entry.ReadSequence();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (extensions.HasData)
                {
                    var extension = ReadExtension(extensions, seen);
                    if (extension.Oid == UaCertificateOids.CrlReason)
                    {
                        var reason = new AsnReader(extension.Value, AsnEncodingRules.DER);
                        var value = reason.ReadEnumeratedValue<X509RevocationReason>();
                        reason.ThrowIfNotEmpty();
                        if (!Enum.IsDefined(value) || value == X509RevocationReason.RemoveFromCrl)
                        {
                            throw new CryptographicException("The complete CRL contains an unsupported revocation reason.");
                        }
                    }
                    else if (extension.Critical || extension.Oid == UaCertificateOids.CertificateIssuer)
                    {
                        throw new CryptographicException("The CRL entry contains an unsupported critical or indirect extension.");
                    }
                }
            }
            entry.ThrowIfNotEmpty();
        }
    }

    /// <summary>
    /// 扩展只能出现一次；DER 布尔和 OCTET STRING 必须完整消费。
    /// </summary>
    private static UaCrlExtension ReadExtension(AsnReader reader, HashSet<string> seen)
    {
        var extension = reader.ReadSequence();
        var oid = extension.ReadObjectIdentifier();
        if (!seen.Add(oid))
        {
            throw new CryptographicException("The CRL contains duplicate extensions.");
        }
        var critical = extension.HasData && extension.PeekTag().HasSameClassAndValue(Asn1Tag.Boolean) && extension.ReadBoolean();
        var value = extension.ReadOctetString();
        extension.ThrowIfNotEmpty();
        return new UaCrlExtension(oid, critical, value);
    }

    /// <summary>
    /// 支持 X.509 两种时间标签，禁止把其它类型或缺失 nextUpdate 解释为无限有效。
    /// </summary>
    private static DateTimeOffset ReadTime(AsnReader reader)
    {
        return reader.PeekTag().HasSameClassAndValue(Asn1Tag.UtcTime) ? reader.ReadUtcTime() : reader.ReadGeneralizedTime();
    }

    /// <summary>
    /// 验证当前链签发者与完整列表认证；无效列表不提供任何未撤销证明。
    /// </summary>
    internal bool AuthenticatesIssuer(X509Certificate2 issuer)
    {
        if (!_issuer.Span.SequenceEqual(issuer.SubjectName.RawData))
        {
            return false;
        }
        var usage = issuer.Extensions[UaCertificateOids.KeyUsage];
        if (usage == null || (new X509KeyUsageExtension(usage, usage.Critical).KeyUsages & X509KeyUsageFlags.CrlSign) == 0)
        {
            return false;
        }
        if (_authorityKeyIdentifier?.KeyIdentifier is { } identifier)
        {
            var ski = issuer.Extensions[UaCertificateOids.SubjectKeyIdentifier];
            if (ski == null || !Convert.FromHexString(new X509SubjectKeyIdentifierExtension(ski, ski.Critical).SubjectKeyIdentifier!)
                .AsSpan().SequenceEqual(identifier.Span))
            {
                return false;
            }
        }
        if (_authorityKeyIdentifier?.RawIssuer != null
            && (_authorityKeyIdentifier.NamedIssuer == null
                || !_authorityKeyIdentifier.NamedIssuer.RawData.AsSpan().SequenceEqual(issuer.IssuerName.RawData)
                || _authorityKeyIdentifier.SerialNumber is not { } serial
                || NormalizeSerial(serial.Span) != NormalizeSerial(Convert.FromHexString(issuer.SerialNumber))))
        {
            return false;
        }
        return UaCertificateSignature.Verify(issuer, _signedData.Span, _algorithm, _signature);
    }

    /// <summary>
    /// 先选择最新已认证列表再检查有效期，不能用旧空列表绕过新版已过期的撤销状态。
    /// </summary>
    internal bool IsCurrent(DateTimeOffset now)
    {
        return now >= ThisUpdate && now < NextUpdate;
    }

    /// <summary>
    /// 相同编号与签发时刻的不同正文不能因输入顺序不同而改变撤销结果。
    /// </summary>
    internal bool HasSameContent(UaCertificateRevocationList other)
    {
        return _signedData.Span.SequenceEqual(other._signedData.Span);
    }

    /// <summary>
    /// X509Certificate2 的序列号为大端无符号值，统一去除 ASN.1 符号填充后匹配。
    /// </summary>
    internal bool IsRevoked(X509Certificate2 certificate)
    {
        return _revoked.Contains(NormalizeSerial(Convert.FromHexString(certificate.SerialNumber)));
    }

    /// <summary>
    /// 正整数的前置零不参与身份比较，零值本身保留一个字节。
    /// </summary>
    private static string NormalizeSerial(ReadOnlySpan<byte> serial)
    {
        while (serial.Length > 1 && serial[0] == 0)
        {
            serial = serial[1..];
        }
        return Convert.ToHexString(serial);
    }
}

/// <summary>
/// 一条已完整消费的扩展数据，仅承载当前解析循环的有界值。
/// </summary>
internal readonly record struct UaCrlExtension(string Oid, bool Critical, ReadOnlyMemory<byte> Value);
