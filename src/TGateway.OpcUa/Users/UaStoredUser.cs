using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>凭据文件的当前账户合同，只有盐散列和公开配置，不包含明文或会话证明。</summary>
internal sealed record UaStoredUser
{
    /// <summary>按Ordinal精确比较的用户名，不在认证时裁剪或改写大小写。</summary>
    public required string UserName { get; init; }
    /// <summary>标准账户配置位，恢复时重新验证支持性与组合。</summary>
    public uint Configuration { get; init; }
    /// <summary>运行时按标准具名标志访问，内部属性不进入源生成JSON合同。</summary>
    internal UserConfigurationMask Flags => (UserConfigurationMask)Configuration;
    /// <summary>标准用户说明，不参与身份比较。</summary>
    public string? Description { get; init; }
    /// <summary>每次设密独立生成的随机盐。</summary>
    public required byte[] Salt { get; init; }
    /// <summary>固定长度PBKDF2-SHA256派生密钥。</summary>
    public required byte[] Hash { get; init; }
    /// <summary>本条凭据实际使用的有界工作因子。</summary>
    public int Iterations { get; init; }
}

/// <summary>凭据文件显式版本及整份目录，未知合同不作部分恢复。</summary>
internal sealed record UaUserCredentialDocument
{
    /// <summary>独立于UA线协议的当前持久化格式版本。</summary>
    internal const int CurrentVersion = 1;
    /// <summary>缺失或未知版本均拒绝加载。</summary>
    public required int Version { get; init; }
    /// <summary>账户数组不允许空条目或重复名称。</summary>
    public required UaStoredUser[] Users { get; init; }
}
