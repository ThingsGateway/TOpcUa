using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;
using TOpcUa.Validation.Models;

namespace TOpcUa.Validation;

/// <summary>
/// 在独立 TCP 宿主消费 C# 源生成模型，客户端不共享服务器绑定或类型发现缓存。
/// </summary>
internal static class SampleCSharpModel
{
    /// <summary>
    /// 声明模型和安装目录共用业务 URI，实际 namespace 索引由服务器分配。
    /// </summary>
    internal const string NamespaceUri = "urn:TOpcUa:Validation:CSharp";

    /// <summary>
    /// 变量身份与生成的数据类型及编码身份分开。
    /// </summary>
    private const string VariableName = "CSharpReading";

    /// <summary>
    /// 将当前生成描述器的线字段发布为标准在线定义，并安装由专用 codec 编码的初值。
    /// </summary>
    internal static void Install(UaServer server)
    {
        var index = server.AddressSpace.RegisterNamespace(NamespaceUri);
        if (!server.AddressSpace.TryGetNode(UaNodeIds.NamespaceArray, out var table)
            || table!.Read(UaAttributeIds.Value).Value?.Value is not string[] namespaces)
        {
            throw new InvalidOperationException("The server namespace table is unavailable.");
        }
        var model = new CSharpBindings(namespaces);
        var descriptor = model.CSharpMeasurement;
        var definition = new StructureDefinition
        {
            BaseDataType = UaNodeIds.Structure,
            DefaultEncodingId = descriptor.BinaryEncodingId,
            StructureType = StructureType.StructureWithOptionalFields,
            Fields = descriptor.Fields.Select(field => new StructureField
            {
                Name = field.Name,
                DataType = field.DataTypeId,
                IsOptional = field.IsOptional,
                ValueRank = field.IsArray ? field.ArrayRank : UaValueRanks.Scalar
            }).ToArray()
        };
        server.AddressSpace.AddNode(new UaNode(descriptor.DataTypeId, NodeClass.DataType, new UaQualifiedName(index, descriptor.Name),
            new UaLocalizedText(descriptor.Name), dataTypeDefinition: definition));
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, descriptor.DataTypeId);
        server.AddressSpace.AddNode(new UaNode(descriptor.BinaryEncodingId, NodeClass.Object,
            new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasEncoding, descriptor.BinaryEncodingId);
        server.AddressSpace.AddNode(new UaNode(descriptor.XmlEncodingId, NodeClass.Object,
            new UaQualifiedName(0, UaXmlNames.DefaultXml), new UaLocalizedText(UaXmlNames.DefaultXml)));
        server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasEncoding, descriptor.XmlEncodingId);
        var initial = new CSharpBindings.CSharpMeasurementValue { Sequence = ulong.MaxValue, Samples = Array.Empty<double>() };
        var variable = new UaNodeId(VariableName, index);
        server.AddressSpace.AddNode(new UaNode(variable, NodeClass.Variable, new UaQualifiedName(index, VariableName),
            new UaLocalizedText(VariableName), descriptor.DataTypeId,
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, model.EncodeCSharpMeasurement(initial))), writable: true));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, variable);
    }

    /// <summary>
    /// 使用线上 URI 表重新绑定，验证独占复制、存在位写回和未知类型发现器的独立解码结果。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        var table = await ReadAsync(client, UaNodeIds.NamespaceArray, cancellationToken).ConfigureAwait(false);
        var namespaceUris = table.Value?.Value as string[]
            ?? throw new InvalidOperationException("NamespaceArray does not contain a String array.");
        var model = new CSharpBindings(namespaceUris);
        var variable = new UaNodeId(VariableName, model.CSharpMeasurementDataTypeId.NamespaceIndex);
        var initial = await ReadAsync(client, variable, cancellationToken).ConfigureAwait(false);
        var original = model.DecodeCSharpMeasurement(Body(initial));
        if (original.Sequence != ulong.MaxValue || original.Samples is not { Length: 0 } || original.HasLabel)
        {
            throw new InvalidOperationException("The C#-generated initial value is incorrect.");
        }
        var modified = original.DeepClone();
        modified.HasLabel = true;
        modified.Label = null;
        modified.Samples = new[] { -2.5, 42.0 };
        if (original.ContentEquals(modified) || original.HasLabel || original.Samples.Length != 0)
        {
            throw new InvalidOperationException("The C#-generated clone changed its source.");
        }
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = variable, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, model.EncodeCSharpMeasurement(modified))) } }
        }, cancellationToken).ConfigureAwait(false);
        if (written.Results is not { Length: 1 } || written.Results[0] != UaStatusCodes.Good)
        {
            throw new InvalidOperationException("The C#-generated model write failed.");
        }
        var returned = await ReadAsync(client, variable, cancellationToken).ConfigureAwait(false);
        var typed = model.DecodeCSharpMeasurement(Body(returned));
        using var loader = new UaComplexTypeLoader(client);
        await loader.LoadAsync(model.CSharpMeasurementDataTypeId, cancellationToken).ConfigureAwait(false);
        var dynamic = loader.Registry.Decode(Body(returned))
            ?? throw new InvalidOperationException("The discovered C# model encoding is missing.");
        if (!typed.ContentEquals(modified) || !dynamic.IsPresent(dynamic.Descriptor.GetFieldIndex("Label")) || dynamic["Label"] != null
            || dynamic["Sequence"] is not ulong sequence || sequence != ulong.MaxValue
            || dynamic["Samples"] is not double[] samples || !samples.AsSpan().SequenceEqual(modified.Samples))
        {
            throw new InvalidOperationException("The C#-generated typed and discovered values disagree.");
        }
        var context = new UaTextEncodingContext(namespaceUris);
        var json = model.EncodeCSharpMeasurementJson(typed, context);
        var jsonValue = loader.Registry.DecodeJson(model.CSharpMeasurementDataTypeId, json, context);
        var jsonTyped = model.DecodeCSharpMeasurementJson(loader.Registry.EncodeJson(jsonValue, context), context);
        if (!jsonTyped.ContentEquals(typed) || !jsonValue.IsPresent(jsonValue.Descriptor.GetFieldIndex("Label")))
        {
            throw new InvalidOperationException("C# JSON codecs changed the discovered model value or its presence bits.");
        }
        SampleJsonCodec.VerifyRegisteredExtension(Body(returned), model.CSharpMeasurementDataTypeId, namespaceUris, model, loader.Registry);
        var xml = model.EncodeCSharpMeasurementXml(typed, context);
        if (!model.DecodeCSharpMeasurementXml(xml, context).ContentEquals(typed))
            throw new InvalidOperationException("The C# XML codec changed its typed fields.");
        await SampleXmlCodec.VerifyRegisteredExtensionAsync(client, variable, Body(returned), model.CSharpMeasurementDataTypeId,
            namespaceUris, model, loader.Registry, cancellationToken);
    }

    /// <summary>
    /// 每次通过公开 Read 服务读取单个值，状态错误不能伪装成空正文。
    /// </summary>
    private static async Task<UaDataValue> ReadAsync(UaClient client, UaNodeId id, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } },
            TimestampsToReturn = TimestampsToReturn.Neither
        }, cancellationToken).ConfigureAwait(false);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good)
        {
            throw new InvalidOperationException("The C# model read failed.");
        }
        return response.Results[0];
    }

    /// <summary>
    /// 类型化入口只接受真实 ExtensionObject，不把其它 Variant 存储重新解释为结构正文。
    /// </summary>
    private static UaExtensionObject Body(UaDataValue value) => value.Value?.Value is UaExtensionObject body ? body
        : throw new InvalidOperationException("The C# model variable is not an ExtensionObject.");
}
