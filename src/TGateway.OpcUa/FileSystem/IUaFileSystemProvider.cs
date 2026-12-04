using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 独立文件后端合同；全部路径为规范相对路径，方法返回的Stream由协议句柄拥有并异步释放。
/// </summary>
public interface IUaFileSystemProvider
{
    /// <summary>
    /// 整体写能力，协议层仍执行节点角色及会话句柄所有权检查。
    /// </summary>
    bool Writable { get; }

    /// <summary>
    /// 等价路径必须返回相同的Ordinal身份键，Windows大小写别名不能绕过写者互斥。
    /// </summary>
    string GetIdentity(string path);

    /// <summary>
    /// 读取一个条目的真实元数据，不存在时抛出文件系统异常。
    /// </summary>
    ValueTask<UaFileSystemEntry> GetEntryAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// 只枚举目录直接子项，协议层有界消费，不能返回整个目录树的无界快照。
    /// </summary>
    IAsyncEnumerable<UaFileSystemEntry> EnumerateAsync(string directory, CancellationToken cancellationToken = default);

    /// <summary>
    /// 打开已存在的普通文件，应用模式并返回可定位的流；不隐式创建不存在的文件。
    /// </summary>
    ValueTask<Stream> OpenAsync(string path, UaFileOpenMode mode, CancellationToken cancellationToken = default);

    /// <summary>
    /// 创建一个不存在的直接目录，父目录必须存在。
    /// </summary>
    ValueTask CreateDirectoryAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// 创建一个不存在的空文件，父目录必须存在，不覆盖已有条目。
    /// </summary>
    ValueTask CreateFileAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// 删除一个条目；目录是否递归由显式参数决定，根目录一律不能删除。
    /// </summary>
    ValueTask DeleteAsync(string path, bool recursive, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在同一provider内移动或复制到不存在的目标，失败不能覆盖既有目标。
    /// </summary>
    ValueTask MoveOrCopyAsync(string source, string target, bool copy, CancellationToken cancellationToken = default);
}
