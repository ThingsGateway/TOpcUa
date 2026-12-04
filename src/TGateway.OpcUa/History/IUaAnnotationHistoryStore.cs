using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 与原始数据独立的注释历史流，节点身份始终是父变量，不能以数据点计数冒充注释计数。
/// </summary>
public interface IUaAnnotationHistoryStore
{
    /// <summary>
    /// 按来源时间打开注释快照，同来源时间的多个AnnotationTime保持有序且分别返回。
    /// </summary>
    ValueTask<IUaHistoryReader> OpenAnnotationReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按来源时间与AnnotationTime的组合身份执行逐值增改删，正文修改不改变身份。
    /// </summary>
    ValueTask<HistoryUpdateResult> UpdateAnnotationsAsync(UpdateStructureDataDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default);
}
