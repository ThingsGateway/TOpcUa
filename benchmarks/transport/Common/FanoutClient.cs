using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>全部独立连接在每轮同时提交完整业务，只有所有响应校验完成才计一次成功。</summary>
internal sealed class FanoutClient : ITransportBenchmarkClient
{
    /// <summary>每个元素拥有一条独立连接和会话，实例之间只共享远端地址空间。</summary>
    private readonly ITransportBenchmarkClient[] _clients;

    /// <summary>任务槽按固定客户端数复用，双方仍经过相同的异步汇合。</summary>
    private readonly Task[] _pending;

    /// <summary>调用方一次提交完整客户端组，其所有权交给当前聚合客户端。</summary>
    internal FanoutClient(ITransportBenchmarkClient[] clients)
    {
        _clients = clients;
        _pending = new Task[clients.Length];
    }

    /// <summary>先初始化共享证书库，再限并发完成独立连接和模型核验，准备阶段不进入测量窗口。</summary>
    public async ValueTask ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        await _clients[0].ConnectAsync(endpoint, cancellationToken);
        await Parallel.ForAsync(1, _clients.Length,
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken },
            async (index, token) => await _clients[index].ConnectAsync(endpoint, token));
    }

    /// <summary>一次样本包含全部客户端的请求、返回校验及公平等待，不按 RPC 数量缩小分配量。</summary>
    public async ValueTask InvokeAsync(int iteration, CancellationToken cancellationToken)
    {
        for (var index = 0; index < _clients.Length; index++)
        {
            var client = _clients[index];
            // 连接释放可能同步等待底层退出；先排入线程池，避免首个客户端阻塞整组提交。
            _pending[index] = Task.Run(async () => await client.InvokeAsync(iteration, cancellationToken), cancellationToken);
        }
        await Task.WhenAll(_pending);
    }

    /// <summary>限并发释放全部独立连接；一个释放失败仍继续回收其它连接，最后报告原始错误。</summary>
    public async ValueTask DisposeAsync()
    {
        Exception? failure = null;
        await Parallel.ForAsync(0, _clients.Length, new ParallelOptions { MaxDegreeOfParallelism = 16 },
            async (index, _) =>
            {
                try { await _clients[index].DisposeAsync(); }
                catch (Exception error) { Interlocked.CompareExchange(ref failure, error, null); }
            });
        if (failure != null) throw failure;
    }
}
