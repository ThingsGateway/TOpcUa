using System;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 一个已发布的文件系统条目与它拥有的模型节点，刷新保持未变化实例及现有句柄的身份。
/// </summary>
internal sealed class UaFileObject
{
    /// <summary>条目快照与属性发布共享短锁，不能覆盖并发写入的长度或打开数量。</summary>
    private readonly object _gate = new();

    /// <summary>最近一次成功元数据或流写入的快照，不借用provider可变对象。</summary>
    private UaFileSystemEntry _entry;

    /// <summary>只在挂载目录门内改变，包含正在打开及等待物理释放的句柄。</summary>
    internal int OpenCount { get; set; }

    /// <summary>当前写者尚未物理释放时禁止所有其它打开。</summary>
    internal bool HasWriter { get; set; }

    /// <summary>provider规范身份用于路径别名互斥，独立于对客户端可见的NodeId。</summary>
    internal string Identity { get; }

    /// <summary>对象的稳定节点身份，不因属性更新改变。</summary>
    internal UaNodeId Id { get; }

    /// <summary>节点清单供同一地址空间事务卸载，不能只删除父对象遗留子方法。</summary>
    internal List<UaNode> Nodes { get; } = new();

    /// <summary>实例内部方法及参数关系在构建时固定，事务提交不重复解析节点名称。</summary>
    internal List<UaModelReference> References { get; } = new();

    /// <summary>标准只读属性按名称索引，只在低频模型构建和操作完成时访问。</summary>
    internal Dictionary<string, UaNode> Properties { get; } = new(StringComparer.Ordinal);

    /// <summary>读取不可变快照，路径、种类及元数据在一次刷新中共同替换。</summary>
    internal UaFileSystemEntry Entry { get { lock (_gate) return _entry; } }

    /// <summary>实例创建时固定身份，属性节点由挂载在发布前构造。</summary>
    internal UaFileObject(UaFileSystemEntry entry, string identity, UaNodeId id)
    {
        _entry = entry;
        Identity = identity;
        Id = id;
    }

    /// <summary>在没有在途写者时接收provider快照，打开数量独立于物理目录变化。</summary>
    internal void Publish(UaFileSystemEntry entry)
    {
        lock (_gate)
        {
            _entry = entry;
            Set("Size", UaBuiltInType.UInt64, entry.Size);
            Set("Writable", UaBuiltInType.Boolean, entry.Writable);
            Set("UserWritable", UaBuiltInType.Boolean, entry.Writable);
            Set("MimeType", UaBuiltInType.String, entry.MimeType);
            Set("LastModifiedTime", UaBuiltInType.DateTime, entry.LastModifiedTime);
        }
    }

    /// <summary>流持有写锁时按已提交的真实长度更新属性，不再次打开文件读取完整内容。</summary>
    internal void PublishLength(long length)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            _entry = _entry with { Size = checked((ulong)length), LastModifiedTime = now };
            Set("Size", UaBuiltInType.UInt64, _entry.Size);
            Set("LastModifiedTime", UaBuiltInType.DateTime, now);
        }
    }

    /// <summary>OpenCount包含尚未退出的物理资源，关闭请求发起时不能提前回落。</summary>
    internal void PublishOpenCount() => Set("OpenCount", UaBuiltInType.UInt16, checked((ushort)OpenCount));

    /// <summary>属性不存在时不凭空创建，目录条目无需承担文件属性分配。</summary>
    private void Set(string name, UaBuiltInType type, object? value)
    {
        if (Properties.TryGetValue(name, out var property)) property.UpdateValue(new UaDataValue(new UaVariant(type, value)));
    }
}
