using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 一个会话的有界通知流，按订阅去重并按序重传缺口；消费者取走通知后才在下一次 Publish 确认。
/// </summary>
public sealed class UaPublishStream
{
    /// <summary>
    /// 无符号通知序号跳过零，半环距离区分前向缺口与重复旧通知。
    /// </summary>
    private const uint HalfSequenceRange = uint.MaxValue / 2;

    /// <summary>
    /// 通知正文的标准 Binary 身份由实际生成类型提供，快路径不解码无关的数据通知。
    /// </summary>
    private static readonly UaNodeId EventNotificationEncoding = new(new EventNotificationList().BinaryEncodingId);

    /// <summary>
    /// 发布流借用的服务传输。模型装载器使用同一实例登记监听，传输的生命周期由调用方管理。
    /// </summary>
    public IUaServiceTransport Transport { get; }

    /// <summary>
    /// 消费者与游标配置共用此锁，不在锁中等待网络或执行用户迭代器代码。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 每个订阅下一条尚未交付的通知序号，可在恢复时显式从已保存游标继续。
    /// </summary>
    private readonly Dictionary<uint, uint> _nextSequences = new();

    /// <summary>
    /// 已经交付但尚未收到确认响应的消息，网络失败后保留以供重新枚举时重试。
    /// </summary>
    private readonly List<SubscriptionAcknowledgement> _acknowledgements = new();

    /// <summary>
    /// 会话内订阅目录上限，服务端不能利用新身份使客户端状态无限增长。
    /// </summary>
    private readonly int _maximumSubscriptions;

    /// <summary>
    /// 一次允许恢复的最大序号缺口，防止恶意或已失效序号产生无界重传循环。
    /// </summary>
    private readonly int _maximumRecoverableGap;

    /// <summary>
    /// 每个流最多有一项发布读取或订阅变更在途，保证网络回执、游标和恢复定义顺序一致。
    /// </summary>
    private bool _busy;

    /// <summary>发生不可重传缺口或对端终止通知的订阅编号。恢复该组时从新的发布序列重新取得初值。</summary>
    public uint UnrecoverableSubscriptionId { get; private set; }

    /// <summary>显式登记的恢复定义与发布游标同寿命，纯协议读取不分配这个目录。</summary>
    private Dictionary<uint, UaRecoverableSubscription>? _registrations;

    /// <summary>在开始重连前取得恢复计划，活动发布消费者必须先退出。</summary>
    internal UaRecoverableSubscription[] GetRegistrations(UaClient owner)
    {
        if (!ReferenceEquals(owner, Transport is UaSessionTransport bound ? bound.Client : Transport))
            throw new ArgumentException("The notification stream belongs to a different client.");
        return _registrations == null ? [] : [.. _registrations.Values];
    }

    /// <summary>将读取预算传给替代会话上的新流。</summary>
    internal UaPublishStream ForReplacement(IUaServiceTransport transport)
        => new(transport, _maximumSubscriptions, _maximumRecoverableGap);

    /// <summary>
    /// 只有显式监控模型时才分配目录，订阅和客户端句柄共同决定通知归属。
    /// </summary>
    private Dictionary<(uint Subscription, uint Handle), UaComplexTypeLoader>? _modelWatches;

    /// <summary>
    /// 固定借用的会话及恢复预算；同一会话的全部订阅由同一实例消费，避免 Publish 被不同读取器抢占。
    /// </summary>
    public UaPublishStream(IUaServiceTransport transport, int maximumSubscriptions = 1024, int maximumRecoverableGap = 1024)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSubscriptions, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumRecoverableGap, 1);
        Transport = transport;
        _maximumSubscriptions = maximumSubscriptions;
        _maximumRecoverableGap = maximumRecoverableGap;
    }

    /// <summary>
    /// 设置已有订阅的下一条交付序号。新订阅从一开始，转移后的订阅可沿用已保存的游标。
    /// </summary>
    /// <remarks>此方法只登记序号。需要在重连时重建订阅的调用方应通过 <see cref="CreateSubscriptionAsync"/> 登记创建参数和监视项。</remarks>
    public void Track(uint subscriptionId, uint nextSequence = 1)
    {
        ArgumentOutOfRangeException.ThrowIfZero(subscriptionId);
        ArgumentOutOfRangeException.ThrowIfZero(nextSequence);
        lock (_gate)
        {
            RequireIdle();
            SetCursor(subscriptionId, nextSequence);
        }
    }

    /// <summary>在目录锁内安装游标，对新编号应用容量限制。</summary>
    private void SetCursor(uint subscriptionId, uint nextSequence)
    {
        if (!_nextSequences.ContainsKey(subscriptionId)) RequireAvailableSlot();
        _nextSequences[subscriptionId] = nextSequence;
    }

    /// <summary>新增订阅占用一个游标名额。在目录锁内或独占操作期间检查容量。</summary>
    private void RequireAvailableSlot()
    {
        if (_nextSequences.Count == _maximumSubscriptions)
            throw new UaException(UaStatusCodes.BadTooManySubscriptions, "The notification stream subscription limit has been reached.");
    }

    /// <summary>建立订阅并借用创建设置和监视项定义直到退订。调用方保持定义不变，在发布读取停止时串行建组、退订和重连。</summary>
    public async Task<UaRecoverableSubscription> CreateSubscriptionAsync(CreateSubscriptionRequest settings,
        MonitoredItemCreateRequest[] items, int maximumItemsPerCall = int.MaxValue, CancellationToken cancellationToken = default)
    {
        using var operation = AcquireOperation();
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumItemsPerCall, 1);
        RequireAvailableSlot();
        var group = await UaRecoverableSubscription.CreateAsync(Transport, settings, items, maximumItemsPerCall, cancellationToken).ConfigureAwait(false);
        try
        {
            Track(group);
            return group;
        }
        catch (Exception error)
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await group.DeleteAsync(Transport, budget.Token).ConfigureAwait(false); }
            catch (Exception cleanupError) { error.Data["UaSubscriptionCleanupError"] = cleanupError; }
            throw;
        }
    }

    /// <summary>在所属会话中重新申请指定订阅的临时缺项。成功项和永久拒绝项保留原结果。</summary>
    public async Task RetryMissingItemsAsync(uint subscriptionId, CancellationToken cancellationToken = default)
    {
        using var operation = AcquireOperation();
        if (_registrations == null || !_registrations.TryGetValue(subscriptionId, out var group))
            throw new UaException(UaStatusCodes.BadSubscriptionIdInvalid, "This stream has no recovery definition for the subscription.");
        await group.RetryMissingItemsAsync(Transport, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>撤销本地恢复资格并删除远端订阅。远端清理失败仍可用同一编号再次请求删除。</summary>
    public async Task RemoveSubscriptionAsync(uint subscriptionId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(subscriptionId);
        using var operation = AcquireOperation();
        lock (_gate) ForgetCore(subscriptionId);
        await UaRecoverableSubscription.DeleteRemoteAsync(Transport, subscriptionId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>将创建成功的订阅与其下一交付序号安装到当前流。</summary>
    internal void Track(UaRecoverableSubscription registration, uint nextSequence = 1)
    {
        ArgumentNullException.ThrowIfNull(registration);
        lock (_gate)
        {
            SetCursor(registration.SubscriptionId, nextSequence);
            (_registrations ??= new())[registration.SubscriptionId] = registration;
        }
    }

    /// <summary>将仍属有效订阅且尚未收到响应的确认带到替代流。</summary>
    internal void RestoreAcknowledgements(UaPublishStream source, IReadOnlyDictionary<uint, UaRecoverableSubscription> replacements)
    {
        lock (source._gate)
        {
            foreach (var acknowledgement in source._acknowledgements)
                if (replacements.TryGetValue(acknowledgement.SubscriptionId, out var group)
                    && ReferenceEquals(group, source._registrations![acknowledgement.SubscriptionId]))
                    _acknowledgements.Add(acknowledgement);
        }
    }

    /// <summary>
    /// 为模型监控创建独占过滤器，首字段固定为 EventType；可选明细供业务审计，缓存总是整代失效。
    /// </summary>
    public static EventFilter CreateModelChangeFilter(bool includeChanges = false)
    {
        var eventType = new SimpleAttributeOperand
        {
            TypeDefinitionId = UaNodeIds.BaseEventType,
            BrowsePath = new[] { new UaQualifiedName(0, "EventType") },
            AttributeId = UaAttributeIds.Value
        };
        var clauses = includeChanges ? new[] { eventType, new SimpleAttributeOperand
        {
            TypeDefinitionId = UaNodeIds.GeneralModelChangeEventType,
            BrowsePath = new[] { new UaQualifiedName(0, "Changes") }, AttributeId = UaAttributeIds.Value
        } } : new[] { eventType };
        return new EventFilter
        {
            SelectClauses = clauses,
            WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement
            {
                FilterOperator = FilterOperator.OfType, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand
                {
                    Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseModelChangeEventType)
                }) }
            } }
            }
        };
    }

    /// <summary>
    /// 显式关联使用模型过滤器的监控项，不创建隐藏订阅或第二个 Publish 消费者；同一传输的多个装载器可分别登记。
    /// </summary>
    public void WatchModelChanges(uint subscriptionId, uint clientHandle, UaComplexTypeLoader loader)
    {
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentOutOfRangeException.ThrowIfZero(subscriptionId);
        if (!ReferenceEquals(loader.Transport, Transport))
            throw new ArgumentException("The model loader must use the notification stream transport.", nameof(loader));
        lock (_gate)
        {
            RequireIdle();
            if (_modelWatches != null && !_modelWatches.ContainsKey((subscriptionId, clientHandle))
                && _modelWatches.Count == _maximumSubscriptions)
                throw new UaException(UaStatusCodes.BadTooManyMonitoredItems, "The model monitor limit has been reached.");
            TrackReceivedSubscription(subscriptionId);
            _modelWatches ??= new();
            _modelWatches[(subscriptionId, clientHandle)] = loader;
        }
    }

    /// <summary>
    /// 返回恢复时应继续读取的序号。消费者请求下一条时才提交上一条，未知订阅从一开始。
    /// </summary>
    public uint GetNextSequence(uint subscriptionId)
    {
        lock (_gate)
            return _nextSequences.TryGetValue(subscriptionId, out var next) ? next : 1;
    }

    /// <summary>
    /// 清除指定订阅在此流中的恢复定义、交付游标、待确认项和模型监听。
    /// </summary>
    /// <remarks>远端订阅保持原状。若还需要向服务器退订，请调用 <see cref="RemoveSubscriptionAsync"/>。两种操作均须等活动读取结束。</remarks>
    public void Forget(uint subscriptionId)
    {
        lock (_gate)
        {
            RequireIdle();
            ForgetCore(subscriptionId);
        }
    }

    /// <summary>移除游标、恢复定义和与该编号关联的监听及待确认项。</summary>
    private void ForgetCore(uint subscriptionId)
    {
        if (UnrecoverableSubscriptionId == subscriptionId) UnrecoverableSubscriptionId = 0;
        _nextSequences.Remove(subscriptionId);
        _registrations?.Remove(subscriptionId);
        if (_modelWatches != null)
        {
            foreach (var key in _modelWatches.Keys)
                if (key.Subscription == subscriptionId) _modelWatches.Remove(key);
            if (_modelWatches.Count == 0) _modelWatches = null;
        }
        for (var index = _acknowledgements.Count - 1; index >= 0; index--)
            if (_acknowledgements[index].SubscriptionId == subscriptionId)
                _acknowledgements.RemoveAt(index);
    }

    /// <summary>
    /// 按需发送 Publish，向消费者交付数据通知并跳过保活。无法重传的缺口以协议错误报告。
    /// </summary>
    /// <remarks>继续枚举时才提交上一条的游标和确认。收到一条后直接结束枚举，恢复读取时可能再次收到该条。</remarks>
    public async IAsyncEnumerable<UaPublishedNotification> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var operation = AcquireOperation();
        var authenticationToken = (Transport as IUaSessionSource)?.AuthenticationToken ?? default;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var acknowledgements = _acknowledgements.ToArray();
            var response = await Transport.PublishAsync(new PublishRequest
            {
                SubscriptionAcknowledgements = acknowledgements
            }, cancellationToken).ConfigureAwait(false);
            EnsureSession(authenticationToken);
            AcceptAcknowledgements(response.Results, acknowledgements.Length);
            var message = response.NotificationMessage;
            var sequence = message.SequenceNumber;
            if (response.SubscriptionId == 0 || sequence == 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "A Publish response contains an invalid subscription or sequence number.");
            TrackReceivedSubscription(response.SubscriptionId);
            var expected = GetNextSequence(response.SubscriptionId);
            var distance = sequence >= expected ? sequence - expected : uint.MaxValue - expected + sequence;
            if (distance > HalfSequenceRange)
            {
                if (message.NotificationData is { Length: > 0 })
                    QueueAcknowledgement(response.SubscriptionId, sequence);
                continue;
            }
            if (distance > _maximumRecoverableGap)
            {
                UnrecoverableSubscriptionId = response.SubscriptionId;
                InvalidateSubscription(response.SubscriptionId, authenticationToken);
                throw new UaException(UaStatusCodes.BadSequenceNumberInvalid, "The notification sequence gap exceeds the recovery limit.");
            }
            while (expected != sequence)
            {
                RepublishResponse recovered;
                try
                {
                    recovered = await Transport.RepublishAsync(new RepublishRequest
                    {
                        SubscriptionId = response.SubscriptionId,
                        RetransmitSequenceNumber = expected
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (UaException error)
                {
                    if (error.StatusCode is UaStatusCodes.BadMessageNotAvailable or UaStatusCodes.BadSequenceNumberUnknown
                        or UaStatusCodes.BadSubscriptionIdInvalid) UnrecoverableSubscriptionId = response.SubscriptionId;
                    InvalidateSubscription(response.SubscriptionId, authenticationToken);
                    throw;
                }
                EnsureSession(authenticationToken);
                if (recovered.NotificationMessage.SequenceNumber != expected || recovered.NotificationMessage.NotificationData is not { Length: > 0 })
                {
                    InvalidateSubscription(response.SubscriptionId, authenticationToken);
                    throw new UaException(UaStatusCodes.BadDecodingError, "Republish did not return the requested notification sequence.");
                }
                ObserveNotification(response.SubscriptionId, recovered.NotificationMessage, authenticationToken);
                yield return new UaPublishedNotification(response.SubscriptionId, recovered.NotificationMessage, true);
                EnsureSession(authenticationToken);
                Commit(response.SubscriptionId, expected);
                expected = GetNextSequence(response.SubscriptionId);
            }
            if (message.NotificationData is { Length: > 0 })
            {
                ObserveNotification(response.SubscriptionId, message, authenticationToken);
                yield return new UaPublishedNotification(response.SubscriptionId, message, false);
                EnsureSession(authenticationToken);
                Commit(response.SubscriptionId, sequence);
            }
        }
    }

    /// <summary>
    /// 会话转换后旧读取器必须显式退场，不能用旧响应推进新会话的游标或确认。
    /// </summary>
    private void EnsureSession(UaNodeId authenticationToken)
    {
        if (Transport is IUaSessionSource client && client.AuthenticationToken != authenticationToken)
            throw new UaException(UaStatusCodes.BadSessionIdInvalid, "The notification stream session changed during delivery.");
    }

    /// <summary>托管订阅在对端终止后报告编号与状态；已登记的模型监听在业务交付前失效。</summary>
    private void ObserveNotification(uint subscriptionId, NotificationMessage message, UaNodeId authenticationToken)
    {
        if (_registrations?.ContainsKey(subscriptionId) == true)
        {
            foreach (var body in message.NotificationData!)
                if ((body.EncodingId == new UaNodeId(UaBinaryEncodingIds.StatusChangeNotification) || body.EncodingId == UaXmlEncodingIds.StatusChangeNotification)
                    && UaMessageEncoding.DecodeExtension(body) is StatusChangeNotification { Status: not UaStatusCodes.Good } change)
                {
                    UnrecoverableSubscriptionId = subscriptionId;
                    InvalidateSubscription(subscriptionId, authenticationToken);
                    throw new UaException(change.Status, "The server ended or transferred the subscription.");
                }
        }
        if (_modelWatches != null) InvalidateModels(subscriptionId, message, authenticationToken);
    }

    /// <summary>
    /// 有监控的订阅才识别事件正文，合法通知和溢出在交付前失效；坏正文先退役目录，再拒绝确认该消息。
    /// </summary>
    private void InvalidateModels(uint subscriptionId, NotificationMessage message, UaNodeId authenticationToken)
    {
        if (_modelWatches == null) return;
        var watched = false;
        foreach (var key in _modelWatches.Keys)
            if (key.Subscription == subscriptionId) { watched = true; break; }
        if (!watched) return;
        HashSet<UaComplexTypeLoader>? invalidated = null;
        try
        {
            foreach (var body in message.NotificationData!)
            {
                if (body.EncodingId != EventNotificationEncoding && body.EncodingId != UaXmlEncodingIds.EventNotificationList)
                    continue;
                if (UaMessageEncoding.DecodeExtension(body) is not EventNotificationList { Events: { } events })
                    throw new UaException(UaStatusCodes.BadDecodingError, "The model event notification body is invalid.");
                foreach (var item in events)
                {
                    if (!_modelWatches.TryGetValue((subscriptionId, item.ClientHandle), out var loader)) continue;
                    if (item.EventFields is not { Length: > 0 } fields || fields[0].Type != UaBuiltInType.NodeId
                        || fields[0].IsArray || fields[0].Value is not UaNodeId type || type.IsNull)
                        throw new UaException(UaStatusCodes.BadDecodingError, "The model event must expose a non-null EventType as its first field.");
                    if ((invalidated ??= new()).Add(loader)) loader.InvalidateModel(authenticationToken);
                }
            }
        }
        catch (UaException)
        {
            foreach (var watch in _modelWatches)
                if (watch.Key.Subscription == subscriptionId && (invalidated ??= new()).Add(watch.Value))
                    watch.Value.InvalidateModel(authenticationToken);
            throw;
        }
    }

    /// <summary>
    /// 序号缺口无法恢复时退役相应订阅的目录，即使丢失正文中没有可读取的模型事件。
    /// </summary>
    private void InvalidateSubscription(uint subscriptionId, UaNodeId authenticationToken)
    {
        if (_modelWatches == null) return;
        HashSet<UaComplexTypeLoader>? invalidated = null;
        foreach (var watch in _modelWatches)
            if (watch.Key.Subscription == subscriptionId && (invalidated ??= new()).Add(watch.Value))
                watch.Value.InvalidateModel(authenticationToken);
    }

    /// <summary>发布读取、订阅修改和重连各自独占该流，网络等待期间释放目录锁。</summary>
    internal Operation AcquireOperation()
    {
        lock (_gate)
        {
            RequireIdle();
            _busy = true;
            return new(this);
        }
    }

    /// <summary>由持有目录锁的调用者检查在途操作。</summary>
    private void RequireIdle()
    {
        if (_busy) throw new InvalidOperationException("A notification reader or subscription operation is already active on this stream.");
    }

    /// <summary>发布读取或订阅操作退出时恢复目录的变更资格。</summary>
    internal readonly struct Operation(UaPublishStream stream) : IDisposable
    {
        /// <summary>结束所属调用的独占访问。</summary>
        public void Dispose()
        {
            lock (stream._gate) stream._busy = false;
        }
    }

    /// <summary>
    /// 新订阅只在预算内建立初始游标，容量失败不覆盖已注册订阅的状态。
    /// </summary>
    private void TrackReceivedSubscription(uint subscriptionId)
    {
        lock (_gate)
        {
            if (_nextSequences.ContainsKey(subscriptionId))
                return;
            RequireAvailableSlot();
            _nextSequences.Add(subscriptionId, 1);
        }
    }

    /// <summary>
    /// 确认结果必须与请求位置一一对应，已淘汰消息和已删除订阅可结束确认，其他失败保持可重试状态。
    /// </summary>
    private void AcceptAcknowledgements(uint[]? results, int count)
    {
        if ((results?.Length ?? 0) != count)
            throw new UaException(UaStatusCodes.BadDecodingError, "The Publish acknowledgement result count does not match the request.");
        for (var index = 0; index < count; index++)
            if (results![index] is not (UaStatusCodes.Good or UaStatusCodes.BadSequenceNumberUnknown or UaStatusCodes.BadSubscriptionIdInvalid))
                throw new UaException(results[index], "The server rejected a notification acknowledgement.");
        _acknowledgements.RemoveRange(0, count);
    }

    /// <summary>
    /// 只有消费者继续枚举才推进游标和确认，停在 yield 后释放迭代器会保留该消息供上层恢复。
    /// </summary>
    private void Commit(uint subscriptionId, uint sequence)
    {
        lock (_gate)
            _nextSequences[subscriptionId] = sequence == uint.MaxValue ? 1 : sequence + 1;
        QueueAcknowledgement(subscriptionId, sequence);
    }

    /// <summary>
    /// 待确认数量受单次缺口和发布响应约束，确认对象只包含订阅及序号，不持有业务载荷。
    /// </summary>
    private void QueueAcknowledgement(uint subscriptionId, uint sequence)
    {
        _acknowledgements.Add(new SubscriptionAcknowledgement { SubscriptionId = subscriptionId, SequenceNumber = sequence });
    }
}

/// <summary>
/// 已按订阅顺序交付的一条通知及其是否由 Republish 恢复，消息正文由当前响应独占。
/// </summary>
public sealed record UaPublishedNotification(uint SubscriptionId, NotificationMessage Message, bool Republished);
