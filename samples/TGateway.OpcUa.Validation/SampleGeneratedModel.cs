using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Validation.Models;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// 用构建期 NodeSet 模型安装独立变量，客户端按真实 NamespaceArray 绑定后执行类型化读改写。
/// </summary>
internal static class SampleGeneratedModel
{
    /// <summary>
    /// 业务 URI 与服务器应用 URI 分开注册，模型源索引不能直接用于当前会话。
    /// </summary>
    private const string ModelNamespaceUri = "urn:TGateway.OpcUa:Validation:Generated";

    /// <summary>
    /// 变量标识由业务定义，数据类型和编码身份使用源生成绑定类。
    /// </summary>
    private const string VariableName = "GeneratedReading";

    /// <summary>
    /// 监听前安装模型及初值，类型字段元数据直接消费编译期生成的描述器。
    /// </summary>
    internal static void Install(UaServer server)
    {
        var namespaceIndex = server.AddressSpace.RegisterNamespace(ModelNamespaceUri);
        if (!server.AddressSpace.TryGetNode(UaNodeIds.NamespaceArray, out var namespaceNode)
            || namespaceNode!.Read(UaAttributeIds.Value).Value?.Value is not string[] namespaceUris)
        {
            throw new InvalidOperationException("Server namespace table is unavailable.");
        }
        var model = new ValidationModel(namespaceUris);
        foreach (var descriptor in model.Descriptors)
        {
            var options = descriptor.Kind is UaTypeKind.OptionSet or UaTypeKind.IntegerOptionSet;
            IUaEncodable definition = options ? new EnumDefinition
            {
                Fields = descriptor.EnumMembers.Select(member => new EnumField { Name = member.Name, Value = member.Value }).ToArray()
            } : new StructureDefinition
            {
                DefaultEncodingId = descriptor.BinaryEncodingId,
                BaseDataType = UaNodeIds.Structure,
                StructureType = StructureType.StructureWithOptionalFields,
                Fields = descriptor.Fields.Select(field => new StructureField
                {
                    Name = field.Name,
                    DataType = field.DataTypeId,
                    ValueRank = field.IsArray ? field.ArrayRank : UaValueRanks.Scalar,
                    IsOptional = field.IsOptional
                }).ToArray()
            };
            server.AddressSpace.AddNode(new UaNode(descriptor.DataTypeId, NodeClass.DataType,
                new UaQualifiedName(namespaceIndex, descriptor.Name), new UaLocalizedText(descriptor.Name), dataTypeDefinition: definition));
            var parent = descriptor.Kind == UaTypeKind.OptionSet ? UaNodeIds.OptionSet
                : descriptor.Kind == UaTypeKind.IntegerOptionSet ? new UaNodeId((uint)descriptor.EnumStorage) : UaNodeIds.Structure;
            server.AddressSpace.AddReference(parent, UaNodeIds.HasSubtype, descriptor.DataTypeId);
            if (!descriptor.BinaryEncodingId.IsNull)
            {
                server.AddressSpace.AddNode(new UaNode(descriptor.BinaryEncodingId, NodeClass.Object,
                    new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
                server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasEncoding, descriptor.BinaryEncodingId);
            }
            if (!descriptor.XmlEncodingId.IsNull)
            {
                server.AddressSpace.AddNode(new UaNode(descriptor.XmlEncodingId, NodeClass.Object,
                    new UaQualifiedName(0, UaXmlNames.DefaultXml), new UaLocalizedText(UaXmlNames.DefaultXml)));
                server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasEncoding, descriptor.XmlEncodingId);
            }
        }
        var initial = new ValidationModel.MeasurementValue
        {
            Sequence = ulong.MaxValue,
            Reading = 42.5,
            Samples = Array.Empty<double>(),
            Access = ValidationModel.AccessValue.Read | ValidationModel.AccessValue.High,
            Features = new ValidationModel.FeaturesValue()
        };
        initial.Features.SetBit(ValidationModel.FeaturesBit.Extended, true);
        var nodeId = new UaNodeId(VariableName, namespaceIndex);
        server.AddressSpace.AddNode(new UaNode(nodeId, NodeClass.Variable, new UaQualifiedName(namespaceIndex, VariableName),
            new UaLocalizedText(VariableName), model.MeasurementDataTypeId,
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, model.EncodeMeasurement(initial))), writable: true));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, nodeId);
    }

    /// <summary>
    /// 客户端使用实际 URI 表，强类型和未知类型发现器互读同一协议值，修改后再次从网络读取核对。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var namespaces = await ReadAsync(client, UaNodeIds.NamespaceArray, cancellationToken);
        if (namespaces.Value?.Value is not string[] namespaceUris)
        {
            throw new InvalidOperationException("NamespaceArray does not contain a String array.");
        }
        var model = new ValidationModel(namespaceUris);
        var nodeId = new UaNodeId(VariableName, model.MeasurementDataTypeId.NamespaceIndex);
        var initial = await ReadAsync(client, nodeId, cancellationToken);
        if (initial.Value?.Value is not UaExtensionObject extension)
        {
            throw new InvalidOperationException("Generated model variable is not an ExtensionObject.");
        }
        var value = model.DecodeMeasurement(extension);
        if (value.Sequence != ulong.MaxValue || value.Reading != 42.5 || value.Samples is not { Length: 0 } || value.HasLabel
            || value.Access != (ValidationModel.AccessValue.Read | ValidationModel.AccessValue.High)
            || value.Features?.GetBit(ValidationModel.FeaturesBit.Extended) != true)
        {
            throw new InvalidOperationException("Generated model initial fields are incorrect.");
        }
        using var loader = new UaComplexTypeLoader(client);
        await loader.LoadAsync(model.MeasurementDataTypeId, cancellationToken);
        var dynamicValue = loader.Registry.Decode(extension);
        if (dynamicValue?["Sequence"] is not ulong sequence || sequence != ulong.MaxValue)
        {
            throw new InvalidOperationException("Discovered metadata cannot decode the generated model.");
        }
        var dynamicClone = loader.Registry.DeepClone(dynamicValue);
        if (!loader.Registry.ContentEquals(dynamicValue, dynamicClone))
        {
            throw new InvalidOperationException("Discovered model clone changed its logical content.");
        }
        var changed = value.DeepClone();
        if (!value.ContentEquals(changed))
        {
            throw new InvalidOperationException("Generated model clone changed its logical content.");
        }
        changed.Features!.SetBit(ValidationModel.FeaturesBit.Extended, false);
        if (value.Features!.GetBit(ValidationModel.FeaturesBit.Extended) != true || value.ContentEquals(changed))
        {
            throw new InvalidOperationException("Generated model clone shares mutable OptionSet bytes.");
        }
        value = changed;
        value.Reading = 43.5;
        value.Samples = null;
        value.HasLabel = true;
        value.Label = null;
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = nodeId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, model.EncodeMeasurement(value))) } }
        }, cancellationToken);
        if (write.Results is not { Length: 1 } || write.Results[0] != UaStatusCodes.Good)
        {
            throw new InvalidOperationException("Generated model write was rejected.");
        }
        var verified = await ReadAsync(client, nodeId, cancellationToken);
        if (verified.Value?.Value is not UaExtensionObject actual)
        {
            throw new InvalidOperationException("Generated model read-back has an invalid storage type.");
        }
        var result = model.DecodeMeasurement(actual);
        var discovered = loader.Registry.Decode(actual)!;
        if (result.Sequence != ulong.MaxValue || result.Reading != 43.5 || result.Samples != null || !result.HasLabel || result.Label != null
            || !discovered.IsPresent(discovered.Descriptor.GetFieldIndex("Label")) || discovered["Samples"] != null
            || result.Access != (ValidationModel.AccessValue.Read | ValidationModel.AccessValue.High)
            || result.Features?.GetBit(ValidationModel.FeaturesBit.Extended) != false
            || UaOptionSetBits.GetBit((UaStructureValue)discovered["Features"]!, "Extended") != false)
        {
            throw new InvalidOperationException("Generated model read-back lost precision, presence, or null state.");
        }
        var context = new UaTextEncodingContext(namespaceUris);
        var json = model.EncodeMeasurementJson(result, context);
        var jsonValue = loader.Registry.DecodeJson(model.MeasurementDataTypeId, json, context);
        var jsonTyped = model.DecodeMeasurementJson(loader.Registry.EncodeJson(jsonValue, context), context);
        if (!jsonTyped.ContentEquals(result) || !jsonValue.IsPresent(jsonValue.Descriptor.GetFieldIndex("Label")))
        {
            throw new InvalidOperationException("NodeSet JSON codecs changed the discovered model value or its presence bits.");
        }
        SampleJsonCodec.VerifyRegisteredExtension(actual, model.MeasurementDataTypeId, namespaceUris, model, loader.Registry);
        var xml = model.EncodeMeasurementXml(result, context);
        if (!model.DecodeMeasurementXml(xml, context).ContentEquals(result))
            throw new InvalidOperationException("The NodeSet XML codec changed its typed fields.");
        await SampleXmlCodec.VerifyRegisteredExtensionAsync(client, nodeId, actual, model.MeasurementDataTypeId,
            namespaceUris, model, loader.Registry, cancellationToken);
    }

    /// <summary>
    /// 每次读取都校验逐项状态和结果形状，错误不能被类型转换或空值默认掩盖。
    /// </summary>
    private static async Task<UaDataValue> ReadAsync(UaClient client, UaNodeId nodeId, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good)
        {
            throw new InvalidOperationException("Generated model sample read failed.");
        }
        return response.Results[0];
    }
}
