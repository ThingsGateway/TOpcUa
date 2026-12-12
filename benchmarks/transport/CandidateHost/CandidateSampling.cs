using System;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace TOpcUa.TransportBenchmarks;

/// <summary>为恢复负载安装只观察读取的模型回调，实际监控、队列与调度仍由冻结产品执行。</summary>
internal static class CandidateSampling
{
    /// <summary>绑定现有内部动态读取入口，不改动冻结产品或使用反射扫描。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ValueReader")]
    private static extern void SetReader(UaNodeOptions options, Func<UaDataValue> reader);

    /// <summary>绑定现有动态写入入口，使两端使用同一业务标量存储。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ValueWriter")]
    private static extern void SetWriter(UaNodeOptions options, Func<UaVariant, uint> writer);

    /// <summary>借用服务器的原订阅管理器，不创建第二套监控状态。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Subscriptions")]
    [return: UnsafeAccessorType("TOpcUa.UaSubscriptionManager, TOpcUa")]
    private static extern object GetManager(UaServer server);

    /// <summary>观察与实际入队共用同一把锁，避免读到尚未完成的队列更新。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gate")]
    private static extern ref object GetGate([UnsafeAccessorType("TOpcUa.UaSubscriptionManager, TOpcUa")] object manager);

    /// <summary>以真实节点身份匹配客户端所属分区。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_node")]
    private static extern ref UaNode GetNode([UnsafeAccessorType("TOpcUa.UaMonitoredItemState, TOpcUa")] object item);

    /// <summary>该基线仅在原监控项接纳通知时更新，读取发生在管理器锁内。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lastValue")]
    private static extern ref UaDataValue? GetLastValue([UnsafeAccessorType("TOpcUa.UaMonitoredItemState, TOpcUa")] object item);

    /// <summary>安装只读队列屏障；逐项核对最后接纳值，不调用采样或发布。</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "JIT 验收使用未裁剪的冻结产品，初始化时绑定内部队列，测量循环不使用反射。")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "队列观察器仅用于未裁剪 JIT 验收，官方及候选均观察原监控项的提交结果。")]
    internal static void ObserveQueues(UaServer server)
    {
        var manager = GetManager(server);
        var current = (IDictionary)manager.GetType().GetField("_subscriptions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        var subscriptionType = current.GetType().GenericTypeArguments[1];
        var parameter = Expression.Parameter(typeof(object));
        var getItems = Expression.Lambda<Func<object, IDictionary>>(Expression.Convert(
            Expression.Property(Expression.Convert(parameter, subscriptionType), "Items"), typeof(IDictionary)), parameter).Compile();
        var subscriptions = new object[FanoutContract.ClientCount];
        var items = new object[TransportContract.VariableCount];
        RecoverySampling.MonitorCommitted = (iteration, write, first, count) =>
        {
            var matched = 0;
            lock (GetGate(manager))
            {
                var subscriptionCount = current.Count;
                current.Values.CopyTo(subscriptions, 0);
                for (var subscriptionIndex = 0; subscriptionIndex < subscriptionCount; subscriptionIndex++)
                {
                    var monitored = getItems(subscriptions[subscriptionIndex]);
                    var itemCount = monitored.Count;
                    monitored.Values.CopyTo(items, 0);
                    for (var itemIndex = 0; itemIndex < itemCount; itemIndex++)
                    {
                        var item = items[itemIndex];
                        var name = GetNode(item).NodeId.StringIdentifier;
                        if (name == null || !name.StartsWith("Value.", StringComparison.Ordinal)
                            || !int.TryParse(name.AsSpan(6), out var index) || index < first || index >= first + count) continue;
                        if (GetLastValue(item) is { Value: { } value }
                            && value.GetDouble() == (write < 0 ? TransportContract.Value(iteration, index - first)
                                : MonitorContract.Value(iteration, write, index - first))) matched++;
                    }
                    Array.Clear(items, 0, itemCount);
                }
                Array.Clear(subscriptions, 0, subscriptionCount);
            }
            return matched == count;
        };
    }

    /// <summary>每节点的稳定索引只在安装时捕获，采样回调保存真实读到的完整标量。</summary>
    internal static UaNodeOptions Create(int index)
    {
        var options = new UaNodeOptions();
        SetReader(options, () => new UaDataValue(UaVariant.FromDouble(RecoverySampling.Read(index))));
        SetWriter(options, value =>
        {
            RecoverySampling.Write(index, value.GetDouble());
            return UaStatusCodes.Good;
        });
        return options;
    }
}
