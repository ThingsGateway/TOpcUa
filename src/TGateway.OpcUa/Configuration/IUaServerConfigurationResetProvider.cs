using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>宿主显式提供供应商定义的默认配置；驱动负责响应、宽限和最终停机，不创建默认账户。</summary>
public interface IUaServerConfigurationResetProvider
{
    /// <summary>在响应已提交和宽限结束后恢复默认配置；失败须保持原配置，成功后由驱动停止服务器。不得等待本服务器停机。</summary>
    ValueTask ResetToServerDefaultsAsync(CancellationToken cancellationToken = default);
}
