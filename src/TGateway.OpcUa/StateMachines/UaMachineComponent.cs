using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>普通对象路径中的独立机器安装计划，持有未发布根节点、真实父对象和有序声明覆盖。</summary>
internal sealed record UaMachineComponent(UaNode Node, UaNode Parent, IReadOnlyList<UaNode> Declarations);
