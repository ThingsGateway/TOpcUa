using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>独立有限状态机实例配置，图来自真实类型模型，运行期间不读取XML或使用反射。</summary>
public sealed record UaStateMachineOptions
{
    /// <summary>标准对象可在模型安装前完成初态准备，普通状态机仍由宿主显式激活。</summary>
    internal UaNodeId InitialState { get; init; }
    /// <summary>整组创建期间传递真实会话来源，实例保存配置时移除此请求上下文，避免延长输入正文生命周期。</summary>
    internal UaMethodContext? CreationContext { get; init; }
    /// <summary>附加标准对象生命周期只绑定根实例，不自动传给其所有子机。</summary>
    internal UaStateMachineBehavior? Behavior { get; init; }
    /// <summary>实例使用业务命名空间身份，完整字段及方法在同一模型事务安装。</summary>
    public required UaNodeId NodeId { get; init; }
    /// <summary>业务浏览名，不改变类型中状态及转换的标准限定名称。</summary>
    public required string Name { get; init; }
    /// <summary>必须为非抽象FiniteStateMachineType子类型且具有完整状态图。</summary>
    public required UaNodeId TypeDefinition { get; init; }
    /// <summary>实例通过HasComponent挂到真实父对象，默认属于Server。</summary>
    public UaNodeId ParentId { get; init; } = UaNodeIds.Server;
    /// <summary>可选具体TransitionEventType子类，用于真实转换事件及匹配的声明效果。</summary>
    public UaNodeId EventType { get; init; }
    /// <summary>实例及动态只读字段继承相同权限，字段不会继承可写能力。</summary>
    public UaNodeOptions? NodeOptions { get; init; }
    /// <summary>普通GuardVariableType没有标准机器语义，由宿主同步判断；回调不得重入状态机写入或改变模型。</summary>
    public Func<UaStateMachineGuardContext, bool>? GuardEvaluator { get; init; }
    /// <summary>可选同步方法业务准备器，提供参数语义及输出；结果先按真实签名验证再提交转换，回调不得重入写入或更改模型。</summary>
    public Func<UaMethodContext, CallMethodResult>? MethodHandler { get; init; }
}

/// <summary>普通守卫评估的真实实例和声明身份，不将可变图或内部工作数组交给回调。</summary>
public readonly record struct UaStateMachineGuardContext(UaNodeId MachineId, UaNodeId TransitionId, UaNodeId GuardId);
