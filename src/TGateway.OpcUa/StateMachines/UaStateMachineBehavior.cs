using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>标准对象的附加生命周期参与同一个状态机准备批次，业务数据不在方法准备回调中提前发布。</summary>
internal abstract class UaStateMachineBehavior
{
    /// <summary>整组模型尚未发布时校验专属容量，失败不得提前登记任何实例或改写类型计数。</summary>
    internal abstract void ValidateInstallation(IReadOnlyList<UaStateMachine> machines);
    /// <summary>全部模型和机器目录安装成功后登记专属句柄，安装前的完整校验保证此阶段没有业务拒绝。</summary>
    internal abstract void Installed(UaStateMachine machine);
    /// <summary>实例安装之前固定的附加不可变视图，不与其他实例共享可变正文。</summary>
    internal abstract UaStateMachineData InitialData { get; }
    /// <summary>直接状态配置与真实本机边沿分别校验，专属对象不能通过初始化绕过业务生命周期。</summary>
    internal abstract void ValidateEntry(UaNodeId state, bool localTransition);
    /// <summary>类型中的可选成员可由实际实例省略，类型专属成员仍由基础引擎统一过滤。</summary>
    internal abstract bool Includes(UaNode declaration, string? path);
    /// <summary>动态字段在安装时绑定直接读取器，采样不重新解析声明或取得写入锁。</summary>
    internal abstract Func<UaDataValue>? CreateReader(UaStateMachine machine, UaNode declaration, string? path);
    /// <summary>标准对象进一步限制原因映射和运行配额，不改变通用状态图的声明引用。</summary>
    internal abstract bool CanInvoke(UaNode method, UaMachineTransition transition, UaStateMachineSnapshot state);
    /// <summary>专属事件由附加准备器提供完整字段，其他事件仍交给通用引擎。</summary>
    internal abstract bool HandlesEvent(UaNodeId eventType);
    /// <summary>返回完整新视图及已构造事件，异常时整树状态、诊断和结果均保持旧代次。</summary>
    internal abstract UaStateMachineSnapshot Prepare(UaStateMachine machine, UaMachineCommit commit, List<UaEvent> reports);
    /// <summary>转换已发布并报告完整事件后执行标准对象的自动删除，不在准备阶段移除模型。</summary>
    internal abstract bool RemoveAfterCommit(UaStateMachineSnapshot state);
    /// <summary>方法签名或可执行检查失败也能记录真实失败请求，成功调用已在状态事务中完成诊断。</summary>
    internal abstract void ObserveResult(UaStateMachine machine, UaMethodContext context, CallMethodResult result);
    /// <summary>允许成功的方法完成复核其自身删除，认证和权限仍由通用Call边界重新检查。</summary>
    internal abstract bool RemovesOwnNode { get; }
}

/// <summary>附加数据只由所属标准对象解释，并随整棵状态机的一份快照原子交换。</summary>
internal abstract record UaStateMachineData;

/// <summary>附加准备器只收到已验证的本次方法结果和完整边沿，不能修改通用引擎的工作数组。</summary>
internal readonly record struct UaMachineCommit(UaStateMachineSnapshot Before, UaStateMachineSnapshot After,
    IReadOnlyList<UaMachineStep> Steps, UaNode? Method, UaMethodContext? Context, CallMethodResult? Result, DateTime Time);
