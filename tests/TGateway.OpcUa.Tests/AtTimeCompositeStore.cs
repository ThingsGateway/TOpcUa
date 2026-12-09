using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>外部测试存储把固定数据库快照交给公开组合入口，不自行实现插值、聚合或续点。</summary>
internal sealed class AtTimeCompositeStore : IUaHistoryStore, IUaHistoryCapabilitiesProvider
{
    /// <summary>测试数据库与计算配置仅由夹具构造时确定，查询返回独占结果。</summary>
    private readonly UaDataValue[] _values;
    /// <summary>原始数据库页与协议输出页使用同一配置的不同属性。</summary>
    private readonly UaHistoryOptions _options;
    /// <summary>观察SDK取得的真实源，验证打开、读取和释放均到达正确阶段。</summary>
    internal ExternalHistoryDataSource? LastSource { get; private set; }
    /// <summary>统计真正取得的数据库范围页，不把输出页误计为数据库读取。</summary>
    internal int RawPageCount { get; private set; }
    /// <summary>数据库实际最大页长固定500，输出大于该值不能改变它。</summary>
    internal int MaximumRawPageLength { get; private set; }

    /// <summary>服务器启动时捕获真实外部存储声明，普通数据输出上限为500条。</summary>
    public UaHistoryCapabilities Capabilities { get; } = new() { AccessHistoryData = true, MaxReturnDataValues = 500 };

    /// <summary>借用夹具所有的不可变数据库，单次快照仍由SDK负责释放。</summary>
    internal AtTimeCompositeStore(UaDataValue[] values, UaHistoryOptions options)
    {
        _values = values;
        _options = options;
    }

    /// <summary>打开新的稳定快照，记录原始页后将全部计算与资源接管交给SDK。</summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details,
        CancellationToken cancellationToken = default)
    {
        var source = new ExternalHistoryDataSource(_values, 500)
        {
            TransformPage = page =>
            {
                RawPageCount++;
                MaximumRawPageLength = Math.Max(MaximumRawPageLength, page.DataValues.Length);
                return page;
            }
        };
        LastSource = source;
        if (details is ReadAtTimeDetails atTime)
            return UaHistoryProcessing.OpenAtTimeAsync(source, atTime, _options, cancellationToken);
        if (details is ReadProcessedDetails processed)
            return UaHistoryProcessing.OpenProcessedAsync(source, processed, _options, cancellationToken);
        source.Dispose();
        throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The fixture supports calculated data history.");
    }

    /// <summary>只读数据库不会伪造成功修改。</summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });
}
