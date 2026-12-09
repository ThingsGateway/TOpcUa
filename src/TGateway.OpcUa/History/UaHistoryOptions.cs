using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 历史存储和会话游标的独立预算，达到容量后返回明确错误而不静默删除归档值。
/// </summary>
public sealed record UaHistoryOptions
{
    /// <summary>
    /// 普通历史响应的最大值数；客户端更小的 NumValuesPerNode 会进一步收紧此值，指定时刻可另设页长。
    /// </summary>
    public int PageSize { get; init; } = 1024;

    /// <summary>
    /// 指定时刻响应的独立页长；零沿用普通页长和能力上限，正值覆盖两者而不改变原始数据的读取页长。
    /// </summary>
    public int AtTimePageSize { get; init; }

    /// <summary>
    /// 单次指定时刻请求中有效节点项数乘时刻数的上限，重复节点分别计入；零保留逐节点准入。
    /// </summary>
    public int MaximumAtTimeValuesPerRequest { get; init; }

    /// <summary>外部事件源按原始页边界返回过滤结果，允许筛空页保留续点；默认合并到下一条匹配事件。</summary>
    public bool PreserveEventSourcePages { get; init; }

    /// <summary>外部事件源在双向读取时使用时间升序的左闭右开范围；默认按请求方向排除终点。</summary>
    public bool UseChronologicalEventBounds { get; init; }

    /// <summary>
    /// 指定时刻读取采用阶梯保持；关闭时数值按斜率插值，精确原始时刻始终原样返回。
    /// </summary>
    public bool Stepped { get; init; }

    /// <summary>
    /// 请求选择服务器默认能力时采用的不可变聚合品质配置。
    /// </summary>
    public UaAggregateOptions AggregateConfiguration { get; init; } = new();

    /// <summary>
    /// 历史请求采用Historian配置规则：空或全零配置使用节点默认，所选好坏百分比合计至少为100。
    /// </summary>
    public bool UseHistorianAggregateConfiguration { get; init; }

    /// <summary>
    /// 可选逐变量计算合同，provider构造时复制；配置身份和品质不可变，文件重开由宿主提供同一配置。
    /// </summary>
    public IReadOnlyDictionary<UaNodeId, UaHistoricalDataConfiguration>? DataConfigurations { get; init; }

    /// <summary>
    /// 单个处理历史游标的区间总数上限，分页不会绕过累计输出预算。
    /// </summary>
    public int MaximumProcessedIntervals { get; init; } = 100000;

    /// <summary>
    /// 聚合快照可以保留的原始记录数，含区间之外供插值使用的边界。
    /// </summary>
    public int MaximumProcessedRawValues { get; init; } = 100000;

    /// <summary>
    /// 事件排序预计算的字段值总数上限，事件数乘排序字段数不能放大成无界临时矩阵。
    /// </summary>
    public int MaximumEventSortValues { get; init; } = 1000000;

    /// <summary>
    /// 每个会话同时持有的分页或在途读取数，包含已取走 Token 但尚未完成的游标。
    /// </summary>
    public int MaximumContinuationPoints { get; init; } = 64;

    /// <summary>
    /// 空闲游标的有效期，单位秒；期限使用单调时钟，不受墙钟调整影响。
    /// </summary>
    public double ContinuationLifetimeSeconds { get; init; } = 60;

    /// <summary>
    /// 一个存储实例允许的不同节点数，删除全部值后保留该节点的历史身份。
    /// </summary>
    public int MaximumNodes { get; init; } = 10000;

    /// <summary>
    /// 每个节点的当前值与修改记录总数上限，修改记录与当前值分别计入。
    /// </summary>
    public int MaximumValuesPerNode { get; init; } = 100000;

    /// <summary>
    /// 当前值及修改记录的累计编码正文预算；读游标保留旧快照的成本另由会话游标预算限制。
    /// </summary>
    public long MaximumEncodedBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>
    /// 单个会话分页快照的保守正文及索引预算，旧值因并发修改而延寿时仍不能无限累积。
    /// </summary>
    public long MaximumRetainedBytesPerSession { get; init; } = 16L * 1024 * 1024;

    /// <summary>
    /// 文件日志包含所有已提交变更，达到字节上限后明确拒绝新修改，不静默丢弃审计记录。
    /// </summary>
    public long MaximumJournalBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>
    /// 使用前拒绝零容量、溢出页长和非法时间，两个指定时刻选项允许零以沿用缺省行为。
    /// </summary>
    internal void Validate()
    {
        if (PageSize is < 1 or > 10000 || AtTimePageSize is < 0 or > 10000 || MaximumAtTimeValuesPerRequest < 0
            || MaximumContinuationPoints is < 1 or > 10000
            || !double.IsFinite(ContinuationLifetimeSeconds) || ContinuationLifetimeSeconds <= 0
            || MaximumNodes < 1 || MaximumValuesPerNode < 1 || MaximumEncodedBytes < 1 || MaximumRetainedBytesPerSession < 1
            || MaximumJournalBytes < 1)
            throw new System.ArgumentOutOfRangeException(nameof(UaHistoryOptions), "History limits must be positive and bounded.");
        if (MaximumProcessedIntervals < 1 || MaximumProcessedRawValues < 1 || MaximumEventSortValues < 1 || AggregateConfiguration == null)
            throw new System.ArgumentOutOfRangeException(nameof(UaHistoryOptions), "Processed history limits and defaults must be valid.");
        AggregateConfiguration.Validate();
    }
}
