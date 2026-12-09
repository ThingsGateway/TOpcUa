using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 完成变量的真实业务写入并返回逐项UA状态；取消包含服务期限、远端Cancel和连接关闭。
/// </summary>
public delegate ValueTask<uint> UaValueWriteHandler(UaValueWriteContext context, CancellationToken cancellationToken);
