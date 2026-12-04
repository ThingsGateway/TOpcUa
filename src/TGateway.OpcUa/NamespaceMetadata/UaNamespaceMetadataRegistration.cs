using System.Collections.Generic;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>
/// 一个命名空间的稳定模型身份与当前快照，更新保留已有必选字段节点，使原监控项继续观察新值。
/// </summary>
public sealed class UaNamespaceMetadataRegistration
{
    /// <summary>全部字段和授权默认值只在完整验证和图事务成功后替换。</summary>
    private UaNamespaceMetadataSnapshot _snapshot;
    /// <summary>注册对象及字段的原实例用于事务所有权核对，不能误删或覆写外部同编号替代节点。</summary>
    internal Dictionary<string, UaNode> Nodes { get; set; } = new(System.StringComparer.Ordinal);
    /// <summary>目标命名空间索引只用于本服务器，跨服务器使用Metadata.NamespaceUri。</summary>
    internal ushort NamespaceIndex { get; }
    /// <summary>只有目录自动填充的元数据跟随后继模型目录同步，宿主显式Set后保留其配置。</summary>
    internal bool IsAutomatic { get; private set; }
    /// <summary>外部删除原根后，旧默认值立即失效；同编号重建不能继承旧权限。</summary>
    internal UaNode Root { get; set; } = null!;
    /// <summary>稳定对象身份，字段更新不会重新分配此标识。</summary>
    public UaNodeId NodeId { get; }
    /// <summary>本次读取取得独占配置，不向宿主泄漏用于授权的内部数组。</summary>
    public UaNamespaceMetadata Metadata => Snapshot.Capture();
    /// <summary>高频授权只取得不可变快照引用，不创建DTO或锁定整个目录。</summary>
    internal UaNamespaceMetadataSnapshot Snapshot => Volatile.Read(ref _snapshot);
    /// <summary>实例在发布之前已经固定身份及独占配置，尚未安装的对象不会进入授权索引。</summary>
    internal UaNamespaceMetadataRegistration(UaNodeId id, ushort index, UaNamespaceMetadataSnapshot snapshot)
    {
        NodeId = id; NamespaceIndex = index; _snapshot = snapshot;
    }
    /// <summary>只能由成功模型事务的提交阶段调用，单次写入同时切换全部属性和默认权限。</summary>
    internal void Publish(UaNamespaceMetadataSnapshot snapshot, bool automatic)
    {
        IsAutomatic = automatic;
        Volatile.Write(ref _snapshot, snapshot);
    }
}
