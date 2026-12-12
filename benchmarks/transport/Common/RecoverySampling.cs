using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>观察原监控项的真实入队，以业务方法确认第一批已提交后再提交第二批。</summary>
internal static class RecoverySampling
{
    /// <summary>业务屏障属于求和对象，客户端通过真实方法服务等待采样。</summary>
    internal const string MethodName = "Calculator.AwaitSampling";

    /// <summary>服务器的动态值和最近采样值按节点索引保存，客户端不创建这些数组。</summary>
    private static double[] _values = Array.Empty<double>(), _sampled = Array.Empty<double>();

    /// <summary>监控负载由宿主在原队列锁内确认最后已接纳值，普通读取不能完成此屏障。</summary>
    internal static Func<int, int, int, int, bool>? MonitorCommitted { private get; set; }

    /// <summary>恢复模型启动时建立有界状态，未采样值不能通过任意初始批次屏障。</summary>
    internal static void Initialize(bool preserveValues = false)
    {
        if (preserveValues && _values.Length == FanoutContract.ModelNodeCount) return;
        _values = new double[FanoutContract.ModelNodeCount];
        _sampled = new double[_values.Length];
        for (var index = 0; index < _values.Length; index++)
        {
            _values[index] = TransportContract.Value(0, index);
            _sampled[index] = double.NaN;
        }
    }

    /// <summary>先捕获完整标量，再发布读取记录；随后写入不会改变这次已捕获的采样。</summary>
    internal static double Read(int index)
    {
        var value = Volatile.Read(ref _values[index]);
        Volatile.Write(ref _sampled[index], value);
        return value;
    }

    /// <summary>业务写入只更新当前值，不能自行制造已经采样的证据。</summary>
    internal static void Write(int index, double value) => Volatile.Write(ref _values[index], value);

    /// <summary>等待每个原监控项接纳本批精确值，五秒超时保留故障而不跳过离线变化。</summary>
    internal static ValueTask<int> WaitAsync(int iteration, int count, CancellationToken cancellationToken)
        => WaitCoreAsync(iteration, -1, 0, count, cancellationToken);

    /// <summary>监控队列逐次等待自己的节点分区全部入队，不把读取或固定延时当作接纳证据。</summary>
    internal static ValueTask<int> WaitMonitorAsync(int iteration, int write, int first, int count, CancellationToken cancellationToken)
        => WaitCoreAsync(iteration, write, first, count, cancellationToken);

    /// <summary>有队列观察器时等待原监控项提交，否则检查已捕获读值；等待不主动采样节点。</summary>
    private static async ValueTask<int> WaitCoreAsync(int iteration, int write, int first, int count, CancellationToken cancellationToken)
    {
        if (iteration < 0 || count <= 0 || count > TransportContract.VariableCount || first < 0 || first > _values.Length - count)
            throw new ArgumentException("The recovery sampling batch is invalid.");
        var deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            if (MonitorCommitted != null)
            {
                if ((MonitorCommitted ?? throw new InvalidOperationException("The monitor queue observer is missing."))
                    (iteration, write, first, count)) return count;
                if (Environment.TickCount64 >= deadline) throw new TimeoutException("The original monitored items did not enqueue the complete batch.");
                await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                continue;
            }
            var completed = 0;
            for (var index = 0; index < count; index++)
                if (Volatile.Read(ref _sampled[first + index]) == (write < 0
                    ? TransportContract.Value(iteration, index) : MonitorContract.Value(iteration, write, index))) completed++;
            if (completed == count) return count;
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("The original monitored items did not sample the complete batch.");
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }
    }
}
