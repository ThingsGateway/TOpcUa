using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>历史provider可选的整请求校验，在创建任何新节点游标前执行，拒绝时按服务故障返回。</summary>
public interface IUaHistoryRequestValidator
{
    /// <summary>只验证整组共享的时间、类型和产品准入规则；只有含新读取的请求执行一次，续点和释放不重复校验。单节点错误仍由普通provider报告。</summary>
    ValueTask ValidateReadAsync(HistoryReadDetails details, CancellationToken cancellationToken = default);
}
