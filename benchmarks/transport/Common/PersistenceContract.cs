using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>持久恢复用磁盘握手安排服务器重建，业务值始终通过标准订阅服务传输。</summary>
internal static class PersistenceContract
{
    /// <summary>持久生命周期和故障恢复共用同一真实落盘合同。</summary>
    internal static bool IsWorkload(string workload) => workload == "PersistenceRestart";

    /// <summary>数据目录由父进程逐窗口隔离，服务器重建时必须重用同一绝对路径。</summary>
    internal static string DataRoot => Path.GetFullPath(Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_DATA_ROOT")
        ?? throw new InvalidOperationException("A dedicated persistence data root is required."));

    /// <summary>文件观察器先于状态读取启动，变更合并只作为唤醒，正文决定实际阶段。</summary>
    private static FileSystemWatcher Watch(string root, string fileName, ChannelWriter<bool> changes)
    {
        var watcher = new FileSystemWatcher(root, fileName) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
        watcher.Changed += (_, _) => changes.TryWrite(true);
        watcher.Created += (_, _) => changes.TryWrite(true);
        watcher.Renamed += (_, _) => changes.TryWrite(true);
        watcher.Error += (_, error) => changes.TryComplete(error.GetException());
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    /// <summary>原子替换控制正文，读取方不会把尚未写完的迭代编号视为有效请求。</summary>
    private static async Task CommitAsync(string path, string value, CancellationToken cancellationToken)
    {
        var pending = path + ".pending";
        await File.WriteAllTextAsync(pending, value, cancellationToken);
        File.Move(pending, path, true);
    }

    /// <summary>一次请求等待完整停止、释放和磁盘恢复完成，确认文件不携带任何业务正文。</summary>
    internal static async Task RestartAsync(int iteration, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var root = Path.Combine(DataRoot, "control");
        Directory.CreateDirectory(root);
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        using var watcher = Watch(root, "restarted", changes.Writer);
        var expected = iteration.ToString(CultureInfo.InvariantCulture);
        await CommitAsync(Path.Combine(root, "restart"), expected, timeout.Token);
        changes.Writer.TryWrite(true);
        await foreach (var _ in changes.Reader.ReadAllAsync(timeout.Token))
        {
            var acknowledgement = Path.Combine(root, "restarted");
            if (File.Exists(acknowledgement) && await File.ReadAllTextAsync(acknowledgement, timeout.Token) == expected) return;
        }
        throw new InvalidOperationException("The persistence restart observer stopped before acknowledgement.");
    }

    /// <summary>服务器每个新编号只重建一次；回调必须先释放旧实例及存储租约再打开同一路径。</summary>
    internal static async Task ServeRestartsAsync(Func<CancellationToken, Task> restart, CancellationToken cancellationToken)
    {
        var root = Path.Combine(DataRoot, "control");
        Directory.CreateDirectory(root);
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        using var watcher = Watch(root, "restart", changes.Writer);
        string? completed = null;
        changes.Writer.TryWrite(true);
        await foreach (var change in changes.Reader.ReadAllAsync(cancellationToken))
        {
            var request = Path.Combine(root, "restart");
            if (!File.Exists(request)) continue;
            var id = await File.ReadAllTextAsync(request, cancellationToken);
            if (id == completed) continue;
            if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new InvalidOperationException("The persistence restart request is invalid.");
            await restart(cancellationToken);
            await CommitAsync(Path.Combine(root, "restarted"), id, cancellationToken);
            completed = id;
        }
    }
}
