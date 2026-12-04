using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 一个已接收 Publish 的关联结果与单调期限，续体总在管理器锁外执行。
/// </summary>
internal sealed record UaPendingPublish(long Created, double Timeout, uint[] Results, CancellationToken Cancellation)
{
    /// <summary>
    /// 标准服务执行器等待此完成源，不占用接收管线或专用工作线程。
    /// </summary>
    internal TaskCompletionSource<PublishResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
