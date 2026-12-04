using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一个程序类型的真实模型所有权和静态结果合同，计数由同一目录锁维护。</summary>
internal sealed class UaProgramType
{
    /// <summary>类型节点对象参与生命周期验证，同NodeId替代不能继承旧注册。</summary>
    internal required UaNode Node { get; init; }
    /// <summary>创建时固定的容量、创建许可与默认生命周期配置。</summary>
    internal required UaProgramTypeOptions Options { get; init; }
    /// <summary>结果顺序和维度已独占复制，所有实例复用只读签名。</summary>
    internal required Argument[] ResultFields { get; init; }
    /// <summary>声明节点到结果槽位的索引只在类型安装时建立，采样不解析浏览路径。</summary>
    internal required Dictionary<UaNodeId, int> ResultSlots { get; init; }
    /// <summary>此注册拥有的全部节点，标准基类型及既有业务基类型不属于此清单。</summary>
    internal required IReadOnlyList<UaNode> OwnedNodes { get; init; }
    /// <summary>每个类型拥有的具体转换事件子类，抽象标准事件不能直接报告。</summary>
    internal required UaNodeId EventType { get; init; }
    /// <summary>具体程序审计事件子类，审计关闭时不构造事件正文。</summary>
    internal required UaNodeId AuditType { get; init; }
    /// <summary>标准类型属性的真实节点，冷路径写入计数不会引入周期任务。</summary>
    internal required UaNode CountNode { get; init; }
    /// <summary>该类型及其全部派生程序的存活数，在模型安装和整树退场时调整。</summary>
    internal uint Count { get; set; }
}
