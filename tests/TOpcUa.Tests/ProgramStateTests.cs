using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>程序四状态九边沿、原因方法、可执行性及真实结果生命周期回归。</summary>
public sealed class ProgramStateTests
{
    /// <summary>五个标准控制经类型方法身份解析，暂停复位明确回到Ready，不能按冲突声明顺序进入Halted。</summary>
    [Test]
    public async Task StandardControlsFollowAllStatesAndDisambiguateSuspendedReset()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var program = server.Programs.Create(new UaProgramOptions { NodeId = new("controls", 1), Name = "Controls" });
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
        Assert.That(program.Current.StateNumber, Is.EqualTo(12u));
        var methods = new[] { UaNodeIds.ProgramStateMachineTypeStart, UaNodeIds.ProgramStateMachineTypeSuspend, UaNodeIds.ProgramStateMachineTypeResume,
            UaNodeIds.ProgramStateMachineTypeSuspend, UaNodeIds.ProgramStateMachineTypeReset, UaNodeIds.ProgramStateMachineTypeHalt,
            UaNodeIds.ProgramStateMachineTypeReset, UaNodeIds.ProgramStateMachineTypeStart, UaNodeIds.ProgramStateMachineTypeHalt };
        var states = new[] { UaNodeIds.ProgramStateMachineTypeRunning, UaNodeIds.ProgramStateMachineTypeSuspended, UaNodeIds.ProgramStateMachineTypeRunning,
            UaNodeIds.ProgramStateMachineTypeSuspended, UaNodeIds.ProgramStateMachineTypeReady, UaNodeIds.ProgramStateMachineTypeHalted,
            UaNodeIds.ProgramStateMachineTypeReady, UaNodeIds.ProgramStateMachineTypeRunning, UaNodeIds.ProgramStateMachineTypeHalted };
        var numbers = new uint[] { 2, 5, 6, 5, 8, 9, 1, 2, 3 };
        for (var index = 0; index < methods.Length; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That((await ProgramTestModel.Call(server, program, methods[index])).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(program.Current.StateId, Is.EqualTo(states[index]));
            Assert.That(program.Current.TransitionNumber, Is.EqualTo(numbers[index]));
            Assert.That(program.Diagnostic.LastTransitionTime, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        }
        Assert.That(program.RecycleCount, Is.EqualTo(1));
        Assert.That(ProgramTestModel.Resolve(server, UaNodeIds.ProgramStateMachineType, new UaQualifiedName(0, "Start")).Method!.Executable, Is.False);
    }

    /// <summary>剩余内部两条边沿和暂停停止使用标准规范身份，内部刺激不改写最后方法诊断。</summary>
    [Test]
    public async Task InternalTransitionsPreserveMethodHistoryAndUseCanonicalEdges()
    {
        await using var server = new UaServer();
        var program = server.Programs.Create(new UaProgramOptions { NodeId = new("internal", 1), Name = "Internal" });
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        var methodTime = program.Diagnostic.LastMethodCallTime;
        program.Transition(UaNodeIds.ProgramStateMachineTypeRunningToReady);
        Assert.That(program.Current.TransitionNumber, Is.EqualTo(4u));
        Assert.That(program.Diagnostic.LastMethodCall, Is.EqualTo("Start"));
        Assert.That(program.Diagnostic.LastMethodCallTime, Is.EqualTo(methodTime));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeSuspend);
        program.Transition(UaNodeIds.ProgramStateMachineTypeSuspendedToReady);
        Assert.That(program.Current.TransitionId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeSuspendedToReady));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeSuspend);
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        Assert.That(program.Current.TransitionNumber, Is.EqualTo(7u));
    }

    /// <summary>非终态没有最终值，Halted保留结果及源时标，Reset保留，到真正Start才清除。</summary>
    [Test]
    public async Task FinalResultsPersistAcrossResetAndClearOnlyOnActualRestart()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var type = ProgramTestModel.Define(server);
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("results", 1),
            Name = "Results",
            TypeDefinition = type,
            TransitionHandler = ProgramTestModel.Results
        });
        var output = ProgramTestModel.Resolve(server, program.NodeId, new(0, "FinalResultData"), ProgramTestModel.ResultName);
        Assert.That(output.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        clock.Advance(TimeSpan.FromSeconds(2));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        var finalTime = clock.GetUtcNow().UtcDateTime;
        Assert.That(output.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(73u));
        Assert.That(output.Read(UaAttributeIds.Value).SourceTimestamp, Is.EqualTo(finalTime));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeReset);
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73u));
        Assert.That(output.Read(UaAttributeIds.Value).SourceTimestamp, Is.EqualTo(finalTime));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        Assert.That(program.GetFinalResults(), Is.Empty);
        Assert.That(output.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNoData));
        Assert.That(ProgramTestModel.Read(server, program, "RecycleCount").Value!.Value.Value, Is.EqualTo(1));
    }

    /// <summary>计数在首次Start、Resume和允许的最后重复边界准确，达到限制后Reset与Start均不可执行。</summary>
    [TestCase(0u, TestName = "Program_RecycleZero")]
    [TestCase(1u, TestName = "Program_RecycleOne")]
    [TestCase(2u, TestName = "Program_RecycleTwo")]
    public async Task RecycleLimitsCountRestartsAndNeverCountResume(uint maximum)
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server, maxRecycles: maximum);
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("recycle", 1),
            Name = "Recycle",
            TypeDefinition = type,
            TransitionHandler = ProgramTestModel.Results
        });
        for (uint index = 0; index <= maximum; index++)
        {
            Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
            await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeSuspend);
            await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeResume);
            Assert.That(program.RecycleCount, Is.EqualTo((int)index));
            await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
            var reset = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeReset);
            Assert.That(reset.StatusCode, Is.EqualTo(index < maximum ? UaStatusCodes.Good : UaStatusCodes.BadNotExecutable));
        }
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeHalted));
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73u));
    }

    /// <summary>省略可选控制不会回退到类型方法，诊断关闭和空结果容器不产生残留实例节点。</summary>
    [Test]
    public async Task OptionalControlsAndDiagnosticNodesAreActuallyOmitted()
    {
        await using var server = new UaServer();
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("optional", 1),
            Name = "Optional",
            Diagnostics = false,
            ControlMethods = new[] { UaNodeIds.ProgramStateMachineTypeStart, UaNodeIds.ProgramStateMachineTypeHalt }
        });
        var children = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = program.NodeId,
            ReferenceTypeId = UaNodeIds.Aggregates,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        });
        Assert.That(children.Select(item => item.BrowseName.Name), Does.Not.Contain("Suspend").And.Not.Contain("ProgramDiagnostic").And.Not.Contain("FinalResultData"));
        await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart);
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeSuspend)).StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        Assert.That(program.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeRunning));
    }

    /// <summary>准备、结果验证和捕获重入失败都不能改变状态、计数和最终结果；纠正处理器后可立即成功。</summary>
    [TestCase("throw", TestName = "Program_PrepareException")]
    [TestCase("invalid", TestName = "Program_InvalidFinalSignature")]
    [TestCase("reenter", TestName = "Program_CaughtReentry")]
    public async Task FailedPreparationPreservesStateAndResultsThenRecovers(string mode)
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server);
        UaProgram? program = null; var fail = true;
        program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("rollback", 1),
            Name = "Rollback",
            TypeDefinition = type,
            TransitionHandler = context =>
            {
                if (!fail) return ProgramTestModel.Results(context);
                if (mode == "throw") throw new InvalidOperationException("Preparation rejected.");
                if (mode == "reenter") { try { program!.Remove(); } catch (UaException) { } }
                return new UaProgramTransitionResult { FinalResults = new[] { UaVariant.FromBoolean(true) } };
            }
        });
        var before = program.Current;
        var failed = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        Assert.That(failed.StatusCode, Is.EqualTo(mode == "invalid" ? UaStatusCodes.BadTypeMismatch : mode == "reenter" ? UaStatusCodes.BadInvalidState : UaStatusCodes.BadUnexpectedError));
        Assert.That(program.Current.StateId, Is.EqualTo(before.StateId));
        Assert.That(program.Current.TransitionId, Is.EqualTo(before.TransitionId));
        Assert.That(program.RecycleCount, Is.Zero);
        Assert.That(program.GetFinalResults(), Is.Empty);
        Assert.That(program.Diagnostic.LastTransitionTime, Is.EqualTo(default(DateTime)));
        Assert.That(program.Diagnostic.LastMethodReturnStatus, Is.EqualTo(failed.StatusCode));
        fail = false;
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(program.GetFinalResults().Single().GetUInt32(), Is.EqualTo(73u));
    }

    /// <summary>结果准备器取消与标准Call取消一致传播，既无方法完成诊断也无程序状态和结果副作用。</summary>
    [Test]
    public async Task CancellationDuringPreparationPublishesNothingAndAllowsRecovery()
    {
        await using var server = new UaServer();
        using var cancellation = new CancellationTokenSource();
        var cancel = true;
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("cancel-program", 1),
            Name = "Cancel",
            TransitionHandler = _ => { if (cancel) cancellation.Cancel(); return new(); }
        });
        var before = program.Current;
        var call = new CallMethodRequest { ObjectId = program.NodeId, MethodId = UaNodeIds.ProgramStateMachineTypeStart };
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await server.AddressSpace.CallAsync(call, cancellation.Token));
        Assert.That(program.Current, Is.SameAs(before));
        Assert.That(program.Diagnostic.LastMethodCall, Is.Null);
        cancel = false;
        Assert.That((await server.AddressSpace.CallAsync(call)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }
}
