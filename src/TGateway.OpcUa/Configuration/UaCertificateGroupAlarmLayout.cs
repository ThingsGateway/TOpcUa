using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>一棵标准告警的固定身份布局；模型构造后只读，不按组重复解析路径。</summary>
internal sealed class UaCertificateGroupAlarmLayout
{
    /// <summary>所有者必须是实际组或对应类型声明，不能借用同名业务节点。</summary>
    internal UaNodeId Owner { get; }
    /// <summary>标准浏览名同时确定双告警的角色。</summary>
    internal string Name { get; }
    /// <summary>事件来源使用所属证书组名称，与条件自身的标准浏览名分开。</summary>
    internal string SourceName { get; }
    /// <summary>标准条件派生类型，沿用既有条件引擎的方法和字段合同。</summary>
    internal UaNodeId EventType { get; }
    /// <summary>声明只供模型浏览，实际实例才进入条件目录。</summary>
    internal bool Instance { get; }
    /// <summary>完整路径到标准身份的只读索引，由编译期清单生成。</summary>
    internal FrozenDictionary<string, UaNodeId> Members { get; }
    /// <summary>空路径对应条件根身份，不通过编号偏移推算子节点。</summary>
    internal UaNodeId NodeId => Members[string.Empty];

    /// <summary>安装一次后冻结身份索引，所有运行实例共享对应布局。</summary>
    internal UaCertificateGroupAlarmLayout(UaNodeId owner, string name, string sourceName, UaNodeId eventType, bool instance, KeyValuePair<string, UaNodeId>[] members)
    { Owner = owner; Name = name; SourceName = sourceName; EventType = eventType; Instance = instance; Members = members.ToFrozenDictionary(StringComparer.Ordinal); }
}
