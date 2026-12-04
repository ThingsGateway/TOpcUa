using System.Threading;

namespace TGateway.OpcUa;

/// <summary>条件方法提交前的宿主审批；标准方法身份与实际实例方法身份分别保存，参数仅在回调期间借用。</summary>
public readonly record struct UaConditionOperation(UaCondition Condition, UaNodeId StandardMethodId, UaMethodContext Request);

/// <summary>在完整参数、状态和方法权限校验后同步执行的无阻塞审批，返回Bad状态拒绝；回调不能重入修改本条件。</summary>
public delegate uint UaConditionOperationHandler(UaConditionOperation operation, CancellationToken cancellationToken);
