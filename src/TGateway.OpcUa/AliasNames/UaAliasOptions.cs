using System;

namespace TGateway.OpcUa;

/// <summary>
/// 独立别名目录的共享预算，不通过增加分类规避实例或查询工作上限。
/// </summary>
public sealed record UaAliasOptions
{
    /// <summary>
    /// 包括三个标准根在内的分类总数。
    /// </summary>
    public int MaximumCategories { get; init; } = 1024;

    /// <summary>
    /// 全目录名称目标映射总量，一个别名的多个目标分别计数。
    /// </summary>
    public int MaximumMappings { get; init; } = 65536;

    /// <summary>
    /// 一次增删的输入映射数，限制状态数组和事务工作区。
    /// </summary>
    public int MaximumBatchSize { get; init; } = 4096;

    /// <summary>
    /// 一次搜索可返回的别名数量，超过上限明确失败而不悄悄截断结果。
    /// </summary>
    public int MaximumResults { get; init; } = 16384;

    /// <summary>
    /// 一次请求共享的Unicode模式编译和匹配工作预算。
    /// </summary>
    public int MaximumSearchSteps { get; init; } = 1_000_000;

    /// <summary>
    /// 名称与搜索模式的UTF-16单元上限，独立于协议消息字节预算。
    /// </summary>
    public int MaximumNameLength { get; init; } = 1024;

    /// <summary>
    /// 监听前和可信本地装配均校验相同预算，负值和无法容纳标准根的配置不被接受。
    /// </summary>
    internal void Validate()
    {
        if (MaximumCategories < UaAliasManager.StandardCategoryCount || MaximumMappings < 0 || MaximumBatchSize < 1
            || MaximumResults < 1 || MaximumSearchSteps < 1 || MaximumNameLength < 1)
            throw new ArgumentOutOfRangeException(nameof(UaAliasOptions), "The alias directory budgets are invalid.");
    }
}
