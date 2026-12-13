using System;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>
/// 串行窗口收集全进程成本，包含真实请求分配；逐请求时钟和校验成本在双方保持一致。
/// </summary>
internal static class TransportMeasurement
{
    /// <summary>读取当前完整进程，不用线程分配量代替异步服务及后台工作产生的分配。</summary>
    internal static TransportSnapshot Capture()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var gc = GC.GetGCMemoryInfo();
        return new TransportSnapshot(GC.GetTotalAllocatedBytes(true), GC.GetTotalMemory(false),
            gc.TotalCommittedBytes, process.PrivateMemorySize64, process.WorkingSet64,
            process.PeakWorkingSet64, process.TotalProcessorTime.Ticks,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            RuntimeFeature.IsDynamicCodeSupported, RuntimeFeature.IsDynamicCodeCompiled, GCSettings.IsServerGC,
            gc.Index, gc.HeapSizeBytes, gc.FragmentedBytes);
    }

    /// <summary>只在计量外回收，单独报告回收后的存活量，不将强制GC成本称作请求延迟。</summary>
    internal static TransportSnapshot Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return Capture();
    }

    /// <summary>源生成序列化并立即刷新，父进程据完整消息推进阶段而非固定等待。</summary>
    internal static void Write(TransportMessage message)
    {
        Console.WriteLine("TransportMeasurement: " + JsonSerializer.Serialize(message, TransportJsonContext.Default.TransportMessage));
        Console.Out.Flush();
    }

    /// <summary>服务器保留真实地址空间和连接，begin与end之间不写日志或主动触发回收。</summary>
    internal static async Task ServeAsync(CancellationToken cancellationToken, TransportSecurity? security = null,
        Func<CancellationToken, Task>? restart = null, Action? inspectTransport = null)
    {
        if (restart != null)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var restarting = PersistenceContract.ServeRestartsAsync(restart, lifetime.Token);
            var serving = ServeAsync(lifetime.Token, security, inspectTransport: inspectTransport);
            try { await await Task.WhenAny(serving, restarting); }
            finally
            {
                lifetime.Cancel();
                try { await Task.WhenAll(serving, restarting); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }
            return;
        }
        Write(new TransportMessage("server-ready", Capture(), Security: security ?? TransportSecurity.None));
        var measuring = false;
        while (await Console.In.ReadLineAsync(cancellationToken) is { } command)
        {
            if (command == "begin")
            {
                measuring = true;
                Write(new TransportMessage("server-begin", Collect()));
            }
            else if (command == "end")
            {
                var after = Capture();
                Write(new TransportMessage("server-end", after, Collect()));
            }
            else if (command == "stop")
                return;
            // 仅准备阶段允许只读监听诊断，测量窗口不接受额外观察工作。
            else if (command == "inspect-transport" && !measuring && inspectTransport != null)
                inspectTransport();
            else
                throw new InvalidOperationException("Unexpected server measurement command.");
        }
        throw new InvalidOperationException("The measurement controller closed before stopping the server.");
    }

    /// <summary>预热与实测沿用连续业务编号和同一会话，保留事件身份唯一性；控制等待不进入操作计时。</summary>
    internal static async Task RunAsync(ITransportBenchmarkClient client, string endpoint, string workload,
        int batchSize, int operations, CancellationToken cancellationToken, TransportSecurity? security = null)
    {
        TransportContract.Validate(workload, batchSize, operations);
        try
        {
            await client.ConnectAsync(endpoint, cancellationToken);
            for (var iteration = 0; iteration < TransportContract.WarmupOperations; iteration++)
                await client.InvokeAsync(iteration, cancellationToken);
        }
        catch (Exception exception)
        {
            // 准备失败尚无测量结果，先保留首个异常及栈，避免外层释放错误遮蔽原因。
            Console.Error.WriteLine(exception);
            Console.Error.WriteLine(exception.StackTrace);
            throw;
        }
        var latencies = new long[operations];
        Write(new TransportMessage("client-ready", Collect(), Security: security ?? TransportSecurity.None));
        if (await Console.In.ReadLineAsync(cancellationToken) != "go")
            throw new InvalidOperationException("The client measurement was not explicitly started.");
        var before = Capture();
        var started = Stopwatch.GetTimestamp();
        var attempted = 0;
        var successful = 0;
        string? failure = null;
        for (var iteration = 0; iteration < operations; iteration++)
        {
            var timestamp = Stopwatch.GetTimestamp();
            attempted++;
            try
            {
                await client.InvokeAsync(iteration + TransportContract.WarmupOperations, cancellationToken);
                successful++;
            }
            catch (Exception exception)
            {
                // 官方协议异常的 ToString 可能只输出状态码，显式保留调用栈才能定位失败阶段。
                failure = exception + Environment.NewLine + exception.StackTrace;
            }
            latencies[iteration] = Stopwatch.GetTimestamp() - timestamp;
            if (failure != null) break;
        }
        var elapsed = Stopwatch.GetTimestamp() - started;
        var after = Capture();
        Write(new TransportMessage("client-measured", after));
        if (await Console.In.ReadLineAsync(cancellationToken) != "report")
            throw new InvalidOperationException("The client reporting phase was not explicitly requested.");
        var result = new TransportRunResult(workload, batchSize, operations, attempted, successful, failure,
            elapsed, Stopwatch.Frequency, latencies, before, after, Collect());
        Write(new TransportMessage("client-result", Result: result));
        if (await Console.In.ReadLineAsync(cancellationToken) != "close")
            throw new InvalidOperationException("The client close phase was not explicitly requested.");
        if (failure != null) throw new InvalidOperationException("A measured transport operation failed: " + failure);
    }
}
