using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一轮同步发布的临时选择状态，失败时原监控队列与触发资格保持不变。</summary>
internal struct UaMonitoredItemPublication
{
    /// <summary>本轮操作的原监控项，提交前仅借用其稳定队列。</summary>
    private readonly UaMonitoredItemState _item;

    /// <summary>有待发布事件时才拥有本轮顺序游标，数据项与空事件项不分配游标。</summary>
    private readonly UaEventPublicationCursor? _events;

    /// <summary>顺序发布列表用原项身份匹配下一轮位置，触发链接索引也由同一身份建立。</summary>
    internal readonly uint ItemId => _item.Id;

    /// <summary>数据预览的初始队列长度及已选择数量。</summary>
    private readonly int _queued;

    /// <summary>本轮越过的通知和拒绝事件总数，成功时按此数推进原队列。</summary>
    private int _taken;

    /// <summary>空队列的标准重发资格只由本轮本地状态消费。</summary>
    private bool _resend;

    /// <summary>内层链接可以仅提交触发资格，此类选择不拥有也不推进外层保留的队列。</summary>
    internal bool OwnsReservation { get; }

    /// <summary>触发链接只修改本轮资格，编码失败不会提前触发后继项。</summary>
    internal bool Triggered { get; set; }

    /// <summary>本轮已读取通知或跳过撤权事件时，空消息也需要提交对应游标。</summary>
    internal readonly bool RequiresCommit => _taken != 0;

    /// <summary>异常前需要保存已拒绝事件，即使本轮尚未成功投影下一条合法通知。</summary>
    internal readonly bool HasRejectedEvents => _events?.DiscardedEvents != null;

    /// <summary>固定本轮数据区间及事件游标，调用者持有订阅管理器锁。</summary>
    internal UaMonitoredItemPublication(UaMonitoredItemState item, int queued, bool resend, UaEventPublicationCursor? events, bool ownsReservation = true)
    {
        _item = item;
        _queued = queued;
        _resend = resend;
        _events = events;
        OwnsReservation = ownsReservation;
        Triggered = item.Triggered;
    }

    /// <summary>资格与剩余数量均针对本轮预览，不受原队列尚未提交的数量干扰。</summary>
    internal bool HasNotifications
    {
        get
        {
            if (_item.RefreshPublicationAccess()) this = _item.PreparePublication();
            if (_events != null) _taken += _item.PrunePublication(_events, _taken, ref _events.DiscardedEvents);
            Triggered |= _item.TakePublicationTrigger();
            return (_item.Mode == MonitoringMode.Reporting || Triggered)
                && (_item.IsEvent ? _events?.HasNotifications == true : _taken < _queued || _resend);
        }
    }

    /// <summary>投影一份原数据，保留原队列中未经时标裁剪的快照。</summary>
    internal void Take(MonitoredItemNotification notification)
    {
        _item.PreviewData(_taken, notification);
        _taken++;
        _resend = false;
        if (_taken >= _queued) Triggered = false;
    }

    /// <summary>事件字段和访问证明属于本轮响应，原事件仅推进临时游标。</summary>
    internal EventFieldList TakeEvent(List<UaNotificationAccess> access)
    {
        var result = _item.PreviewEvent(_events!, access);
        _taken++;
        if (!_events!.HasNotifications) Triggered = false;
        return result;
    }

    /// <summary>内层编码完全成功后一次性确认所选数量及触发状态。</summary>
    internal readonly void Commit()
    {
        if (OwnsReservation) _item.CommitPublication(_taken, Triggered);
        else if (Triggered) _item.TriggerPublication();
    }

    /// <summary>内层触发占位不拥有队列，不得释放外层保留；真正预览在成功和异常出口统一释放。</summary>
    internal readonly void Release()
    {
        if (OwnsReservation) _item.ReleasePublication();
    }

    /// <summary>失败只清除本轮明确拒绝的事件，已预览但仍授权的通知继续等待发布。</summary>
    internal readonly void DiscardRejectedEvents()
    {
        if (_events?.DiscardedEvents is { } discarded) _item.DiscardPublicationEvents(discarded);
    }
}
