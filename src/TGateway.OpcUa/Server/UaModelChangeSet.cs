using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 一个成功提交的不可变模型变更批次；版本只在本地址空间内单调增加，不借用可变的协议 DTO。
/// </summary>
public sealed class UaModelChangeSet
{
    /// <summary>
    /// 只由地址空间提交入口发布，变更集合必须已经是调用方不能写入的独占快照。
    /// </summary>
    internal UaModelChangeSet(long version, IReadOnlyList<UaModelChange> changes)
    {
        Version = version;
        Changes = changes;
    }

    /// <summary>
    /// 空事务保持原版本，失败事务不消耗版本号。
    /// </summary>
    public long Version { get; }

    /// <summary>
    /// 同一受影响身份和类型的操作合并为位掩码，删除和新建的类型不同时保留两条记录。
    /// </summary>
    public IReadOnlyList<UaModelChange> Changes { get; }
}

/// <summary>
/// 模型事件的实际字段值；具名动词来自标准声明的源生成枚举，线编码时保留其 Byte 掩码。
/// </summary>
public readonly record struct UaModelChange(UaNodeId Affected, UaNodeId AffectedType, ModelChangeStructureVerbMask Verb);
