using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>实时聚合通过普通写入、实际采样和发布推进，保持与历史读取不同的负载身份。</summary>
internal static class LiveAggregateContract
{
    /// <summary>实时源不设置历史访问权限，不能通过历史预填充替代监控采样。</summary>
    internal const string NodeName = "LiveAggregates.Signal";
    /// <summary>独立标准属性承载真实 Annotation 正文，半开窗口内固定包含五次注释写入。</summary>
    internal const string AnnotationNodeName = "LiveAggregates.Signal.Annotations";

    /// <summary>实时采样间隔保留完整六点输入，重复源时标由各实现自行处理。</summary>
    internal const double SamplingInterval = 10;

    /// <summary>一秒完整窗口含六个二百毫秒间隔点，双方使用同一比例缩放历史手算向量。</summary>
    internal const int Interval = 1000;

    /// <summary>只接受显式实时聚合前缀，函数目录继续由共同输入生成。</summary>
    internal static bool IsWorkload(string workload) => workload.StartsWith("LiveAggregate.", StringComparison.Ordinal);

    /// <summary>完整处理区间和六个精确来源时标与手算向量一致，预留真实建项时间。</summary>
    internal static DateTime StartTime() => DateTime.UtcNow.AddSeconds(1);

    /// <summary>积分和持续时间随区间同比缩放，普通统计量保持原值。</summary>
    internal static double ExpectedNumber(string function, double value) => function == "AnnotationCount" ? 5 : function is "Total" or "Total2"
        or "DurationGood" or "DurationBad" or "DurationInStateZero" or "DurationInStateNonZero"
            ? value * Interval / HistoryContract.AggregateInterval : value;

    /// <summary>ActualTime2 的右界继续取处理区间结束前一毫秒，其他来源时刻同比缩放。</summary>
    internal static int ExpectedMilliseconds(int value) => value == HistoryContract.AggregateInterval - 1
        ? Interval - 1 : value * Interval / HistoryContract.AggregateInterval;

    /// <summary>按实际墙钟等候采样时刻，所有等待属于完整业务操作且接受宿主取消。</summary>
    internal static async ValueTask WaitUntilAsync(DateTime time, CancellationToken cancellationToken)
    {
        while (DateTime.UtcNow is var now && now < time)
            await Task.Delay(time - now, cancellationToken).ConfigureAwait(false);
    }
}
