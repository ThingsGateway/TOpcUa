using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>类型隐式成员、普通对象方法和完整原所有权通过真实模型与Call入口验证。</summary>
public sealed class StateMachineMemberTests
{
    /// <summary>派生成员覆盖默认值但保留基声明属性，VariableType也必须展开真实隐式属性。</summary>
    [Test]
    public async Task ImplicitTypeMembersMergeInheritedDeclarationsAndVariableTypeProperties()
    {
        await using var server = new UaServer();
        var model = new StateMachineMemberTestModel(server); var machine = model.Create();
        var values = Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Values);
        Assert.That(values.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new uint[] { 4, 9 }));
        Assert.That(Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Values,
            StateMachineMemberTestModel.Unit).Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("pieces"));
        Assert.That(Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Values,
            StateMachineMemberTestModel.Scale).Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(2));
        Assert.That(Resolve(server, machine, StateMachineMemberTestModel.TypedValue, StateMachineMemberTestModel.Unit)
            .Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("samples"));
        Assert.That(server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = values.NodeId,
            ReferenceTypeId = UaNodeIds.HasProperty,
            ResultMask = UaBrowseResultMasks.All
        }).Select(item => item.BrowseName), Is.EquivalentTo(new[] { StateMachineMemberTestModel.Unit, StateMachineMemberTestModel.Scale }));
    }

    /// <summary>相同类型的兄弟路径和另一个实例必须拥有独立可写数组，不能借用类型默认正文。</summary>
    [Test]
    public async Task ReusedTypesAndIndependentInstancesNeverShareWritableMemberValues()
    {
        await using var server = new UaServer();
        var model = new StateMachineMemberTestModel(server); var first = model.Create(); var second = model.Create("Other");
        var value = Resolve(server, first, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Values);
        model.SourceValues[0] = 99;
        Assert.That(value.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new uint[] { 4, 9 }));
        Assert.That(value.Write(new UaDataValue(new UaVariant(UaBuiltInType.UInt32, new uint[] { 12, 17 }, true)), DateTime.UnixEpoch), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Resolve(server, first, StateMachineMemberTestModel.Second, StateMachineMemberTestModel.Values)
            .Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new uint[] { 4, 9 }));
        Assert.That(Resolve(server, second, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Values)
            .Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new uint[] { 4, 9 }));
        Assert.That(value.Read(UaAttributeIds.ArrayDimensions).Value!.Value.Value, Is.EqualTo(new uint[] { 2 }));
    }

    /// <summary>未绑定的类型方法保留真实对象来源、可选尾参数、输出及标准可浏览Argument属性。</summary>
    [Test]
    public async Task NestedMethodsUseTheirActualObjectAndValidateOptionalArguments()
    {
        await using var server = new UaServer();
        var model = new StateMachineMemberTestModel(server); UaMethodContext? observed = null;
        var machine = model.Create(handler: context => { observed = context; return StateMachineMemberTestModel.Sum(context); });
        var owner = Resolve(server, machine, StateMachineMemberTestModel.First);
        var method = Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Inspect);
        var result = await Call(server, owner, method, UaVariant.FromUInt32(3));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.OutputArguments!.Single().GetUInt32(), Is.EqualTo(3));
        Assert.That(observed!.Value.ObjectId, Is.EqualTo(owner.NodeId));
        Assert.That(observed.Value.MethodId, Is.EqualTo(method.NodeId));
        Assert.That(observed.Value.InputArguments.Length, Is.EqualTo(2));
        Assert.That(observed.Value.InputArguments.Span[1].Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That((await Call(server, owner, method, UaVariant.FromUInt32(3), UaVariant.FromUInt32(5))).OutputArguments!.Single().GetUInt32(), Is.EqualTo(8));
        Assert.That((await Call(server, owner, method)).StatusCode, Is.EqualTo(UaStatusCodes.BadArgumentsMissing));
        Assert.That((await Call(server, owner, method, UaVariant.FromBoolean(true))).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        var wrongOwner = Resolve(server, machine, StateMachineMemberTestModel.Second);
        Assert.That((await Call(server, wrongOwner, method, UaVariant.FromUInt32(3))).StatusCode, Is.EqualTo(UaStatusCodes.BadMethodInvalid));
        var input = StateMachineTestModel.Resolve(server, method.NodeId, new UaQualifiedName(0, "InputArguments"));
        var definitions = ((UaExtensionObject[])input.Read(UaAttributeIds.Value).Value!.Value.Value!).Select(value => (Argument)UaMessageEncoding.DecodeExtension(value)!).ToArray();
        Assert.That(definitions.Select(value => value.Name), Is.EqualTo(new[] { "Amount", "Offset" }));
        Assert.That(server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = method.NodeId,
            ReferenceTypeId = UaNodeIds.HasOptionalInputArgumentDescription
        }).Length, Is.EqualTo(1));
        machine.Remove();
        Assert.That(method.Read(UaAttributeIds.Executable).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(method.Method!.Executable, Is.False);
    }

    /// <summary>坏输出、业务拒绝与回调中取消都不能推进状态，恢复处理器后原实例方法仍成功。</summary>
    [TestCase("output", TestName = "MachineMember_InvalidOutput")]
    [TestCase("business", TestName = "MachineMember_BusinessRefusal")]
    [TestCase("cancel", TestName = "MachineMember_CancelDuringHandler")]
    public async Task NestedMethodFailuresPreserveStateAndAllowRecovery(string fault)
    {
        await using var server = new UaServer(); using var cancellation = new CancellationTokenSource();
        var model = new StateMachineMemberTestModel(server); var reject = true;
        var machine = model.Create(handler: context =>
        {
            if (!reject) return StateMachineMemberTestModel.Sum(context);
            if (fault == "cancel") cancellation.Cancel();
            return fault == "output" ? new() { OutputArguments = new[] { UaVariant.FromBoolean(true) } }
                : fault == "business" ? new() { StatusCode = UaStatusCodes.BadOutOfRange } : StateMachineMemberTestModel.Sum(context);
        });
        machine.Activate(); var before = machine.Current;
        var owner = Resolve(server, machine, StateMachineMemberTestModel.First);
        var method = Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Inspect);
        if (fault == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(async () => await server.AddressSpace.CallAsync(
            new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId, InputArguments = new[] { UaVariant.FromUInt32(3) } }, cancellation.Token));
        else Assert.That((await Call(server, owner, method, UaVariant.FromUInt32(3))).StatusCode,
            Is.EqualTo(fault == "output" ? UaStatusCodes.BadUnexpectedError : UaStatusCodes.BadOutOfRange));
        Assert.That(machine.Current, Is.EqualTo(before));
        reject = false;
        Assert.That((await Call(server, owner, method, UaVariant.FromUInt32(3))).OutputArguments!.Single().GetUInt32(), Is.EqualTo(3));
    }

    /// <summary>逐参数结果按线上实际提交个数返回，补齐的可选空值不能导致合法业务结果被重复校验误拒绝。</summary>
    [Test]
    public async Task OptionalPaddingDoesNotChangeTheSuppliedInputResultCount()
    {
        await using var server = new UaServer(); var model = new StateMachineMemberTestModel(server);
        var machine = model.Create(handler: context =>
        {
            var result = StateMachineMemberTestModel.Sum(context);
            result.InputArgumentResults = new uint[context.InputArguments.Span[1].Type == UaBuiltInType.Null ? 1 : 2];
            return result;
        });
        var owner = Resolve(server, machine, StateMachineMemberTestModel.First);
        var method = Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Inspect);
        var result = await Call(server, owner, method, UaVariant.FromUInt32(3));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(result.OutputArguments!.Single().GetUInt32(), Is.EqualTo(3));
        var complete = await Call(server, owner, method, UaVariant.FromUInt32(3), UaVariant.FromUInt32(5));
        Assert.That(complete.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(complete.InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(complete.OutputArguments!.Single().GetUInt32(), Is.EqualTo(8));
    }

    /// <summary>新增隐式成员要求重建实例，旧状态完整保留；重建后真实浏览才能看见新属性。</summary>
    [Test]
    public async Task NewImplicitTypeMembersCannotBeSilentlyOmittedByAnExistingInstance()
    {
        await using var server = new UaServer();
        var model = new StateMachineMemberTestModel(server); var machine = model.Create(); machine.Activate(); var before = machine.Current;
        var name = new UaQualifiedName(1, "Added"); var property = StateMachineMemberTestModel.Property("Added", name, UaVariant.FromUInt32(31), UaNodeIds.UInt32);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { property }, addedReferences: new[] { new UaModelReference(model.BaseType, UaNodeIds.HasProperty, property.NodeId) }));
        Reject(() => machine.Transition(model.Machine.StartId), UaStatusCodes.BadInvalidState);
        Assert.That(machine.Current, Is.EqualTo(before));
        machine.Remove(); var rebuilt = model.Create();
        Assert.That(Resolve(server, rebuilt, StateMachineMemberTestModel.First, name).Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(31));
    }

    /// <summary>已安装方法的参数正文改变必须拒绝旧签名，重新创建后才发布新参数与新业务输出。</summary>
    [Test]
    public async Task ChangedImplicitMethodSignaturesRequireACompleteInstanceRebuild()
    {
        await using var server = new UaServer(); var model = new StateMachineMemberTestModel(server);
        var machine = model.Create(handler: _ => new() { OutputArguments = new[] { UaVariant.FromUInt32(7) } });
        var owner = Resolve(server, machine, StateMachineMemberTestModel.First);
        var method = Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Inspect);
        var changed = new UaMethod(new[] { new Argument { Name = "Amount", DataType = UaNodeIds.Boolean, ValueRank = UaValueRanks.Scalar },
            new Argument { Name = "Offset", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } },
            new[] { new Argument { Name = "Total", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } },
            static (_, _) => ValueTask.FromResult(new CallMethodResult()), optionalInputCount: 1);
        Assert.That(server.AddressSpace.TryGetNode(StateMachineMemberTestModel.Id("Inputs"), out var definition), Is.True);
        definition!.UpdateValue(changed.CreateArgumentsNode(definition.NodeId, true).Read(UaAttributeIds.Value));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { StateMachineMemberTestModel.Property("Tick", new(1, "Tick"), UaVariant.FromUInt32(1), UaNodeIds.UInt32) }));
        Assert.That((await Call(server, owner, method, UaVariant.FromUInt32(3))).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        machine.Remove(); var rebuilt = model.Create(handler: _ => new() { OutputArguments = new[] { UaVariant.FromUInt32(7) } });
        var newOwner = Resolve(server, rebuilt, StateMachineMemberTestModel.First);
        var newMethod = Resolve(server, rebuilt, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Inspect);
        var result = await Call(server, newOwner, newMethod, UaVariant.FromBoolean(true));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(result.OutputArguments!.Single().GetUInt32(), Is.EqualTo(7));
    }

    /// <summary>普通成员覆盖不能放宽基声明的数据类型、秩和维度，失败安装后没有半份实例。</summary>
    [TestCase("type", TestName = "MachineMember_RejectsWidenedDataType")]
    [TestCase("rank", TestName = "MachineMember_RejectsWidenedValueRank")]
    [TestCase("dimensions", TestName = "MachineMember_RejectsWidenedDimensions")]
    public async Task InheritedVariableOverridesCannotWidenTheirDeclaration(string fault)
    {
        await using var server = new UaServer(); var model = new StateMachineMemberTestModel(server);
        var id = StateMachineMemberTestModel.Id("DerivedValues");
        var widened = new UaNode(id, NodeClass.Variable, StateMachineMemberTestModel.Values, default,
            fault == "type" ? UaNodeIds.BaseDataType : UaNodeIds.UInt32,
            valueRank: fault == "rank" ? UaValueRanks.Any : UaValueRanks.OneDimension, typeDefinition: UaNodeIds.BaseDataVariableType,
            options: new UaNodeOptions { ArrayDimensions = fault == "dimensions" ? new uint[] { 3 } : new uint[] { 2 } });
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { widened }, removedNodes: new[] { id },
            addedReferences: new[] { new UaModelReference(model.DerivedType, UaNodeIds.HasComponent, id) }));
        Reject(() => model.Create(), UaStatusCodes.BadInvalidState);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(model.Machine.Id("Instance"), out _), Is.False);
    }

    /// <summary>相同类型默认变量对应两条实例路径时，简单路径能精确绑定，裸声明身份必须明确拒绝歧义。</summary>
    [TestCase(false, TestName = "MachineMember_GuardUsesQualifiedInstancePath")]
    [TestCase(true, TestName = "MachineMember_GuardRejectsAmbiguousDeclarationId")]
    public async Task GuardsNeverSelectAnArbitraryInstanceOfAReusedMemberType(bool ambiguous)
    {
        await using var server = new UaServer(); var model = new StateMachineMemberTestModel(server);
        var operand = ambiguous ? UaMessageEncoding.EncodeExtension(new AttributeOperand
        {
            NodeId = StateMachineMemberTestModel.Id("DerivedValues"),
            AttributeId = UaAttributeIds.Value,
            IndexRange = "0"
        })
            : UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand
            {
                TypeDefinitionId = model.Machine.TypeId,
                BrowsePath = new[] { StateMachineMemberTestModel.First, StateMachineMemberTestModel.Values },
                AttributeId = UaAttributeIds.Value,
                IndexRange = "0"
            });
        var filter = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.Equals,
            FilterOperands = new[] { operand, UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.UInt32, new uint[] { 17 }, true) }) } } }
        };
        var guard = StateMachineMemberTestModel.Id("Guard"); var expression = StateMachineMemberTestModel.Id("Expression");
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[]
        {
            new UaNode(guard, NodeClass.Variable, new(1, "Guard"), default, UaNodeIds.LocalizedText,
                new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("First value equals seventeen"))), typeDefinition: UaNodeIds.ExpressionGuardVariableType),
            new UaNode(expression, NodeClass.Variable, new(0, "Expression"), default, UaNodeIds.ContentFilter,
                new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(filter))), typeDefinition: UaNodeIds.PropertyType)
        }, addedReferences: new[] { new UaModelReference(model.Machine.StartId, UaNodeIds.HasGuard, guard), new(guard, UaNodeIds.HasProperty, expression) }));
        var machine = model.Create(); machine.Activate(); var before = machine.Current;
        var first = Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Values);
        Assert.That(first.Write(new UaDataValue(new UaVariant(UaBuiltInType.UInt32, new uint[] { 17, 23 }, true)), DateTime.UnixEpoch), Is.EqualTo(UaStatusCodes.Good));
        if (ambiguous)
        {
            Reject(() => machine.Transition(model.Machine.StartId), UaStatusCodes.BadFilterOperandInvalid);
            Assert.That(machine.Current, Is.EqualTo(before));
        }
        else
        {
            machine.Transition(model.Machine.StartId);
            Assert.That(machine.Current.StateId, Is.EqualTo(model.Machine.ReadyId));
            Assert.That(Resolve(server, machine, StateMachineMemberTestModel.Second, StateMachineMemberTestModel.Values)
                .Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new uint[] { 4, 9 }));
        }
    }

    /// <summary>普通组件类型的64层上限在最后合法点成功，下一层拒绝且没有安装部分实例。</summary>
    [TestCase(64, TestName = "MachineMember_TypeDepthAtLimit")]
    [TestCase(65, TestName = "MachineMember_TypeDepthBeyondLimit")]
    public async Task MemberTypeDepthHasAnExactInstallationBoundary(int depth)
    {
        await using var server = new UaServer(); var model = new StateMachineTestModel(server, "member-depth");
        var nodes = new System.Collections.Generic.List<UaNode>(); var references = new System.Collections.Generic.List<UaModelReference>();
        var parent = UaNodeIds.BaseObjectType;
        for (var index = 1; index < depth; index++)
        {
            var type = new UaNodeId("member-depth/type/" + index, 1);
            nodes.Add(new(type, NodeClass.ObjectType, new(1, "Type" + index), default));
            references.Add(new(parent, UaNodeIds.HasSubtype, type)); parent = type;
        }
        var component = new UaNodeId("member-depth/component", 1);
        nodes.Add(new(component, NodeClass.Object, new(1, "Component"), default, typeDefinition: parent));
        references.Add(new(model.TypeId, UaNodeIds.HasComponent, component));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        if (depth == 65)
        {
            Reject(() => model.Create(), UaStatusCodes.BadEncodingLimitsExceeded);
            Assert.That(server.StateMachines.Count, Is.Zero); Assert.That(server.AddressSpace.TryGetNode(model.Id("Instance"), out _), Is.False);
        }
        else
        {
            var machine = model.Create(); machine.Activate(); machine.Transition(model.StartId);
            Assert.That(machine.Current.StateId, Is.EqualTo(model.ReadyId));
            Assert.That(StateMachineTestModel.Resolve(server, machine.NodeId, new UaQualifiedName(1, "Component")).TypeDefinition, Is.EqualTo(parent));
        }
    }

    /// <summary>删除或同身份替代普通成员的原类型，旧树必须退休，替代节点不能被清理误删。</summary>
    [TestCase(false, TestName = "MachineMember_RemovedTypeRetiresTree")]
    [TestCase(true, TestName = "MachineMember_ReplacedTypeRetiresTree")]
    public async Task OriginalMemberTypeOwnershipCannotTransferToAReplacement(bool replace)
    {
        await using var server = new UaServer();
        var model = new StateMachineMemberTestModel(server); var machine = model.Create();
        var method = Resolve(server, machine, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Inspect);
        UaNode? replacement = replace ? new(model.DerivedType, NodeClass.ObjectType, new(1, "ReplacementType"), default) : null;
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: replacement == null ? null : new[] { replacement },
            removedNodes: new[] { model.DerivedType }));
        Reject(() => _ = machine.Current, UaStatusCodes.BadNodeIdUnknown);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(method.Read(UaAttributeIds.Executable).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(method.Method!.Executable, Is.False);
        Assert.That(server.AddressSpace.TryGetNode(machine.NodeId, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(model.DerivedType, out var retained), Is.EqualTo(replace));
        if (replace) Assert.That(retained, Is.SameAs(replacement));
    }

    /// <summary>普通类型和组件内状态机都不得绕回祖先类型，循环拒绝不能遗留半份实例。</summary>
    [TestCase(false, TestName = "MachineMember_RejectsImplicitTypeRecursion")]
    [TestCase(true, TestName = "MachineMember_RejectsRecursiveNestedMachine")]
    public async Task RecursiveMemberTreesLeaveNoPartialInstance(bool nestedMachine)
    {
        await using var server = new UaServer();
        var model = new StateMachineMemberTestModel(server);
        var child = new UaNode(StateMachineMemberTestModel.Id("Nested"), NodeClass.Object, new(1, "Nested"), default,
            typeDefinition: nestedMachine ? model.Machine.TypeId : model.DerivedType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { child }, addedReferences: new[] { new UaModelReference(model.DerivedType, UaNodeIds.HasComponent, child.NodeId) }));
        Reject(() => model.Create(), UaStatusCodes.BadEncodingLimitsExceeded);
        Assert.That(server.StateMachines.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(model.Machine.Id("Instance"), out _), Is.False);
    }

    /// <summary>测试只通过标准层级路径获取节点，保持对私有实例编号的独立性。</summary>
    private static UaNode Resolve(UaServer server, UaStateMachine machine, params UaQualifiedName[] path)
        => StateMachineTestModel.Resolve(server, machine.NodeId, path);
    /// <summary>真实Call同时验证ObjectId和MethodId，不直接执行类型中的委托。</summary>
    private static ValueTask<CallMethodResult> Call(UaServer server, UaNode owner, UaNode method, params UaVariant[] input)
        => server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId, InputArguments = input });
    /// <summary>每个拒绝都断言标准状态码，不能只要求任意异常。</summary>
    private static void Reject(Action action, uint status) => Assert.That(Assert.Throws<UaException>(() => action())!.StatusCode, Is.EqualTo(status));
}
