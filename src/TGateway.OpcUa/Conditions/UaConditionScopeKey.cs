namespace TGateway.OpcUa;

/// <summary>过滤范围属于实际条件对象和分支，重建相同NodeId的新实例不能消费旧实例的退出通知。</summary>
internal readonly record struct UaConditionScopeKey(UaNode Condition, UaNodeId BranchId);
