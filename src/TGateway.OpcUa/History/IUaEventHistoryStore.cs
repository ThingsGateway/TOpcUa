using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 事件历史读取需要当前模型编译字段与条件，游标独占过滤计划并沿用会话的预算和释放合同。
/// </summary>
public interface IUaEventHistoryStore
{
    /// <summary>
    /// 固定事件快照、选择字段、条件和排序；返回的事件页不能混入普通数据值。
    /// </summary>
    ValueTask<IUaHistoryReader> OpenEventReaderAsync(UaNodeId nodeId, ReadEventDetails details, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 使用当前模型验证事件类型、字段声明和数值形状后逐事件提交，持久重放不依赖活动地址空间。
    /// </summary>
    ValueTask<HistoryUpdateResult> UpdateEventsAsync(UpdateEventDetails details, UaHistoryUpdateContext context, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default);
}
