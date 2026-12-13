using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>程序类型容量、删除所有权、可选控制及结果独占存储的生命周期验证。</summary>
public sealed class ProgramLifecycleTests
{
    /// <summary>类型容量的零、一和多实例边界均在安装前拒绝，删除后立即恢复可用容量。</summary>
    [TestCase(0u, TestName = "Program_InstanceCapacityZero")]
    [TestCase(1u, TestName = "Program_InstanceCapacityOne")]
    [TestCase(3u, TestName = "Program_InstanceCapacityThree")]
    public async Task TypeCapacityRejectsBeforePartialInstallAndReleasesOnRemoval(uint maximum)
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server, maxInstances: maximum);
        UaProgram? first = null;
        for (uint index = 0; index < maximum; index++)
        {
            var created = server.Programs.Create(new UaProgramOptions { NodeId = new("capacity/" + index, 1), Name = "Capacity" + index, TypeDefinition = type });
            first ??= created;
        }
        var rejected = new UaNodeId("capacity/rejected", 1);
        ProgramTestModel.Reject(() => server.Programs.Create(new UaProgramOptions { NodeId = rejected, Name = "Rejected", TypeDefinition = type }), UaStatusCodes.BadResourceUnavailable);
        Assert.That(server.AddressSpace.TryGetNode(rejected, out _), Is.False);
        Assert.That(server.Programs.Count, Is.EqualTo((int)maximum));
        Assert.That(server.StateMachines.Count, Is.EqualTo((int)maximum));
        var counter = ProgramTestModel.Resolve(server, type, new UaQualifiedName(0, "InstanceCount"));
        Assert.That(counter.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(maximum));
        if (first == null) return;
        first.Remove();
        Assert.That(counter.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(maximum - 1));
        server.Programs.Create(new UaProgramOptions { NodeId = rejected, Name = "AfterRemove", TypeDefinition = type });
        Assert.That(server.Programs.Count, Is.EqualTo((int)maximum));
    }

    /// <summary>派生类型数量也计入基类型的容量和计数，不能通过定义新子类型绕过既有类型上限。</summary>
    [Test]
    public async Task DerivedProgramsShareAncestorCapacityAndPublishAccurateTypeCounters()
    {
        await using var server = new UaServer();
        var parent = ProgramTestModel.Define(server, maxInstances: 1);
        var child = new UaNodeId("derived-program", 1);
        server.Programs.DefineType(new UaProgramTypeOptions { NodeId = child, Name = "Derived", BaseType = parent });
        var first = server.Programs.Create(new UaProgramOptions { NodeId = new("derived-one", 1), Name = "One", TypeDefinition = child });
        ProgramTestModel.Reject(() => server.Programs.Create(new UaProgramOptions { NodeId = new("parent-two", 1), Name = "Two", TypeDefinition = parent }), UaStatusCodes.BadResourceUnavailable);
        Assert.That(ProgramTestModel.Resolve(server, parent, new UaQualifiedName(0, "InstanceCount")).Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(1));
        Assert.That(ProgramTestModel.Resolve(server, child, new UaQualifiedName(0, "InstanceCount")).Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(1));
        first.Remove();
        Assert.That(server.Programs.Count, Is.Zero);
    }

    /// <summary>外部删除根会原子清理仍拥有的其余字段和方法，不删除同身份替代对象，旧句柄不能复活。</summary>
    [Test]
    public async Task ExternalRemovalAndSameIdentityReplacementRetireOldOwnership()
    {
        await using var server = new UaServer();
        var id = new UaNodeId("external-program", 1);
        var program = server.Programs.Create(new UaProgramOptions { NodeId = id, Name = "External" });
        var field = ProgramTestModel.Resolve(server, id, new UaQualifiedName(0, "RecycleCount"));
        var replacement = new UaNode(id, NodeClass.Object, new(1, "Replacement"), new("Replacement"), typeDefinition: UaNodeIds.BaseObjectType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { replacement }, new[] { id }));
        Assert.That(server.Programs.Count, Is.Zero);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(field.NodeId, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(id, out var current), Is.True);
        Assert.That(current, Is.SameAs(replacement));
        ProgramTestModel.Reject(() => _ = program.Current, UaStatusCodes.BadNodeIdUnknown);
        ProgramTestModel.Reject(program.Remove, UaStatusCodes.BadNodeIdUnknown);
    }

    /// <summary>自动删除只在真实终态转换后发生，初始Halted不被误删，最后Call仍返回成功。</summary>
    [Test]
    public async Task AutomaticDeletionWaitsForARealTerminalTransitionAndReleasesTheWholeTree()
    {
        await using var server = new UaServer();
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("auto-program", 1),
            Name = "Auto",
            AutoDelete = true,
            InitialState = UaNodeIds.ProgramStateMachineTypeHalted
        });
        Assert.That(server.Programs.Count, Is.EqualTo(1));
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var result = await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Programs.Count, Is.Zero);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(program.NodeId, out _), Is.False);
        ProgramTestModel.Reject(() => _ = program.Diagnostic, UaStatusCodes.BadNodeIdUnknown);
    }

    /// <summary>最终数组的正文和维度独占，修改准备器、结果读取副本和诊断副本都不能改变协议结果。</summary>
    [Test]
    public async Task ResultAndDiagnosticCopiesOwnAllMutableArraysAndDimensions()
    {
        await using var server = new UaServer();
        var type = ProgramTestModel.Define(server, array: true);
        var body = new uint[] { 4, 9 }; var dimensions = new int[] { 2 };
        var program = server.Programs.Create(new UaProgramOptions
        {
            NodeId = new("array-program", 1),
            Name = "Array",
            TypeDefinition = type,
            TransitionHandler = _ => new() { FinalResults = new[] { new UaVariant(UaBuiltInType.UInt32, body, true, dimensions) } }
        });
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeHalt)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        body[0] = 99; dimensions[0] = 3;
        var first = program.GetFinalResults().Single();
        Assert.That(first.Value, Is.EqualTo(new uint[] { 4, 9 }));
        Assert.That(first.Dimensions, Is.EqualTo(new int[] { 2 }));
        ((uint[])first.Value!)[0] = 88; first.Dimensions![0] = 1;
        Assert.That(program.GetFinalResults().Single().Value, Is.EqualTo(new uint[] { 4, 9 }));
        Assert.That(program.GetFinalResults().Single().Dimensions, Is.EqualTo(new int[] { 2 }));
    }

    /// <summary>停止后旧句柄和目录均不可继续写入，不因已经持有程序目录而懒创建新引擎。</summary>
    [Test]
    public async Task ShutdownClosesTheProgramDirectoryAndAllDynamicValues()
    {
        var server = new UaServer();
        var manager = server.Programs;
        var program = manager.Create(new UaProgramOptions { NodeId = new("stop-program", 1), Name = "Stop" });
        var field = ProgramTestModel.Resolve(server, program.NodeId, new UaQualifiedName(0, "RecycleCount"));
        await server.DisposeAsync();
        Assert.That(field.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        ProgramTestModel.Reject(() => _ = program.Current, UaStatusCodes.BadSessionClosed);
        ProgramTestModel.Reject(program.Remove, UaStatusCodes.BadSessionClosed);
        Assert.Throws<ObjectDisposedException>(() => _ = server.Programs);
    }

    /// <summary>非法初态和重复控制身份在实例安装前拒绝，类型注册仍能创建后继合法实例。</summary>
    [Test]
    public async Task InvalidInitialStatesAndDuplicateControlsDoNotInstallPartialPrograms()
    {
        await using var server = new UaServer();
        var invalid = new UaProgramOptions { NodeId = new("invalid-initial", 1), Name = "Invalid", InitialState = UaNodeIds.ProgramStateMachineTypeRunning };
        ProgramTestModel.Reject(() => server.Programs.Create(invalid), UaStatusCodes.BadInvalidState);
        Assert.Throws<ArgumentException>(() => server.Programs.Create(invalid with
        {
            InitialState = UaNodeIds.ProgramStateMachineTypeReady,
            ControlMethods = new[] { UaNodeIds.ProgramStateMachineTypeStart, UaNodeIds.ProgramStateMachineTypeStart }
        }));
        Assert.That(server.AddressSpace.TryGetNode(invalid.NodeId, out _), Is.False);
        Assert.That(server.Programs.Count, Is.Zero);
        var created = server.Programs.Create(invalid with { InitialState = UaNodeIds.ProgramStateMachineTypeReady });
        Assert.That(created.Current.StateId, Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
    }

    /// <summary>最大可用类型深度仍可创建，下一层必须在类型、事件和属性安装前拒绝。</summary>
    [Test]
    public async Task TypeDepthRejectsBeforeInstallationAndKeepsTheLastAllowedTypeUsable()
    {
        await using var server = new UaServer();
        var parent = UaNodeIds.ProgramStateMachineType;
        for (var index = 1; index < 64; index++)
        {
            var id = new UaNodeId("depth/" + index, 1);
            server.Programs.DefineType(new UaProgramTypeOptions { NodeId = id, Name = "Depth" + index, BaseType = parent });
            parent = id;
        }
        var rejected = new UaNodeId("depth/rejected", 1);
        var version = server.AddressSpace.ModelVersion;
        ProgramTestModel.Reject(() => server.Programs.DefineType(new UaProgramTypeOptions { NodeId = rejected, Name = "Rejected", BaseType = parent }),
            UaStatusCodes.BadEncodingLimitsExceeded);
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        Assert.That(server.AddressSpace.TryGetNode(rejected, out _), Is.False);
        var program = server.Programs.Create(new UaProgramOptions { NodeId = new("deep-program", 1), Name = "Deep", TypeDefinition = parent });
        Assert.That((await ProgramTestModel.Call(server, program, UaNodeIds.ProgramStateMachineTypeStart)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>基类型替代清理全部旧派生合同和实例，不能保留旧事件与结果或借用替代类型创建。</summary>
    [Test]
    public async Task ReplacedBaseTypeRetiresDescendantsAndAllowsAnExplicitFreshRegistration()
    {
        await using var server = new UaServer();
        var parent = ProgramTestModel.Define(server);
        var child = server.Programs.DefineType(new UaProgramTypeOptions { NodeId = new("obsolete-child", 1), Name = "Child", BaseType = parent });
        var program = server.Programs.Create(new UaProgramOptions { NodeId = new("obsolete-program", 1), Name = "Obsolete", TypeDefinition = child });
        var result = ProgramTestModel.Resolve(server, program.NodeId, new(0, "FinalResultData"), ProgramTestModel.ResultName);
        var replacement = new UaNode(parent, NodeClass.ObjectType, new(1, "ReplacementType"), default);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { replacement }, new[] { parent }));
        Assert.That(server.Programs.Count, Is.Zero);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(child, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(result.NodeId, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(parent, out var current), Is.True);
        Assert.That(current, Is.SameAs(replacement));
        ProgramTestModel.Reject(() => server.Programs.Create(new UaProgramOptions { NodeId = program.NodeId, Name = "Stale", TypeDefinition = parent }), UaStatusCodes.BadTypeDefinitionInvalid);
        ProgramTestModel.Reject(() => _ = program.Current, UaStatusCodes.BadNodeIdUnknown);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { parent }));
        Assert.That(ProgramTestModel.Define(server), Is.EqualTo(parent));
        Assert.That(server.Programs.Create(new UaProgramOptions { NodeId = program.NodeId, Name = "Fresh", TypeDefinition = parent }).Current.StateId,
            Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
    }

    /// <summary>辅助节点身份冲突使类型注册整体失败，移除冲突后相同类型可正常注册且没有重复引用。</summary>
    [Test]
    public async Task FailedTypeInstallationDoesNotReserveTheTypeIdentity()
    {
        await using var server = new UaServer();
        var type = new UaNodeId("registration-collision", 1);
        var occupied = new UaNodeId("ProgramType/" + type + "/Create/InputArguments", 1);
        server.AddressSpace.AddNode(new UaNode(occupied, NodeClass.Variable, new(1, "Occupied"), default, UaNodeIds.UInt32));
        var options = new UaProgramTypeOptions { NodeId = type, Name = "Collision", Creatable = true };
        ProgramTestModel.Reject(() => server.Programs.DefineType(options), UaStatusCodes.BadNodeIdExists);
        Assert.That(server.AddressSpace.TryGetNode(type, out _), Is.False);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { occupied }));
        Assert.That(server.Programs.DefineType(options), Is.EqualTo(type));
        Assert.That(server.Programs.Create(new UaProgramOptions { NodeId = new("after-collision", 1), Name = "After", TypeDefinition = type }).Current.StateId,
            Is.EqualTo(UaNodeIds.ProgramStateMachineTypeReady));
    }
}
