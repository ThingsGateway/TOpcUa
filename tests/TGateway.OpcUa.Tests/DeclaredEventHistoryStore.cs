using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 测试自己的只读事件及注释provider，数据与事件使用不同的声明页上限并共享真实归档。
/// </summary>
internal sealed class DeclaredEventHistoryStore : DeclaredDataHistoryStore, IUaEventHistoryStore, IUaAnnotationHistoryStore
{
    /// <summary>
    /// 可选合同由真实实现提供，声明由用例独立设置。
    /// </summary>
    internal DeclaredEventHistoryStore(UaMemoryHistoryStore inner, UaHistoryCapabilities capabilities) : base(inner, capabilities) { }

    /// <summary>
    /// 事件过滤与排序交由真实provider，不以固定事件列表代替协议工作。
    /// </summary>
    public ValueTask<IUaHistoryReader> OpenEventReaderAsync(UaNodeId nodeId, ReadEventDetails details, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default) => Inner.OpenEventReaderAsync(nodeId, details, addressSpace, cancellationToken);

    /// <summary>
    /// 只读事件合同拒绝变更，测试数据由用例预先写入底层归档。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateEventsAsync(UpdateEventDetails details, UaHistoryUpdateContext context, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });

    /// <summary>
    /// 注释仍经过独立归档流，不能借普通数据点充数。
    /// </summary>
    public ValueTask<IUaHistoryReader> OpenAnnotationReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default)
        => Inner.OpenAnnotationReaderAsync(nodeId, details, cancellationToken);

    /// <summary>
    /// 只读注释合同拒绝全部修改而不触及底层归档。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateAnnotationsAsync(UpdateStructureDataDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });
}
