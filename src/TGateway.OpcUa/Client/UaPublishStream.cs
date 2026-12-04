using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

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
    /// 借用调用方拥有的会话传输，流结束不关闭会话或删除订阅。
    /// </summary>
    private readonly IUaServiceTransport _transport;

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
    /// 一个流实例仅允许一个活动消费者，保证游标、确认与网络响应次序一致。
    /// </summary>
    private bool _reading;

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
        _transport = transport;
        _maximumSubscriptions = maximumSubscriptions;
        _maximumRecoverableGap = maximumRecoverableGap;
    }

    /// <summary>
    /// 枚举开始前注册或恢复订阅游标；新建订阅从一开始，转移订阅可使用持久记录的下一序号。
    /// </summary>
    public void Track(uint subscriptionId, uint nextSequence = 1)
    {
        ArgumentOutOfRangeException.ThrowIfZero(subscriptionId);
        ArgumentOutOfRangeException.ThrowIfZero(nextSequence);
        lock (_gate)
        {
            if (_reading)
                throw new InvalidOperationException("Subscription cursors cannot change while the stream is being read.");
            if (!_nextSequences.ContainsKey(subscriptionId) && _nextSequences.Count == _maximumSubscriptions)
                throw new UaException(UaStatusCodes.BadTooManySubscriptions, "The notification stream subscription limit has been reached.");
            _nextSequences[subscriptionId] = nextSequence;
        }
    }

    /// <summary>
    /// 为模型监控创建独占过滤器，首字段固定为 EventType；可选明细供业务审计，缓存总是整代失效。
    /// </summary>
    public static EventFilter CreateModelChangeFilter(bool includeChanges = false)
    {
        var eventType = new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
            BrowsePath = new[] { new UaQualifiedName(0, "EventType") }, AttributeId = UaAttributeIds.Value };
        var clauses = includeChanges ? new[] { eventType, new SimpleAttributeOperand
        {
            TypeDefinitionId = UaNodeIds.GeneralModelChangeEventType,
            BrowsePath = new[] { new UaQualifiedName(0, "Changes") }, AttributeId = UaAttributeIds.Value
        } } : new[] { eventType };
        return new EventFilter
        {
            SelectClauses = clauses,
            WhereClause = new ContentFilter { Elements = new[] { new ContentFilterElement
            {
                FilterOperator = FilterOperator.OfType, FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand
                {
                    Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseModelChangeEventType)
                }) }
            } } }
        };
    }

    /// <summary>
    /// 显式关联使用模型过滤器的监控项，不创建隐藏订阅或第二个 Publish 消费者；同一传输的多个装载器可分别登记。
    /// </summary>
    public void WatchModelChanges(uint subscriptionId, uint clientHandle, UaComplexTypeLoader loader)
    {
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentOutOfRangeException.ThrowIfZero(subscriptionId);
        if (!ReferenceEquals(loader.Transport, _transport))
            throw new ArgumentException("The model loader must use the notification stream transport.", nameof(loader));
        lock (_gate)
        {
            if (_reading)
                throw new InvalidOperationException("Model monitors cannot change while the stream is being read.");
            if (_modelWatches != null && !_modelWatches.ContainsKey((subscriptionId, clientHandle))
                && _modelWatches.Count == _maximumSubscriptions)
                throw new UaException(UaStatusCodes.BadTooManyMonitoredItems, "The model monitor limit has been reached.");
            Track(subscriptionId);
            _modelWatches ??= new();
            _modelWatches[(subscriptionId, clientHandle)] = loader;
        }
    }

    /// <summary>
    /// 返回已经交付通知之后的下一序号，调用方可保存它用于连接恢复；未知订阅返回初始序号一。
    /// </summary>
    public uint GetNextSequence(uint subscriptionId)
    {
        lock (_gate)
            return _nextSequences.TryGetValue(subscriptionId, out var next) ? next : 1;
    }

    /// <summary>
    /// 会话或订阅删除后显式释放其游标和待确认项；活动读取期间禁止移除，避免跳过正在恢复的消息。
    /// </summary>
    public void Forget(uint subscriptionId)
    {
        lock (_gate)
        {
            if (_reading)
                throw new InvalidOperationException("Subscription cursors cannot change while the stream is being read.");
            _nextSequences.Remove(subscriptionId);
            if (_modelWatches != null)
            {
                var removed = new List<(uint Subscription, uint Handle)>();
                foreach (var key in _modelWatches.Keys)
                    if (key.Subscription == subscriptionId) removed.Add(key);
                foreach (var key in removed) _modelWatches.Remove(key);
                if (_modelWatches.Count == 0) _modelWatches = null;
            }
            for (var index = _acknowledgements.Count - 1; index >= 0; index--)
                if (_acknowledgements[index].SubscriptionId == subscriptionId)
                    _acknowledgements.RemoveAt(index);
        }
    }

    /// <summary>
    /// 按消费者需求发送 Publish；保活不交付为业务通知，不能恢复的缺口明确失败且不确认越过缺口的消息。
    /// </summary>
    public async IAsyncEnumerable<UaPublishedNotification> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        BeginReading();
        var authenticationToken = (_transport as IUaSessionSource)?.AuthenticationToken ?? default;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var acknowledgements = _acknowledgements.ToArray();
                var response = await _transport.PublishAsync(new PublishRequest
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
                    InvalidateSubscription(response.SubscriptionId, authenticationToken);
                    throw new UaException(UaStatusCodes.BadSequenceNumberInvalid, "The notification sequence gap exceeds the recovery limit.");
                }
                while (expected != sequence)
                {
                    RepublishResponse recovered;
                    try
                    {
                        recovered = await _transport.RepublishAsync(new RepublishRequest
                        {
                            SubscriptionId = response.SubscriptionId, RetransmitSequenceNumber = expected
                        }, cancellationToken).ConfigureAwait(false);
                    }
                    catch (UaException)
                    {
                        InvalidateSubscription(response.SubscriptionId, authenticationToken);
                        throw;
                    }
                    EnsureSession(authenticationToken);
                    if (recovered.NotificationMessage.SequenceNumber != expected || recovered.NotificationMessage.NotificationData is not { Length: > 0 })
                    {
                        InvalidateSubscription(response.SubscriptionId, authenticationToken);
                        throw new UaException(UaStatusCodes.BadDecodingError, "Republish did not return the requested notification sequence.");
                    }
                    InvalidateModels(response.SubscriptionId, recovered.NotificationMessage, authenticationToken);
                    yield return new UaPublishedNotification(response.SubscriptionId, recovered.NotificationMessage, true);
                    EnsureSession(authenticationToken);
                    Commit(response.SubscriptionId, expected);
                    expected = GetNextSequence(response.SubscriptionId);
                }
                if (message.NotificationData is { Length: > 0 })
                {
                    InvalidateModels(response.SubscriptionId, message, authenticationToken);
                    yield return new UaPublishedNotification(response.SubscriptionId, message, false);
                    EnsureSession(authenticationToken);
                    Commit(response.SubscriptionId, sequence);
                }
            }
        }
        finally
        {
            lock (_gate)
                _reading = false;
        }
    }

    /// <summary>
    /// 会话转换后旧读取器必须显式退场，不能用旧响应推进新会话的游标或确认。
    /// </summary>
    private void EnsureSession(UaNodeId authenticationToken)
    {
        if (_transport is IUaSessionSource client && client.AuthenticationToken != authenticationToken)
            throw new UaException(UaStatusCodes.BadSessionIdInvalid, "The notification stream session changed during delivery.");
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
                    if (item == null)
                        throw new UaException(UaStatusCodes.BadDecodingError, "The model event notification contains a null event.");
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

    /// <summary>
    /// 单消费者标记与外部游标修改互斥，第二个枚举器失败不能撤销第一个枚举器的所有权。
    /// </summary>
    private void BeginReading()
    {
        lock (_gate)
        {
            if (_reading)
                throw new InvalidOperationException("The notification stream already has an active reader.");
            _reading = true;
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
            if (_nextSequences.Count == _maximumSubscriptions)
                throw new UaException(UaStatusCodes.BadTooManySubscriptions, "The notification stream subscription limit has been reached.");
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
