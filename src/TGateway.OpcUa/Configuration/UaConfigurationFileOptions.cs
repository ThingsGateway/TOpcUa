using System;

namespace TGateway.OpcUa;

/// <summary>仅显式提供宿主配置实现时安装ConfigurationFile，所有预算在启用前固定。</summary>
public sealed record UaConfigurationFileOptions
{
    /// <summary>宿主负责正文解释和原子应用；提供者生命周期由宿主拥有。</summary>
    public required IUaConfigurationFileProvider Provider { get; init; }
    /// <summary>单个读快照及写候选的总字节上限，超限在复制和扩容前拒绝。</summary>
    public int MaximumBytes { get; init; } = 16 * 1024 * 1024;
    /// <summary>每次Read/Write字节上限，分块不能绕过完整文件预算。</summary>
    public int MaximumBlockBytes { get; init; } = 64 * 1024;
    /// <summary>总读句柄上限；写者始终与全部其它句柄互斥。</summary>
    public int MaximumOpenFiles { get; init; } = 8;
    /// <summary>CloseAndUpdate允许的最大目标数，验证和复制前检查。</summary>
    public int MaximumTargets { get; init; } = 256;
    /// <summary>每个目标路径的UTF16字符预算，不把巨量路径送入宿主。</summary>
    public int MaximumTargetPathCharacters { get; init; } = 4096;
    /// <summary>文件无方法活动的单调期限，零禁用空闲关闭；活动中的真实I/O受请求期限管理。</summary>
    public TimeSpan ActivityTimeout { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>远端指定的重启延迟及回滚期限上限，零延迟与不自动回滚仍保留标准含义。</summary>
    public TimeSpan MaximumTransitionDelay { get; init; } = TimeSpan.FromDays(1);
}
