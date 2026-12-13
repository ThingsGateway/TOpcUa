using System;
using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>程序计数、诊断、结果和审计的事务参与者，准备期间没有对外字段或模型副作用。</summary>
internal sealed class UaProgramBehavior : UaStateMachineBehavior
{
    /// <summary>共用目录写门和宿主时钟，业务准备器也经过通用引擎重入检查。</summary>
    private readonly UaProgramManager _manager;
    /// <summary>类型容量、结果签名和具体事件在实例创建时固定。</summary>
    private readonly UaProgramType _type;
    /// <summary>安装容量仅沿目录中的原类型和固定祖先计算，不按客户端显示名推测类型。</summary>
    internal UaProgramType Type => _type;
    /// <summary>实例生命周期和业务准备器采用创建时独占配置。</summary>
    private readonly UaProgramOptions _options;
    /// <summary>可选标准控制身份在创建时验证，不按请求文本决定是否提供方法。</summary>
    private readonly HashSet<UaNodeId>? _controls;
    /// <summary>公开结果值复用已验证的真实Argument合同，不在每次转换重新构造方法。</summary>
    private readonly UaMethod _resultValidator;
    /// <summary>安装前已经编码的诊断正文和空结果，无需在首次读取时分配。</summary>
    internal override UaStateMachineData InitialData { get; }
    /// <summary>初次或父状态重入只允许Ready/Halted，Running/Suspended必须来自本程序真实边沿。</summary>
    internal override void ValidateEntry(UaNodeId state, bool localTransition)
    {
        if (!localTransition && state != UaNodeIds.ProgramStateMachineTypeReady && state != UaNodeIds.ProgramStateMachineTypeHalted)
            throw new UaException(UaStatusCodes.BadInvalidState, "A program must enter through Ready or Halted before a local control transition.");
    }
    /// <summary>只有可能自动删除的实例放宽成功Call的原节点存在性复核。</summary>
    internal override bool RemovesOwnNode => _options.AutoDelete;

    /// <summary>同一组的第一个程序一次累计全部祖先需求，避免每个组件重复扫描完整组。</summary>
    internal override void ValidateInstallation(IReadOnlyList<UaStateMachine> machines)
    {
        foreach (var machine in machines)
            if (machine.Behavior is UaProgramBehavior first)
            {
                if (ReferenceEquals(first, this)) _manager.ValidateInstallation(machines);
                return;
            }
    }

    /// <summary>模型成功发布后登记真实实例及祖先数量，组件使用与独立程序一致的生命周期字段。</summary>
    internal override void Installed(UaStateMachine machine) => _manager.Installed(machine, _type, _options.Deletable);

    /// <summary>控制方法及初始诊断先准备，非法数组不能在模型安装后才发现。</summary>
    internal UaProgramBehavior(UaProgramManager manager, UaProgramType type, UaProgramOptions options, UaMethodContext? origin)
    {
        _manager = manager; _type = type; _options = options;
        if (options.ControlMethods != null)
        {
            _controls = new HashSet<UaNodeId>();
            foreach (var id in options.ControlMethods)
            {
                var found = false;
                foreach (var method in UaProgramMethods.Declarations) if (method.Id == id) { found = true; break; }
                if (!found || !_controls.Add(id)) throw new ArgumentException("Program controls must be unique standard method identities.");
            }
        }
        _resultValidator = new UaMethod(null, type.ResultFields, static (_, _) => System.Threading.Tasks.ValueTask.FromResult(new CallMethodResult()));
        var diagnostic = new ProgramDiagnostic2DataType
        {
            CreateSessionId = origin?.SessionId ?? default,
            CreateClientName = origin?.ClientName,
            InvocationCreationTime = manager.Server.TimeProvider.GetUtcNow().UtcDateTime,
            LastMethodInputArguments = Array.Empty<Argument>(),
            LastMethodOutputArguments = Array.Empty<Argument>(),
            LastMethodInputValues = Array.Empty<UaVariant>(),
            LastMethodOutputValues = Array.Empty<UaVariant>()
        };
        InitialData = BuildData(0, false, false, Array.Empty<UaVariant>(), default, diagnostic);
    }

    /// <summary>可选诊断和空结果容器可以省略，控制方法按标准限定名过滤；业务自定义方法仍保留。</summary>
    internal override bool Includes(UaNode declaration, string? path)
    {
        if (declaration.NodeClass == NodeClass.Method && declaration.BrowseName == new UaQualifiedName(0, "Create")) return false;
        if (path == "ProgramDiagnostic" && !_options.Diagnostics) return false;
        if (path == "FinalResultData" && _type.ResultFields.Length == 0) return false;
        if (declaration.NodeClass == NodeClass.Method && declaration.BrowseName.NamespaceIndex == 0)
            foreach (var method in UaProgramMethods.Declarations)
                if (declaration.BrowseName.Name == method.Name) return _controls == null || _controls.Contains(method.Id);
        return true;
    }

    /// <summary>程序专属只读变量绑定固定路径或结果槽位，运行读取只取同代快照和已编码正文。</summary>
    /// <remarks>仅在字段命中时捕获对应机器与槽位或路径，未绑定的声明不创建读回调状态。</remarks>
    internal override Func<UaDataValue>? CreateReader(UaStateMachine machine, UaNode declaration, string? path)
    {
        if (declaration.NodeClass != NodeClass.Variable) return null;
        if (_type.ResultSlots.TryGetValue(declaration.NodeId, out var slot))
        {
            var resultMachine = machine;
            var resultSlot = slot;
            return () => ReadResult(resultMachine, resultSlot);
        }
        if (path is "Deletable" or "AutoDelete" or "RecycleCount" or "ProgramDiagnostic" || path?.StartsWith("ProgramDiagnostic/", StringComparison.Ordinal) == true)
        {
            var fieldMachine = machine;
            var fieldPath = path;
            return () => ReadField(fieldMachine, fieldPath!);
        }
        return null;
    }

    /// <summary>标准原因映射显式处理Suspended Reset；重复启动容量也反映到真实Executable属性。</summary>
    internal override bool CanInvoke(UaNode method, UaMachineTransition transition, UaStateMachineSnapshot state)
    {
        foreach (var standard in UaProgramMethods.Declarations)
        {
            if (method.BrowseName != new UaQualifiedName(0, standard.Name)) continue;
            if (Array.IndexOf(standard.Transitions, transition.Canonical.NodeId) < 0) return false;
            if (standard.Id == UaNodeIds.ProgramStateMachineTypeStart || standard.Id == UaNodeIds.ProgramStateMachineTypeReset)
                return CanRestart((UaProgramData)state.Data!);
            return true;
        }
        return true;
    }

    /// <summary>抽象程序事件和它们的派生效果均由本准备器提供专属结果或审计字段。</summary>
    internal override bool HandlesEvent(UaNodeId eventType) => _manager.Server.AddressSpace.IsSubtypeOf(eventType, UaNodeIds.ProgramTransitionEventType)
        || _manager.Server.AddressSpace.IsSubtypeOf(eventType, UaNodeIds.AuditProgramTransitionEventType);

    /// <summary>每个真实程序边沿先验证结果、容量和参数，再把全部新正文放入同一快照。</summary>
    internal override UaStateMachineSnapshot Prepare(UaStateMachine machine, UaMachineCommit commit, List<UaEvent> reports)
    {
        var data = (UaProgramData)commit.Before.Data!;
        var recycle = data.RecycleCount; var started = data.Started; var hasFinal = data.HasFinalResults;
        var final = data.FinalResults; var finalTime = data.FinalResultTime;
        foreach (var step in commit.Steps)
        {
            if (!ReferenceEquals(step.Machine, machine)) continue;
            var edge = step.Transition;
            if (edge.Canonical.NodeId == UaNodeIds.ProgramStateMachineTypeReadyToRunning)
            {
                if (!CanRestart(data)) throw new UaException(UaStatusCodes.BadInvalidState, "The program recycle limit has been reached.");
                if (started) recycle++;
                started = true; hasFinal = false; final = Array.Empty<UaVariant>(); finalTime = default;
            }
            var context = new UaProgramTransitionContext(machine.NodeId, commit.Before, edge.Canonical.NodeId, edge.To, commit.Context);
            var prepared = _options.TransitionHandler == null ? new UaProgramTransitionResult()
                : _manager.Server.StateMachines.Evaluate(_options.TransitionHandler, context)
                    ?? throw new UaException(UaStatusCodes.BadUnexpectedError, "The program transition handler returned no result.");
            var intermediate = prepared.IntermediateResult;
            if (!_manager.Server.AddressSpace.MatchesValue(intermediate, UaNodeIds.BaseDataType, UaValueRanks.Any, null, 2))
                throw new UaException(UaStatusCodes.BadTypeMismatch, "The program intermediate result is not a valid protocol value.");
            intermediate = UaValueOperations.Clone(intermediate);
            var terminal = edge.To == UaNodeIds.ProgramStateMachineTypeHalted && edge.ToEndpoint.Path.Length == 0;
            if (!terminal && prepared.FinalResults != null)
                throw new UaException(UaStatusCodes.BadInvalidState, "Final results can be supplied only when entering Halted.");
            if (terminal)
            {
                var result = _resultValidator.ValidateResult(_manager.Server.AddressSpace,
                    new CallMethodResult { OutputArguments = prepared.FinalResults }, 0);
                if ((result.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "The final program results do not match their declared signature.");
                final = CloneValues(result.OutputArguments ?? Array.Empty<UaVariant>());
                hasFinal = true; finalTime = commit.Time;
            }
            var completedRemoval = _options.AutoDelete && commit.After.StateId == UaNodeIds.ProgramStateMachineTypeHalted;
            PrepareReports(machine, edge, intermediate, commit, completedRemoval, reports);
        }
        var diagnostic = CopyDiagnostic(data.Diagnostic);
        if (commit.After.TransitionTime != commit.Before.TransitionTime || commit.After.TransitionId != commit.Before.TransitionId)
            diagnostic.LastTransitionTime = commit.After.TransitionTime;
        if (commit.Method != null && commit.Context is { } methodContext)
            RecordMethod(diagnostic, commit.Method, methodContext, commit.Result!, commit.Time);
        return commit.After with { Data = BuildData(recycle, started, hasFinal, final, finalTime, diagnostic) };
    }

    /// <summary>终态仅在真实转换后触发自动删除，首次Halted创建和失败诊断不会误删实例。</summary>
    internal override bool RemoveAfterCommit(UaStateMachineSnapshot state) => _options.AutoDelete && state.StateId == UaNodeIds.ProgramStateMachineTypeHalted
        && !state.TransitionId.IsNull && state.Data is UaProgramData { HasFinalResults: true };

    /// <summary>已完成失败调用更新诊断但不改状态、结果或计数；取消没有完整结果，仍由外层传播。</summary>
    internal override void ObserveResult(UaStateMachine machine, UaMethodContext context, CallMethodResult result)
    {
        if ((result.StatusCode & UaStatusCodeMasks.BadSeverity) == 0) return;
        lock (_manager.Gate)
        {
            if (machine.IsRetired || machine.Node.IsDeleted || context.ObjectId != machine.NodeId) return;
            var before = machine.ReadSnapshot; var data = (UaProgramData)before.Data!;
            if (!_manager.Server.AddressSpace.TryGetNode(context.MethodId, out var method) || method!.Method == null) return;
            var diagnostic = CopyDiagnostic(data.Diagnostic);
            var now = _manager.Server.TimeProvider.GetUtcNow().UtcDateTime;
            RecordMethod(diagnostic, method, context, result, now);
            var next = before with { Data = BuildData(data.RecycleCount, data.Started, data.HasFinalResults, data.FinalResults, data.FinalResultTime, diagnostic) };
            var audit = _manager.Server.Auditing ? CreateAudit(machine, _type.AuditType, before.StateId, before.StateId, 0,
                now, method, context, result, false) : null;
            lock (_manager.Server.EventReportGate)
            {
                _manager.Server.RequireEventReports();
                machine.PublishBehavior(next);
                if (audit != null) _manager.Server.ReportEvent(audit);
            }
        }
    }

    /// <summary>首次执行允许，后继执行服从类型上限及Int32可表示范围，不允许计数回绕。</summary>
    private bool CanRestart(UaProgramData data) => !data.Started || data.RecycleCount < int.MaxValue
        && (uint)data.RecycleCount < _type.Options.MaximumRecycleCount;

    /// <summary>最终结果动态读取保留终态时间，Reset不会清除；开始新一轮后明确返回BadNoData。</summary>
    private static UaDataValue ReadResult(UaStateMachine machine, int slot)
    {
        if (machine.IsRetired || machine.Node.IsDeleted) return new(null, UaStatusCodes.BadNodeIdUnknown);
        var data = (UaProgramData)machine.ReadSnapshot.Data!;
        return data.HasFinalResults ? new(data.FinalResults[slot], SourceTimestamp: data.FinalResultTime) : new(null, UaStatusCodes.BadNoData);
    }

    /// <summary>标量直接构造值类型，参数合同和整个诊断使用已编码独占正文，不为每次采样重新序列化。</summary>
    private UaDataValue ReadField(UaStateMachine machine, string path)
    {
        if (machine.IsRetired || machine.Node.IsDeleted) return new(null, UaStatusCodes.BadNodeIdUnknown);
        var data = (UaProgramData)machine.ReadSnapshot.Data!; var diagnostic = data.Diagnostic;
        var value = path switch
        {
            "Deletable" => UaVariant.FromBoolean(_options.Deletable),
            "AutoDelete" => UaVariant.FromBoolean(_options.AutoDelete),
            "RecycleCount" => new(UaBuiltInType.Int32, data.RecycleCount),
            "ProgramDiagnostic" => data.EncodedDiagnostic,
            "ProgramDiagnostic/CreateSessionId" => new(UaBuiltInType.NodeId, diagnostic.CreateSessionId),
            "ProgramDiagnostic/CreateClientName" => new(UaBuiltInType.String, diagnostic.CreateClientName),
            "ProgramDiagnostic/InvocationCreationTime" => UaVariant.FromDateTime(diagnostic.InvocationCreationTime),
            "ProgramDiagnostic/LastTransitionTime" => UaVariant.FromDateTime(diagnostic.LastTransitionTime),
            "ProgramDiagnostic/LastMethodCall" => new(UaBuiltInType.String, diagnostic.LastMethodCall),
            "ProgramDiagnostic/LastMethodSessionId" => new(UaBuiltInType.NodeId, diagnostic.LastMethodSessionId),
            "ProgramDiagnostic/LastMethodInputArguments" => data.InputDefinitions,
            "ProgramDiagnostic/LastMethodOutputArguments" => data.OutputDefinitions,
            "ProgramDiagnostic/LastMethodInputValues" => new(UaBuiltInType.Variant, diagnostic.LastMethodInputValues, true),
            "ProgramDiagnostic/LastMethodOutputValues" => new(UaBuiltInType.Variant, diagnostic.LastMethodOutputValues, true),
            "ProgramDiagnostic/LastMethodCallTime" => UaVariant.FromDateTime(diagnostic.LastMethodCallTime),
            "ProgramDiagnostic/LastMethodReturnStatus" => new(UaBuiltInType.StatusCode, diagnostic.LastMethodReturnStatus),
            _ => default
        };
        return new(value, SourceTimestamp: diagnostic.LastMethodCallTime > diagnostic.LastTransitionTime
            ? diagnostic.LastMethodCallTime : diagnostic.LastTransitionTime == default ? diagnostic.InvocationCreationTime : diagnostic.LastTransitionTime);
    }

    /// <summary>每个声明效果分别报告且按最终类型去重，标准抽象效果绑定到注册的具体子类。</summary>
    private void PrepareReports(UaStateMachine machine, UaMachineTransition transition, UaVariant intermediate,
        UaMachineCommit commit, bool completedRemoval, List<UaEvent> reports)
    {
        var reported = new HashSet<UaNodeId>();
        foreach (var effect in transition.EventEffects)
        {
            var isTransition = _manager.Server.AddressSpace.IsSubtypeOf(effect.NodeId, UaNodeIds.ProgramTransitionEventType);
            var isAudit = _manager.Server.AddressSpace.IsSubtypeOf(effect.NodeId, UaNodeIds.AuditProgramTransitionEventType);
            if (!isTransition && !isAudit) continue;
            var type = effect.NodeId == UaNodeIds.ProgramTransitionEventType ? _type.EventType
                : effect.NodeId == UaNodeIds.AuditProgramTransitionEventType ? _type.AuditType : effect.NodeId;
            if (effect.IsAbstract && type == effect.NodeId)
                throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "A program event effect must be concrete.");
            if (!reported.Add(type)) continue;
            if (isTransition) reports.Add(machine.CreateEvent(type, transition, commit.Time,
                new[] { Field("IntermediateResult", intermediate) }, completedRemoval));
            else if (_manager.Server.Auditing) reports.Add(CreateAudit(machine, type, transition.From, transition.To, transition.Number,
                commit.Time, commit.Method, commit.Context, commit.Result, completedRemoval));
        }
    }

    /// <summary>完整方法诊断保存声明与实际值，失败输出保持空且不借用请求数组或业务结果数组。</summary>
    private static void RecordMethod(ProgramDiagnostic2DataType diagnostic, UaNode method, UaMethodContext context, CallMethodResult result, DateTime time)
    {
        diagnostic.LastMethodCall = method.BrowseName.Name; diagnostic.LastMethodSessionId = context.SessionId;
        diagnostic.LastMethodInputArguments = method.Method!.CopyArguments(true); diagnostic.LastMethodOutputArguments = method.Method.CopyArguments(false);
        diagnostic.LastMethodInputValues = CloneValues(context.SuppliedArguments.Span);
        diagnostic.LastMethodOutputValues = CloneValues(result.OutputArguments ?? Array.Empty<UaVariant>());
        diagnostic.LastMethodCallTime = time; diagnostic.LastMethodReturnStatus = result.StatusCode;
    }

    /// <summary>只复制结构包装，旧代次持有的数组保持只读，下一步记录方法时使用全新参数正文。</summary>
    private static ProgramDiagnostic2DataType CopyDiagnostic(ProgramDiagnostic2DataType value) => new()
    {
        CreateSessionId = value.CreateSessionId,
        CreateClientName = value.CreateClientName,
        InvocationCreationTime = value.InvocationCreationTime,
        LastTransitionTime = value.LastTransitionTime,
        LastMethodCall = value.LastMethodCall,
        LastMethodSessionId = value.LastMethodSessionId,
        LastMethodInputArguments = value.LastMethodInputArguments,
        LastMethodOutputArguments = value.LastMethodOutputArguments,
        LastMethodInputValues = value.LastMethodInputValues,
        LastMethodOutputValues = value.LastMethodOutputValues,
        LastMethodCallTime = value.LastMethodCallTime,
        LastMethodReturnStatus = value.LastMethodReturnStatus
    };

    /// <summary>每个发布代次预编码诊断和Argument数组，读操作不创建结构模型或编码缓冲。</summary>
    private static UaProgramData BuildData(int recycle, bool started, bool hasFinal, UaVariant[] results, DateTime finalTime, ProgramDiagnostic2DataType diagnostic)
        => new(recycle, started, hasFinal, results, finalTime, diagnostic,
            new(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(diagnostic)),
            EncodeArguments(diagnostic.LastMethodInputArguments), EncodeArguments(diagnostic.LastMethodOutputArguments));

    /// <summary>可浏览的Argument数组与诊断结构使用同一份签名来源，数组元素在发布之前固定编码。</summary>
    private static UaVariant EncodeArguments(Argument[]? arguments)
    {
        var values = new UaExtensionObject[arguments?.Length ?? 0];
        for (var index = 0; index < values.Length; index++) values[index] = UaMessageEncoding.EncodeExtension(arguments![index]);
        return new(UaBuiltInType.ExtensionObject, values, true);
    }

    /// <summary>值、矩阵维度和扩展正文均独占复制，后续设备或调用者写数组不能改变已排队结果。</summary>
    private static UaVariant[] CloneValues(ReadOnlySpan<UaVariant> values)
    {
        if (values.IsEmpty) return Array.Empty<UaVariant>();
        var result = new UaVariant[values.Length];
        for (var index = 0; index < result.Length; index++) result[index] = UaValueOperations.Clone(values[index]);
        return result;
    }

    /// <summary>程序审计带真实会话主体、原始方法和状态，内部转换Status为false，失败不伪造转换编号。</summary>
    private UaEvent CreateAudit(UaStateMachine machine, UaNodeId type, UaNodeId oldState, UaNodeId newState, uint number, DateTime time,
        UaNode? method, UaMethodContext? context, CallMethodResult? result, bool completedRemoval)
    {
        var good = result != null && (result.StatusCode & UaStatusCodeMasks.BadSeverity) == 0;
        var fields = new[] { Field("ActionTimeStamp", UaVariant.FromDateTime(time)), Field("Status", UaVariant.FromBoolean(method != null && good)),
            Field("ServerId", new(UaBuiltInType.String, _manager.Server.ApplicationUri)), Field("ClientAuditEntryId", new(UaBuiltInType.String, context?.AuditEntryId)),
            Field("ClientUserId", new(UaBuiltInType.String, context?.User?.Subject)), Field("ClientApplicationUri", new(UaBuiltInType.String, context?.User?.ApplicationUri)),
            Field("MethodId", new(UaBuiltInType.NodeId, method?.NodeId ?? default)), Field("StatusCodeId", new(UaBuiltInType.StatusCode, result?.StatusCode ?? UaStatusCodes.Good)),
            Field("InputArguments", new(UaBuiltInType.Variant, context?.SuppliedArguments.ToArray() ?? Array.Empty<UaVariant>(), true)),
            Field("OutputArguments", new(UaBuiltInType.Variant, result?.OutputArguments ?? Array.Empty<UaVariant>(), true)),
            Field("OldStateId", new(UaBuiltInType.NodeId, oldState)), Field("NewStateId", new(UaBuiltInType.NodeId, newState)),
            Field("TransitionNumber", UaVariant.FromUInt32(number)) };
        return new UaEvent(machine.Node, type, machine.NodeId, method == null ? "Program" : "Method/" + method.BrowseName.Name,
            time, new UaLocalizedText("Program state transition"), UaEvent.MinimumSeverity, fields, completedRemoval);
    }

    /// <summary>专属程序字段均为标准单段限定名，避免运行时分词及重复路径数组构造。</summary>
    private static UaEventField Field(string name, UaVariant value) => new(new[] { new UaQualifiedName(0, name) }, value);
}
