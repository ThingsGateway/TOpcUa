using System;

namespace TGateway.OpcUa;

/// <summary>
/// 独立服务器的订阅容量与时间修订边界，启动后由管理器固定为不可变配置。
/// </summary>
public sealed class UaSubscriptionOptions
{
    /// <summary>
    /// 全服务器与单会话的订阅上限，防止多个会话绕过总预算。
    /// </summary>
    public int MaximumSubscriptions { get; init; } = 1024;
    /// <summary>
    /// 一个会话可以独占的订阅数量。
    /// </summary>
    public int MaximumSubscriptionsPerSession { get; init; } = 128;
    /// <summary>
    /// 单订阅与全服务器的监控项容量分别受限。
    /// </summary>
    public int MaximumMonitoredItemsPerSubscription { get; init; } = 4096;
    /// <summary>
    /// 服务器所有订阅共享的监控项数量预算。
    /// </summary>
    public int MaximumMonitoredItems { get; init; } = 65536;
    /// <summary>
    /// 单监控项保存的通知数上限，实际队列在修订后一次分配。
    /// </summary>
    public int MaximumQueueSize { get; init; } = 1024;
    /// <summary>
    /// 全服务器监控队列的总槽位上限，事件额外预留最坏容量加一的溢出位置，单项上限不能绕过总预算。
    /// </summary>
    public int MaximumQueuedValues { get; init; } = 1048576;
    /// <summary>全服务器尚未消费的条件刷新事件和首尾标记总预算，小队列也不能绕过此独立上限。</summary>
    public int MaximumConditionRefreshEvents { get; init; } = 65536;
    /// <summary>显式启用时，条件刷新与实时事件共用监控项队列及溢出规则；默认保留独立的完整刷新序列。</summary>
    public bool UseEventQueueForConditionRefresh { get; init; }
    /// <summary>全服务器事件项仍在客户端过滤范围内的条件/分支总预算，超限报告事件溢出而不无界跟踪。</summary>
    public int MaximumFilteredRetainEntries { get; init; } = 65536;
    /// <summary>单事件项的过滤范围上限与全局预算同时有效，零表示不再接纳新范围。</summary>
    public int MaximumFilteredRetainEntriesPerItem { get; init; } = 4096;
    /// <summary>
    /// 聚合项另有数量限制，与每项正文上限相乘即为聚合原始正文的服务器总上界。
    /// </summary>
    public int MaximumAggregateItems { get; init; } = 128;
    /// <summary>
    /// 单聚合项保留的原始样本数量，包括区间之外的必要插值边界。
    /// </summary>
    public int MaximumAggregateSamplesPerItem { get; init; } = 4096;
    /// <summary>
    /// 每项聚合原始正文及索引的字节预算，超限的区间返回明确失败品质。
    /// </summary>
    public long MaximumAggregateBytesPerItem { get; init; } = 1024 * 1024;
    /// <summary>
    /// 聚合处理间隔的服务器下界，实际值还必须至少为修订采样间隔的两倍，单位毫秒。
    /// </summary>
    public double MinimumProcessingInterval { get; init; } = 1000;
    /// <summary>
    /// 监控聚合请求使用服务器默认配置时固定的品质规则。
    /// </summary>
    public UaAggregateOptions AggregateConfiguration { get; init; } = new();
    /// <summary>
    /// 实时聚合默认使用线性插值，启用后使用阶梯保持。
    /// </summary>
    public bool AggregateStepped { get; init; }
    /// <summary>
    /// 单订阅尚未确认的通知消息数上限，容量满后淘汰最旧通知。
    /// </summary>
    public int MaximumRetransmissionMessages { get; init; } = 128;
    /// <summary>单订阅未确认消息的逻辑保留字节上限，零表示只按消息数限制。</summary>
    public long MaximumRetransmissionBytesPerSubscription { get; init; }
    /// <summary>所有订阅共享的未确认消息逻辑保留字节上限，零关闭此独立限制。</summary>
    public long MaximumRetransmissionBytes { get; init; }
    /// <summary>
    /// 单会话待响应 Publish 数量，溢出时按协议结束最旧请求。
    /// </summary>
    public int MaximumPublishRequests { get; init; } = 64;
    /// <summary>
    /// 每个 Publish 实际输出的通知项预算，零请求上限也不能绕过它。
    /// </summary>
    public int MaximumNotificationsPerPublish { get; init; } = 4096;
    /// <summary>
    /// 唯一共享 TimerX 的调度粒度，也是发布和采样修订的最短间隔，单位毫秒。
    /// </summary>
    public int MinimumInterval { get; init; } = 10;
    /// <summary>
    /// 最长修订间隔，单位毫秒。
    /// </summary>
    public int MaximumInterval { get; init; } = 3600000;
    /// <summary>
    /// 发布请求未指定 TimeoutHint 时采用的有界等待期限，单位毫秒。
    /// </summary>
    public int DefaultPublishTimeout { get; init; } = 60000;

    /// <summary>
    /// 在创建调度资源或发布任何订阅前检查所有容量与单位约束。
    /// </summary>
    internal void Validate()
    {
        if (MaximumSubscriptions < 1 || MaximumSubscriptionsPerSession < 1 || MaximumSubscriptionsPerSession > MaximumSubscriptions
            || MaximumMonitoredItemsPerSubscription < 1 || MaximumMonitoredItems < MaximumMonitoredItemsPerSubscription
            || MaximumQueueSize < 1 || MaximumQueuedValues < 1 || MaximumConditionRefreshEvents < 2 || MaximumRetransmissionMessages < 1 || MaximumPublishRequests < 1
            || MaximumRetransmissionBytesPerSubscription < 0 || MaximumRetransmissionBytes < 0
            || MaximumNotificationsPerPublish < 1 || MinimumInterval < 1 || MaximumInterval < MinimumInterval || DefaultPublishTimeout < 1)
            throw new ArgumentOutOfRangeException(nameof(UaSubscriptionOptions), "Invalid subscription limits or timing configuration.");
        if (MaximumFilteredRetainEntries < 0 || MaximumFilteredRetainEntriesPerItem < 0)
            throw new ArgumentOutOfRangeException(nameof(UaSubscriptionOptions), "Filtered retain capacities cannot be negative.");
        if (MaximumAggregateItems < 1 || MaximumAggregateSamplesPerItem < 4 || MaximumAggregateBytesPerItem < 1
            || !double.IsFinite(MinimumProcessingInterval) || MinimumProcessingInterval <= 0
            || MinimumProcessingInterval * TimeSpan.TicksPerMillisecond >= DateTime.MaxValue.Ticks
            || AggregateConfiguration == null)
            throw new ArgumentOutOfRangeException(nameof(UaSubscriptionOptions), "Invalid aggregate limits or default configuration.");
        AggregateConfiguration.Validate();
    }

    /// <summary>
    /// 非有限或非正请求使用最短周期，其余向上取整到公共调度粒度，不能比修订值更快采样。
    /// </summary>
    internal double ReviseInterval(double requested)
    {
        if (!double.IsFinite(requested) || requested <= MinimumInterval)
            return MinimumInterval;
        return Math.Min(MaximumInterval, Math.Ceiling(requested / MinimumInterval) * MinimumInterval);
    }

    /// <summary>
    /// 创建、修改和实际分配共用同一修订结果，先核对总预算再分配，避免请求值与实际容量不一致。
    /// </summary>
    internal int ReviseQueueSize(uint requested)
    {
        return (int)Math.Clamp(requested, 1u, (uint)MaximumQueueSize);
    }

    /// <summary>
    /// 实际分配前以六十四位计算队列与事件溢出元数据的槽位总量，超大请求不能整数回绕绕过预算。
    /// </summary>
    internal long RequiredQueueSlots(uint requested, bool events)
    {
        var capacity = ReviseQueueSize(requested);
        return events ? capacity * 2L + 1 : capacity;
    }
}
