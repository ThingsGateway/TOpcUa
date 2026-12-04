using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一个独立程序调用实例的生命周期和业务准备合同，所有设备动作由宿主拥有。</summary>
public sealed record UaProgramOptions
{
    /// <summary>业务命名空间中的独立实例身份，不采用服务器隐式递增编号。</summary>
    public required UaNodeId NodeId { get; init; }
    /// <summary>真实实例浏览名和显示名。</summary>
    public required string Name { get; init; }
    /// <summary>已注册的标准程序类型或业务派生类型。</summary>
    public UaNodeId TypeDefinition { get; init; } = UaNodeIds.ProgramStateMachineType;
    /// <summary>实例挂接的真实对象，默认属于Server。</summary>
    public UaNodeId ParentId { get; init; } = UaNodeIds.Server;
    /// <summary>创建只允许Ready或Halted，初态在模型发布之前准备。</summary>
    public UaNodeId InitialState { get; init; } = UaNodeIds.ProgramStateMachineTypeReady;
    /// <summary>客户端只能在Halted删除允许删除的独立实例；状态所属子机发布为不可单独删除，可信宿主不受此标志限制。</summary>
    public bool Deletable { get; init; } = true;
    /// <summary>真实进入Halted后先报告最终事件再删除；状态所属子机卸载原所有权组，独立组件仅卸载自身子树，初态Halted不触发。</summary>
    public bool AutoDelete { get; init; }
    /// <summary>发布可选ProgramDiagnostic及全部标准子字段。</summary>
    public bool Diagnostics { get; init; } = true;
    /// <summary>空值提供五种控制，显式数组只实例化指定标准控制方法；数组在创建时复制。</summary>
    public UaNodeId[]? ControlMethods { get; init; }
    /// <summary>根、动态字段及方法沿用宿主角色和限制，标准输出字段仍只读。</summary>
    public UaNodeOptions? NodeOptions { get; init; }
    /// <summary>普通Guard的宿主判断，与整树准备共用禁止重入和模型变更检查。</summary>
    public Func<UaStateMachineGuardContext, bool>? GuardEvaluator { get; init; }
    /// <summary>派生控制方法的同步输入语义及输出准备，签名由真实类型声明提供。</summary>
    public Func<UaMethodContext, CallMethodResult>? MethodHandler { get; init; }
    /// <summary>只准备本次中间值和终态结果，不能提交不可回滚的设备动作或重入程序、模型写入。</summary>
    public Func<UaProgramTransitionContext, UaProgramTransitionResult>? TransitionHandler { get; init; }
}

/// <summary>一个待提交程序边沿及其真实方法来源，内部设备转换没有虚构方法上下文。</summary>
public readonly record struct UaProgramTransitionContext(UaNodeId ProgramId, UaStateMachineSnapshot Before,
    UaNodeId TransitionId, UaNodeId TargetStateId, UaMethodContext? Method);

/// <summary>同步准备器的独立结果，最终值严格对应所属程序类型的FinalResultFields顺序。</summary>
public sealed record UaProgramTransitionResult
{
    /// <summary>随当前转换事件发送的BaseDataType值，可为空；提交前按协议值合同校验并深复制。</summary>
    public UaVariant IntermediateResult { get; init; }
    /// <summary>仅进入Halted时允许提供，所有字段必须完整，正文在提交前深复制。</summary>
    public UaVariant[]? FinalResults { get; init; }
}
