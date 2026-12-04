using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>普通组件的继承类型、变量类型及未绑定方法使用真实模型声明，实例通过公共路径定位。</summary>
internal sealed class StateMachineMemberTestModel
{
    /// <summary>两条组件路径复用同一类型，用于识别声明节点被错误共享为实例的情况。</summary>
    internal static readonly UaQualifiedName First = new(1, "First"), Second = new(1, "Second"), Values = new(1, "Values"),
        Unit = new(1, "Unit"), Scale = new(1, "Scale"), Inspect = new(1, "Inspect"), TypedValue = new(1, "TypedValue");
    /// <summary>测试服务器拥有模型和调用入口，不替换内部状态机字段。</summary>
    internal UaServer Server { get; }
    /// <summary>有限状态机提供规范状态图，普通类型作为其业务组件。</summary>
    internal StateMachineTestModel Machine { get; }
    /// <summary>普通对象的基类型身份用于新增成员、替代和循环来源验证。</summary>
    internal UaNodeId BaseType => Id("EquipmentType");
    /// <summary>派生类型同时覆盖Values并添加其属性。</summary>
    internal UaNodeId DerivedType => Id("SpecialEquipmentType");
    /// <summary>源数组在创建后仍可被宿主修改，不能改变实例独占副本。</summary>
    internal uint[] SourceValues { get; } = new uint[] { 4, 9 };

    /// <summary>ObjectType、VariableType及实例声明在同一真实模型事务安装。</summary>
    internal StateMachineMemberTestModel(UaServer server)
    {
        Server = server; Machine = new(server, "members");
        var nodes = new List<UaNode>
        {
            new(BaseType, NodeClass.ObjectType, new(1, "EquipmentType"), default),
            new(DerivedType, NodeClass.ObjectType, new(1, "SpecialEquipmentType"), default),
            new(Id("VectorType"), NodeClass.VariableType, new(1, "VectorType"), default, UaNodeIds.UInt32,
                valueRank: UaValueRanks.OneDimension, options: new UaNodeOptions { ArrayDimensions = new uint[] { 2 } }),
            new(Id("BaseValues"), NodeClass.Variable, Values, default, UaNodeIds.UInt32,
                new UaDataValue(new UaVariant(UaBuiltInType.UInt32, new uint[] { 1, 2 }, true)), writable: true,
                valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.BaseDataVariableType,
                options: new UaNodeOptions { ArrayDimensions = new uint[] { 2 } }),
            new(Id("DerivedValues"), NodeClass.Variable, Values, default, UaNodeIds.UInt32,
                new UaDataValue(new UaVariant(UaBuiltInType.UInt32, SourceValues, true)), writable: true,
                valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.BaseDataVariableType,
                options: new UaNodeOptions { ArrayDimensions = new uint[] { 2 } }),
            Property("BaseUnit", Unit, new UaVariant(UaBuiltInType.String, "pieces"), UaNodeIds.String),
            Property("DerivedScale", Scale, UaVariant.FromUInt32(2), UaNodeIds.UInt32),
            Property("VectorUnit", Unit, new UaVariant(UaBuiltInType.String, "samples"), UaNodeIds.String),
            new(Id("First"), NodeClass.Object, First, default, typeDefinition: DerivedType),
            new(Id("Second"), NodeClass.Object, Second, default, typeDefinition: DerivedType),
            new(Id("TypedValue"), NodeClass.Variable, TypedValue, default, UaNodeIds.UInt32,
                new UaDataValue(new UaVariant(UaBuiltInType.UInt32, new uint[] { 7, 11 }, true)), writable: true,
                valueRank: UaValueRanks.OneDimension, typeDefinition: Id("VectorType"),
                options: new UaNodeOptions { ArrayDimensions = new uint[] { 2 } })
        };
        var references = new List<UaModelReference>
        {
            new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, BaseType), new(BaseType, UaNodeIds.HasSubtype, DerivedType),
            new(UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype, Id("VectorType")),
            new(BaseType, UaNodeIds.HasComponent, Id("BaseValues")), new(DerivedType, UaNodeIds.HasComponent, Id("DerivedValues")),
            new(Id("BaseValues"), UaNodeIds.HasProperty, Id("BaseUnit")), new(Id("DerivedValues"), UaNodeIds.HasProperty, Id("DerivedScale")),
            new(Id("VectorType"), UaNodeIds.HasProperty, Id("VectorUnit")),
            new(Machine.TypeId, UaNodeIds.HasComponent, Id("First")), new(Machine.TypeId, UaNodeIds.HasComponent, Id("Second")),
            new(Machine.TypeId, UaNodeIds.HasComponent, Id("TypedValue"))
        };
        var signature = new UaMethod(new[] { Argument("Amount"), Argument("Offset") }, new[] { Argument("Total") },
            static (_, _) => ValueTask.FromResult(new CallMethodResult()), optionalInputCount: 1);
        nodes.Add(new(Id("Inspect"), NodeClass.Method, Inspect, default));
        references.Add(new(BaseType, UaNodeIds.HasComponent, Id("Inspect")));
        foreach (var input in new[] { true, false })
        {
            var property = signature.CreateArgumentsNode(Id(input ? "Inputs" : "Outputs"), input);
            nodes.Add(property); references.Add(new(Id("Inspect"), UaNodeIds.HasProperty, property.NodeId));
        }
        var optional = signature.CreateOptionalInputNode(Id("Offset"), 0);
        nodes.Add(optional); references.Add(new(Id("Inspect"), UaNodeIds.HasOptionalInputArgumentDescription, optional.NodeId));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
    }

    /// <summary>每个实例的业务准备器默认对实际输入求和，类型声明方法本身没有可执行委托。</summary>
    internal UaStateMachine Create(string name = "Instance", Func<UaMethodContext, CallMethodResult>? handler = null)
        => Machine.Create(name: name, handler: handler ?? Sum);

    /// <summary>方法输入与输出均通过真实UaMethod签名，不从类型默认值读取参数。</summary>
    internal static CallMethodResult Sum(UaMethodContext context)
    {
        uint total = 0;
        foreach (var value in context.InputArguments.Span) if (value.Type != UaBuiltInType.Null) total += value.GetUInt32();
        return new() { OutputArguments = new[] { UaVariant.FromUInt32(total) } };
    }

    /// <summary>稳定业务字符串身份让测试无需知道生产实例的路径编码。</summary>
    internal static UaNodeId Id(string name) => new("member-model/" + name, 1);
    /// <summary>小型属性保持普通PropertyType和真实数据类型，避免私有夹具元数据。</summary>
    internal static UaNode Property(string id, UaQualifiedName name, UaVariant value, UaNodeId dataType)
        => new(Id(id), NodeClass.Variable, name, default, dataType, new UaDataValue(value), typeDefinition: UaNodeIds.PropertyType);
    /// <summary>方法参数使用标准UInt32标量声明，默认值由可选尾参数语义决定。</summary>
    private static Argument Argument(string name) => new() { Name = name, DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar };
}
