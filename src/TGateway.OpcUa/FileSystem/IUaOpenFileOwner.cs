using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 普通挂载及临时传输共同拥有真实文件流；句柄引擎只负责串行I/O和关闭排空。
/// </summary>
internal interface IUaOpenFileOwner
{
    /// <summary>句柄已登记后才调用，慢生成和打开同样受原会话退役管理。</summary>
    ValueTask<Stream> OpenStreamAsync(UaOpenFile file, CancellationToken cancellationToken);

    /// <summary>真实流退出后归还目录、会话和模型所有权。</summary>
    void Release(UaOpenFile file);

    /// <summary>关闭失败保留容量并提供可观察的宿主诊断。</summary>
    void RecordCloseFailure();
}
