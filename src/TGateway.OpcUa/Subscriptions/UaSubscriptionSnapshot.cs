using System;

namespace TGateway.OpcUa;

/// <summary>
/// 检查点各状态共用有界长度和时间转换，所有标准正文仍走源生成Binary编解码。
/// </summary>
internal static class UaSubscriptionSnapshot
{
    /// <summary>
    /// 毫秒与单调刻度按同一时间来源换算，恢复只重建不足一个有界周期的剩余量。
    /// </summary>
    internal const int MillisecondsPerSecond = 1000;

    /// <summary>
    /// 在分配前同时核对编码器预算、实际输入长度和所在订阅自己的容量，不接受空值数组标记。
    /// </summary>
    internal static int ReadCount(ref UaBinaryReader reader, int maximum, int minimumElementSize = 1)
    {
        var count = reader.ReadArrayLength(minimumElementSize);
        if (count < 0 || count > maximum)
            throw Invalid();
        return count;
    }

    /// <summary>
    /// 持续时间必须非负有限；错误或未来检查点不能通过浮点溢出获得无限订阅寿命。
    /// </summary>
    internal static double ReadDuration(ref UaBinaryReader reader)
    {
        var value = reader.ReadDouble();
        if (!double.IsFinite(value) || value < 0) throw Invalid();
        return value;
    }

    /// <summary>
    /// 剩余周期已受服务器间隔上限约束，只有可表示的刻度才参与新进程的采样基准。
    /// </summary>
    internal static long TimestampBefore(TimeProvider clock, long now, double milliseconds)
    {
        var ticks = milliseconds * clock.TimestampFrequency / MillisecondsPerSecond;
        if (!double.IsFinite(ticks) || ticks < 0 || ticks >= long.MaxValue) throw Invalid();
        return unchecked(now - (long)ticks);
    }

    /// <summary>
    /// 校验失败统一返回解码错误，不能把损坏或不同模型的检查点当作空订阅成功恢复。
    /// </summary>
    internal static UaException Invalid() => new(UaStatusCodes.BadDecodingError, "The durable subscription checkpoint violates its state or capacity contract.");
}
