using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Order;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;

namespace TOpcUa.Benchmarks;

/// <summary>
/// 沿用默认排序与分组语义，在串行报表生成期间复用分组键，避免每个比率单元格重复扫描整个用例集合。
/// </summary>
internal sealed class BenchmarkReportOrderer : IOrderer
{
    /// <summary>仅保存最近一次不可变用例集合，切换汇总时释放上一组用例的缓存引用。</summary>
    private ImmutableArray<BenchmarkCase> _cases;

    /// <summary>缓存上限为当前汇总的用例数量，不跨汇总累积历史用例。</summary>
    private readonly Dictionary<BenchmarkCase, string?> _groupKeys = new();

    /// <summary>执行顺序沿用默认实现，参数、作业与分类的排序规则保持一致。</summary>
    public IEnumerable<BenchmarkCase> GetExecutionOrder(ImmutableArray<BenchmarkCase> benchmarkCases,
        IEnumerable<BenchmarkLogicalGroupRule>? order = null)
        => DefaultOrderer.Instance.GetExecutionOrder(benchmarkCases, order);

    /// <summary>汇总首次排序沿用默认实现，缓存仅用于后续重复的分组查询。</summary>
    public IEnumerable<BenchmarkCase> GetSummaryOrder(ImmutableArray<BenchmarkCase> benchmarkCases, Summary summary)
        => DefaultOrderer.Instance.GetSummaryOrder(benchmarkCases, summary);

    /// <summary>高亮分组沿用默认的参数展示规则。</summary>
    public string? GetHighlightGroupKey(BenchmarkCase benchmarkCase)
        => DefaultOrderer.Instance.GetHighlightGroupKey(benchmarkCase);

    /// <summary>按当前集合缓存默认分组结果，保留基线、作业、参数和分类的全部隐式规则。</summary>
    public string? GetLogicalGroupKey(ImmutableArray<BenchmarkCase> allBenchmarkCases, BenchmarkCase benchmarkCase)
    {
        if (!_cases.Equals(allBenchmarkCases))
        {
            _cases = allBenchmarkCases;
            _groupKeys.Clear();
        }

        if (!_groupKeys.TryGetValue(benchmarkCase, out var key))
        {
            key = DefaultOrderer.Instance.GetLogicalGroupKey(allBenchmarkCases, benchmarkCase);
            _groupKeys.Add(benchmarkCase, key);
        }

        return key;
    }

    /// <summary>逻辑组之间的顺序沿用默认实现。</summary>
    public IEnumerable<IGrouping<string, BenchmarkCase>> GetLogicalGroupOrder(
        IEnumerable<IGrouping<string, BenchmarkCase>> logicalGroups, IEnumerable<BenchmarkLogicalGroupRule>? order = null)
        => DefaultOrderer.Instance.GetLogicalGroupOrder(logicalGroups, order);

    /// <summary>报表按默认规则分隔逻辑组。</summary>
    public bool SeparateLogicalGroups => DefaultOrderer.Instance.SeparateLogicalGroups;
}
