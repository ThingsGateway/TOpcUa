using System;

namespace TGateway.OpcUa;

/// <summary>
/// 持久订阅的存储、生命周期及检查点预算，未配置时普通订阅不增加持久化任务或快照分配。
/// </summary>
public sealed class UaDurableSubscriptionOptions
{
    /// <summary>
    /// 显式提供的独立存储；可用内存实现跨服务器实例保留，文件实现支持进程重新启动。
    /// </summary>
    public required IUaDurableSubscriptionStore Store { get; init; }

    /// <summary>
    /// 标准方法请求零或超过上限时修订到此小时数，配置必须至少允许一小时。
    /// </summary>
    public uint MaximumLifetimeInHours { get; init; } = 24;

    /// <summary>
    /// 后台检查点的毫秒间隔；每轮最多一个写入，崩溃后恢复最后一次成功提交的状态。
    /// </summary>
    public int CheckpointInterval { get; init; } = 1000;

    /// <summary>
    /// 全服务器一个完整检查点的正文预算，包含监控合同、排队值、聚合输入及未确认重传正文。
    /// </summary>
    public int MaximumSnapshotBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>
    /// 在注册任何后台保存任务前验证可用存储及实际编码预算。
    /// </summary>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Store);
        if (MaximumLifetimeInHours == 0 || CheckpointInterval < 1 || MaximumSnapshotBytes < UaEncodingLimits.MinimumMessageLength)
            throw new ArgumentOutOfRangeException(nameof(UaDurableSubscriptionOptions), "Invalid durable subscription storage or timing limits.");
    }
}
