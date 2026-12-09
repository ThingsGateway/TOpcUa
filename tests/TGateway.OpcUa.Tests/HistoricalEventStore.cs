using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>测试外部provider只提供源工厂，真实SDK负责授权、过滤、编码和续点。</summary>
internal sealed class HistoricalEventStore : IUaHistoryStore, IUaEventHistoryStore
{
    /// <summary>每次请求由数据源所有者建立独立快照。</summary>
    private readonly Func<IUaEventHistorySource> _source;
    /// <summary>与会话一致的显式页合同及预算。</summary>
    private readonly UaHistoryOptions _options;

    /// <summary>保存现有公开组合入口所需信息，不添加另一个权限系统。</summary>
    internal HistoricalEventStore(Func<IUaEventHistorySource> source, UaHistoryOptions options)
    {
        _source = source;
        _options = options;
    }

    /// <summary>源转交公开SDK组合器，构造失败也由组合器释放。</summary>
    public ValueTask<IUaHistoryReader> OpenEventReaderAsync(UaNodeId nodeId, ReadEventDetails details, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(UaHistoryProcessing.OpenEvents(_source(), details, addressSpace, _options));
    }

    /// <summary>测试provider没有数值历史，错误不能伪装为事件空页。</summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details,
        CancellationToken cancellationToken = default)
        => throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "This source only provides events.");

    /// <summary>只读外部归档明确拒绝数值修改。</summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });

    /// <summary>只读外部归档明确拒绝事件修改。</summary>
    public ValueTask<HistoryUpdateResult> UpdateEventsAsync(UpdateEventDetails details, UaHistoryUpdateContext context,
        UaAddressSpace addressSpace, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });
}
