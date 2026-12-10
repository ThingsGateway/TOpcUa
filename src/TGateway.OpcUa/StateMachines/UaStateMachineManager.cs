using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>独立宿主的有界状态机目录，与模型及告警共用写入协调锁，不创建后台轮询器。</summary>
public sealed class UaStateMachineManager
{
    /// <summary>实例所有权以对象及NodeId共同验证，同编号替代不能复活旧句柄。</summary>
    private readonly Dictionary<UaNodeId, UaStateMachine> _machines = new();
    /// <summary>所属服务器拥有时钟、模型、事件和停止边界。</summary>
    internal UaServer Server { get; }
    /// <summary>所有写入与模型提交采用同一锁序，动态字段读取不进入此门。</summary>
    internal object Gate => Server.AddressSpace.ModelUpdateGate;
    /// <summary>停止与回调标记只在协调锁中变化，回调不能递归提交另一状态机。</summary>
    private bool _stopped, _inCallback;
    /// <summary>回调即使捕获重入异常也不能把已经违反准备边界的批次伪装为成功。</summary>
    private bool _callbackRejected;

    /// <summary>容量由服务器初始化属性确定，空目录不分配机器图或工作区。</summary>
    internal UaStateMachineManager(UaServer server)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(server.MaximumStateMachines);
        Server = server;
    }

    /// <summary>当前仍由目录拥有的实例数量。</summary>
    public int Count { get { lock (Gate) return _machines.Count; } }

    /// <summary>先编译完整图与字段、签名，再原子安装真实模型，不留下半份机器。</summary>
    public UaStateMachine Create(UaStateMachineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.NodeId.IsNull || options.NodeId.NamespaceIndex == 0 || string.IsNullOrWhiteSpace(options.Name) || options.Name.Length > 256)
            throw new ArgumentException("A state machine requires a business identity and a bounded nonempty name.");
        lock (Gate)
        {
            RequireWrite();
            if (_machines.Count >= Server.MaximumStateMachines)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The state machine capacity has been reached.");
            var hierarchy = new UaStateMachineHierarchy(this, options);
            foreach (var machine in hierarchy.Machines) machine.Behavior?.ValidateInstallation(hierarchy.Machines);
            lock (Server.EventReportGate)
            {
                Server.RequireEventReports();
                Server.AddressSpace.ApplyUpdate(hierarchy.CreateModel());
                foreach (var machine in hierarchy.Machines) _machines.Add(machine.NodeId, machine);
                foreach (var machine in hierarchy.Machines) machine.Behavior?.Installed(machine);
            }
            return hierarchy.Root;
        }
    }

    /// <summary>每棵树只核对一次原节点，失去任意所属节点时退役全部后代，不随树大小反复扫描同一清单。</summary>
    internal void ModelChanged()
    {
        lock (Gate)
        {
            if (_stopped) return;
            List<UaStateMachineHierarchy>? retired = null;
            foreach (var pair in _machines)
                if (ReferenceEquals(pair.Value, pair.Value.Hierarchy.Root) && !pair.Value.Hierarchy.IsCurrent)
                {
                    (retired ??= new()).Add(pair.Value.Hierarchy);
                    pair.Value.Hierarchy.Retire();
                    foreach (var machine in pair.Value.Hierarchy.Machines)
                    {
                        _machines.Remove(machine.NodeId);
                    }
                }
            if (retired != null) foreach (var hierarchy in retired) Server.AddressSpace.RemoveOwnedNodes(hierarchy.Nodes);
        }
    }

    /// <summary>显式卸载只删除本实例仍拥有的节点，不按文本身份删除替代模型。</summary>
    internal void Remove(UaStateMachine machine)
    {
        lock (Gate)
        {
            Require(machine);
            lock (Server.EventReportGate)
            {
                Server.RequireEventReports();
                var hierarchy = machine.Hierarchy;
                Server.AddressSpace.RemoveOwnedNodes(hierarchy.Nodes);
                hierarchy.Retire();
                foreach (var owned in hierarchy.Machines)
                {
                    _machines.Remove(owned.NodeId);
                }
            }
        }
    }

    /// <summary>独立组件只卸载自己的真实拥有子树；整组根及状态所属子机按原所有权组退场，不留下断裂父图。</summary>
    internal void RemoveWithOwnership(UaStateMachine machine)
    {
        lock (Gate)
        {
            Require(machine);
            if (ReferenceEquals(machine.Hierarchy.Root, machine) || machine.Parent != null) { Remove(machine); return; }
            lock (Server.EventReportGate)
            {
                Server.RequireEventReports();
                var removed = machine.Hierarchy.Detach(machine);
                foreach (var owned in removed.Machines)
                {
                    _machines.Remove(owned.NodeId);
                }
                Server.AddressSpace.RemoveOwnedNodes(removed.Nodes);
            }
        }
    }

    /// <summary>外部旧句柄、停止或宿主守卫回调中的递归写入都在任何副作用前拒绝。</summary>
    internal void Require(UaStateMachine machine, bool mutation = true)
    {
        if (mutation) RequireWrite();
        else if (_stopped) throw new UaException(UaStatusCodes.BadSessionClosed, "The state machine manager has stopped.");
        if (!_machines.TryGetValue(machine.NodeId, out var current) || !ReferenceEquals(current, machine) || !machine.Hierarchy.IsCurrent)
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The state machine is no longer registered.");
    }

    /// <summary>普通守卫的宿主语义没有反射调用，finally恢复准入，拒绝或异常不会推进状态。</summary>
    internal TResult Evaluate<TContext, TResult>(Func<TContext, TResult> evaluator, TContext context)
    {
        RequireWrite();
        _inCallback = true;
        _callbackRejected = false;
        var version = Server.AddressSpace.ModelVersion;
        var mutation = Server.AddressSpace.ModelMutationStamp;
        try
        {
            var result = evaluator(context);
            if (_callbackRejected)
                throw new UaException(UaStatusCodes.BadInvalidState, "A state machine callback attempted a reentrant mutation.");
            if (version != Server.AddressSpace.ModelVersion || mutation != Server.AddressSpace.ModelMutationStamp)
                throw new UaException(UaStatusCodes.BadInvalidState, "A state machine guard changed the address space model.");
            return result;
        }
        finally { _inCallback = false; _callbackRejected = false; }
    }

    /// <summary>回调重入检查早于停止检查，不允许调用者绕过实例方法去创建或删除模型。</summary>
    private void RequireWrite()
    {
        if (_inCallback)
        {
            _callbackRejected = true;
            throw new UaException(UaStatusCodes.BadInvalidState, "A state machine callback cannot reenter state machine mutations.");
        }
        if (_stopped) throw new UaException(UaStatusCodes.BadSessionClosed, "The state machine manager has stopped.");
    }

    /// <summary>共用本目录事务的标准对象入口在任何模型副作用之前执行相同重入和停止检查。</summary>
    internal void RequireMutation() => RequireWrite();

    /// <summary>停止不再发布事件或重建图，原动态节点随实例退役明确失效。</summary>
    internal void Stop()
    {
        lock (Gate)
        {
            _stopped = true;
            foreach (var machine in _machines.Values)
                if (ReferenceEquals(machine, machine.Hierarchy.Root)) machine.Hierarchy.Retire();
            _machines.Clear();
        }
    }
}
