using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>确认及中断会话的延迟更新必须持久保存候选和回滚状态，重启不能丢失待确认事务。</summary>
public interface IUaRecoverableConfigurationFileProvider : IUaConfigurationFileProvider
{
    /// <summary>返回前原子保存旧配置、候选、目标与准确身份；已有其它事务时拒绝，不能覆盖。</summary>
    ValueTask StageAsync(UaPendingConfigurationUpdate update, ReadOnlyMemory<byte> configuration,
        ReadOnlyMemory<ConfigurationUpdateTargetType> targets, CancellationToken cancellationToken = default);
    /// <summary>启动恢复读取持久事务；无事务返回空，提供者拥有实际候选与旧配置。</summary>
    ValueTask<UaPendingConfigurationUpdate?> GetPendingAsync(CancellationToken cancellationToken = default);
    /// <summary>完整响应成功后原子标记原准确候选可应用并保存从响应完成计的期限；未就绪候选重启只可放弃。</summary>
    ValueTask ReadyAsync(UaPendingConfigurationUpdate update, CancellationToken cancellationToken = default);
    /// <summary>准确身份到期后幂等应用，原子记录IsApplied、版本和时间；失败保持原生效状态。</summary>
    ValueTask ApplyPendingAsync(Guid updateId, CancellationToken cancellationToken = default);
    /// <summary>只确认准确且已生效的事务；同一身份重复调用幂等，不得确认另一事务。</summary>
    ValueTask ConfirmAsync(Guid updateId, CancellationToken cancellationToken = default);
    /// <summary>准确身份幂等回滚或放弃未应用候选；成功后清除持久事务，失败必须保留可重试状态。</summary>
    ValueTask RevertAsync(Guid updateId, CancellationToken cancellationToken = default);
}
