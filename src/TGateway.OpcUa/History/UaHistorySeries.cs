using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 一个节点的时间有序当前值与修改档案，全部访问由所属存储的提交锁保护。
/// </summary>
internal sealed class UaHistorySeries
{
    /// <summary>
    /// 同一来源时间最多一个当前值，二分定位后插入或替换。
    /// </summary>
    internal List<UaHistoryRecord> Current { get; } = new();

    /// <summary>
    /// 旧值按来源时间递增、同点修改时间递减排列，同修改时间保持提交顺序；正文与当前值共享，可变元数据独立。
    /// </summary>
    internal List<UaHistoryRecord> Modified { get; } = new();

    /// <summary>
    /// 注释按来源时间及创建时间组合排序，同一原始值可以拥有多个独立注释。
    /// </summary>
    internal List<UaHistoryAnnotation> Annotations { get; } = new();

    /// <summary>
    /// 当前事件按来源时间与EventId排序，同一时刻可有多条事件，修改档案不进入此索引。
    /// </summary>
    internal List<UaHistoryEventRecord> Events { get; } = new();

    /// <summary>
    /// 事件身份用于常数时间检查重复或定位替换，不以时间戳代替唯一EventId。
    /// </summary>
    internal Dictionary<string, UaHistoryEventRecord> EventIds { get; } = new(System.StringComparer.Ordinal);

    /// <summary>
    /// 被替换或删除的事件保留准确旧字段与提交作者，按旧事件时间稳定排序。
    /// </summary>
    internal List<UaHistoryEventRecord> ModifiedEvents { get; } = new();

    /// <summary>
    /// 同节点数据、注释和事件共同占用记录预算，任一入口不能绕过容量限制。
    /// </summary>
    internal int Count => Current.Count + Modified.Count + Annotations.Count + Events.Count + ModifiedEvents.Count;
}
