using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 单个历史游标的请求绑定与预算，在途时不公布 Token，防止同时消费同一页。
/// </summary>
internal sealed class UaHistoryContinuation
{
    /// <summary>
    /// 原节点实例必须匹配，删除后复用同名 NodeId 不允许继续原游标。
    /// </summary>
    internal required UaNode Node { get; init; }

    /// <summary>
    /// 正文种类在首次请求固定，事件续点不能被数据详情重新解释。
    /// </summary>
    internal bool IsEvent { get; init; }

    /// <summary>
    /// 注释属性实际归档所属的父变量实例；父变量退役后原属性游标同样失效。
    /// </summary>
    internal UaNode? SourceNode { get; set; }

    /// <summary>
    /// 页间保持相同范围文本，避免 Token 被用于不同的数组切片。
    /// </summary>
    internal string? IndexRange { get; init; }

    /// <summary>
    /// 页间编码选择绑定到首次请求。
    /// </summary>
    internal UaQualifiedName DataEncoding { get; init; }

    /// <summary>
    /// 修订后的固定页长，不由后续详情放宽。
    /// </summary>
    internal int PageSize { get; init; }

    /// <summary>
    /// 页间保持相同的时标筛选语义。
    /// </summary>
    internal TimestampsToReturn Timestamps { get; init; }

    /// <summary>
    /// provider 成功打开后才安装资源，失败时仍能归还预留名额。
    /// </summary>
    internal IUaHistoryReader? Reader { get; set; }

    /// <summary>
    /// 记录打开时固定的保守长度，不依赖外部 provider 后续可变属性。
    /// </summary>
    internal long RetainedBytes { get; set; }

    /// <summary>
    /// 最近交付 Token 的单调刻度，用于空闲过期。
    /// </summary>
    internal long LastAccess { get; set; }
}
