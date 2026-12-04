using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 单个独立挂载的模型与传输预算；宿主显式配置根身份，不向协议泄漏物理目录。
/// </summary>
public sealed record UaFileSystemOptions
{
    /// <summary>内部标准对象可使用FileType派生类型，普通挂载仍按条目种类选择原类型。</summary>
    internal UaNodeId RootTypeDefinition { get; init; }
    /// <summary>标准对象组件以namespace0的准确BrowseName公布，普通挂载继续使用自身命名空间。</summary>
    internal UaQualifiedName? RootBrowseName { get; init; }
    /// <summary>内部文件组件使用HasComponent，普通目录挂载保持Organizes。</summary>
    internal UaNodeId RootReferenceType { get; init; } = UaNodeIds.Organizes;
    /// <summary>命名空间文件先生成候选正文，完成后仍须核对原会话和权限才能提交。</summary>
    internal Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>>? ExportNamespace { get; init; }
    /// <summary>候选正文在文件操作门及原会话锁内同步提交，发布者在此核对父元数据的原实例。</summary>
    internal Action<ReadOnlyMemory<byte>, CancellationToken>? CommitNamespace { get; init; }
    /// <summary>挂载节点的命名空间URI，同一服务器的多个挂载可共用命名空间。</summary>
    public string NamespaceUri { get; init; } = "urn:TGateway.OpcUa:FileSystem";

    /// <summary>挂载根在标准Server.FileSystem下面的唯一名称。</summary>
    public string Name { get; init; } = "Files";

    /// <summary>根文件或目录所在的Object，缺省挂在标准Server.FileSystem下。</summary>
    public UaNodeId ParentNodeId { get; init; } = UaNodeIds.FileSystem;

    /// <summary>包含根的条目上限；每个条目的方法和属性仍受地址空间事务预算限制。</summary>
    public int MaximumEntries { get; init; } = 10000;

    /// <summary>根为零层的最大目录深度，先验证再发布整份模型。</summary>
    public int MaximumDepth { get; init; } = 64;

    /// <summary>包含正在打开和正在关闭的全挂载句柄上限。</summary>
    public int MaximumOpenFiles { get; init; } = 256;

    /// <summary>每个逻辑会话在本挂载的句柄上限，不因物理断线重新计算所有权。</summary>
    public int MaximumOpenFilesPerSession { get; init; } = 32;

    /// <summary>每次Read或Write允许的最大ByteString字节数。</summary>
    public int MaximumByteStringLength { get; init; } = 65536;

    /// <summary>文件大小与写入后大小的最大字节数，不用整文件缓存实现配额。</summary>
    public long MaximumFileSize { get; init; } = long.MaxValue;

    /// <summary>挂载访问和目录变更的可选角色、安全限制；内部属性保持只读。</summary>
    public UaNodeOptions? NodeOptions { get; init; }

    /// <summary>
    /// 所有预算在扫描provider或修改模型之前验证，非法配置不产生文件系统副作用。
    /// </summary>
    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(NamespaceUri);
        _ = UaFilePath.Child(string.Empty, Name);
        if (ParentNodeId.IsNull) throw new ArgumentException("A file-system parent object is required.", nameof(ParentNodeId));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumEntries, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumEntries, 20000);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumDepth, 256);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumOpenFiles, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumOpenFiles, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumOpenFilesPerSession, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumOpenFilesPerSession, MaximumOpenFiles);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumByteStringLength, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumByteStringLength, 16 * 1024 * 1024);
        ArgumentOutOfRangeException.ThrowIfNegative(MaximumFileSize);
    }
}
