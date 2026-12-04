using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>宿主解释标准UABinaryFileDataType正文并原子更新所选目标；驱动只管理协议和生命周期。</summary>
public interface IUaConfigurationFileProvider
{
    /// <summary>当前生效配置的VersionTime；每次成功更新或回滚后必须准确反映当前版本。</summary>
    uint CurrentVersion { get; }
    /// <summary>最近成功更新的UTC时间，失败不能提前改变此值。</summary>
    DateTime LastUpdateTime { get; }
    /// <summary>固定的确认策略；需要确认时必须同时实现持久事务接口。</summary>
    bool RequiresConfirmation { get; }
    /// <summary>宿主真实支持的应用配置范围，驱动在启用时取得独占副本。</summary>
    UaApplicationConfigurationCapabilities Capabilities { get; }
    /// <summary>返回当前配置的完整标准二进制文件正文；发布后的内存不得修改，驱动检查预算后复制为独占快照。</summary>
    ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken = default);
    /// <summary>验证每个目标及整体正文，不改变生效配置；未被Targets选择的内容不能应用。</summary>
    ValueTask<UaConfigurationUpdatePlan> ValidateAsync(ReadOnlyMemory<byte> configuration,
        ReadOnlyMemory<ConfigurationUpdateTargetType> targets, CancellationToken cancellationToken = default);
    /// <summary>原子应用已验证的目标并更新版本与时间；抛出异常时必须保持旧配置，不能保留部分变更。</summary>
    ValueTask ApplyAsync(ReadOnlyMemory<byte> configuration, ReadOnlyMemory<ConfigurationUpdateTargetType> targets,
        CancellationToken cancellationToken = default);
}
