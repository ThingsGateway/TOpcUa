using System;
using System.Collections.Generic;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>一棵有限状态机树的模型所有权与事务边界，全部后代从同一份不可变视图读取。</summary>
internal sealed class UaStateMachineHierarchy
{
    /// <summary>整批Choice及整树模型的容量独立于单个类型，递归配置不能放大同步工作。</summary>
    private const int MaximumSteps = 256, MaximumNodes = 16384, MaximumMachines = 128, MaximumDepth = 32;
    /// <summary>目录提供模型写门、服务器停止边界和事件报告门。</summary>
    private readonly UaStateMachineManager _manager;
    /// <summary>安装顺序为父级在前，倒序用于汇总后代的有效状态。</summary>
    private readonly List<UaStateMachine> _machines = new();
    /// <summary>子机实例声明参与原对象生命周期，同身份替代不能复用旧运行树。</summary>
    private readonly List<UaNode> _declarations = new();
    /// <summary>快照数组发布后只读；一次转换只替换数组引用，不逐台发布中间状态。</summary>
    private UaMachineView[] _views = Array.Empty<UaMachineView>();
    /// <summary>整树安装和卸载共用原节点清单。</summary>
    private readonly List<UaNode> _nodes = new();
    /// <summary>模型引用与全部节点同一事务安装，不先创建根再逐个挂接后代。</summary>
    private readonly List<UaModelReference> _references = new();
    /// <summary>原节点只在地址空间模型代次改变后重查，普通转换及Guard回调不重复扫描整树。</summary>
    private long _lifecycleVersion = -1;
    /// <summary>直接结构写入后重查原节点，避免批次版本未变化时延用旧所有权判断。</summary>
    private long _lifecycleMutation = -1;
    /// <summary>所有权一旦失效就永久关闭，后续相同NodeId的新节点不能复活旧树。</summary>
    private bool _current = true;
    /// <summary>目录只把根作为树的公共创建结果，但所有子机都计入机器配额。</summary>
    internal UaStateMachine Root { get; }
    /// <summary>已编译的全部实际机器，顺序在构造后不再改变。</summary>
    internal IReadOnlyList<UaStateMachine> Machines => _machines;
    /// <summary>卸载按原节点对象删除，不能误删被其他模型替代的节点。</summary>
    internal IReadOnlyList<UaNode> Nodes => _nodes;

    /// <summary>只准备整树模型，容量、声明和签名全部通过后才交给目录安装。</summary>
    internal UaStateMachineHierarchy(UaStateMachineManager manager, UaStateMachineOptions options)
    {
        _manager = manager;
        options = manager.Server.PrepareMachineOptions(options);
        var space = manager.Server.AddressSpace;
        var graph = new UaStateMachineGraph(space, options.TypeDefinition);
        if (graph.MachineCount > manager.Server.MaximumStateMachines - manager.Count)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The state machine tree exceeds the remaining capacity.");
        var parent = UaStateMachineGraph.RequireNode(space, options.ParentId, NodeClass.Object);
        Root = Build(options, graph, parent, null, default, null, new HashSet<UaNodeId>());
        _views = new UaMachineView[_machines.Count];
        foreach (var machine in _machines) _views[machine.Index] = machine.InitialView;
        foreach (var machine in _machines)
        {
            if (machine.Parent != null || machine.InstallationState.IsNull) continue;
            var steps = new List<UaMachineStep>();
            Enter(machine, machine.Graph.StateId(machine.InstallationState), _views, steps, manager.Server.TimeProvider.GetUtcNow().UtcDateTime, default);
            if (steps.Count != 0) throw Invalid("An installed initial state cannot require an implicit transition.");
        }
        RefreshEffective(_views);
        RefreshMethods(_views);
    }

    /// <summary>构造路径同时覆盖组件和子机，兄弟复用类型合法，祖先递归在发布前拒绝，临时路径不随运行组保留。</summary>
    private UaStateMachine Build(UaStateMachineOptions options, UaStateMachineGraph graph, UaNode parent,
        UaStateMachine? owner, UaNodeId ownerState, UaQualifiedName? name, HashSet<UaNodeId> buildingTypes, UaNode? instanceNode = null,
        IReadOnlyList<UaNode>? instanceDeclarations = null)
    {
        options = _manager.Server.PrepareMachineOptions(options, owner != null);
        if (buildingTypes.Count >= MaximumDepth || !buildingTypes.Add(options.TypeDefinition) || _machines.Count >= MaximumMachines)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The component state machine graph is cyclic or too large.");
        if (_machines.Count >= _manager.Server.MaximumStateMachines - _manager.Count)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The component state machines exceed the remaining capacity.");
        var machine = new UaStateMachine(_manager, options, this, graph, parent, owner, ownerState, _machines.Count, name,
            instanceNode, instanceDeclarations);
        _machines.Add(machine);
        _nodes.AddRange(machine.ModelNodes);
        _references.AddRange(machine.ModelReferences);
        if (_nodes.Count > MaximumNodes) throw Invalid("The state machine tree node capacity was exceeded.");
        var children = new UaStateMachine[graph.Children.Count];
        for (var index = 0; index < children.Length; index++)
        {
            var declaration = graph.Children[index];
            _declarations.Add(declaration.Node);
            var childOptions = options with
            {
                NodeId = new UaNodeId("StateMachine/" + machine.NodeId + "/Submachines/" + declaration.Node.NodeId, options.NodeId.NamespaceIndex),
                Name = declaration.Node.BrowseName.Name!,
                TypeDefinition = declaration.Node.TypeDefinition,
                ParentId = machine.NodeId,
                Behavior = null,
                InitialState = default
            };
            children[index] = Build(childOptions, declaration.Graph, machine.Node, machine, declaration.OwnerState, declaration.Node.BrowseName, buildingTypes);
        }
        machine.SetChildren(children);
        foreach (var component in machine.ComponentMachines)
        {
            var componentGraph = new UaStateMachineGraph(_manager.Server.AddressSpace, component.Node.TypeDefinition, component.Declarations);
            var componentOptions = options with
            {
                NodeId = component.Node.NodeId,
                Name = component.Node.BrowseName.Name!,
                TypeDefinition = component.Node.TypeDefinition,
                ParentId = component.Parent.NodeId,
                EventType = default,
                Behavior = null,
                InitialState = default
            };
            Build(componentOptions, componentGraph, component.Parent, null, default, component.Node.BrowseName,
                buildingTypes, component.Node, component.Declarations);
        }
        buildingTypes.Remove(options.TypeDefinition);
        return machine;
    }

    /// <summary>根及后代在一个地址空间事务安装，失败不会占用目录额度。</summary>
    internal UaAddressSpaceUpdate CreateModel() => new(_nodes, addedReferences: _references);

    /// <summary>退役整树并释放目录持有的终态正文。原视图的读者和已分离组件仍能读取各自的有效槽位。</summary>
    internal void Retire()
    {
        if (Root.IsRetired) return;
        var next = (UaMachineView[])_views.Clone();
        foreach (var machine in _machines)
        {
            machine.Retire();
            next[machine.Index] = machine.InitialView;
        }
        _current = false;
        Volatile.Write(ref _views, next);
    }

    /// <summary>独立组件先脱离原节点清单，再以合法初始视图释放最终正文，已通过退役检查的在途读取仍有有效载体。</summary>
    internal (IReadOnlyList<UaStateMachine> Machines, IReadOnlyList<UaNode> Nodes) Detach(UaStateMachine root)
    {
        var machines = new List<UaStateMachine>();
        var nodes = new HashSet<UaNode>();
        var identities = new HashSet<UaNodeId>();
        var next = (UaMachineView[])_views.Clone();
        foreach (var machine in _machines)
            if (ReferenceEquals(machine, root) || nodes.Contains(machine.ModelParent))
            {
                machines.Add(machine);
                machine.Retire();
                foreach (var node in machine.ModelNodes) { nodes.Add(node); identities.Add(node.NodeId); }
                next[machine.Index] = machine.InitialView;
            }
        _machines.RemoveAll(machines.Contains);
        _nodes.RemoveAll(nodes.Contains);
        _references.RemoveAll(reference => identities.Contains(reference.Source) || identities.Contains(reference.Target));
        _declarations.Clear();
        foreach (var machine in _machines)
            foreach (var child in machine.Graph.Children) _declarations.Add(child.Node);
        _lifecycleVersion = -1;
        Publish(next);
        return (machines, new List<UaNode>(nodes));
    }

    /// <summary>动态字段按固定槽位读取整代次视图，不取模型写门。</summary>
    internal UaMachineView Read(int index) => Volatile.Read(ref _views)[index];

    /// <summary>整树任一原节点、类型或子机声明失效时，旧树不能继续运行。</summary>
    internal bool IsCurrent
    {
        get
        {
            if (!_current) return false;
            var space = _manager.Server.AddressSpace;
            var version = space.ModelVersion;
            var mutation = space.ModelMutationStamp;
            if (_lifecycleVersion == version && _lifecycleMutation == mutation) return true;
            foreach (var machine in _machines) if (!machine.IsCurrent) { _current = false; return false; }
            foreach (var declaration in _declarations) if (declaration.IsDeleted) { _current = false; return false; }
            _lifecycleVersion = version;
            _lifecycleMutation = mutation;
            return _current;
        }
    }

    /// <summary>模型代次变更只在写入口重新编译，先核对整树结构和签名，再替换所有图。</summary>
    internal void Require()
    {
        var space = _manager.Server.AddressSpace;
        if (Root.Graph.Version == space.ModelVersion && Root.Graph.Mutation == space.ModelMutationStamp) return;
        var pairs = new List<(UaStateMachine Machine, UaStateMachineGraph Graph)>();
        foreach (var machine in _machines)
            if (machine.Parent == null)
                Validate(machine, new UaStateMachineGraph(_manager.Server.AddressSpace, machine.Node.TypeDefinition, machine.InstanceDeclarations), pairs);
        foreach (var pair in pairs) pair.Machine.ReplaceGraph(pair.Graph);
        var next = (UaMachineView[])_views.Clone();
        foreach (var machine in _machines) next[machine.Index] = machine.CreateView(next[machine.Index].Snapshot);
        Publish(next);
    }

    /// <summary>组件路径经过标准地址空间解析后还须属于原所有权组，外部引用不能借用别组句柄。</summary>
    internal UaStateMachine FindComponent(UaStateMachine owner, UaQualifiedName[] path)
    {
        var elements = new RelativePathElement[path.Length];
        for (var index = 0; index < elements.Length; index++) elements[index] = new RelativePathElement
        { ReferenceTypeId = UaNodeIds.HasComponent, IncludeSubtypes = true, TargetName = path[index] };
        var result = _manager.Server.AddressSpace.Translate(new BrowsePath
        {
            StartingNode = owner.NodeId,
            RelativePath = new RelativePath { Elements = elements }
        });
        if (result.StatusCode == UaStatusCodes.Good && result.Targets is { Length: 1 } targets
            && targets[0].RemainingPathIndex == uint.MaxValue && targets[0].TargetId.ServerIndex == 0 && targets[0].TargetId.NamespaceUri == null)
            foreach (var machine in _machines) if (machine.NodeId == targets[0].TargetId.NodeId) return machine;
        throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The component path does not identify a machine in this ownership group.");
    }

    /// <summary>已安装的后代和原声明不能在写入时悄悄换型、改所属状态或增删。</summary>
    private static void Validate(UaStateMachine machine, UaStateMachineGraph graph,
        List<(UaStateMachine Machine, UaStateMachineGraph Graph)> pairs)
    {
        machine.ValidateGraph(graph);
        if (machine.Children.Length != graph.Children.Count) throw Invalid("The submachine structure changed; recreate the tree.");
        for (var index = 0; index < machine.Children.Length; index++)
        {
            var child = machine.Children[index];
            var declaration = graph.Children[index];
            if (child.Node.BrowseName != declaration.Node.BrowseName || child.Node.TypeDefinition != declaration.Node.TypeDefinition
                || child.ParentStateId != declaration.OwnerState || !ReferenceEquals(machine.Graph.Children[index].Node, declaration.Node))
                throw Invalid("A submachine declaration changed; recreate the tree.");
            Validate(child, declaration.Graph, pairs);
        }
        pairs.Add((machine, graph));
    }

    /// <summary>限定路径只浏览编译后直接子机，不在每次转换访问地址空间。</summary>
    internal UaStateMachine Resolve(UaStateMachine owner, UaQualifiedName[] path)
    {
        var current = owner;
        foreach (var name in path)
        {
            UaStateMachine? found = null;
            foreach (var child in current.Children) if (child.Node.BrowseName == name) { found = child; break; }
            current = found ?? throw Invalid("A transition submachine path is no longer available.");
        }
        return current;
    }

    /// <summary>原因方法和公开转换都检查真实来源子机及整个祖先活动路径。</summary>
    internal bool CanStart(UaStateMachine owner, UaMachineTransition transition, UaMachineView[]? views = null)
    {
        views ??= _views;
        var source = Resolve(owner, transition.FromEndpoint.Path);
        if (!views[source.Index].Snapshot.Active || views[source.Index].Snapshot.StateId != transition.From) return false;
        for (var current = source; current != owner; current = current.Parent!)
            if (current.Parent == null || !views[current.Parent.Index].Snapshot.Active
                || views[current.Parent.Index].Snapshot.StateId != current.ParentStateId) return false;
        return views[owner.Index].Snapshot.Active;
    }

    /// <summary>显式子机激活要求所属父状态已经活动，自动子机进入和Choice也在同一准备批次。</summary>
    internal UaStateMachineSnapshot Activate(UaStateMachine machine, UaNodeId state, CancellationToken cancellationToken)
    {
        if (machine.Parent is { } parent && (!_views[parent.Index].Snapshot.Active || _views[parent.Index].Snapshot.StateId != machine.ParentStateId))
            throw Invalid("A submachine can activate only while its owning parent state is active.");
        var next = (UaMachineView[])_views.Clone();
        var steps = new List<UaMachineStep>();
        var time = _manager.Server.TimeProvider.GetUtcNow().UtcDateTime;
        Enter(machine, state, next, steps, time, cancellationToken);
        Commit(next, steps, time, cancellationToken);
        return next[machine.Index].Snapshot;
    }

    /// <summary>停用一台机器同时关闭所有后代，原状态和转换历史保留但标准字段品质不再成功。</summary>
    internal UaStateMachineSnapshot Deactivate(UaStateMachine machine, CancellationToken cancellationToken)
    {
        var next = (UaMachineView[])_views.Clone();
        Exit(machine, next);
        Commit(next, new List<UaMachineStep>(), _manager.Server.TimeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        return next[machine.Index].Snapshot;
    }

    /// <summary>先准备跨层目标、全部Choice、业务输出和效果；任一失败都不发布任何机器状态。</summary>
    internal UaMachineOperation Transition(UaStateMachine owner, UaMachineTransition transition, CancellationToken cancellationToken,
        UaNode? method = null, UaMethodContext? context = null, bool guardChecked = false)
    {
        if (!CanStart(owner, transition) || !owner.CanUse(transition) || transition.Otherwise
            || !guardChecked && !owner.GuardsPass(transition)) throw Invalid("The transition is not permitted in the current state.");
        var next = (UaMachineView[])_views.Clone();
        var steps = new List<UaMachineStep>();
        var time = _manager.Server.TimeProvider.GetUtcNow().UtcDateTime;
        Edge(owner, transition, next, steps, time, cancellationToken);
        var result = method == null ? new CallMethodResult() : owner.PrepareMethod(method, context!.Value);
        if ((result.StatusCode & UaStatusCodeMasks.BadSeverity) != 0) return new(_views[owner.Index].Snapshot, result);
        Commit(next, steps, time, cancellationToken, method, context, result);
        return new(next[owner.Index].Snapshot, result);
    }

    /// <summary>没有状态边沿的附加业务方法仍提交同一标准对象诊断事务，不伪造转换或转换事件。</summary>
    internal void CompleteMethod(UaNode method, UaMethodContext context, CallMethodResult result, CancellationToken cancellationToken)
        => Commit((UaMachineView[])_views.Clone(), new List<UaMachineStep>(), _manager.Server.TimeProvider.GetUtcNow().UtcDateTime,
            cancellationToken, method, context, result);

    /// <summary>所有活动后代先退出；同状态自转换也重新进入其初始子状态，不继承旧活动子机。</summary>
    private void Enter(UaStateMachine machine, UaNodeId stateId, UaMachineView[] next, List<UaMachineStep> steps,
        DateTime time, CancellationToken cancellationToken, UaQualifiedName[]? targetPath = null, int pathIndex = 0, UaNodeId targetState = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!machine.HasState(stateId)) throw Invalid("A target state is not available in its machine instance.");
        if (machine.Behavior is { } behavior)
        {
            var localTransition = steps.Count != 0 && ReferenceEquals(steps[^1].Machine, machine)
                && steps[^1].Transition.ToEndpoint.Path.Length == 0 && steps[^1].Transition.To == stateId;
            behavior.ValidateEntry(stateId, localTransition);
        }
        foreach (var child in machine.Children) Exit(child, next);
        var state = machine.Graph.States[stateId];
        var snapshot = next[machine.Index].Snapshot with
        {
            Active = true,
            StateId = state.Canonical.NodeId,
            StateName = state.Node.BrowseName,
            StateDisplayName = state.Node.DisplayName,
            StateNumber = state.Number,
            StateTime = time,
            EffectiveDisplayName = state.Node.DisplayName,
            EffectiveTransitionTime = time
        };
        next[machine.Index] = machine.CreateView(snapshot);
        if (state.Choice)
        {
            var choice = SelectChoice(machine, next);
            Edge(choice.Machine, choice.Transition, next, steps, time, cancellationToken);
            return;
        }
        var marker = next[machine.Index];
        foreach (var child in machine.Children)
        {
            if (child.ParentStateId != stateId) continue;
            if (targetPath != null && pathIndex < targetPath.Length && child.Node.BrowseName == targetPath[pathIndex])
                EnterPath(child, targetPath, pathIndex + 1, targetState, next, steps, time, cancellationToken);
            else
            {
                var initial = child.InstallationState.IsNull ? child.Graph.InitialState : child.InstallationState;
                if (!initial.IsNull) Enter(child, initial, next, steps, time, cancellationToken);
            }
            if (!ReferenceEquals(marker, next[machine.Index])) return;
        }
    }

    /// <summary>显式跨层目标优先于子机默认初态；其余被新父状态激活的并行子机按各自初态进入。</summary>
    private void EnterPath(UaStateMachine machine, UaQualifiedName[] path, int offset, UaNodeId state,
        UaMachineView[] next, List<UaMachineStep> steps, DateTime time, CancellationToken cancellationToken)
    {
        if (offset == path.Length) { Enter(machine, state, next, steps, time, cancellationToken); return; }
        var child = Child(machine, path[offset]);
        Enter(machine, child.ParentStateId, next, steps, time, cancellationToken, path, offset, state);
    }

    /// <summary>跨层边沿在来源和目标最近公共机器处分叉，保持不相关兄弟实例和祖先状态的身份与时间。</summary>
    private void Edge(UaStateMachine owner, UaMachineTransition transition, UaMachineView[] next, List<UaMachineStep> steps,
        DateTime time, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (steps.Count >= MaximumSteps) throw Invalid("The state machine choice chain is cyclic or too deep.");
        if (!owner.CanUse(transition)) throw Invalid("A transition target or edge is unavailable.");
        steps.Add(new(owner, transition));
        var snapshot = next[owner.Index].Snapshot with
        {
            TransitionId = transition.Canonical.NodeId,
            TransitionName = transition.Node.BrowseName,
            TransitionDisplayName = transition.Node.DisplayName,
            TransitionNumber = transition.Number,
            TransitionTime = time,
            EffectiveTransitionTime = time
        };
        next[owner.Index] = owner.CreateView(snapshot);
        var from = transition.FromEndpoint.Path;
        var to = transition.ToEndpoint.Path;
        var common = 0;
        var current = owner;
        while (common < from.Length && common < to.Length && from[common] == to[common])
        {
            current = Child(current, from[common]); common++;
        }
        if (common == to.Length) Enter(current, transition.To, next, steps, time, cancellationToken);
        else if (common == from.Length)
        {
            var target = Child(current, to[common]);
            Enter(current, target.ParentStateId, next, steps, time, cancellationToken, to, common, transition.To);
        }
        else
        {
            var target = Child(current, to[common]);
            if (next[current.Index].Snapshot.StateId != target.ParentStateId)
                Enter(current, target.ParentStateId, next, steps, time, cancellationToken, to, common, transition.To);
            else
            {
                Exit(Child(current, from[common]), next);
                EnterPath(target, to, common + 1, transition.To, next, steps, time, cancellationToken);
            }
        }
    }

    /// <summary>Choice可以使用本机或祖先声明的跨层出边，Else仅在全部普通可用分支为假时采用。</summary>
    private UaMachineStep SelectChoice(UaStateMachine machine, UaMachineView[] next)
    {
        UaMachineStep? fallback = null;
        for (var owner = machine; owner != null; owner = owner.Parent)
            foreach (var candidate in owner.Graph.OrderedTransitions)
            {
                if (!ReferenceEquals(Resolve(owner, candidate.FromEndpoint.Path), machine) || !CanStart(owner, candidate, next)
                    || !owner.CanUse(candidate)) continue;
                if (candidate.Otherwise)
                {
                    if (fallback != null) throw Invalid("A choice state has ambiguous inherited Else transitions.");
                    fallback = new(owner, candidate); continue;
                }
                if (owner.GuardsPass(candidate)) return new(owner, candidate);
            }
        return fallback ?? throw Invalid("A choice state has no enabled outgoing transition.");
    }

    /// <summary>编译时已经验证限定名唯一；运行路径不接受未声明的新子机。</summary>
    private static UaStateMachine Child(UaStateMachine parent, UaQualifiedName name)
    {
        foreach (var child in parent.Children) if (child.Node.BrowseName == name) return child;
        throw Invalid("The transition submachine path does not exist.");
    }

    /// <summary>退出只关闭活动标记，保留独立机器的最近状态及转换历史。</summary>
    private static void Exit(UaStateMachine machine, UaMachineView[] next)
    {
        foreach (var child in machine.Children) Exit(child, next);
        if (next[machine.Index].Snapshot.Active)
            next[machine.Index] = machine.CreateView(next[machine.Index].Snapshot with { Active = false });
    }

    /// <summary>先构造完整效果清单再进入报告门，停止和取消均不能留下半棵已经发布的树。</summary>
    private void Commit(UaMachineView[] next, List<UaMachineStep> steps, DateTime time, CancellationToken cancellationToken,
        UaNode? method = null, UaMethodContext? context = null, CallMethodResult? result = null)
    {
        var reports = new List<UaEvent>();
        var effects = new List<Dictionary<UaCondition, UaAlarmTransitionControl>>();
        foreach (var step in steps) step.Machine.PrepareEffects(step.Transition, time, reports, effects, cancellationToken);
        foreach (var machine in _machines)
            if (machine.Behavior is { } behavior && (!ReferenceEquals(_views[machine.Index], next[machine.Index]) || context?.ObjectId == machine.NodeId))
            {
                var commit = new UaMachineCommit(_views[machine.Index].Snapshot, next[machine.Index].Snapshot, steps,
                    context?.ObjectId == machine.NodeId ? method : null, context?.ObjectId == machine.NodeId ? context : null, result, time);
                next[machine.Index] = machine.CreateView(behavior.Prepare(machine, commit, reports));
            }
        cancellationToken.ThrowIfCancellationRequested();
        _manager.Require(Root);
        RefreshEffective(next);
        var server = _manager.Server;
        lock (server.EventReportGate)
        {
            server.RequireEventReports();
            foreach (var effect in effects) server.Conditions.CommitTransitionEffects(effect);
            Publish(next);
            foreach (var report in reports) server.ReportEvent(report);
            List<UaStateMachine>? removals = null;
            foreach (var machine in _machines)
                if (machine.Behavior?.RemoveAfterCommit(next[machine.Index].Snapshot) == true)
                    (removals ??= new()).Add(machine);
            if (removals != null)
                foreach (var machine in removals) if (!machine.IsRetired) _manager.RemoveWithOwnership(machine);
        }
    }

    /// <summary>后代改变仅推进有效时间和有效显示名，祖先本地状态时间与最近转换身份保持真实含义。</summary>
    private void RefreshEffective(UaMachineView[] next)
    {
        for (var index = _machines.Count - 1; index >= 0; index--)
        {
            var machine = _machines[index];
            var state = next[machine.Index].Snapshot;
            if (!state.Active) continue;
            var display = state.StateDisplayName;
            var effective = state.EffectiveTransitionTime;
            foreach (var child in machine.Children)
            {
                var substate = next[child.Index].Snapshot;
                if (!substate.Active) continue;
                if (substate.EffectiveTransitionTime > effective) effective = substate.EffectiveTransitionTime;
                display = substate.EffectiveDisplayName;
            }
            if (display != state.EffectiveDisplayName || effective != state.EffectiveTransitionTime)
                next[machine.Index] = machine.CreateView(state with { EffectiveDisplayName = display, EffectiveTransitionTime = effective });
        }
    }

    /// <summary>可用集合的单机变更仍从整树视图发布，所有跨层原因方法随之刷新。</summary>
    internal void PublishSingle(UaStateMachine machine, UaMachineView view)
    {
        var next = (UaMachineView[])_views.Clone(); next[machine.Index] = view; Publish(next);
    }

    /// <summary>先更新方法可执行属性，最后以单次引用交换发布整树不可变视图。</summary>
    private void Publish(UaMachineView[] next)
    {
        RefreshMethods(next);
        Volatile.Write(ref _views, next);
    }

    /// <summary>本地及祖先跨层原因都依据同一准备视图判断，不能只看根的CurrentState。</summary>
    private void RefreshMethods(UaMachineView[] next)
    {
        foreach (var machine in _machines) machine.RefreshMethods(next);
    }

    /// <summary>层级和运行状态错误均保留标准BadInvalidState，调用方可以处理后重试合法边沿。</summary>
    private static UaException Invalid(string message) => new(UaStatusCodes.BadInvalidState, message);
}

/// <summary>单个已准备边沿保留所属机器，事件来源和告警控制不使用叶子端点猜测。</summary>
internal sealed record UaMachineStep(UaStateMachine Machine, UaMachineTransition Transition);

/// <summary>业务方法结果与已经提交的状态一起返回，业务失败保留原状态。</summary>
internal readonly record struct UaMachineOperation(UaStateMachineSnapshot Snapshot, CallMethodResult Result);
