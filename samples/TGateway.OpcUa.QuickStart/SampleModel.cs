using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>
/// 独立宿主的业务标识和模型；标准节点、属性与类型继续使用生成常量目录。
/// </summary>
internal static class SampleModel
{
    /// <summary>
    /// 示例应用命名空间，与服务器 NamespaceArray 中的索引一对应。
    /// </summary>
    internal const string ApplicationUri = "urn:TGateway.OpcUa:QuickStart";

    /// <summary>
    /// 可读写 Double 变量的业务身份。
    /// </summary>
    internal static readonly UaNodeId SetpointId = new("Setpoint", 1);

    /// <summary>
    /// 求和方法在 Objects 对象下公开。
    /// </summary>
    internal static readonly UaNodeId AddId = new("Add", 1);

    /// <summary>
    /// 输入元数据是独立的变量节点，不使用标准数据类型编号代替业务节点。
    /// </summary>
    internal static readonly UaNodeId AddInputsId = new("Add.InputArguments", 1);

    /// <summary>
    /// 输出元数据供普通客户端浏览和读取。
    /// </summary>
    internal static readonly UaNodeId AddOutputsId = new("Add.OutputArguments", 1);

    /// <summary>
    /// 运行时定义的测量结构类型，不需要为它生成新的 CLR 类型。
    /// </summary>
    internal static readonly UaNodeId MeasurementTypeId = new("MeasurementType", 1);

    /// <summary>
    /// 数据类型身份与 Binary 编码身份分开登记。
    /// </summary>
    internal static readonly UaNodeId MeasurementEncodingId = new("MeasurementType.DefaultBinary", 1);

    /// <summary>
    /// 结构变量通过 ExtensionObject 暴露，客户端可先发现模型再读写成员。
    /// </summary>
    internal static readonly UaNodeId MeasurementId = new("Measurement", 1);

    /// <summary>
    /// 在监听之前一次性安装业务模型、初始值和 Objects 层级引用，使普通客户端可发现变量。
    /// </summary>
    internal static void Install(UaServer server)
    {
        server.AddressSpace.AddNode(new UaNode(SetpointId, NodeClass.Variable,
            new UaQualifiedName(1, "Setpoint"), new UaLocalizedText("Setpoint"), UaNodeIds.Double,
            new UaDataValue(UaVariant.FromDouble(42.5)), writable: true));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, SetpointId);
        var add = new UaMethod(new[]
        {
            new Argument
            {
                Name = "Left",
                DataType = UaNodeIds.Int32,
                ValueRank = UaValueRanks.Scalar
            },
            new Argument
            {
                Name = "Right",
                DataType = UaNodeIds.Int32,
                ValueRank = UaValueRanks.Scalar
            }
        }, new[]
        {
            new Argument
            {
                Name = "Sum",
                DataType = UaNodeIds.Int64,
                ValueRank = UaValueRanks.Scalar
            }
        }, static (context, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var left = context.InputArguments.Span[0].GetInt32();
            var right = context.InputArguments.Span[1].GetInt32();
            return ValueTask.FromResult(new CallMethodResult
            {
                OutputArguments = new[] { UaVariant.FromInt64((long)left + right) }
            });
        });
        server.AddressSpace.AddMethod(UaNodeIds.ObjectsFolder, new UaNode(AddId, NodeClass.Method,
            new UaQualifiedName(1, "Add"), new UaLocalizedText("Add"), method: add), AddInputsId, AddOutputsId);
        var descriptor = new UaTypeDescriptor(MeasurementTypeId, MeasurementEncodingId, "MeasurementType",
            UaTypeKind.OptionalStructure, new[]
            {
                new UaFieldDescriptor("Value", UaNodeIds.Double),
                new UaFieldDescriptor("Label", UaNodeIds.String, IsOptional: true)
            });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        server.AddressSpace.AddNode(new UaNode(MeasurementTypeId, NodeClass.DataType,
            new UaQualifiedName(1, descriptor.Name), new UaLocalizedText(descriptor.Name),
            dataTypeDefinition: new StructureDefinition
            {
                DefaultEncodingId = MeasurementEncodingId,
                BaseDataType = UaNodeIds.Structure,
                StructureType = StructureType.StructureWithOptionalFields,
                Fields = new[]
                {
                    new StructureField
                    {
                        Name = "Value",
                        DataType = UaNodeIds.Double,
                        ValueRank = UaValueRanks.Scalar
                    },
                    new StructureField
                    {
                        Name = "Label",
                        DataType = UaNodeIds.String,
                        ValueRank = UaValueRanks.Scalar,
                        IsOptional = true
                    }
                }
            }));
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, MeasurementTypeId);
        server.AddressSpace.AddNode(new UaNode(MeasurementEncodingId, NodeClass.Object,
            new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddReference(MeasurementTypeId, UaNodeIds.HasEncoding, MeasurementEncodingId);
        var value = new UaStructureValue(descriptor)
        {
            ["Value"] = 12.5,
            ["Label"] = "initial"
        };
        server.AddressSpace.AddNode(new UaNode(MeasurementId, NodeClass.Variable,
            new UaQualifiedName(1, "Measurement"), new UaLocalizedText("Measurement"), MeasurementTypeId,
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, registry.Encode(value))), writable: true));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, MeasurementId);
        SampleEvents.Install(server);
        SampleModelChanges.Install(server);
    }
}
