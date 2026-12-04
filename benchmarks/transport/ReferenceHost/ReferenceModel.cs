using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;
using Opc.Ua.Server;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>使用官方异步节点管理器实现独立业务图和方法，保持真实标准服务器请求路径。</summary>
internal sealed class ReferenceModel : AsyncCustomNodeManager
{
    /// <summary>管理器及其命名空间仅属于本次服务器进程。</summary>
    internal ReferenceModel(IServerInternal server, ApplicationConfiguration configuration)
        : base(server, configuration, TransportContract.ModelUri)
    {
    }

    /// <summary>安装与新服务器相同的一千个变量、引用、方法签名及确定性初值。</summary>
    public override async ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences,
        CancellationToken cancellationToken = default)
    {
        var ns = NamespaceIndexes[0];
        var values = new BaseObjectState(null)
        {
            NodeId = new NodeId(TransportContract.ValuesName, ns), BrowseName = new QualifiedName(TransportContract.ValuesName, ns),
            DisplayName = new LocalizedText(TransportContract.ValuesName), TypeDefinitionId = ObjectTypeIds.FolderType
        };
        values.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        await AddPredefinedNodeAsync(SystemContext, values, cancellationToken);
        for (var index = 0; index < TransportContract.VariableCount; index++)
        {
            var name = TransportContract.VariableName(index);
            var variable = new BaseDataVariableState(null)
            {
                NodeId = new NodeId(name, ns), BrowseName = new QualifiedName(name, ns), DisplayName = new LocalizedText(name),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType, DataType = DataTypeIds.Double, ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentReadOrWrite, UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Value = Variant.From(TransportContract.Value(0, index)), StatusCode = StatusCodes.Good, Timestamp = DateTimeUtc.Now
            };
            variable.AddReference(ReferenceTypeIds.Organizes, true, values.NodeId);
            await AddPredefinedNodeAsync(SystemContext, variable, cancellationToken);
        }
        var calculator = new BaseObjectState(null)
        {
            NodeId = new NodeId(TransportContract.CalculatorName, ns), BrowseName = new QualifiedName(TransportContract.CalculatorName, ns),
            DisplayName = new LocalizedText(TransportContract.CalculatorName), TypeDefinitionId = ObjectTypeIds.BaseObjectType
        };
        calculator.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        var method = new MethodState(calculator)
        {
            NodeId = new NodeId(TransportContract.AddName, ns), BrowseName = new QualifiedName("Add", ns), DisplayName = new LocalizedText("Add"),
            ReferenceTypeId = ReferenceTypeIds.HasComponent, Executable = true, UserExecutable = true
        };
        method.InputArguments = Arguments(method, BrowseNames.InputArguments, ns, new[]
        {
            new Argument { Name = "Left", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
            new Argument { Name = "Right", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar }
        });
        method.OutputArguments = Arguments(method, BrowseNames.OutputArguments, ns,
            new[] { new Argument { Name = "Sum", DataType = DataTypeIds.Int64, ValueRank = ValueRanks.Scalar } });
        method.OnCallMethod2 = static (_, _, _, inputs, outputs) =>
        {
            outputs[0] = Variant.From((long)inputs[0].GetInt32() + inputs[1].GetInt32());
            return ServiceResult.Good;
        };
        calculator.AddChild(method);
        await AddPredefinedNodeAsync(SystemContext, calculator, cancellationToken);
        await AddReverseReferencesAsync(externalReferences, cancellationToken);
    }

    /// <summary>参数使用官方静态结构构造器，标准属性属于零命名空间。</summary>
    private static PropertyState<ArrayOf<Argument>> Arguments(MethodState method, string name, ushort ns, Argument[] arguments)
        => new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
        {
            NodeId = new NodeId(TransportContract.AddName + "." + name, ns), BrowseName = new QualifiedName(name), DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty, TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = DataTypeIds.Argument, ValueRank = ValueRanks.OneDimension, AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead, Value = arguments, StatusCode = StatusCodes.Good, Timestamp = DateTimeUtc.Now
        };
}
