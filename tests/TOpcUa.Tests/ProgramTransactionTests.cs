using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>程序的派生签名、准备结果和并发竞争必须服从同一状态事务，失败不能部分发布。</summary>
public sealed class ProgramTransactionTests
{
    /// <summary>非法中间正文、非终态最终值、结果数量和维度分别拒绝，恢复合法处理器后仍可执行。</summary>
    [TestCase("intermediate", TestName = "Program_InvalidIntermediateStorage")]
    [TestCase("nonterminal", TestName = "Program_NonterminalFinalResult")]
    [TestCase("missing", TestName = "Program_MissingFinalResult")]
    [TestCase("extra", TestName = "Program_ExtraFinalResult")]
    [TestCase("rank", TestName = "Program_FinalResultRank")]
    [TestCase("dimension", TestName = "Program_FinalResultDimension")]
    public async Task InvalidPreparedValuesKeepTheWholePreviousState(string fault)
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server, array: fault == "dimension");
        var reject = true;
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("invalid-values", 1),
            Name = "Values",
            TypeDefinition = type,
            TransitionHandler = context => !reject ? new()
            {
                FinalResults = context.TargetStateId == UaNodeIds.ProgramStateMachineTypeHalted
                ? new[] { fault == "dimension" ? new UaVariant(UaBuiltInType.UInt32, new uint[] { 4, 9 }, true) : UaVariant.FromUInt32(73) } : null
            }
                : fault switch
                {
                    "intermediate" => new() { IntermediateResult = new(UaBuiltInType.UInt32, "invalid"), FinalResults = new[] { UaVariant.FromUInt32(73) } },
                    "nonterminal" => new() { FinalResults = new[] { UaVariant.FromUInt32(73) } },
                    "missing" => new(),
                    "extra" => new() { FinalResults = new[] { UaVariant.FromUInt32(73), UaVariant.FromUInt32(74) } },
                    "rank" => new() { FinalResults = new[] { new UaVariant(UaBuiltInType.UInt32, new uint[] { 73 }, true) } },
                    _ => new() { FinalResults = new[] { new UaVariant(UaBuiltInType.UInt32, new uint[] { 73, 74, 75 }, true) } }
                }
        });
        var before = program.Current;
        var method = fault == "nonterminal" ? UaNodeIds.ProgramStateMachineTypeStart : UaNodeIds.ProgramStateMachineTypeHalt;
        var result = await ProgramTestModel.Call(server, program, method);
        Assert.That(result.StatusCode, Is.EqualTo(fault == "nonterminal" ? UaStatusCodes.BadInvalidState : UaStatusCodes.BadTypeMismatch));
        Assert.That(program.Current.StateId, Is.EqualTo(before.StateId));
        Assert.That(program.Current.TransitionId, Is.EqualTo(before.TransitionId));
        Assert.That(program.RecycleCount, Is.Zero);
        Assert.That(program.GetFinalResults(), Is.Empty);
        Assert.That(program.Diagnostic.LastTransitionTime, Is.EqualTo(default(DateTime)));
        reject = false;
        Assert.That((await ProgramTestModel.Call(server, program, method)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>派生控制的实际参数与结果进入诊断，输入、输出失败都保持旧状态并保存真实错误。</summary>
    [Test]
    public async Task DerivedControlSignaturesValidateBeforePublishingAndOwnDiagnosticArrays()
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server);
        var methodId = new UaNodeId("derived-start", 1);
        var signature = new[] { new Argument { Name = "Values", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.OneDimension,
            ArrayDimensions = new uint[] { 2 } } };
        var declaration = new UaMethod(signature, signature, static (_, _) => ValueTask.FromResult(new CallMethodResult())) { Executable = false };
        var nodes = new List<UaNode> { new(methodId, NodeClass.Method, new(0, "Start"), default, method: declaration) };
        var references = new List<UaModelReference> { new(type, UaNodeIds.HasComponent, methodId) };
        foreach (var input in new[] { true, false })
        {
            var property = declaration.CreateArgumentsNode(new(input ? "derived-start/inputs" : "derived-start/outputs", 1), input);
            nodes.Add(property); references.Add(new(methodId, UaNodeIds.HasProperty, property.NodeId));
        }
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        var invalidOutput = true; var output = new uint[] { 4, 9 }; var handled = 0;
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("derived-signature", 1),
            Name = "Signature",
            TypeDefinition = type,
            MethodHandler = _ =>
            {
                handled++; return new()
                {
                    OutputArguments = new[] { invalidOutput ? UaVariant.FromBoolean(true)
                : new UaVariant(UaBuiltInType.UInt32, output, true, new[] { 2 }) }
                };
            },
            TransitionHandler = ProgramTestModel.Results
        });
        var badInput = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart, new[] { UaVariant.FromBoolean(true) });
        Assert.That(badInput.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(handled, Is.Zero);
        Assert.That(program.Diagnostic.LastMethodReturnStatus, Is.EqualTo(badInput.StatusCode));
        var body = new uint[] { 1, 2 }; var inputValue = new UaVariant(UaBuiltInType.UInt32, body, true, new[] { 2 });
        var badOutput = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart, new[] { inputValue });
        Assert.That(badOutput.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        invalidOutput = false;
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart, new[] { inputValue })).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        body[0] = 99; output[0] = 99;
        var diagnostic = program.Diagnostic;
        Assert.That(diagnostic.LastMethodInputValues!.Single().Value, Is.EqualTo(new uint[] { 1, 2 }));
        Assert.That(diagnostic.LastMethodOutputValues!.Single().Value, Is.EqualTo(new uint[] { 4, 9 }));
        Assert.That(diagnostic.LastMethodInputArguments!.Single().ArrayDimensions, Is.EqualTo(new uint[] { 2 }));
        ((uint[])diagnostic.LastMethodInputValues!.Single().Value!)[0] = 88;
        diagnostic.LastMethodInputArguments!.Single().ArrayDimensions![0] = 1;
        Assert.That(program.Diagnostic.LastMethodInputValues!.Single().Value, Is.EqualTo(new uint[] { 1, 2 }));
        var encoded = (UaExtensionObject)ProgramTestModel.Read(server, program, "ProgramDiagnostic").Value!.Value.Value!;
        var browsed = (ProgramDiagnostic2DataType)UaMessageEncoding.DecodeExtension(encoded)!;
        Assert.That(browsed.LastMethodReturnStatus, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(ProgramTestModel.Read(server, program, "ProgramDiagnostic", "LastMethodReturnStatus").Value!.Value.GetStatusCode(), Is.EqualTo(browsed.LastMethodReturnStatus));
        Assert.That(ProgramTestModel.Read(server, program, "ProgramDiagnostic", "LastMethodSessionId").Value!.Value.Value, Is.EqualTo(browsed.LastMethodSessionId));
        var inputField = (UaVariant[])ProgramTestModel.Read(server, program, "ProgramDiagnostic", "LastMethodInputValues").Value!.Value.Value!;
        Assert.That(inputField, Has.Length.EqualTo(browsed.LastMethodInputValues!.Length));
        Assert.That(UaValueOperations.ContentEquals(inputField.Single(), browsed.LastMethodInputValues.Single()), Is.True);
    }

    /// <summary>省略可选尾参数时，程序诊断和逐参数结果保留真实提交数量，参数定义仍提供完整签名。</summary>
    [Test]
    public async Task OptionalControlDiagnosticsPreserveSuppliedValuesAndCompleteDefinitions()
    {
        await using var server = new UaServer();
        var type = server.Programs.DefineType(new UaProgramTypeOptions { NodeId = new("optional-program-type", 1), Name = "OptionalProgram" });
        var inputs = new[] { new Argument { Name = "Amount", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar },
            new Argument { Name = "Offset", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } };
        var method = new UaMethod(inputs, null, static (_, _) => ValueTask.FromResult(new CallMethodResult()), optionalInputCount: 1) { Executable = false };
        server.AddressSpace.AddMethod(type, new UaNode(new("optional-program-start", 1), NodeClass.Method, new(0, "Start"), default, method: method),
            new("optional-program-inputs", 1), optionalInputDescriptionIds: new[] { new UaNodeId("optional-program-offset", 1) });
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("optional-program", 1),
            Name = "Optional",
            TypeDefinition = type,
            MethodHandler = context => new()
            {
                InputArgumentResults = new uint[context.InputArguments.Length == 0 ? 0
                : context.InputArguments.Span[1].Type == UaBuiltInType.Null ? 1 : 2]
            }
        });
        var result = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart, new[] { UaVariant.FromUInt32(17) });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning));
        Assert.That(program.Diagnostic.LastMethodInputArguments, Has.Length.EqualTo(2));
        Assert.That(program.Diagnostic.LastMethodInputValues, Has.Length.EqualTo(1));
        Assert.That(program.Diagnostic.LastMethodInputValues![0].GetUInt32(), Is.EqualTo(17));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeReset);
        var complete = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart, new[] { UaVariant.FromUInt32(17), UaVariant.FromUInt32(23) });
        Assert.That(complete.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(complete.InputArgumentResults, Has.Length.EqualTo(2));
        Assert.That(program.Diagnostic.LastMethodInputValues!.Select(value => value.GetUInt32()), Is.EqualTo(new uint[] { 17, 23 }));
        Assert.That(program.RecycleCount, Is.EqualTo(1));
    }

    /// <summary>并发Start只提交一次，其他请求在可执行检查或锁内边沿检查拒绝，重复运行及诊断不能多计。</summary>
    [Test]
    public async Task ConcurrentControlsCommitOnlyOneStartAndRecoverThroughReset()
    {
        await using var server = new UaServer();
        var prepared = 0;
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("concurrent-program", 1),
            Name = "Concurrent",
            TransitionHandler = _ => { prepared++; return new(); }
        });
        var requests = Enumerable.Range(0, 16).Select(_ => Task.Run(async () => await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart))).ToArray();
        var results = await Task.WhenAll(requests);
        Assert.That(results.Count(item => item.StatusCode == UaStatusCodes.Good), Is.EqualTo(1));
        Assert.That(results.Count(item => item.StatusCode is UaStatusCodes.BadNotExecutable or UaStatusCodes.BadInvalidState), Is.EqualTo(15));
        Assert.That(prepared, Is.EqualTo(1));
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning));
        Assert.That(program.RecycleCount, Is.Zero);
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeReset);
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(program.RecycleCount, Is.EqualTo(1));
    }

    /// <summary>附加业务方法没有状态边沿也更新完整方法诊断，状态、最近转换和重复次数保持真实历史。</summary>
    [Test]
    public async Task SuccessfulAdditionalMethodsUpdateDiagnosticsWithoutInventingATransition()
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server);
        var method = new UaNodeId("program-inspect-method", 1);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { new UaNode(method, NodeClass.Method, new(1, "Inspect"), default,
            method: new UaMethod(null, null, static (_, _) => ValueTask.FromResult(new CallMethodResult())) { Executable = false }) },
            addedReferences: new[] { new UaModelReference(type, UaNodeIds.HasComponent, method) }));
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("program-inspect", 1),
            Name = "Inspect",
            TypeDefinition = type,
            MethodHandler = _ => new(),
            TransitionHandler = ProgramTestModel.Results
        });
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        var before = program.Current;
        var result = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = program.NodeId, MethodId = method });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(program.Diagnostic.LastMethodCall, Is.EqualTo("Inspect"));
        Assert.That(program.Diagnostic.LastMethodReturnStatus, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(program.Diagnostic.LastTransitionTime, Is.EqualTo(before.TransitionTime));
        Assert.That(program.Current.StateId, Is.EqualTo(before.StateId));
        Assert.That(program.Current.TransitionId, Is.EqualTo(before.TransitionId));
        Assert.That(program.RecycleCount, Is.Zero);
    }

    /// <summary>普通Guard拒绝、异常及捕获后的程序目录重入都不能发布结果，合法后继调用仍完整成功。</summary>
    [TestCase("false", TestName = "Program_GuardRefusal")]
    [TestCase("throw", TestName = "Program_GuardException")]
    [TestCase("reenter", TestName = "Program_GuardCaughtDirectoryReentry")]
    [TestCase("model", TestName = "Program_GuardChangesModel")]
    [TestCase("reference", TestName = "Program_GuardChangesReference")]
    [TestCase("namespace", TestName = "Program_GuardChangesNamespace")]
    public async Task GuardFailuresPreserveProgramDataAndAllowRecovery(string fault)
    {
        await using var server = new UaServer();
        var guard = new UaNodeId("program-guard", 1);
        var side = new UaNodeId("program-guard-reference-target", 1);
        server.AddressSpace.AddNode(new UaNode(side, NodeClass.Object, new(1, "ReferenceTarget"), default));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { new UaNode(guard, NodeClass.Variable, new(1, "Permit"), default,
            UaNodeIds.LocalizedText, typeDefinition: UaNodeIds.GuardVariableType) }, addedReferences: new[] {
            new UaModelReference(UaNodeIds.ProgramStateMachineTypeReadyToRunning, UaNodeIds.HasGuard, guard) }));
        var fail = true;
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("guarded-program", 1),
            Name = "Guarded",
            GuardEvaluator = _ =>
            {
                if (!fail) return true;
                if (fault == "throw") throw new InvalidOperationException("The program interlock could not be evaluated.");
                if (fault == "reenter")
                {
                    try { server.Programs.DefineType(new UaProgramTypeOptions { NodeId = new("guard-reentry-type", 1), Name = "Reentry" }); }
                    catch (UaException) { }
                }
                if (fault == "model") server.AddressSpace.AddNode(new UaNode(new("guard-side-model", 1), NodeClass.Object, new(1, "SideModel"), default));
                if (fault == "reference") server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, side);
                if (fault == "namespace") server.AddressSpace.RegisterNamespace("urn:invalid-program-guard-mutation");
                return fault != "false";
            }
        });
        var before = program.Current;
        var result = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        Assert.That(result.StatusCode, Is.EqualTo(fault == "throw" ? UaStatusCodes.BadUnexpectedError : UaStatusCodes.BadInvalidState));
        Assert.That(program.Current.StateId, Is.EqualTo(before.StateId));
        Assert.That(program.Current.TransitionId, Is.EqualTo(before.TransitionId));
        Assert.That(program.RecycleCount, Is.Zero);
        Assert.That(program.Diagnostic.LastTransitionTime, Is.EqualTo(default(DateTime)));
        Assert.That(server.AddressSpace.TryGetNode(new("guard-reentry-type", 1), out _), Is.False);
        fail = false;
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning));
    }

    /// <summary>程序与普通加工子机共用整树进入退出，子机方法不冒充程序控制，终态结果与后代停用一起提交。</summary>
    [Test]
    public async Task ProgramTransitionsOwnTheSubmachineLifecycleWithoutForgingItsMethodOrigin()
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server);
        var child = new StateMachineTestModel(server, "program-child");
        var declaration = new UaNodeId("program-child-declaration", 1);
        var name = new UaQualifiedName(1, "Processing");
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { new UaNode(declaration, NodeClass.Object, name, default, typeDefinition: child.TypeId) },
            addedReferences: new[] { new UaModelReference(type, UaNodeIds.HasComponent, declaration),
                new(UaNodeIds.ProgramStateMachineTypeRunning, UaNodeIds.HasSubStateMachine, declaration) }));
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("program-with-child", 1),
            Name = "WithChild",
            TypeDefinition = type,
            TransitionHandler = ProgramTestModel.Results
        });
        var machine = program.GetSubmachine(name);
        Assert.That(machine.Current.Active, Is.False);
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        Assert.That(machine.Current.StateId, Is.EqualTo(child.InitialId));
        Assert.That(machine.Current.Active, Is.True);
        var called = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = machine.NodeId, MethodId = child.MethodId });
        Assert.That(called.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(machine.Current.StateId, Is.EqualTo(child.ReadyId));
        Assert.That(program.Diagnostic.LastMethodCall, Is.EqualTo("Start"));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        Assert.That(machine.Current.Active, Is.False);
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73u));
        program.Remove();
        Assert.That(server.StateMachines.Count, Is.Zero);
        ProgramTestModel.Reject(() => _ = machine.Current, UaStatusCodes.BadNodeIdUnknown);
    }
}
