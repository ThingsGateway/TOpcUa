using System;

namespace TGateway.OpcUa;

/// <summary>显式启用在线证书配置的独立实例预算，普通服务器不自动创建配置存储。</summary>
public sealed record UaServerConfigurationOptions
{
    /// <summary>单个DER证书的最大字节数，在解析证书和复制拒绝记录前核对。</summary>
    public int MaximumCertificateBytes { get; init; } = 64 * 1024;
    /// <summary>导入PEM或PFX的独占临时私钥字节预算，处理结束清理内部副本。</summary>
    public int MaximumPrivateKeyBytes { get; init; } = 1024 * 1024;
    /// <summary>按拒绝发生顺序保留的不同叶证书数量，达到上限后淘汰最早一项。</summary>
    public int MaximumRejectedCertificates { get; init; } = 64;
    /// <summary>完整信任目录的编码预算，读快照和每个写句柄均受此上限限制。</summary>
    public int MaximumTrustListBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>同一目录允许的读句柄总数，写句柄与全部读者互斥。</summary>
    public int MaximumOpenTrustLists { get; init; } = 8;
    /// <summary>单次FileType读写块预算，不能用一个大块绕过完整目录上限。</summary>
    public int MaximumTrustListBlockBytes { get; init; } = 64 * 1024;
    /// <summary>可选原子配置文件，保存加密或无密码PFX及准确公共链；空值明确采用内存模式。</summary>
    public string? CertificateFile { get; init; }
    /// <summary>只用于本地PFX存储的密码，不进入标准属性、审计或远端响应。</summary>
    public string? CertificatePassword { get; init; }
    /// <summary>完整本地配置文件预算，读取和原子替换前均检查。</summary>
    public int MaximumStoredBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>宿主已知的应用配置阶段；空值不挂载该可选属性，不从默认账户或密码策略推测。</summary>
    public bool? InApplicationSetup { get; init; }

    /// <summary>供应商恢复动作显式启用；空值保留不支持，不删除凭据或猜测默认配置。</summary>
    public IUaServerConfigurationResetProvider? ResetProvider { get; init; }
    /// <summary>宿主显式提供完整配置文件功能；空值不挂载可选实例。</summary>
    public UaConfigurationFileOptions? ConfigurationFile { get; init; }
    /// <summary>显式管理独立用户证书信任目录，必须同时配置用户证书认证；不创建应用私钥槽。</summary>
    public bool EnableUserTokenGroup { get; init; }
    /// <summary>独立HTTPS/WSS服务器身份和TLS客户端目录，空值不安装可选实例。</summary>
    public UaHttpsCertificateOptions? HttpsCertificate { get; init; }
    /// <summary>全部已启用证书组共享的告警检查周期，默认一分钟；实际到期判定使用服务器UTC时钟。</summary>
    public TimeSpan CertificateAlarmCheckInterval { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>响应完整发送后公布的关机宽限，范围零至一天；实际恢复由实例单调时钟控制。</summary>
    public TimeSpan ResetShutdownDelay { get; init; } = TimeSpan.FromSeconds(10);
}
