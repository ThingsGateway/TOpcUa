using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Client.Subscriptions;

namespace TGateway.OpcUa.InteropReference;

/// <summary>只由官方自动Publish泵回调写入观测，标量在回调内复制，不保留可回收通知容器。</summary>
internal sealed class OfficialSubscriptionObserver : ISubscriptionNotificationHandler
{
    /// <summary>保留重连退避期间积累的合法保活和全部数据；异常风暴超过六十四条即失败，不能无限占用内存。</summary>
    private readonly Channel<Observation> _observations = Channel.CreateBounded<Observation>(64);
    /// <summary>每次真实创建开启新的删除代次，恢复中的旧删除不能提前满足最终禁用等待。</summary>
    private TaskCompletionSource<bool> _deleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>对回调观测使用统一的有界外部取消期限。</summary>
    internal ValueTask<Observation> ReadAsync(CancellationToken cancellationToken)
        => _observations.Reader.ReadAsync(cancellationToken);

    /// <summary>状态机的真实删除事件不能由本地Dispose或任意超时替代。</summary>
    internal Task WaitDeletedAsync(CancellationToken cancellationToken) => Volatile.Read(ref _deleted).Task.WaitAsync(cancellationToken);

    /// <summary>逐值核对品质、句柄与双时标；恢复初值和后继变化可在同一消息中，值的位置保留消息序号语义。</summary>
    public ValueTask OnDataChangeNotificationAsync(ISubscription subscription, uint sequenceNumber, DateTime publishTime,
        ReadOnlyMemory<DataValueChange> notification, PublishState publishStateMask, IReadOnlyList<string> stringTable)
    {
        if (notification.IsEmpty || notification.Length > 4 || sequenceNumber == 0 || publishTime == default)
            return Fail("The official publish pump returned incorrect data notification metadata.");
        for (var index = 0; index < notification.Length; index++)
        {
            var change = notification.Span[index];
            if (change.PartitionServerId == 0 || change.ClientHandle == 0 || change.MonitoredItem == null
                || change.MonitoredItem.ServerId == 0 || change.MonitoredItem.ClientHandle != change.ClientHandle
                || change.Value.StatusCode != StatusCodes.Good || change.Value.SourceTimestamp == default || change.Value.ServerTimestamp == default
                || change.DiagnosticInfo != null)
                return Fail("The official publish pump lost the item identity, quality or timestamps.");
            if (!_observations.Writer.TryWrite(new(change.PartitionServerId, sequenceNumber, change.ClientHandle,
                change.MonitoredItem.ServerId, change.Value.WrappedValue.GetDouble(), publishTime, index, notification.Length)))
                return Fail("The official publish pump exceeded the bounded observation budget.");
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>数据场景没有事件监控项，任何意外事件均使原始观测任务失败。</summary>
    public ValueTask OnEventDataNotificationAsync(ISubscription subscription, uint sequenceNumber, DateTime publishTime,
        ReadOnlyMemory<EventNotification> notification, PublishState publishStateMask, IReadOnlyList<string> stringTable)
        => Fail("The official data-only publish pump returned an unexpected event.");

    /// <summary>保活作为独立观测，证明自动泵继续请求并为前一个数据消息提交确认。</summary>
    public ValueTask OnKeepAliveNotificationAsync(ISubscription subscription, uint sequenceNumber, DateTime publishTime,
        PublishState publishStateMask)
    {
        if (sequenceNumber == 0 || publishTime == default || !_observations.Writer.TryWrite(new(0, sequenceNumber, 0, 0, null, publishTime)))
            return Fail("The official publish pump returned an invalid or excessive keepalive.");
        return ValueTask.CompletedTask;
    }

    /// <summary>新创建重置已结束的删除代次，只接受当前代次的真实标准删除状态。</summary>
    public ValueTask OnSubscriptionStateChangedAsync(ISubscription subscription, SubscriptionState state, PublishState publishStateMask,
        CancellationToken ct = default)
    {
        if ((state & SubscriptionState.Created) != 0 && Volatile.Read(ref _deleted).Task.IsCompleted)
            Interlocked.Exchange(ref _deleted, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if ((state & SubscriptionState.Deleted) != 0) Volatile.Read(ref _deleted).TrySetResult(true);
        return ValueTask.CompletedTask;
    }

    /// <summary>失败沿场景读取任务传播，不依赖官方后台日志或被框架捕获的回调异常。</summary>
    private ValueTask Fail(string message)
    {
        var error = new InvalidOperationException(message);
        _observations.Writer.TryComplete(error);
        _deleted.TrySetException(error);
        return ValueTask.CompletedTask;
    }

    /// <summary>只保存标量；空Value表示保活，同消息内多个值共享序号并由位置及数量区分。</summary>
    internal readonly record struct Observation(uint SubscriptionId, uint SequenceNumber, uint ClientHandle,
        uint MonitoredItemId, double? Value, DateTime PublishTime, int ValueIndex = 0, int ValueCount = 1);
}
