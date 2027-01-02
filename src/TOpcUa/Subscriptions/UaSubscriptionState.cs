using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 单个订阅的发布周期、监控项和重传所有权，由服务器订阅管理器在同一锁内驱动。
/// </summary>
internal sealed class UaSubscriptionState
{
    /// <summary>
    /// Lifetime 至少为 KeepAlive 的三倍，计数上限防止乘法溢出和不受控长寿命配置。
    /// </summary>
    private const uint LifetimeMultiplier = 3, MaximumKeepAliveCount = 10000, MaximumLifetimeCount = 1000000;
    /// <summary>
    /// 发布毫秒与 TimeProvider 每秒刻度之间的换算，保留迟到回调尚未消费的周期余量。
    /// </summary>
    private const int MillisecondsPerSecond = 1000;
    /// <summary>
    /// 最近一次发布周期的单调时间戳。
    /// </summary>
    private long _lastPublishing;
    /// <summary>
    /// 未取得 Publish 请求的周期数和未发送通知的周期数。
    /// </summary>
    private ulong _lifetime, _keepAlive;
    /// <summary>
    /// 创建后第一个发布周期即返回保活，不必等到最大保活计数。
    /// </summary>
    private bool _initial = true;
    /// <summary>
    /// 下一个非零通知序号；保活只公布它，不推进它。
    /// </summary>
    private uint _nextSequence = 1;
    /// <summary>
    /// 详细诊断仅由原订阅锁写入，采集开关采用服务器的只读可见状态，不获取模型转换锁。
    /// </summary>
    private readonly UaServerDiagnostics? _diagnostics;
    /// <summary>
    /// 连续等待发布的多个周期只形成一次LATE事件，真正消费请求后才结束该段迟到状态。
    /// </summary>
    private bool _late;
    /// <summary>
    /// 权限查询可在模型锁内发生，原子拥有者快照避免模型锁反向等待订阅锁。
    /// </summary>
    private UaSubscriptionDiagnosticIdentity _diagnosticIdentity = new(default, true);
    /// <summary>
    /// 累计诊断字段不与响应共享，当前资源字段在读取时由真实状态填入。
    /// </summary>
    internal SubscriptionDiagnosticsDataType Counters { get; } = new();
    /// <summary>
    /// 客户端应用URI随订阅拥有者保留，孤立和进程恢复后仍可正确区分同应用与不同应用转移。
    /// </summary>
    internal string? ClientApplicationUri { get; set; }
    /// <summary>
    /// 没有服务器诊断模型的内部管理器仍可采集，服务器停采时不增加详细累计值。
    /// </summary>
    internal bool CollectDiagnostics => _diagnostics?.Enabled != false;
    /// <summary>
    /// 缓存与顺序表共同保存有界未确认消息，序号回绕不改变淘汰顺序。
    /// </summary>
    private readonly Dictionary<uint, UaRetainedNotification> _retransmissions = new();
    /// <summary>
    /// 重传消息的实际发送次序，与无符号数值排序分开。
    /// </summary>
    private readonly LinkedList<uint> _retransmissionOrder = new();
    /// <summary>
    /// 单订阅字节限额和共享服务器账本只在显式启用时参与选择和退场。
    /// </summary>
    private readonly long _maximumRetransmissionBytes;
    /// <summary>同一管理器的可选重传总额度，活动操作均持有原订阅锁。</summary>
    private readonly UaRetransmissionBudget? _retransmissionBudget;
    /// <summary>本订阅已登记的逻辑字节；同一条消息确认、淘汰或退场时只归还一次。</summary>
    private long _retransmissionBytes;

    /// <summary>整个进程每种发布容器最多保留一份256项工作区，超大响应和并发归还的多余容器直接释放。</summary>
    private const int MaximumRetainedPublishCapacity = 256;

    /// <summary>原子租出整份编码工作区，并发和重入不能借用同一列表；归还前清空每项正文。</summary>
    private static List<MonitoredItemNotification>? _notificationBatch;

    /// <summary>事件工作区归还前解除全部事件引用，多个订阅共用一个有界空列表。</summary>
    private static List<EventFieldList>? _eventBatch;

    /// <summary>节点访问证明只在当前发布内借用；归还空列表后，原节点仅由独占重传记录持有。</summary>
    private static List<UaNotificationAccess>? _accessBatch;

    /// <summary>
    /// 全服务器唯一订阅身份，不随会话转移而变化。
    /// </summary>
    internal uint Id { get; }
    /// <summary>
    /// 当前拥有订阅的会话认证身份。
    /// </summary>
    internal UaNodeId Session
    {
        get => Volatile.Read(ref _diagnosticIdentity).Session;
        set => Volatile.Write(ref _diagnosticIdentity, new(value, true));
    }

    /// <summary>
    /// 访问检查固定同一代完整身份，节点准入不读取多字段结构的撕裂值，也不获取状态锁。
    /// </summary>
    internal UaSubscriptionDiagnosticIdentity DiagnosticIdentity => Volatile.Read(ref _diagnosticIdentity);

    /// <summary>
    /// 目录删除前立即撤销动态诊断的原实例访问，旧节点尚未退场时也不能继续读取正文。
    /// </summary>
    internal void RetireDiagnostics() => Volatile.Write(ref _diagnosticIdentity, new(Session, false));

    /// <summary>退出主目录并结算监控项后释放其引用和重传正文，旧诊断节点只保留累计状态。</summary>
    internal void ReleaseRetiredResources()
    {
        Items.Clear();
        ClearRetransmissions();
        Authorization = null;
    }
    /// <summary>
    /// 会话关闭后仍保留认证所有者，用于后继会话转移时的访问检查。
    /// </summary>
    internal UaSubscriptionOwner Owner { get; set; }
    /// <summary>
    /// 当前会话授权上下文，可信宿主直接创建的订阅可不携带线上身份。
    /// </summary>
    internal UaAuthorizationContext? Authorization { get; set; }
    /// <summary>
    /// 本订阅独占的监控项，不与其他会话共享服务模型。
    /// </summary>
    internal Dictionary<uint, UaMonitoredItemState> Items { get; } = new();
    /// <summary>
    /// 修订后的发布间隔，单位毫秒。
    /// </summary>
    internal double PublishingInterval { get; private set; }
    /// <summary>
    /// 修订后的无 Publish 生存周期数。
    /// </summary>
    internal uint LifetimeCount { get; private set; }
    /// <summary>
    /// 修订后的保活周期数。
    /// </summary>
    internal uint KeepAliveCount { get; private set; }
    /// <summary>
    /// 本订阅每次响应允许输出的通知项数。
    /// </summary>
    internal int MaximumNotifications { get; private set; }
    /// <summary>
    /// 暂停发布仍然采样与保活，排队数据等恢复后再报告。
    /// </summary>
    internal bool PublishingEnabled { get; set; }
    /// <summary>
    /// 服务器在同一会话的就绪订阅间按优先级调度。
    /// </summary>
    internal byte Priority { get; private set; }
    /// <summary>
    /// 同优先级按最后选择次序轮转，避免一个订阅持续占用 Publish 队列。
    /// </summary>
    internal ulong LastSelected { get; set; }
    /// <summary>
    /// 当前发布周期已到达或还有上次未发送完的通知。
    /// </summary>
    internal bool Ready { get; private set; }

    /// <summary>
    /// 只有标准方法成功设置的订阅进入检查点；普通订阅不因服务器配置了存储而自动持久化。
    /// </summary>
    internal bool Durable { get; private set; }

    /// <summary>
    /// 新进程恢复后尚无认证上下文，重新转移前暂停采样和事件接纳，不把空上下文当成可信宿主。
    /// </summary>
    internal bool AwaitingTransfer { get; private set; }

    /// <summary>
    /// 请求小时数与发布周期数分开保存，修改发布周期后仍按标准ModifySubscription合同修订寿命。
    /// </summary>
    internal uint DurableLifetimeInHours { get; private set; }

    /// <summary>
    /// 固定身份后修订完整参数，创建时不启动独立计时器。
    /// </summary>
    internal UaSubscriptionState(uint id, UaNodeId session, CreateSubscriptionRequest request, UaSubscriptionOptions options, long now,
        UaServerDiagnostics? diagnostics = null, UaRetransmissionBudget? retransmissionBudget = null)
    {
        _diagnostics = diagnostics;
        _maximumRetransmissionBytes = options.MaximumRetransmissionBytesPerSubscription;
        _retransmissionBudget = retransmissionBudget;
        Id = id;
        Session = session;
        PublishingEnabled = request.PublishingEnabled;
        Revise(request.RequestedPublishingInterval, request.RequestedLifetimeCount, request.RequestedMaxKeepAliveCount,
            request.MaxNotificationsPerPublish, request.Priority, options, now);
    }

    /// <summary>
    /// 参数修订使用有界整数运算，保留发布开关；修改成功重置生存计数及发布基准。
    /// </summary>
    internal void Revise(double interval, uint lifetime, uint keepAlive, uint notifications, byte priority, UaSubscriptionOptions options, long now)
    {
        PublishingInterval = options.ReviseInterval(interval);
        KeepAliveCount = Math.Clamp(keepAlive, 1, MaximumKeepAliveCount);
        LifetimeCount = Math.Max(Math.Clamp(lifetime, 1, Durable ? uint.MaxValue : MaximumLifetimeCount), KeepAliveCount * LifetimeMultiplier);
        MaximumNotifications = notifications == 0 ? options.MaximumNotificationsPerPublish
            : (int)Math.Min(notifications, (uint)options.MaximumNotificationsPerPublish);
        Priority = priority;
        _lastPublishing = now;
        _lifetime = _keepAlive = 0;
    }

    /// <summary>
    /// 以实际经过周期更新保活与生存计数，调度延迟不能悄悄延长订阅期限。
    /// </summary>
    internal bool Advance(TimeProvider clock, long now, bool hasPublishRequest)
    {
        var elapsed = clock.GetElapsedTime(_lastPublishing, now).TotalMilliseconds;
        if (elapsed < PublishingInterval)
            return true;
        var periods = (ulong)Math.Min(uint.MaxValue, Math.Floor(elapsed / PublishingInterval));
        _lastPublishing = unchecked(_lastPublishing + (long)(periods * PublishingInterval * clock.TimestampFrequency / MillisecondsPerSecond));
        _lifetime = hasPublishRequest ? 0 : _lifetime + periods;
        _keepAlive += periods;
        if (_lifetime >= LifetimeCount)
            return false;
        var waiting = Ready || periods > 1 && (_initial || HasNotifications() || _keepAlive - 1 >= KeepAliveCount);
        var late = !AwaitingTransfer && waiting && !hasPublishRequest;
        if (late && !_late && CollectDiagnostics)
            Counters.LatePublishRequestCount = UaServerDiagnostics.Increment(Counters.LatePublishRequestCount);
        _late = late;
        if (!AwaitingTransfer) Ready |= _initial || _keepAlive >= KeepAliveCount || HasNotifications();
        return true;
    }

    /// <summary>
    /// 只扫描具有报告资格的项，发布禁用期间队列继续保留。
    /// </summary>
    internal bool HasNotifications()
    {
        if (!PublishingEnabled)
            return false;
        UaMonitoredItemState? reserved = null;
        try
        {
            foreach (var item in Items.Values)
            {
                if (!item.TryReservePublication()) continue;
                reserved = item;
                if (item.HasNotifications) return true;
                item.ReleasePublication();
                reserved = null;
            }
            return false;
        }
        finally
        {
            reserved?.ReleasePublication();
        }
    }

    /// <summary>
    /// 服务访问订阅后恢复生存计数，不修改已经安排的采样或发布周期。
    /// </summary>
    internal void Touch()
    {
        _lifetime = 0;
    }

    /// <summary>
    /// 持久化寿命至少为三个保活周期；用六十四位计算小时到毫秒，最终周期数饱和到UInt32上限。
    /// </summary>
    internal void SetDurable(uint lifetimeInHours)
    {
        var milliseconds = (ulong)lifetimeInHours * (ulong)(TimeSpan.TicksPerHour / TimeSpan.TicksPerMillisecond);
        var periods = Math.Floor(milliseconds / PublishingInterval);
        LifetimeCount = (uint)Math.Min(uint.MaxValue, Math.Max(periods, (ulong)KeepAliveCount * LifetimeMultiplier));
        DurableLifetimeInHours = lifetimeInHours;
        Durable = true;
        Touch();
    }

    /// <summary>
    /// 只唤醒Reporting数据项，保留发布开关、周期、原队列和重传缓存，禁止事件重放或触发Sampling项。
    /// </summary>
    internal void ResendData()
    {
        foreach (var item in Items.Values) item.ResendData();
        Ready |= HasNotifications();
    }

    /// <summary>
    /// 每轮从各监控项依序取一个值，触发关联可在同次或后继 Publish 报告采样队列。
    /// </summary>
    internal NotificationMessage Publish(DateTime now, UaSubscriptionOptions options)
    {
        List<MonitoredItemNotification>? notifications = null;
        List<EventFieldList>? events = null;
        List<UaNotificationAccess>? access = null;
        List<UaMonitoredItemPublication>? selections = null;
        Dictionary<uint, int>? selectionIndices = null;
        var committed = false;
        var released = false;
        UaMonitoredItemState? pendingReservation = null;
        try
        {
            var collect = CollectDiagnostics;
            if (collect) Counters.PublishRequestCount = UaServerDiagnostics.Increment(Counters.PublishRequestCount);
            var count = 0;
            var notificationCount = 0;
            if (PublishingEnabled)
            {
                var progressed = true;
                while (progressed && count < MaximumNotifications)
                {
                    progressed = false;
                    var selectionCursor = 0;
                    foreach (var item in Items.Values)
                    {
                        var selectionIndex = -1;
                        if (selectionIndices != null)
                        {
                            if (selectionIndices.TryGetValue(item.Id, out var index)) selectionIndex = index;
                        }
                        else if (selections != null && selectionCursor < selections.Count && selections[selectionCursor].ItemId == item.Id)
                            selectionIndex = selectionCursor++;
                        if (selectionIndex >= 0 && !selections![selectionIndex].OwnsReservation) continue;
                        if (selectionIndex < 0)
                        {
                            if (!item.TryReservePublication()) continue;
                            pendingReservation = item;
                        }
                        var selection = selectionIndex < 0 ? item.PreparePublication() : selections![selectionIndex];
                        if (!selection.HasNotifications)
                        {
                            if (selectionIndex >= 0 || selection.RequiresCommit)
                            {
                                StorePublication(ref selections, ref selectionIndices, ref selectionIndex, ref selectionCursor, selection);
                                pendingReservation = null;
                            }
                            else
                            {
                                item.ReleasePublication();
                                pendingReservation = null;
                            }
                            continue;
                        }
                        if (selection.HasRejectedEvents)
                        {
                            StorePublication(ref selections, ref selectionIndices, ref selectionIndex, ref selectionCursor, selection);
                            pendingReservation = null;
                        }
                        access ??= Interlocked.Exchange(ref _accessBatch, null) ?? new List<UaNotificationAccess>();
                        if (item.IsEvent)
                            (events ??= Interlocked.Exchange(ref _eventBatch, null) ?? new List<EventFieldList>()).Add(selection.TakeEvent(access));
                        else
                        {
                            notifications ??= Interlocked.Exchange(ref _notificationBatch, null) ?? new List<MonitoredItemNotification>();
                            if (notificationCount < notifications.Count)
                                selection.Take(notifications[notificationCount]);
                            else
                            {
                                var notification = new MonitoredItemNotification();
                                selection.Take(notification);
                                notifications.Add(notification);
                            }
                            notificationCount++;
                        }
                        StorePublication(ref selections, ref selectionIndices, ref selectionIndex, ref selectionCursor, selection);
                        pendingReservation = null;
                        item.AddNotificationAccess(access);
                        count++;
                        progressed = true;
                        foreach (var linked in item.Links)
                            if (Items.TryGetValue(linked, out var target) && target.Mode == MonitoringMode.Sampling)
                            {
                                selectionIndices ??= IndexPublications(selections!);
                                var targetIndex = selectionIndices.TryGetValue(linked, out var existing) ? existing : -1;
                                UaMonitoredItemPublication targetSelection;
                                if (targetIndex >= 0) targetSelection = selections![targetIndex];
                                else if (target.TryReservePublication())
                                {
                                    pendingReservation = target;
                                    targetSelection = target.PreparePublication();
                                }
                                else targetSelection = new UaMonitoredItemPublication(target, 0, false, null, ownsReservation: false);
                                targetSelection.Triggered = true;
                                StorePublication(ref selections, ref selectionIndices, ref targetIndex, ref selectionCursor, targetSelection);
                                pendingReservation = null;
                            }
                        if (count == MaximumNotifications)
                            break;
                    }
                }
            }
            var bodies = notifications == null && events == null ? Array.Empty<UaExtensionObject>()
                : new UaExtensionObject[(notifications == null ? 0 : 1) + (events == null ? 0 : 1)];
            if (notifications != null)
            {
                if (notifications.Count > notificationCount)
                    notifications.RemoveRange(notificationCount, notifications.Count - notificationCount);
                bodies[0] = EncodeDataChanges(notifications);
            }
            if (events != null)
                bodies[^1] = EncodeEvents(events);
            var message = new NotificationMessage
            {
                SequenceNumber = _nextSequence,
                PublishTime = now,
                NotificationData = bodies
            };
            var charge = count == 0 ? 0 : RetransmissionCharge(bodies, access!.Count);
            var retain = count != 0 && _diagnosticIdentity.Active && CanRetain(charge, _retransmissionBytes);
            var result = retain ? CloneMessage(message) : message;
            committed = true;
            if (selections != null)
            {
                foreach (var selection in selections)
                {
                    selection.Commit();
                    selection.Release();
                }
            }
            released = true;
            _initial = false;
            _late = false;
            _keepAlive = _lifetime = 0;
            if (collect)
            {
                Counters.DataChangeNotificationsCount = UaServerDiagnostics.Add(Counters.DataChangeNotificationsCount, (uint)(notifications?.Count ?? 0));
                Counters.EventNotificationsCount = UaServerDiagnostics.Add(Counters.EventNotificationsCount, (uint)(events?.Count ?? 0));
                Counters.NotificationsCount = UaServerDiagnostics.Add(Counters.NotificationsCount, (uint)count);
            }
            if (count != 0)
            {
                _nextSequence = _nextSequence == uint.MaxValue ? 1 : _nextSequence + 1;
                if (retain)
                    RetainPublishedMessage(message, access!, charge, options, collect);
                else if (collect) Counters.DiscardedMessageCount = UaServerDiagnostics.Increment(Counters.DiscardedMessageCount);
            }
            Ready = HasNotifications();
            return result;
        }
        catch
        {
            if (!committed && selections != null)
                foreach (var selection in selections) selection.DiscardRejectedEvents();
            throw;
        }
        finally
        {
            pendingReservation?.ReleasePublication();
            if (!released && selections != null)
                foreach (var selection in selections) selection.Release();
            if (notifications != null)
                foreach (var notification in notifications)
                    notification.Value = default;
            events?.Clear();
            access?.Clear();
            if (notifications?.Capacity <= MaximumRetainedPublishCapacity) Interlocked.CompareExchange(ref _notificationBatch, notifications, null);
            if (events?.Capacity <= MaximumRetainedPublishCapacity) Interlocked.CompareExchange(ref _eventBatch, events, null);
            if (access?.Capacity <= MaximumRetainedPublishCapacity) Interlocked.CompareExchange(ref _accessBatch, access, null);
        }
    }

    /// <summary>普通轮次按原项顺序追加；触发或动态授权改变选择顺序后用按需索引，避免反复插入移动整份列表。</summary>
    private static void StorePublication(ref List<UaMonitoredItemPublication>? selections, ref Dictionary<uint, int>? indices,
        ref int index, ref int cursor, UaMonitoredItemPublication selection)
    {
        if (index >= 0)
        {
            selections![index] = selection;
            return;
        }
        selections ??= new List<UaMonitoredItemPublication>();
        if (indices == null && cursor < selections.Count) indices = IndexPublications(selections);
        index = selections.Count;
        selections.Add(selection);
        if (indices == null) cursor++;
        else indices.Add(selection.ItemId, index);
    }

    /// <summary>仅为已选择项建立整数位置索引，后续列表扩容不影响索引，也不保存集合内部引用。</summary>
    private static Dictionary<uint, int> IndexPublications(List<UaMonitoredItemPublication> selections)
    {
        var indices = new Dictionary<uint, int>(selections.Count);
        for (var index = 0; index < selections.Count; index++) indices.Add(selections[index].ItemId, index);
        return indices;
    }

    /// <summary>数据变化仅同步借用当前批次，逐项沿生成编码器写出，省去临时数组和外层模型；正文仍由消息独占。</summary>
    private static UaExtensionObject EncodeDataChanges(List<MonitoredItemNotification> notifications)
    {
        var buffer = UaMessageEncoding.RentEncodingBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer);
            writer.EnterStructure();
            try
            {
                writer.WriteArrayLength(notifications.Count);
                foreach (var notification in notifications)
                    UaProtocolCodec.WriteMonitoredItemNotification(ref writer, notification);
                writer.WriteArrayLength(-1);
            }
            finally
            {
                writer.ExitStructure();
            }
            return new UaExtensionObject(new UaNodeId(UaBinaryEncodingIds.DataChangeNotification),
                (byte)UaExtensionObjectEncodings.Binary, buffer.Span.ToArray());
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
        }
    }

    /// <summary>事件批次保留原顺序并由生成编码器处理完整字段，编码结束即释放临时缓冲，消息只持有自己的正文。</summary>
    private static UaExtensionObject EncodeEvents(List<EventFieldList> events)
    {
        var buffer = UaMessageEncoding.RentEncodingBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer);
            writer.EnterStructure();
            try
            {
                writer.WriteArrayLength(events.Count);
                foreach (var value in events)
                    UaProtocolCodec.WriteEventFieldList(ref writer, value);
            }
            finally
            {
                writer.ExitStructure();
            }
            return new UaExtensionObject(new UaNodeId(UaBinaryEncodingIds.EventNotificationList),
                (byte)UaExtensionObjectEncodings.Binary, buffer.Span.ToArray());
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
        }
    }

    /// <summary>
    /// 确认必须属于本订阅的现存消息，重复确认返回未知序号而不是伪成功。
    /// </summary>
    internal uint Acknowledge(uint sequence)
    {
        if (!_retransmissions.Remove(sequence, out var retained))
            return UaStatusCodes.BadSequenceNumberUnknown;
        _retransmissionOrder.Remove(sequence);
        AdjustRetransmissionBytes(-retained.Bytes);
        return UaStatusCodes.Good;
    }

    /// <summary>完整独占扩展正文、访问证明数组与每条消息的固定元数据一次计费，节点模型仍归地址空间所有。</summary>
    private long RetransmissionCharge(UaExtensionObject[] bodies, int accessCount)
    {
        if (_maximumRetransmissionBytes == 0 && _retransmissionBudget == null) return 0;
        const int messageAndIndexBytes = 128;
        return messageAndIndexBytes + UaValueOperations.RetainedBytes(new UaVariant(UaBuiltInType.ExtensionObject, bodies, true))
            + UaValueOperations.ArrayRetainedBytes(accessCount, Unsafe.SizeOf<UaNotificationAccess>());
    }

    /// <summary>一次同时核对本订阅和全服务器余额，避免为永远放不下的消息淘汰可用旧记录。</summary>
    private bool CanRetain(long added, long released) =>
        (_maximumRetransmissionBytes == 0 || added <= _maximumRetransmissionBytes - (_retransmissionBytes - released))
        && (_retransmissionBudget?.CanReplace(released, added) ?? true);

    /// <summary>已提交的通知按发送顺序腾出消息和字节额度，再保存该次发布的访问凭据快照。</summary>
    private void RetainPublishedMessage(NotificationMessage message, List<UaNotificationAccess> access, long charge, UaSubscriptionOptions options, bool collect)
    {
        while (_retransmissionOrder.Count >= options.MaximumRetransmissionMessages || !CanRetain(charge, 0))
        {
            var sequence = _retransmissionOrder.First!.Value;
            var oldest = _retransmissions[sequence];
            _retransmissions.Remove(sequence);
            _retransmissionOrder.RemoveFirst();
            AdjustRetransmissionBytes(-oldest.Bytes);
            if (collect) Counters.DiscardedMessageCount = UaServerDiagnostics.Increment(Counters.DiscardedMessageCount);
        }
        StoreRetransmission(message, access.ToArray(), charge);
    }

    /// <summary>消息、权限证明、入账大小和发送次序在同一个订阅事务中登记。</summary>
    private void StoreRetransmission(NotificationMessage message, UaNotificationAccess[] access, long bytes)
    {
        _retransmissions.Add(message.SequenceNumber, new(message, access, bytes));
        _retransmissionOrder.AddLast(message.SequenceNumber);
        AdjustRetransmissionBytes(bytes);
    }

    /// <summary>按首次计费值同步调整本地和共享账本，退场不再遍历编码正文。</summary>
    private void AdjustRetransmissionBytes(long delta)
    {
        _retransmissionBytes += delta;
        _retransmissionBudget?.Adjust(delta);
    }

    /// <summary>主体更换、删除和停机均整批解除旧消息，并归还仍登记的全部字节。</summary>
    private void ClearRetransmissions()
    {
        _retransmissions.Clear();
        _retransmissionOrder.Clear();
        AdjustRetransmissionBytes(-_retransmissionBytes);
    }

    /// <summary>
    /// 关闭生存期或转移时生成独立状态通知，状态消息占用标准通知序号但不伪装成保活。
    /// </summary>
    internal NotificationMessage Status(DateTime now, uint status)
    {
        var message = new NotificationMessage
        {
            SequenceNumber = _nextSequence,
            PublishTime = now,
            NotificationData = new[] { UaMessageEncoding.EncodeExtension(new StatusChangeNotification { Status = status }) }
        };
        _nextSequence = _nextSequence == uint.MaxValue ? 1 : _nextSequence + 1;
        return message;
    }

    /// <summary>
    /// 提交新会话后重新开始生存与保活计数，授权通过的同主体队列和重传继续保留。
    /// </summary>
    internal void Transfer(UaNodeId session, UaSubscriptionOwner owner, bool sendInitialValues, TimeProvider clock,
        UaAuthorizationContext? authorization = null)
    {
        if (CollectDiagnostics)
        {
            if (string.Equals(ClientApplicationUri, authorization?.User.ApplicationUri, StringComparison.Ordinal))
                Counters.TransferredToSameClientCount = UaServerDiagnostics.Increment(Counters.TransferredToSameClientCount);
            else Counters.TransferredToAltClientCount = UaServerDiagnostics.Increment(Counters.TransferredToAltClientCount);
        }
        Session = session;
        UpdateAuthorization(owner, authorization, clock);
        AwaitingTransfer = false;
        _lifetime = _keepAlive = 0;
        _initial = true;
        _late = false;
        if (sendInitialValues)
        {
            foreach (var item in Items.Values)
            {
                item.ResendInitialValue();
                item.Sample(clock, clock.GetTimestamp());
            }
        }
        Ready = HasNotifications();
    }

    /// <summary>
    /// 重传返回独占正文，调用方不能通过修改响应污染下一次重传。
    /// </summary>
    internal NotificationMessage Republish(uint sequence)
    {
        var collect = CollectDiagnostics;
        if (collect)
        {
            Counters.RepublishRequestCount = UaServerDiagnostics.Increment(Counters.RepublishRequestCount);
            Counters.RepublishMessageRequestCount = UaServerDiagnostics.Increment(Counters.RepublishMessageRequestCount);
        }
        if (!_retransmissions.TryGetValue(sequence, out var retained))
            throw new UaException(UaStatusCodes.BadMessageNotAvailable, "The notification message is not available for retransmission.");
        var status = CheckAccess(Authorization, retained.Access);
        if (status != UaStatusCodes.Good)
        {
            Acknowledge(sequence);
            throw new UaException(status, "The current session cannot access the cached notification.");
        }
        if (collect) Counters.RepublishMessageCount = UaServerDiagnostics.Increment(Counters.RepublishMessageCount);
        return CloneMessage(retained.Message);
    }

    /// <summary>
    /// 转移检查先于任何所有权变化，已撤权监控项和旧事件来源均不能被新会话接管。
    /// </summary>
    internal uint CheckTransfer(UaAuthorizationContext? authorization)
    {
        foreach (var item in Items.Values)
        {
            var status = item.CheckAccess(authorization);
            if (status != UaStatusCodes.Good) return status;
        }
        foreach (var retained in _retransmissions.Values)
        {
            var status = CheckAccess(authorization, retained.Access);
            if (status != UaStatusCodes.Good) return status;
        }
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 身份切换退休全部旧正文；相同主体重新激活保留可重传消息，并为所有监控项替换上下文。
    /// </summary>
    internal void UpdateAuthorization(UaSubscriptionOwner owner, UaAuthorizationContext? authorization, TimeProvider clock)
    {
        var reset = Owner.TokenType != owner.TokenType || Owner.Key != owner.Key;
        Owner = owner;
        if (!ReferenceEquals(Authorization, authorization)) Authorization?.Retire();
        Authorization = authorization;
        ClientApplicationUri = authorization?.User.ApplicationUri;
        if (reset)
            ClearRetransmissions();
        foreach (var item in Items.Values)
        {
            item.UpdateAuthorization(authorization, reset);
            if (reset) item.Sample(clock, clock.GetTimestamp());
        }
        Ready = HasNotifications();
    }

    /// <summary>
    /// 缓存仍绑定原节点实例，安全模式与角色位在每次重传或转移前重新求值。
    /// </summary>
    private static uint CheckAccess(UaAuthorizationContext? authorization, UaNotificationAccess[] access)
    {
        foreach (var entry in access)
        {
            var status = entry.Check(authorization);
            if (status != UaStatusCodes.Good) return status;
        }
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 发送顺序的序号快照不泄露内部链表，确认后立即反映队列状态。
    /// </summary>
    internal uint[] AvailableSequences()
    {
        if (_retransmissionOrder.Count == 0) return Array.Empty<uint>();
        var values = new uint[_retransmissionOrder.Count];
        _retransmissionOrder.CopyTo(values, 0);
        return values;
    }

    /// <summary>
    /// 调用者已持有订阅管理器锁，所有当前数量与序号来自同一时刻，不推进采样或消费消息。
    /// </summary>
    internal SubscriptionDiagnosticsDataType CaptureDiagnostics(UaNodeId publicSessionId)
    {
        var value = UaDiagnosticProjection.Copy(Counters);
        value.SessionId = publicSessionId;
        value.SubscriptionId = Id;
        value.Priority = Priority;
        value.PublishingInterval = PublishingInterval;
        value.MaxKeepAliveCount = KeepAliveCount;
        value.MaxLifetimeCount = LifetimeCount;
        value.MaxNotificationsPerPublish = (uint)MaximumNotifications;
        value.PublishingEnabled = PublishingEnabled;
        value.CurrentKeepAliveCount = (uint)Math.Min(uint.MaxValue, _keepAlive);
        value.CurrentLifetimeCount = (uint)Math.Min(uint.MaxValue, _lifetime);
        value.UnacknowledgedMessageCount = (uint)_retransmissions.Count;
        value.NextSequenceNumber = _nextSequence;
        value.MonitoredItemCount = (uint)Items.Count;
        value.DisabledMonitoredItemCount = CountDisabledItems();
        return value;
    }

    /// <summary>调用方持有订阅锁时仅提取所需标量，累计字段复用源生成投影。</summary>
    internal UaVariant ReadDiagnostic(UaNodeId publicSessionId, string field) => field switch
    {
        nameof(SubscriptionDiagnosticsDataType.SessionId) => new(UaBuiltInType.NodeId, publicSessionId),
        nameof(SubscriptionDiagnosticsDataType.SubscriptionId) => UaVariant.FromUInt32(Id),
        nameof(SubscriptionDiagnosticsDataType.Priority) => UaVariant.FromByte(Priority),
        nameof(SubscriptionDiagnosticsDataType.PublishingInterval) => UaVariant.FromDouble(PublishingInterval),
        nameof(SubscriptionDiagnosticsDataType.MaxKeepAliveCount) => UaVariant.FromUInt32(KeepAliveCount),
        nameof(SubscriptionDiagnosticsDataType.MaxLifetimeCount) => UaVariant.FromUInt32(LifetimeCount),
        nameof(SubscriptionDiagnosticsDataType.MaxNotificationsPerPublish) => UaVariant.FromUInt32((uint)MaximumNotifications),
        nameof(SubscriptionDiagnosticsDataType.PublishingEnabled) => UaVariant.FromBoolean(PublishingEnabled),
        nameof(SubscriptionDiagnosticsDataType.CurrentKeepAliveCount) => UaVariant.FromUInt32((uint)Math.Min(uint.MaxValue, _keepAlive)),
        nameof(SubscriptionDiagnosticsDataType.CurrentLifetimeCount) => UaVariant.FromUInt32((uint)Math.Min(uint.MaxValue, _lifetime)),
        nameof(SubscriptionDiagnosticsDataType.UnacknowledgedMessageCount) => UaVariant.FromUInt32((uint)_retransmissions.Count),
        nameof(SubscriptionDiagnosticsDataType.NextSequenceNumber) => UaVariant.FromUInt32(_nextSequence),
        nameof(SubscriptionDiagnosticsDataType.MonitoredItemCount) => UaVariant.FromUInt32((uint)Items.Count),
        nameof(SubscriptionDiagnosticsDataType.DisabledMonitoredItemCount) => UaVariant.FromUInt32(CountDisabledItems()),
        _ => UaDiagnosticProjection.Read(Counters, field)
    };

    /// <summary>只在请求禁用项数量或完整快照时统计实际模式，不维护额外生命周期索引。</summary>
    private uint CountDisabledItems()
    {
        uint count = 0;
        foreach (var item in Items.Values)
            if (item.Mode == MonitoringMode.Disabled) count++;
        return count;
    }

    /// <summary>
    /// 实际队列丢失按数据与事件分别累计，删除监控项不清除所属订阅已经发生的损失。
    /// </summary>
    internal void RecordQueueOverflow(bool events, uint count = 1)
    {
        if (!CollectDiagnostics) return;
        if (events) Counters.EventQueueOverflowCount = UaServerDiagnostics.Add(Counters.EventQueueOverflowCount, count);
        else Counters.MonitoringQueueOverflowCount = UaServerDiagnostics.Add(Counters.MonitoringQueueOverflowCount, count);
    }

    /// <summary>
    /// 编码正文仍是可变字节数组，逐份复制以保持缓存和每个响应之间的所有权。
    /// </summary>
    private static NotificationMessage CloneMessage(NotificationMessage message)
    {
        var source = message.NotificationData ?? Array.Empty<UaExtensionObject>();
        var copy = new UaExtensionObject[source.Length];
        for (var index = 0; index < copy.Length; index++)
            copy[index] = source[index] with { Body = source[index].Body?.AsSpan().ToArray() };
        return new NotificationMessage { SequenceNumber = message.SequenceNumber, PublishTime = message.PublishTime, NotificationData = copy };
    }

    /// <summary>
    /// 保存标准配置、监控项和发送次序，不保存SessionToken、密码、签名或连接；未确认正文与访问证明成对编码。
    /// </summary>
    internal void WriteCheckpoint(ref UaBinaryWriter writer, TimeProvider clock, long now)
    {
        writer.WriteUInt32(Id);
        writer.WriteUInt32((uint)Owner.TokenType);
        writer.WriteString(Owner.Key);
        writer.WriteBoolean(Owner.Secure);
        writer.WriteString(ClientApplicationUri);
        new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = PublishingInterval,
            RequestedLifetimeCount = LifetimeCount,
            RequestedMaxKeepAliveCount = KeepAliveCount,
            MaxNotificationsPerPublish = (uint)MaximumNotifications,
            PublishingEnabled = PublishingEnabled,
            Priority = Priority
        }.Encode(ref writer);
        writer.WriteUInt32(DurableLifetimeInHours);
        writer.WriteDouble(clock.GetElapsedTime(_lastPublishing, now).TotalMilliseconds);
        writer.WriteUInt64(_lifetime);
        writer.WriteUInt64(_keepAlive);
        writer.WriteBoolean(_initial);
        writer.WriteBoolean(Ready);
        writer.WriteUInt32(_nextSequence);
        writer.WriteUInt64(LastSelected);
        writer.WriteInt32(Items.Count);
        foreach (var item in Items.Values) item.WriteCheckpoint(ref writer, clock, now);
        writer.WriteInt32(_retransmissionOrder.Count);
        foreach (var sequence in _retransmissionOrder)
        {
            var retained = _retransmissions[sequence];
            retained.Message.Encode(ref writer);
            writer.WriteInt32(retained.Access.Length);
            foreach (var entry in retained.Access) entry.WriteCheckpoint(ref writer);
        }
    }

    /// <summary>
    /// 构造未绑定会话的完整候选，重编译过滤器及读取合同后恢复独占正文；离线时长参与生存期，不能重启续命。
    /// </summary>
    internal static UaSubscriptionState ReadCheckpoint(ref UaBinaryReader reader, UaAddressSpace space, TimeProvider clock,
        UaSubscriptionOptions options, UaDurableSubscriptionOptions durableOptions, double downtime,
        IUaHistoryStore? historyStore, bool annotationAvailable, ref int remainingItems, ref int remainingAggregates, ref int remainingSlots,
        ref int remainingRefreshSlots, UaConditionScopeBudget? scopeBudget = null, UaServerDiagnostics? diagnostics = null,
        UaRetransmissionBudget? retransmissionBudget = null)
    {
        var id = reader.ReadUInt32();
        var tokenType = (UserTokenType)reader.ReadUInt32();
        var key = reader.ReadString();
        var secure = reader.ReadBoolean();
        var clientApplicationUri = reader.ReadString();
        if (id == 0 || key == null || tokenType is not (UserTokenType.Anonymous or UserTokenType.UserName or UserTokenType.Certificate or UserTokenType.IssuedToken))
            throw UaSubscriptionSnapshot.Invalid();
        var request = UaProtocolCodec.ReadCreateSubscriptionRequest(ref reader);
        if (!request.RequestHeader.AuthenticationToken.IsNull || !double.IsFinite(request.RequestedPublishingInterval)
            || request.RequestedPublishingInterval < options.MinimumInterval || request.RequestedPublishingInterval > options.MaximumInterval
            || request.RequestedMaxKeepAliveCount is < 1 or > MaximumKeepAliveCount
            || request.RequestedLifetimeCount < request.RequestedMaxKeepAliveCount * LifetimeMultiplier
            || request.MaxNotificationsPerPublish < 1 || request.MaxNotificationsPerPublish > options.MaximumNotificationsPerPublish)
            throw UaSubscriptionSnapshot.Invalid();
        var hours = reader.ReadUInt32();
        if (hours == 0 || hours > durableOptions.MaximumLifetimeInHours) throw UaSubscriptionSnapshot.Invalid();
        var elapsed = UaSubscriptionSnapshot.ReadDuration(ref reader) + downtime;
        var subscription = new UaSubscriptionState(id, default, request, options, clock.GetTimestamp(), diagnostics, retransmissionBudget)
        {
            ClientApplicationUri = clientApplicationUri,
            Owner = new UaSubscriptionOwner(tokenType, key, secure),
            Durable = true,
            AwaitingTransfer = true,
            DurableLifetimeInHours = hours,
            LifetimeCount = request.RequestedLifetimeCount,
            _lifetime = reader.ReadUInt64(),
            _keepAlive = reader.ReadUInt64(),
            _initial = reader.ReadBoolean(),
            Ready = reader.ReadBoolean(),
            _nextSequence = reader.ReadUInt32(),
            LastSelected = reader.ReadUInt64()
        };
        if (subscription.PublishingInterval != request.RequestedPublishingInterval || subscription._nextSequence == 0
            || subscription._lifetime > uint.MaxValue || subscription._keepAlive > uint.MaxValue
            || !double.IsFinite(elapsed) || elapsed / subscription.PublishingInterval >= ulong.MaxValue / 2d)
            throw UaSubscriptionSnapshot.Invalid();
        var periods = (ulong)Math.Floor(elapsed / subscription.PublishingInterval);
        subscription._lifetime += periods;
        subscription._keepAlive += periods;
        subscription._lastPublishing = UaSubscriptionSnapshot.TimestampBefore(clock, clock.GetTimestamp(), elapsed % subscription.PublishingInterval);
        var count = UaSubscriptionSnapshot.ReadCount(ref reader, Math.Min(options.MaximumMonitoredItemsPerSubscription, remainingItems));
        remainingItems -= count;
        for (var index = 0; index < count; index++)
        {
            var item = UaMonitoredItemState.ReadCheckpoint(ref reader, space, clock, options, subscription.PublishingInterval,
                downtime, historyStore, annotationAvailable, remainingSlots, remainingAggregates, remainingRefreshSlots, scopeBudget, subscription);
            if (!subscription.Items.TryAdd(item.Id, item)) throw UaSubscriptionSnapshot.Invalid();
            remainingSlots -= item.ReservedQueueSlots;
            remainingRefreshSlots -= item.RefreshSlots;
            if (item.IsAggregate) remainingAggregates--;
        }
        foreach (var item in subscription.Items.Values)
            foreach (var link in item.Links)
                if (link == item.Id || !subscription.Items.ContainsKey(link)) throw UaSubscriptionSnapshot.Invalid();
        var messages = UaSubscriptionSnapshot.ReadCount(ref reader, options.MaximumRetransmissionMessages);
        for (var index = 0; index < messages; index++)
        {
            var message = UaProtocolCodec.ReadNotificationMessage(ref reader);
            if (message.SequenceNumber == 0 || message.SequenceNumber == subscription._nextSequence
                || message.NotificationData is not { Length: > 0 } || subscription._retransmissions.ContainsKey(message.SequenceNumber))
                throw UaSubscriptionSnapshot.Invalid();
            var accessCount = UaSubscriptionSnapshot.ReadCount(ref reader, (int)Math.Min(int.MaxValue, options.MaximumNotificationsPerPublish * 4L));
            if (accessCount == 0) throw UaSubscriptionSnapshot.Invalid();
            var charge = subscription.CheckpointExpired ? 0 : subscription.RetransmissionCharge(message.NotificationData, accessCount);
            if (!subscription.CanRetain(charge, 0)) throw UaSubscriptionSnapshot.Invalid();
            var entries = new UaNotificationAccess[accessCount];
            for (var accessIndex = 0; accessIndex < entries.Length; accessIndex++)
            {
                entries[accessIndex] = UaNotificationAccess.ReadCheckpoint(ref reader, space);
            }
            subscription.StoreRetransmission(message, entries, charge);
        }
        return subscription;
    }

    /// <summary>
    /// 恢复候选在提交目录前检查离线剩余周期，到期状态不复活为可转移订阅。
    /// </summary>
    internal bool CheckpointExpired => _lifetime >= LifetimeCount;
}

/// <summary>每个已发送序号只在目录中登记一次，持有其独占消息、重传授权依据和首次计费值。</summary>
internal readonly record struct UaRetainedNotification(NotificationMessage Message, UaNotificationAccess[] Access, long Bytes);

/// <summary>
/// 单一不可变引用同时发布诊断拥有者与存活状态，转移和退役都是低频替换。
/// </summary>
/// <param name="Session">内部会话认证身份，只用于授权关联，不编码到诊断正文。</param>
/// <param name="Active">原订阅实例仍在目录中，退休后同编号新实例不能取得旧节点。</param>
internal sealed record UaSubscriptionDiagnosticIdentity(UaNodeId Session, bool Active);
