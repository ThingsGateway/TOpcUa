using System;
using System.Buffers.Binary;
using System.Globalization;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>历史读取的共同业务向量，归档由两套公开 HistoryUpdate 服务分别建立。</summary>
internal static class HistoryContract
{
    /// <summary>仅历史负载安装该变量，避免普通读写场景承担无关归档常驻成本。</summary>
    internal const string NodeName = "History.Values";

    /// <summary>聚合与原始读取使用独立变量，六点手算向量不会被大样本历史覆盖。</summary>
    internal const string AggregateNodeName = "History.Aggregates";

    /// <summary>事件历史使用独立通知对象，访问权限与变量历史分别声明。</summary>
    internal const string EventNodeName = "History.Events";

    /// <summary>筛选场景选择高严重度事件，低严重度事件仍实际归档并经过过滤。</summary>
    internal const ushort EventSeverityThreshold = 500;

    /// <summary>不同严重度保留可预期的交错分布，避免过滤负载退化为全部匹配。</summary>
    internal static ushort EventSeverity(int index) => (ushort)(index % 2 == 0 ? 800 : 200);

    /// <summary>事件身份按位置确定，同一时间范围内不依赖随机碰撞概率。</summary>
    internal static byte[] EventId(int index)
    {
        var value = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(value, index + 1);
        return value;
    }

    /// <summary>每个事件具有不同消息，全部字段都可核对而非只消费固定空正文。</summary>
    internal static string EventMessage(int index) => "Event." + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>聚合采用六个两秒间隔的 Int32 点，最后一点只用作右端插值边界。</summary>
    internal const int AggregateSampleCount = 6;

    /// <summary>聚合窗口与处理间隔均为十秒，单位毫秒。</summary>
    internal const int AggregateInterval = 10000;

    /// <summary>包含插值上边界的一千零一个来源样本，每个样本间隔一秒。</summary>
    internal const int SampleCount = 1001;

    /// <summary>分页负载每页最多一百点，千点读取必须经过十次实际历史服务。</summary>
    internal const uint PageSize = 100;

    /// <summary>固定 UTC 来源时间与当前墙钟独立，原始值与插值时间均可精确核对。</summary>
    internal static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>只为已声明的历史场景启用有界归档，未知名称不能隐式匹配。</summary>
    internal static bool IsWorkload(string? workload) => workload is "HistoryRaw" or "HistoryPaged" or "HistoryReverse" or "HistoryPagedReverse"
        or "HistoryBounds" or "HistoryBoundsReverse" or "HistoryAtTime" or "HistoryAtTimeExact" or "HistoryAtTimeMixed"
        or "HistoryModified" or "HistoryModifiedPaged" or "HistoryModifiedReverse" or "HistoryModifiedPagedReverse"
        or "HistoryRelease" or "HistoryReuse"
        || IsMutation(workload) || IsEvent(workload) || workload?.StartsWith("Aggregate.", StringComparison.Ordinal) == true;

    /// <summary>只有这些负载启用事件通知对象，普通数据历史不增加事件模型常驻成本。</summary>
    internal static bool IsEvent(string? workload) => workload is "HistoryEvents" or "HistoryEventsPaged" or "HistoryEventsReverse"
        or "HistoryEventsPagedReverse" or "HistoryEventsFiltered" or "HistoryEventsFilteredPaged"
        or "HistoryEventsFilteredReverse" or "HistoryEventsFilteredPagedReverse" or "HistoryEventsConsume" or "HistoryEventsConsumePaged";

    /// <summary>更新负载在每个计量操作内创建、验证并清理归档，不随迭代数增长。</summary>
    internal static bool IsMutation(string? workload) => MutationWorkload(workload) != null;

    /// <summary>物化与逐项消费使用相同更新事务和验证内容，名称仅选择返回值的消费方式。</summary>
    internal static string? MutationWorkload(string? workload) => workload switch
    {
        "HistoryInsertLifecycle" or "HistoryInsertConsumeLifecycle" => "HistoryInsertLifecycle",
        "HistoryReplaceLifecycle" or "HistoryReplaceConsumeLifecycle" => "HistoryReplaceLifecycle",
        "HistoryUpsertLifecycle" or "HistoryUpsertConsumeLifecycle" => "HistoryUpsertLifecycle",
        "HistoryDeleteAtTimeLifecycle" or "HistoryDeleteAtTimeConsumeLifecycle" => "HistoryDeleteAtTimeLifecycle",
        "HistoryDeleteRangeLifecycle" or "HistoryDeleteRangeConsumeLifecycle" => "HistoryDeleteRangeLifecycle",
        "HistoryDeleteModifiedLifecycle" or "HistoryDeleteModifiedConsumeLifecycle" => "HistoryDeleteModifiedLifecycle",
        _ => null
    };

    /// <summary>逐项历史值场景独立计量，不能替换需要完整可变数组的原场景。</summary>
    internal static bool ConsumesValues(string workload) => workload is "HistoryInsertConsumeLifecycle" or "HistoryReplaceConsumeLifecycle"
        or "HistoryUpsertConsumeLifecycle" or "HistoryDeleteAtTimeConsumeLifecycle" or "HistoryDeleteRangeConsumeLifecycle"
        or "HistoryDeleteModifiedConsumeLifecycle";

    /// <summary>修改读取独立准备一次替换，只读取该次替换前的完整旧值。</summary>
    internal static bool IsModified(string workload) => workload is "HistoryModified" or "HistoryModifiedPaged"
        or "HistoryModifiedReverse" or "HistoryModifiedPagedReverse";

    /// <summary>请求时刻同时包含缺失点、倒序点、重复点和插值点，以输入位置保留各自语义。</summary>
    internal static int TimeOffsetMilliseconds(string workload, int index) => workload switch
    {
        "HistoryAtTimeExact" => index * 1000,
        "HistoryAtTimeMixed" => (index % 4) switch
        {
            0 => -1000,
            1 or 2 => (SampleCount - 2 - index / 4) * 1000,
            _ => index / 4 * 1000 + 500
        },
        _ => index * 1000 + 500
    };

    /// <summary>线性 Double 序列保证每个原始点和半秒插值均有独立、精确的业务预期。</summary>
    internal static double Value(int index) => index * 2.0;
}
