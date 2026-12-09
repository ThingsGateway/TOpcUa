using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>同一轮同步发布的选择副本共同推进此游标，平时借用原队列，重入修改前冻结原事件顺序。</summary>
internal sealed class UaEventPublicationCursor
{
    /// <summary>本轮尚未投影的普通事件区间，原环形槽位在提交时才清理。</summary>
    internal int Head, Remaining;

    /// <summary>普通事件的绝对读位置，用于穿插原溢出标记及条件刷新。</summary>
    internal ulong Position;

    /// <summary>队首合并溢出与其余按位置排列的溢出标记均借用原对象。</summary>
    internal UaEvent? StartOverflow;

    /// <summary>持有值类型枚举器，预览不从原溢出目录移除条目。</summary>
    internal Queue<UaEventOverflow>.Enumerator Overflows;

    /// <summary>已经推进到的下一个溢出标记；空值表示本轮标记已耗尽。</summary>
    internal UaEventOverflow? NextOverflow;

    /// <summary>刷新数组与原起点只读借用，全部成功后由原队列推进。</summary>
    internal UaConditionRefresh? Refresh;

    /// <summary>当前刷新元素位置与普通事件之间的顺序边界。</summary>
    internal int RefreshIndex;

    /// <summary>刷新开始的普通事件绝对位置。</summary>
    internal ulong RefreshPosition;

    /// <summary>仅事件拒绝路径记录原逻辑序号，失败后清除撤权项而保留仍授权的通知。</summary>
    internal List<int>? DiscardedEvents;

    /// <summary>只有同步回调修改在途队列时才冻结原顺序，普通发布继续直接借用环。</summary>
    internal UaEventPublicationEntry[]? Snapshot;

    /// <summary>冻结前已预览或拒绝的逻辑条数，也是冻结数组的下一读取位置。</summary>
    internal int Consumed;

    /// <summary>冻结刷新元素保留原序列身份，提交不得消费回调中新建的刷新。</summary>
    internal UaConditionRefresh? SnapshotRefresh;

    /// <summary>禁用或清空已重置普通环，旧位置不能再匹配之后重新入队的事件。</summary>
    internal bool QueueReset;

    /// <summary>数据、溢出或刷新有任一剩余内容时仍可投影下一项。</summary>
    internal bool HasNotifications => Snapshot is { } entries ? Consumed < entries.Length
        : Remaining != 0 || StartOverflow != null || NextOverflow != null || Refresh != null;
}

/// <summary>同步重入时保留原事件与所属位置，提交只删除原轮次实际拥有的条目。</summary>
/// <param name="Value">不可变的原事件引用。</param>
/// <param name="Position">普通环绝对位置或独立刷新索引。</param>
/// <param name="Kind">区分普通事件、队首溢出、定位溢出和独立刷新。</param>
internal readonly record struct UaEventPublicationEntry(UaEvent Value, ulong Position, byte Kind)
{
    /// <summary>普通环以绝对位置和引用共同匹配，后续复用同一事件也不会被误删。</summary>
    internal const byte Queued = 0;
    /// <summary>丢弃最旧策略的合并溢出位。</summary>
    internal const byte StartOverflow = 1;
    /// <summary>保留最旧策略的有序溢出位。</summary>
    internal const byte PositionedOverflow = 2;
    /// <summary>默认独立刷新序列的原数组槽位。</summary>
    internal const byte Refresh = 3;
}
