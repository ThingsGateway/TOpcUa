using System;

namespace TOpcUa.TransportBenchmarks;

/// <summary>队列、采样和慢消费使用相同的有限写入序列，每次操作独占订阅。</summary>
internal static class MonitorContract
{
    /// <summary>四个位置足以区分保留最旧值、保留最新值与溢出标记。</summary>
    internal const uint QueueSize = 4;

    /// <summary>两端通过同名方法等待原监控项真实读取，避免定时误差吞掉中间写入。</summary>
    internal const string SamplingMethod = "Calculator.AwaitMonitorSampling";

    /// <summary>覆盖丢弃两种方向、采样模式及没有挂起发布请求的消费者。</summary>
    internal static bool IsWorkload(string workload) => workload is "MonitorQueueOldest" or "MonitorQueueNewest"
        or "MonitorSampling" or "MonitorSlowConsumer";

    /// <summary>采样模式不溢出，其他入口产生两倍于队列容量的变化。</summary>
    internal static int Writes(string workload) => workload == "MonitorSampling" ? 3 : 8;

    /// <summary>整数编码同时保留业务轮次、写入次序和批内位置。</summary>
    internal static double Value(int iteration, int write, int index) => ((double)iteration * 16 + write) * 1000 + index;

    /// <summary>从完整写入序列计算可见队列，完整比较丢弃策略。</summary>
    internal static int ExpectedWrite(string workload, int position) => workload switch
    {
        "MonitorQueueNewest" => position < 3 ? position + 1 : 8,
        "MonitorSampling" => position + 1,
        _ => position + 5
    };

    /// <summary>每次写入后跨越两个实际采样周期，保证变化进入监控队列。</summary>
    internal static TimeSpan SampleDelay(double revised)
    {
        if (!double.IsFinite(revised) || revised < 0 || revised > 10000)
            throw new InvalidOperationException("The monitored item sampling interval is invalid.");
        return TimeSpan.FromMilliseconds(Math.Max(20, revised * 2 + 5));
    }
}
