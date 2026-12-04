using System;

namespace TGateway.OpcUa;

/// <summary>角色目录及匹配预算，启动后保持不变；身份来源回调只接收已经认证的主体。</summary>
public sealed class UaRoleOptions
{
    /// <summary>包括九种标准角色的总量，目录提交时同时限制角色和节点的常驻成本。</summary>
    public int MaximumRoles { get; init; } = 256;
    /// <summary>所有角色的身份、应用及端点条目总量，防止分散配置绕过全局预算。</summary>
    public int MaximumMappings { get; init; } = 8192;
    /// <summary>单个文本的UTF8字节上限，适用于规则、角色名、URI和端点字段。</summary>
    public int MaximumTextBytes { get; init; } = 4096;
    /// <summary>宿主从已验证的外部身份系统取得当前claims；返回数据在本次同步调用期间必须稳定。</summary>
    public Func<UaAuthenticatedUser, UaRoleClaims?>? ResolveClaims { get; init; }
    /// <summary>CustomConfiguration明确启用时的外部授予裁决，空回调始终不额外授予角色。</summary>
    public Func<UaAuthenticatedUser, UaNodeId, bool>? ResolveCustomRole { get; init; }
}

/// <summary>由可信宿主提供的当前访问令牌claims，不从用户提交的未验证字符串构造。</summary>
public sealed record UaRoleClaims
{
    /// <summary>签发者与带iss前缀的角色规则精确比较，空值不匹配任何限定签发者。</summary>
    public string? Issuer { get; init; }
    /// <summary>本次已经验证的角色名称，不等同于服务器内部Role NodeId。</summary>
    public ReadOnlyMemory<string> Roles { get; init; }
    /// <summary>本次已经验证的组标识，按大小写敏感的完整文本匹配。</summary>
    public ReadOnlyMemory<string> Groups { get; init; }
}
