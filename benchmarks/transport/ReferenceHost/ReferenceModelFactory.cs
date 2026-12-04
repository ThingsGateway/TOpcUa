using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Server;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>官方主节点管理器通过公开工厂安装相同业务图，不引用新驱动节点模型。</summary>
internal sealed class ReferenceModelFactory : IAsyncNodeManagerFactory
{
    /// <summary>模型身份按URI声明，由官方服务器实际分配命名空间索引。</summary>
    public ArrayOf<string> NamespacesUris => new[] { TransportContract.ModelUri };

    /// <summary>每个服务实例独占完整节点管理器，不跨进程共享变量或回调状态。</summary>
    public ValueTask<IAsyncNodeManager> CreateAsync(IServerInternal server, ApplicationConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IAsyncNodeManager>(new ReferenceModel(server, configuration));
    }
}
