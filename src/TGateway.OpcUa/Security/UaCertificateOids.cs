namespace TGateway.OpcUa;

/// <summary>
/// X.509 证书、完整撤销列表及应用用途的标准对象标识，避免解析路径散落数字字符串。
/// </summary>
internal static class UaCertificateOids
{
    /// <summary>X.500通用名，角色主体规则中的CN字段。</summary>
    internal const string CommonName = "2.5.4.3";
    /// <summary>X.500组织名，角色主体规则中的O字段。</summary>
    internal const string OrganizationName = "2.5.4.10";
    /// <summary>X.500组织单位，角色主体规则中的OU字段。</summary>
    internal const string OrganizationalUnitName = "2.5.4.11";
    /// <summary>X.500域组成部分，角色主体规则中的DC字段。</summary>
    internal const string DomainComponent = "0.9.2342.19200300.100.1.25";
    /// <summary>X.500地区名，角色主体规则中的L字段。</summary>
    internal const string LocalityName = "2.5.4.7";
    /// <summary>X.500州省名，角色主体规则中的S字段。</summary>
    internal const string StateOrProvinceName = "2.5.4.8";
    /// <summary>X.500国家名，角色主体规则中的C字段。</summary>
    internal const string CountryName = "2.5.4.6";
    /// <summary>X.500可分辨名称限定项，保留规范字段名dnQualifier。</summary>
    internal const string DistinguishedNameQualifier = "2.5.4.46";
    /// <summary>X.500主体序列号，与证书本身的签发序列号分开。</summary>
    internal const string SerialNumber = "2.5.4.5";
    /// <summary>
    /// 主体备用名称扩展，用于精确匹配应用 URI 和端点 DNS/IP。
    /// </summary>
    internal const string SubjectAlternativeName = "2.5.29.17";

    /// <summary>
    /// 根及中间证书的 CA 约束。
    /// </summary>
    internal const string BasicConstraints = "2.5.29.19";

    /// <summary>
    /// 数字签名、密钥封装、证书签发及 CRL 签发的用途位。
    /// </summary>
    internal const string KeyUsage = "2.5.29.15";

    /// <summary>
    /// 应用证书的客户端和服务器角色约束。
    /// </summary>
    internal const string ExtendedKeyUsage = "2.5.29.37";

    /// <summary>
    /// CA 的通用扩展用途标识，仍由完整链的应用策略继续约束。
    /// </summary>
    internal const string AnyExtendedKeyUsage = "2.5.29.37.0";

    /// <summary>
    /// TLS 服务器认证用途同样标识 UA 服务器应用证书角色。
    /// </summary>
    internal const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>
    /// TLS 客户端认证用途同样标识 UA 客户端应用证书角色。
    /// </summary>
    internal const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

    /// <summary>
    /// 主体密钥标识用于与撤销列表的签发者密钥标识关联。
    /// </summary>
    internal const string SubjectKeyIdentifier = "2.5.29.14";

    /// <summary>
    /// 签发者密钥标识避免同名 CA 或轮换密钥的撤销列表被混用。
    /// </summary>
    internal const string AuthorityKeyIdentifier = "2.5.29.35";

    /// <summary>
    /// 完整 CRL 的单调列表编号。
    /// </summary>
    internal const string CrlNumber = "2.5.29.20";

    /// <summary>
    /// 增量 CRL 不能单独证明某证书未被撤销。
    /// </summary>
    internal const string DeltaCrlIndicator = "2.5.29.27";

    /// <summary>
    /// 范围或间接 CRL 不能当作整个签发者的完整列表。
    /// </summary>
    internal const string IssuingDistributionPoint = "2.5.29.28";

    /// <summary>
    /// 撤销条目原因；从列表移除只允许用于增量列表。
    /// </summary>
    internal const string CrlReason = "2.5.29.21";

    /// <summary>
    /// 条目级证书签发者只用于间接 CRL，当前完整直接列表明确拒绝。
    /// </summary>
    internal const string CertificateIssuer = "2.5.29.29";

    /// <summary>
    /// PKCS1 v1.5 与 SHA256 的签名标识。
    /// </summary>
    internal const string RsaSha256 = "1.2.840.113549.1.1.11";

    /// <summary>
    /// PKCS1 v1.5 与 SHA384 的签名标识。
    /// </summary>
    internal const string RsaSha384 = "1.2.840.113549.1.1.12";

    /// <summary>
    /// PKCS1 v1.5 与 SHA512 的签名标识。
    /// </summary>
    internal const string RsaSha512 = "1.2.840.113549.1.1.13";

    /// <summary>
    /// ECDSA 与 SHA256 的签名标识。
    /// </summary>
    internal const string EcdsaSha256 = "1.2.840.10045.4.3.2";

    /// <summary>
    /// ECDSA 与 SHA384 的签名标识。
    /// </summary>
    internal const string EcdsaSha384 = "1.2.840.10045.4.3.3";

    /// <summary>
    /// ECDSA 与 SHA512 的签名标识。
    /// </summary>
    internal const string EcdsaSha512 = "1.2.840.10045.4.3.4";
}
