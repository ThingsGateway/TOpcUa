using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>
/// 公共计量器仅控制生命周期和操作次数，双方自己构造请求并逐字段验证协议结果。
/// </summary>
internal interface ITransportBenchmarkClient : IAsyncDisposable
{
    /// <summary>在计量前完成真实连接、会话激活和命名空间发现。</summary>
    ValueTask ConnectAsync(string endpoint, CancellationToken cancellationToken);

    /// <summary>执行一个完整逻辑操作；写后回读包含两次真实服务，全部正文必须验证。</summary>
    ValueTask InvokeAsync(int iteration, CancellationToken cancellationToken);
}
