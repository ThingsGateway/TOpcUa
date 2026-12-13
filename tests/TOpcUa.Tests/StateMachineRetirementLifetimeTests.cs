using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>经真实程序终态与模型退场验证状态树不继续拥有不可读取的最终正文。</summary>
public sealed class StateMachineRetirementLifetimeTests
{
    /// <summary>大正文只由提交快照拥有，足以区分旧结果根与固定模型元数据。</summary>
    private const int BodyLength = 1024 * 1024;

    /// <summary>正文首尾标记用于验证外部旧快照没有被退场操作改写。</summary>
    private const byte FirstMarker = 17, LastMarker = 91;

    /// <summary>移除、同身份替换和关闭后保留句柄与动态节点，不应因此保留已退役结果。</summary>
    [TestCase("remove")]
    [TestCase("replace")]
    [TestCase("stop")]
    public async Task RetirementReleasesResultWhileHandlesRemain(string path)
    {
        await using var server = new UaServer();
        var program = Create(server);
        var result = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var field = ProgramTestModel.Resolve(server, program.NodeId,
            new UaQualifiedName(0, "FinalResultData"), new UaQualifiedName(1, "Body"));
        var body = CaptureBody(program);

        await Retire(server, program, path);

        Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        ProgramTestModel.Reject(() => _ = program.Current,
            path == "stop" ? UaStatusCodes.BadSessionClosed : UaStatusCodes.BadNodeIdUnknown);
        Collect();
        Assert.That(body.TryGetTarget(out _), Is.False,
            "The retired hierarchy still owns the final result body.");
        GC.KeepAlive(field);
        GC.KeepAlive(program);
        GC.KeepAlive(server);
    }

    /// <summary>外部已持有的旧快照继续拥有独占正文，退场不能原地清空它或改写内容。</summary>
    [Test]
    public async Task SnapshotRetainedByCallerKeepsItsOriginalBody()
    {
        await using var server = new UaServer();
        var program = Create(server);
        var result = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var snapshot = program.Current;
        var body = CaptureBody(program);

        program.Remove();
        Collect();

        Assert.That(body.TryGetTarget(out var retained), Is.True);
        var data = (UaProgramData)snapshot.Data!;
        Assert.That(data.FinalResults[0].Value, Is.SameAs(retained));
        Assert.That(retained, Has.Length.EqualTo(BodyLength));
        Assert.That(retained![0], Is.EqualTo(FirstMarker));
        Assert.That(retained[^1], Is.EqualTo(LastMarker));
        GC.KeepAlive(snapshot);
    }

    /// <summary>同一服务器的独立程序不因另一个状态树退役而丢失终态结果或调用资格。</summary>
    [Test]
    public async Task RetiringOneTreePreservesAnotherProgramsResult()
    {
        await using var server = new UaServer();
        var first = Create(server);
        var second = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new UaNodeId("retirement/second", 1),
            Name = "Second",
            TypeDefinition = first.Machine.Node.TypeDefinition,
            TransitionHandler = static context => Results(context)
        });
        Assert.That((await ProgramTestModel.Call(server, first, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await ProgramTestModel.Call(server, second, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        var body = CaptureBody(first);

        first.Remove();
        Collect();

        Assert.That(body.TryGetTarget(out _), Is.False);
        Assert.That(second.GetFinalResults()[0].Value, Has.Length.EqualTo(BodyLength));
        Assert.That((await ProgramTestModel.Call(server, second, UaNodeIds.ProgramStateMachineTypeReset)).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        GC.KeepAlive(first);
    }

    /// <summary>结果在业务回调内新建，外部夹具没有捕获正文，避免制造额外所有者。</summary>
    private static UaProgram Create(UaServer server)
    {
        var type = server.Programs.DefineType(new UaProgramTypeOptions
        {
            NodeId = new UaNodeId("retirement/type", 1),
            Name = "Retirement",
            FinalResultFields = new[] { new Argument { Name = "Body", DataType = UaNodeIds.ByteString,
                ValueRank = UaValueRanks.Scalar } }
        });
        return server.Programs.Create(new UaProgramOptions
        {
            NodeId = new UaNodeId("retirement/first", 1),
            Name = "First",
            TypeDefinition = type,
            TransitionHandler = static context => Results(context)
        });
    }

    /// <summary>固定端点字节验证正文身份和内容，数组在提交后由程序快照独占。</summary>
    private static UaProgramTransitionResult Results(UaProgramTransitionContext context)
    {
        if (context.TargetStateId != UaNodeIds.ProgramStateMachineTypeHalted) return new UaProgramTransitionResult();
        var body = new byte[BodyLength];
        body[0] = FirstMarker;
        body[^1] = LastMarker;
        return new UaProgramTransitionResult { FinalResults = new[] { new UaVariant(UaBuiltInType.ByteString, body) } };
    }

    /// <summary>只保留真实已提交正文的弱引用，禁止内联以免局部强引用进入后续收集窗口。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<byte[]> CaptureBody(UaProgram program)
        => new((byte[])((UaProgramData)program.Current.Data!).FinalResults[0].Value!);

    /// <summary>通过现有公共入口触发三种退场，不直接修改运行时状态。</summary>
    private static async ValueTask Retire(UaServer server, UaProgram program, string path)
    {
        switch (path)
        {
            case "remove": program.Remove(); break;
            case "replace":
                server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(
                    new[] { new UaNode(program.NodeId, NodeClass.Object, new UaQualifiedName(1, "Replacement"), default,
                        typeDefinition: UaNodeIds.BaseObjectType) }, new[] { program.NodeId }));
                break;
            case "stop": await server.DisposeAsync(); break;
            default: throw new ArgumentOutOfRangeException(nameof(path));
        }
    }

    /// <summary>只在生命周期断言中完整收集，不计入任何分配或自然GC成本窗口。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
