using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.TransportBenchmarks;

namespace TGateway.OpcUa.Tests;

/// <summary>记录计量器传入的业务身份，协议正确性继续由真实双端宿主验证。</summary>
internal sealed class RecordingTransportBenchmarkClient : ITransportBenchmarkClient
{
    /// <summary>保存预热和正式操作的准确顺序，重复身份不能被集合去重掩盖。</summary>
    internal List<int> Iterations { get; } = new();

    /// <summary>记录连接次数，确认同一序列没有隐式创建第二个会话。</summary>
    internal int Connections { get; private set; }

    /// <summary>在指定真实调用编号抛出异常，验证失败样本不会被计量器标记为成功。</summary>
    internal int? FailureIteration { get; init; }

    /// <summary>连接入口保留取消语义，只登记本次计量调用。</summary>
    public ValueTask ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Connections++;
        return ValueTask.CompletedTask;
    }

    /// <summary>每次操作原样登记编号，由断言检查完整数量和连续性。</summary>
    public ValueTask InvokeAsync(int iteration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Iterations.Add(iteration);
        if (iteration == FailureIteration)
            throw new InvalidOperationException("The measured operation was rejected.");
        return ValueTask.CompletedTask;
    }

    /// <summary>记录器没有外部资源，释放入口与真实宿主客户端保持一致。</summary>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
