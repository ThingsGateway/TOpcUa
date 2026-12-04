using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Validation.Models;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// 独立宿主通过源生成 XML 和真实 TCP 演示准确编码选择、矩阵与类型身份，不依赖网关或官方 SDK。
/// </summary>
internal static class SampleXmlCodec
{
    /// <summary>
    /// 所有业务 namespace 安装完毕后一次注册静态 XML codec，服务器转换使用同一完整 URI 快照。
    /// </summary>
    internal static void Install(UaServer server)
    {
        if (!server.AddressSpace.TryGetNode(UaNodeIds.NamespaceArray, out var table)
            || table!.Read(UaAttributeIds.Value).Value?.Value is not string[] namespaces)
            throw new InvalidOperationException("The server namespace table is unavailable.");
        server.AddressSpace.SetXmlModelCodecs(new IUaXmlModelCodec[]
        {
            new ValidationModel(namespaces), new LegacyModel(namespaces), new CSharpBindings(namespaces)
        });
    }

    /// <summary>
    /// 三种模型来源共用真实 Read 编码选择，分别校验静态转换、在线目录转换、准确身份和独占正文。
    /// </summary>
    internal static async Task VerifyRegisteredExtensionAsync(UaClient client, UaNodeId variableId, UaExtensionObject binary,
        UaNodeId dataTypeId, IReadOnlyList<string> namespaces, IUaXmlModelCodec model, UaComplexTypeRegistry registry,
        CancellationToken cancellationToken)
    {
        var generated = new UaTextEncodingContext(namespaces, xmlModelCodecs: new[] { model });
        var discovered = new UaTextEncodingContext(namespaces, xmlModelCodecs: new IUaXmlModelCodec[] { registry });
        if (!registry.TryGet(dataTypeId, out var descriptor) || descriptor!.XmlEncodingId.IsNull)
            throw new InvalidOperationException("The discovered model has no explicit XML encoding identity.");
        var result = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(variableId, UaXmlNames.DefaultXml), Read(variableId, UaXmlNames.DefaultBinary) }
        }, cancellationToken);
        if (result.Results is not { Length: 2 } || result.Results[0].StatusCode != UaStatusCodes.Good
            || result.Results[1].StatusCode != UaStatusCodes.Good || result.Results[0].Value?.Value is not UaExtensionObject xml
            || xml.Encoding != UaExtensionObjectEncodings.Xml || xml.EncodingId != descriptor.XmlEncodingId)
            throw new InvalidOperationException("The registered model did not return its explicit XML encoding over TCP.");
        foreach (var context in new[] { generated, discovered })
        {
            var restored = UaXmlEncoding.ConvertExtension(xml, (byte)UaExtensionObjectEncodings.Binary, context);
            if (restored.EncodingId != binary.EncodingId || restored.Body == null || !restored.Body.AsSpan().SequenceEqual(binary.Body)
                || ReferenceEquals(restored.Body, xml.Body))
                throw new InvalidOperationException("Registered XML conversion changed the Binary value or borrowed its storage.");
            var encoded = UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, context);
            if (encoded.EncodingId != xml.EncodingId
                || !UaXmlEncoding.ConvertExtension(encoded, (byte)UaExtensionObjectEncodings.Binary, context).Body!.AsSpan().SequenceEqual(binary.Body))
                throw new InvalidOperationException("Registered XML encoding lost its explicit identity or field values.");
        }
        var dynamic = registry.DecodeXml(dataTypeId, xml.Body!, discovered);
        if (!registry.Encode(dynamic).Body!.AsSpan().SequenceEqual(binary.Body)
            || result.Results[1].Value?.Value is not UaExtensionObject stored || !stored.Body!.AsSpan().SequenceEqual(binary.Body))
            throw new InvalidOperationException("XML data encoding changed the stored Binary value or its discovered field layout.");
    }

    /// <summary>
    /// 先核对独占矩阵，再对同一服务器值请求两种标准编码并检查无效 JSON 选择的逐项错误。
    /// </summary>
    internal static async Task VerifyAsync(UaServer server, UaClient client, CancellationToken cancellationToken)
    {
        var schema = UaXmlTypeDictionary.Parse(Encoding.UTF8.GetBytes("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:t="urn:sample:xml"
                targetNamespace="urn:sample:xml">
              <xs:simpleType name="Counter"><xs:restriction base="xs:unsignedLong"/></xs:simpleType>
              <xs:element name="Counter" type="t:Counter"/>
            </xs:schema>
            """));
        if (schema.GetSchema("Counter") is not { Length: > 0 } declaration
            || UaXmlTypeDictionary.Parse(declaration).NamespaceUri != "urn:sample:xml")
            throw new InvalidOperationException("The XML dictionary example lost its declaration or namespace.");
        var matrix = new UaVariant(UaBuiltInType.UInt64, new[] { 0UL, 1UL, 2UL, ulong.MaxValue }, true, new[] { 2, 2 });
        var decoded = UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(matrix));
        if (!UaValueOperations.ContentEquals(matrix, decoded) || ReferenceEquals(matrix.Value, decoded.Value)
            || ReferenceEquals(matrix.Dimensions, decoded.Dimensions))
            throw new InvalidOperationException("The XML matrix lost its value, shape, or independent ownership.");

        var model = new Argument { Name = "XmlExample", DataType = UaNodeIds.UInt64, ValueRank = UaValueRanks.Scalar };
        var binary = UaMessageEncoding.EncodeExtension(model);
        var id = new UaNodeId("XmlEncodingExample", 1);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, "XmlEncodingExample"),
            new UaLocalizedText("XmlEncodingExample"), UaNodeIds.Argument, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, binary))));
        var result = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                Read(id, UaXmlNames.DefaultXml), Read(id, UaXmlNames.DefaultBinary), Read(id, UaXmlNames.DefaultJson)
            }
        }, cancellationToken);
        if (result.Results is not { Length: 3 } || result.Results[0].StatusCode != UaStatusCodes.Good
            || result.Results[1].StatusCode != UaStatusCodes.Good || result.Results[2].StatusCode != UaStatusCodes.BadDataEncodingInvalid)
            throw new InvalidOperationException("The XML data encoding example returned incorrect per-item status codes.");
        var xml = result.Results[0].Value?.Value is UaExtensionObject extension ? extension
            : throw new InvalidOperationException("The XML data encoding example did not return an ExtensionObject.");
        var restored = UaMessageEncoding.DecodeExtension(xml, context: server.AddressSpace.TextEncodingContext) as Argument;
        if (xml.EncodingId != UaXmlEncodingIds.Argument || xml.Encoding != UaExtensionObjectEncodings.Xml
            || restored == null || restored.Name != model.Name || restored.DataType != model.DataType || restored.ValueRank != model.ValueRank)
            throw new InvalidOperationException("The XML data encoding example changed its encoding identity or fields.");
        var standard = (ReadResponse)UaXmlEncoding.DecodeMessage(UaXmlEncoding.EncodeMessage(result, server.AddressSpace.TextEncodingContext),
            server.AddressSpace.TextEncodingContext);
        if (standard.Results is not { Length: 3 } || standard.Results[2].StatusCode != UaStatusCodes.BadDataEncodingInvalid
            || standard.Results[0].Value?.Value is not UaExtensionObject normalized || normalized.Encoding != UaExtensionObjectEncodings.Binary
            || normalized.EncodingId != binary.EncodingId || normalized.Body == null || !normalized.Body.AsSpan().SequenceEqual(binary.Body))
            throw new InvalidOperationException("The generated XML service codec changed its known extension value or partial error.");
    }

    /// <summary>
    /// 数据编码名称以标准零命名空间发送，不把文本序列化模式当成 Read 成功编码。
    /// </summary>
    private static ReadValueId Read(UaNodeId id, string encoding) => new()
    {
        NodeId = id,
        AttributeId = UaAttributeIds.Value,
        DataEncoding = new UaQualifiedName(0, encoding)
    };
}
