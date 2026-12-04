using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Client;

namespace TGateway.OpcUa.InteropReference;

/// <summary>仅从官方Classic自动发布事件复制独立观测，不发送手动Publish或持有通知正文。</summary>
internal sealed class OfficialClassicSubscriptionObserver
{
    /// <summary>原订阅对象贯穿恢复或重建，其他订阅的事件不能满足本场景。</summary>
    private readonly Subscription _subscription;
    /// <summary>客户端监控对象提供固定句柄及当前真实服务器身份。</summary>
    private readonly MonitoredItem _item;
    /// <summary>六十四条预算保留重连退避期间的合法保活，背景回调故障和通知风暴仍使等待者失败。</summary>
    private readonly Channel<OfficialSubscriptionObserver.Observation> _observations
        = Channel.CreateBounded<OfficialSubscriptionObserver.Observation>(64);

    /// <summary>绑定已有官方对象，事件的注册和解除由场景统一管理。</summary>
    internal OfficialClassicSubscriptionObserver(Subscription subscription, MonitoredItem item)
    {
        _subscription = subscription;
        _item = item;
    }

    /// <summary>线上通知仅携带客户端句柄，初始回调可以早于创建响应；读取时在已完成创建的同一订阅中核对服务器身份。</summary>
    internal async ValueTask<OfficialSubscriptionObserver.Observation> ReadAsync(CancellationToken cancellationToken)
    {
        var observation = await _observations.Reader.ReadAsync(cancellationToken);
        if (!observation.Value.HasValue || observation.MonitoredItemId != 0) return observation;
        var serverId = _item.ServerId;
        if (!_item.Created || serverId == 0 || observation.SubscriptionId != _subscription.Id
            || observation.ClientHandle != _item.ClientHandle)
            throw new InvalidOperationException("The official Classic initial notification could not be bound to its completed monitored item creation.");
        return observation with { MonitoredItemId = serverId };
    }

    /// <summary>同时核对数据类型、品质、双时标及所有者；合法空保活单独记录原始序号。</summary>
    internal void OnNotification(ISession session, NotificationEventArgs args)
    {
        if (!ReferenceEquals(args.Subscription, _subscription)) return;
        try
        {
            var message = args.NotificationMessage;
            if (_subscription.Id == 0 || message.SequenceNumber == 0 || message.PublishTime == default)
                throw new InvalidOperationException("The official Classic publish pump returned invalid message metadata.");
            if (message.NotificationData.Count == 0)
            {
                if (!_observations.Writer.TryWrite(new(_subscription.Id, message.SequenceNumber, 0, 0, null, message.PublishTime.ToDateTime())))
                    throw new InvalidOperationException("The official Classic publish pump exceeded the bounded observation budget.");
            }
            else
            {
                if (message.NotificationData.Count != 1 || !message.NotificationData[0].TryGetValue<DataChangeNotification>(out var changes)
                    || changes.MonitoredItems.Count is < 1 or > 4 || changes.DiagnosticInfos.Count != 0)
                    throw new InvalidOperationException("The official Classic publish pump returned an unexpected notification payload.");
                for (var index = 0; index < changes.MonitoredItems.Count; index++)
                {
                    var change = changes.MonitoredItems[index];
                    var serverId = _item.ServerId;
                    var clientHandle = _item.ClientHandle;
                    if (change.ClientHandle == 0 || change.ClientHandle != clientHandle
                        || change.Value.StatusCode != StatusCodes.Good || change.Value.SourceTimestamp == default || change.Value.ServerTimestamp == default)
                        throw new InvalidOperationException($"The official Classic publish pump lost its monitored identity, quality or timestamps. "
                            + $"ServerId={serverId}; ClientHandle={change.ClientHandle}/{clientHandle}; Status={change.Value.StatusCode}; "
                            + $"SourceTimestamp={change.Value.SourceTimestamp}; ServerTimestamp={change.Value.ServerTimestamp}.");
                    if (!_observations.Writer.TryWrite(new(_subscription.Id, message.SequenceNumber, change.ClientHandle, _item.ServerId,
                        change.Value.WrappedValue.GetDouble(), message.PublishTime.ToDateTime(), index, changes.MonitoredItems.Count)))
                        throw new InvalidOperationException("The official Classic publish pump exceeded the bounded observation budget.");
                }
            }
        }
        catch (Exception error) { _observations.Writer.TryComplete(error); }
    }
}
