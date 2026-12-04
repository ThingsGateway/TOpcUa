using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Server;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 在官方服务生命周期内创建异步节点管理器，业务命名空间由实际服务器分配索引。
/// </summary>
internal sealed class InteropNodeManagerFactory : IAsyncNodeManagerFactory
{
    /// <summary>
    /// 测试模型的稳定身份由 URI 表示，客户端不能猜测它在服务器中的索引。
    /// </summary>
    internal const string ModelNamespace = "urn:TGateway.OpcUa:ReferenceModel";

    /// <summary>
    /// 提前向官方主节点管理器声明此工厂负责的命名空间。
    /// </summary>
    public ArrayOf<string> NamespacesUris => new[] { ModelNamespace };

    /// <summary>
    /// 使用当前服务器上下文构造模型管理器，不共享其它测试进程的状态。
    /// </summary>
    public ValueTask<IAsyncNodeManager> CreateAsync(IServerInternal server, ApplicationConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IAsyncNodeManager>(new InteropNodeManager(server, configuration));
    }
}
