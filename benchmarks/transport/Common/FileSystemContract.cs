using System;
using System.Globalization;
using System.IO;

namespace TOpcUa.TransportBenchmarks;

/// <summary>两方共享文件正文与目录输入，实际存储和标准方法由各自服务器实现。</summary>
internal static class FileSystemContract
{
    /// <summary>挂载名称及命名空间与官方文件系统公开模型保持一致。</summary>
    internal const string MountName = "BenchmarkFiles", NamespaceUri = "http://opcfoundation.org/UA/Server/FileSystem/BenchmarkFiles";

    /// <summary>单次传输固定六十四KiB，多块正文不能通过整文件缓存替代。</summary>
    internal const int BlockSize = 65536;

    /// <summary>两端文件挂载都能容纳整组并发会话持有的句柄，默认规模至少保留一千零二十四个。</summary>
    internal static int OpenHandleCapacity => Math.Max(1024, checked(FanoutContract.ClientCount * FanoutContract.RequestsPerClient));

    /// <summary>仅文件合同创建物理目录，普通服务负载不携带存储成本。</summary>
    internal static bool IsWorkload(string workload) => workload is "FileStream" or "FileEmpty" or "FileDirectoryLifecycle";

    /// <summary>共享会话隔离使用同一真实文件挂载，但仍执行会话业务分派。</summary>
    internal static bool RequiresMount(string workload) => IsWorkload(workload) || workload is "SessionShared4" or "SessionShared16" or "HostingLifecycle";

    /// <summary>每个客户端持有独立文件，防止并发写者改变其他客户端的验证正文。</summary>
    internal static string FileName(int clientIndex) => "Client." + clientIndex.ToString(CultureInfo.InvariantCulture) + ".bin";

    /// <summary>三种批量分别代表小文件、完整块和跨块大文件，完整业务操作数独立计量。</summary>
    internal static int Length(string workload, int batchSize) => workload == "FileEmpty" ? 0 : batchSize switch
    { 1 => 4096, 100 => BlockSize, 1000 => 1024 * 1024 + 17, _ => throw new ArgumentOutOfRangeException(nameof(batchSize)) };

    /// <summary>迭代、块位置和字节位置共同进入正文，旧文件或重复块均不能通过读回。</summary>
    internal static byte[] Block(int iteration, int offset, int length)
    {
        var bytes = new byte[length];
        for (var index = 0; index < bytes.Length; index++) bytes[index] = unchecked((byte)(iteration * 31 + (offset + index) * 17));
        return bytes;
    }

    /// <summary>服务器只在父进程为本轮分配的目录内创建文件，不共享其他运行的存储。</summary>
    internal static string PrepareDirectory()
    {
        var root = Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_DATA_ROOT");
        if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("A dedicated transport data root is required for file workloads.");
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        for (var index = 0; index < FanoutContract.ClientCount; index++)
            using (File.Open(Path.Combine(root, FileName(index)), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)) { }
        return root;
    }
}
