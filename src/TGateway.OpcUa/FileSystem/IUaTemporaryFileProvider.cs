using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 宿主生成独立临时流；传输拥有返回流，普通Close放弃写入，只有Commit才能发布业务变更。
/// </summary>
public interface IUaTemporaryFileProvider
{
    /// <summary>返回从头读取的可定位独立流；失败不得遗留未交付给传输的资源。</summary>
    ValueTask<Stream> GenerateForReadAsync(UaVariant options, CancellationToken cancellationToken);

    /// <summary>返回独立可定位写入流，尚未提交的数据不得影响宿主已发布内容。</summary>
    ValueTask<Stream> GenerateForWriteAsync(UaVariant options, CancellationToken cancellationToken);

    /// <summary>
    /// 借用游标已归零的暂存流及原生成选项，不得释放它；失败必须允许用同一正文重试，成功后传输关闭流。
    /// </summary>
    ValueTask CommitAsync(Stream content, UaVariant options, CancellationToken cancellationToken);
}
