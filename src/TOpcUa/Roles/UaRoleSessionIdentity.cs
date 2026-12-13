using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>激活完成后固定的真实通道及证书匹配资料，订阅借用同一不可变身份而不持有证书句柄。</summary>
internal sealed class UaRoleSessionIdentity
{
    /// <summary>只有已验证证书及应用签名的通道才可匹配应用规则。</summary>
    internal bool TrustedApplication { get; }
    /// <summary>真实监听端点及固定安全模式，不采用客户端请求中的端点自述。</summary>
    internal EndpointType Endpoint { get; }
    /// <summary>已经验证的应用URI，None会话不在这里加入未经证明的ApplicationUri。</summary>
    internal string? ApplicationUri { get; }
    /// <summary>用户或其已验证颁发者的标准证书指纹，和应用证书身份分开保存。</summary>
    internal string[] Thumbprints { get; }
    /// <summary>用户证书链中的标准顺序主体名，从DER解析而不按显示字符串逗号切割。</summary>
    internal string[] Subjects { get; }

    /// <summary>只由真实认证边界传入成功验证的资料，所有数组由该实例独占。</summary>
    internal UaRoleSessionIdentity(EndpointType endpoint, bool trustedApplication, string? applicationUri, ReadOnlySpan<UaRoleCertificateIdentity> userCertificates = default)
    {
        Endpoint = UaRoleSnapshot.Clone(endpoint);
        TrustedApplication = trustedApplication && endpoint.SecurityMode is MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt;
        ApplicationUri = TrustedApplication ? applicationUri : null;
        Thumbprints = new string[userCertificates.Length]; Subjects = new string[userCertificates.Length];
        for (var index = 0; index < userCertificates.Length; index++)
        {
            Thumbprints[index] = userCertificates[index].Thumbprint;
            Subjects[index] = userCertificates[index].Subject;
        }
    }

    /// <summary>按规范字段顺序构造精确主体；无法在规则语法表达的引号值保持不匹配，不能截断成较短身份。</summary>
    internal static string Subject(X509Certificate2 certificate)
    {
        var components = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var relative in certificate.SubjectName.EnumerateRelativeDistinguishedNames())
        {
            if (relative.HasMultipleElements) return string.Empty;
            var name = relative.GetSingleElementType().Value switch
            {
                UaCertificateOids.CommonName => "CN",
                UaCertificateOids.OrganizationName => "O",
                UaCertificateOids.OrganizationalUnitName => "OU",
                UaCertificateOids.DomainComponent => "DC",
                UaCertificateOids.LocalityName => "L",
                UaCertificateOids.StateOrProvinceName => "S",
                UaCertificateOids.CountryName => "C",
                UaCertificateOids.DistinguishedNameQualifier => "dnQualifier",
                UaCertificateOids.SerialNumber => "serialNumber",
                _ => null
            };
            if (name == null) continue;
            var value = relative.GetSingleElementValue();
            if (value == null || value.Contains('"')) return string.Empty;
            if (!components.TryGetValue(name, out var values)) components.Add(name, values = new());
            values.Add(value);
        }
        var result = new StringBuilder();
        foreach (var name in new[] { "CN", "O", "OU", "DC", "L", "S", "C", "dnQualifier", "serialNumber" })
        {
            if (!components.TryGetValue(name, out var values)) continue;
            foreach (var value in values) { if (result.Length != 0) result.Append('/'); result.Append(name).Append("=\"").Append(value).Append('"'); }
        }
        return result.ToString();
    }
}

/// <summary>通过完整信任、用途和撤销验证的用户或CA证书身份，不保存原生句柄和凭据。</summary>
internal readonly record struct UaRoleCertificateIdentity(string Thumbprint, string Subject);
