using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 测试自己的只读provider，借用真实归档并显式提供可更换的声明，用于检查启动快照与非法配置恢复。
/// </summary>
internal class DeclaredDataHistoryStore : IUaHistoryStore, IUaHistoryCapabilitiesProvider
{
    /// <summary>
    /// 归档由用例释放，装饰器不接管底层生命周期。
    /// </summary>
    protected UaMemoryHistoryStore Inner { get; }

    /// <summary>
    /// 声明可由用例修改，生产服务器必须复制而不能在每页重新借用它。
    /// </summary>
    public UaHistoryCapabilities Capabilities { get; set; }

    /// <summary>
    /// 保留真实读取路径，默认只声明数据读取，不从底层内置实现继承其它能力。
    /// </summary>
    internal DeclaredDataHistoryStore(UaMemoryHistoryStore inner, UaHistoryCapabilities? capabilities = null)
    {
        Inner = inner;
        Capabilities = capabilities ?? new UaHistoryCapabilities { AccessHistoryData = true };
    }

    /// <summary>
    /// 业务游标仍由内置归档产生，值和分页不会被测试伪造。
    /// </summary>
    public ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default)
        => Inner.OpenReaderAsync(nodeId, details, cancellationToken);

    /// <summary>
    /// 只读provider明确拒绝修改，后继读回可证明被拒绝的请求没有覆盖归档。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new HistoryUpdateResult { StatusCode = UaStatusCodes.BadHistoryOperationUnsupported });
}
