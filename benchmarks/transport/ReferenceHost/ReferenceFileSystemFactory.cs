using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>通过官方公开配置创建文件挂载，句柄容量与候选宿主覆盖相同并发业务峰值。</summary>
internal sealed class ReferenceFileSystemFactory : IAsyncNodeManagerFactory
{
    /// <summary>目录按当前独立测量准备，文件读写与句柄所有权仍由官方实现执行。</summary>
    private readonly PhysicalFileSystemProvider _provider = new(
        FileSystemContract.PrepareDirectory(), FileSystemContract.MountName, true);

    /// <summary>挂载公布与候选端相同的文件系统命名空间。</summary>
    public ArrayOf<string> NamespacesUris => [FileSystemContract.NamespaceUri];

    /// <summary>只配置公开容量和访问策略，节点管理器的服务逻辑保持官方实现。</summary>
    public ValueTask<IAsyncNodeManager> CreateAsync(IServerInternal server,
        ApplicationConfiguration configuration, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IAsyncNodeManager>(new FileSystemNodeManager(server, configuration, _provider)
        {
            AllowAnonymousWrite = true,
            MaxOpenFiles = FileSystemContract.OpenHandleCapacity
        });
}
