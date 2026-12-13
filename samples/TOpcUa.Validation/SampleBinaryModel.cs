using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;
using TOpcUa.Validation.Models;

namespace TOpcUa.Validation;

/// <summary>
/// 将 BSD 字段布局和 NodeSet 身份共同生成的模型用于实际 TCP 变量，不在运行时读取两份模型文件。
/// </summary>
internal static class SampleBinaryModel
{
    /// <summary>
    /// 业务 URI 在服务器中独立注册，模型文件中的源索引不能作为客户端会话索引。
    /// </summary>
    private const string NamespaceUri = "urn:TOpcUa:Validation:Legacy";

    /// <summary>
    /// 实际变量的业务身份，与数据类型和编码对象的生成身份分开。
    /// </summary>
    private const string VariableName = "LegacyReading";

    /// <summary>
    /// 在监听前安装生成描述器及初值，字段来自 BSD 而节点身份来自 NodeSet。
    /// </summary>
    internal static void Install(UaServer server)
    {
        var namespaceIndex = server.AddressSpace.RegisterNamespace(NamespaceUri);
        var namespaces = server.AddressSpace.TryGetNode(UaNodeIds.NamespaceArray, out var node)
            ? node!.Read(UaAttributeIds.Value).Value?.Value as string[] : null;
        var model = new LegacyModel(namespaces ?? throw new InvalidOperationException("Server namespace table is unavailable."));
        var descriptor = model.LegacyMeasurement;
        var definition = new StructureDefinition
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
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, descriptor.DataTypeId);
        server.AddressSpace.AddNode(new UaNode(descriptor.BinaryEncodingId, NodeClass.Object,
            new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasEncoding, descriptor.BinaryEncodingId);
        server.AddressSpace.AddNode(new UaNode(descriptor.XmlEncodingId, NodeClass.Object,
            new UaQualifiedName(0, UaXmlNames.DefaultXml), new UaLocalizedText(UaXmlNames.DefaultXml)));
        server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasEncoding, descriptor.XmlEncodingId);
        var initial = new LegacyModel.LegacyMeasurementValue { Sequence = ulong.MaxValue, Samples = new[] { int.MinValue, int.MaxValue } };
        var variableId = new UaNodeId(VariableName, namespaceIndex);
        server.AddressSpace.AddNode(new UaNode(variableId, NodeClass.Variable,
            new UaQualifiedName(namespaceIndex, VariableName), new UaLocalizedText(VariableName), descriptor.DataTypeId,
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, model.EncodeLegacyMeasurement(initial))), writable: true));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, variableId);
    }

    /// <summary>
    /// 客户端重新绑定实际 URI，检查强类型读写和动态目录互读；显式 null 与缺失不能相互替代。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var namespaces = await ReadAsync(client, UaNodeIds.NamespaceArray, cancellationToken);
        var namespaceUris = namespaces.Value?.Value as string[]
            ?? throw new InvalidOperationException("NamespaceArray does not contain a String array.");
        var model = new LegacyModel(namespaceUris);
        var variableId = new UaNodeId(VariableName, model.LegacyMeasurementDataTypeId.NamespaceIndex);
        var initial = await ReadAsync(client, variableId, cancellationToken);
        var value = model.DecodeLegacyMeasurement(initial.Value?.Value is UaExtensionObject body ? body
            : throw new InvalidOperationException("BSD variable is not an ExtensionObject."));
        if (value.Sequence != ulong.MaxValue || value.HasLabel || value.Samples is not { Length: 2 }
            || value.Samples[0] != int.MinValue || value.Samples[1] != int.MaxValue)
        {
            throw new InvalidOperationException("BSD-generated model initial fields are incorrect.");
        }
        var copy = value.DeepClone();
        copy.Samples![0] = 42;
        copy.HasLabel = true;
        copy.Label = null;
        if (value.Samples[0] != int.MinValue || value.ContentEquals(copy))
        {
            throw new InvalidOperationException("BSD-generated clone does not own its mutable content.");
        }
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = variableId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, model.EncodeLegacyMeasurement(copy))) } }
        }, cancellationToken);
        if (written.Results is not { Length: 1 } || written.Results[0] != UaStatusCodes.Good)
        {
            throw new InvalidOperationException("BSD-generated model write was rejected.");
        }
        var returned = await ReadAsync(client, variableId, cancellationToken);
        var actual = model.DecodeLegacyMeasurement(returned.Value?.Value is UaExtensionObject encoded ? encoded
            : throw new InvalidOperationException("BSD variable read-back is not an ExtensionObject."));
        using var loader = new UaComplexTypeLoader(client);
        await loader.LoadAsync(model.LegacyMeasurementDataTypeId, cancellationToken);
        var dynamicValue = loader.Registry.Decode(model.EncodeLegacyMeasurement(actual));
        if (!copy.ContentEquals(actual) || dynamicValue?["Sequence"] is not ulong sequence || sequence != ulong.MaxValue
            || dynamicValue["Samples"] is not int[] { Length: 2 } samples || samples[0] != 42
            || !dynamicValue.IsPresent(dynamicValue.Descriptor.GetFieldIndex("Label")) || dynamicValue["Label"] != null)
        {
            throw new InvalidOperationException("BSD-generated model read-back or discovered metadata is inconsistent.");
        }
        var package = loader.ExportBinaryModel(cancellationToken: cancellationToken);
        var descriptors = UaBinarySchema.Parse(package.Dictionaries.Values.Select(document => document.ToArray()),
            loader.Registry.GetDescriptors().Select(descriptor => new UaBinaryTypeBinding(descriptor.NamespaceUri,
                descriptor.Name, descriptor.DataTypeId, descriptor.BinaryEncodingId)), cancellationToken: cancellationToken);
        var exportedRegistry = new UaComplexTypeRegistry();
        exportedRegistry.Register(descriptors);
        var exported = exportedRegistry.Decode(model.EncodeLegacyMeasurement(actual));
        if (package.NodeSets.Count != 1 || package.Dictionaries.Count != 1 || exported?["Sequence"] is not ulong exportedSequence
            || exportedSequence != ulong.MaxValue || exported["Samples"] is not int[] { Length: 2 } exportedSamples
            || exportedSamples[0] != 42 || !exported.IsPresent(exported.Descriptor.GetFieldIndex("Label")) || exported["Label"] != null)
        {
            throw new InvalidOperationException("Exported BSD model package does not preserve the discovered value contract.");
        }
        var context = new UaTextEncodingContext(namespaceUris);
        var json = model.EncodeLegacyMeasurementJson(actual, context);
        var jsonValue = loader.Registry.DecodeJson(model.LegacyMeasurementDataTypeId, json, context);
        var jsonTyped = model.DecodeLegacyMeasurementJson(loader.Registry.EncodeJson(jsonValue, context), context);
        if (!jsonTyped.ContentEquals(actual) || !jsonValue.IsPresent(jsonValue.Descriptor.GetFieldIndex("Label")))
        {
            throw new InvalidOperationException("BSD JSON codecs changed the discovered model value or its presence bits.");
        }
        SampleJsonCodec.VerifyRegisteredExtension(encoded, model.LegacyMeasurementDataTypeId,
            namespaceUris, model, loader.Registry);
        var xml = model.EncodeLegacyMeasurementXml(actual, context);
        if (!model.DecodeLegacyMeasurementXml(xml, context).ContentEquals(actual))
            throw new InvalidOperationException("The BSD XML codec changed its typed fields.");
        await SampleXmlCodec.VerifyRegisteredExtensionAsync(client, variableId, encoded, model.LegacyMeasurementDataTypeId,
            namespaceUris, model, loader.Registry, cancellationToken);
    }

    /// <summary>
    /// 每次真实读取核对逐项状态，不能把错误服务返回的默认字段当作已完成读回。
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
            throw new InvalidOperationException("BSD-generated model value read was rejected.");
        }
        return response.Results[0];
    }
}
