using System;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>
/// 实例独立的离线信任输入；验证器构造时复制公开证书和撤销字节，不接管调用方句柄。
/// </summary>
public sealed class UaCertificateValidationOptions
{
    /// <summary>
    /// 明确信任的根或应用叶证书；直接信任叶仍须通过完整链、身份、用途和撤销检查。
    /// </summary>
    public X509Certificate2[] TrustedCertificates { get; init; } = Array.Empty<X509Certificate2>();

    /// <summary>
    /// 仅用于建立签发链的中间及根证书，放入此集合本身不授予信任。
    /// </summary>
    public X509Certificate2[] IssuerCertificates { get; init; } = Array.Empty<X509Certificate2>();

    /// <summary>
    /// DER 编码的离线完整 CRL；不从证书中的 URL 下载，不使用系统撤销缓存。
    /// </summary>
    public ReadOnlyMemory<byte>[] RevocationLists { get; init; } = Array.Empty<ReadOnlyMemory<byte>>();

    /// <summary>
    /// 显式接纳完整且有效但未受信的证书链；仍检查身份、期限、用途、密钥、签名及配置的撤销规则，默认关闭。
    /// </summary>
    public bool AcceptUntrustedCertificates { get; init; }

    /// <summary>
    /// 默认要求每个非自签链成员有有效完整 CRL；显式关闭时仍执行所有其它验证。
    /// </summary>
    public bool CheckRevocation { get; init; } = true;

    /// <summary>
    /// 每次验证只获取一次当前 UTC 时间，证书与撤销列表共享同一验证时刻。
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
