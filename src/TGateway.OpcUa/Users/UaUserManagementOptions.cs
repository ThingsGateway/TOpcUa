using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>显式启用独立账户目录时固定的密码策略及资源预算，不创建隐含账户。</summary>
public sealed class UaUserManagementOptions
{
    /// <summary>用户名及说明的单项UTF8字节预算。</summary>
    public int MaximumTextBytes { get; init; } = 4096;
    /// <summary>目录的账户总量上限，禁用账户仍占用容量。</summary>
    public int MaximumUsers { get; init; } = 1024;
    /// <summary>密码的最少UTF16字符数，与标准PasswordLength低限一致。</summary>
    public int MinimumPasswordLength { get; init; } = 8;
    /// <summary>密码的最多UTF16字符数，在分配编码缓冲前检查。</summary>
    public int MaximumPasswordLength { get; init; } = 256;
    /// <summary>每个账户独立加盐的PBKDF2-SHA256工作因子，修改密码时更新。</summary>
    public int PasswordIterations { get; init; } = UaUserCredential.DefaultIterations;
    /// <summary>服务器实际支持的管理标志和密码字符要求，未广告能力不能被请求使用。</summary>
    public PasswordOptionsMask PasswordOptions { get; init; } = PasswordOptionsMask.SupportInitialPasswordChange
        | PasswordOptionsMask.SupportDisableUser | PasswordOptionsMask.SupportDisableDeleteForUser
        | PasswordOptionsMask.SupportNoChangeForUser | PasswordOptionsMask.SupportDescriptionForUser;
    /// <summary>可浏览的额外密码策略说明；字符策略仍由PasswordOptions准确声明。</summary>
    public UaLocalizedText PasswordRestrictions { get; init; }
    /// <summary>可选凭据文件；仅保存盐、散列和公开账户配置，服务器拥有独占写租约。</summary>
    public string? CredentialFile { get; init; }
    /// <summary>凭据文件的完整正文预算，加载前检查，损坏文件不会作为空目录覆盖。</summary>
    public int MaximumStoredBytes { get; init; } = 16 * 1024 * 1024;
}
