using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Validation.Models;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// 独立宿主直接调用源生成三模式JSON codec，检查精度、URI身份、元数据及未知正文的独占保存。
/// </summary>
internal static class SampleJsonCodec
{
    /// <summary>
    /// 业务namespace使用稳定URI，示例不依赖网关进程或全局可变类型工厂。
    /// </summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:sample:json" });

    /// <summary>
    /// 同一公开入口可由JIT与后续统一NativeAOT验收执行，不调用反射序列化或动态代码生成。
    /// </summary>
    internal static void Verify()
    {
        var matrix = new UaVariant(UaBuiltInType.UInt64, new ulong[] { 0, 1, 2, ulong.MaxValue }, true, new[] { 2, 2 });
        var encoded = UaJsonEncoding.EncodeVariant(matrix, Context);
        var restored = UaJsonEncoding.DecodeVariant(encoded, Context);
        if (!UaValueOperations.ContentEquals(matrix, restored) || ReferenceEquals(matrix.Value, restored.Value)
            || ReferenceEquals(matrix.Dimensions, restored.Dimensions))
        {
            throw new InvalidOperationException("The JSON matrix lost precision, shape, or independent ownership.");
        }
        var rawBytes = UaJsonEncoding.EncodeDataValue(new UaDataValue(matrix), Context, options: UaJsonEncodingOptions.RawData);
        var rawValue = UaJsonEncoding.DecodeDataValue(rawBytes, UaBuiltInType.UInt64, true, Context);
        using var rawDocument = JsonDocument.Parse(rawBytes);
        if (rawDocument.RootElement.TryGetProperty("UaType", out _) || rawValue.Value is not { } rawMatrix
            || !UaValueOperations.ContentEquals(matrix, rawMatrix) || ReferenceEquals(matrix.Value, rawMatrix.Value)
            || ReferenceEquals(matrix.Dimensions, rawMatrix.Dimensions))
        {
            throw new InvalidOperationException("RawData metadata did not preserve the matrix value or its ownership.");
        }

        var response = new ReadResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = 7 },
            Results = new[] { new UaDataValue(matrix, SourceTimestamp: new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)) }
        };
        var message = UaJsonEncoding.EncodeMessage(response, Context);
        var decoded = (ReadResponse)UaJsonEncoding.DecodeMessage(message, Context);
        if (decoded.ResponseHeader.RequestHandle != response.ResponseHeader.RequestHandle || decoded.Results is not { Length: 1 }
            || !UaValueOperations.ContentEquals(decoded.Results[0], response.Results[0]))
        {
            throw new InvalidOperationException("The source-generated JSON ReadResponse changed its data value.");
        }

        var request = new ReadRequest
        {
            RequestHeader = new RequestHeader { RequestHandle = 8 },
            NodesToRead = new[] { new ReadValueId { NodeId = new UaNodeId("Counter", 1), AttributeId = UaAttributeIds.Value } }
        };
        var requestBytes = UaJsonEncoding.EncodeMessage(request, Context);
        var decodedRequest = (ReadRequest)UaJsonEncoding.DecodeMessage(requestBytes, Context);
        if (decodedRequest.NodesToRead is not { Length: 1 } || decodedRequest.NodesToRead[0].NodeId != new UaNodeId("Counter", 1))
        {
            throw new InvalidOperationException("The JSON request did not preserve its namespace URI identity.");
        }

        var unknownBytes = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"nsu=urn:sample:json;s=VendorType\",\"Counter\":\"18446744073709551615\"}");
        var reader = new UaJsonReader(unknownBytes, Context);
        var unknown = reader.ReadExtensionObject();
        reader.EnsureEnd();
        var expected = (byte[])unknownBytes.Clone();
        Array.Fill(unknownBytes, (byte)' ');
        using var writer = new UaJsonWriter(Context);
        writer.WriteExtensionObject(unknown);
        if (unknown.Encoding != UaExtensionObjectEncodings.Json || !writer.GetEncodedBytes().AsSpan().SequenceEqual(expected)
            || UaMessageEncoding.DecodeExtension(unknown) != null)
        {
            throw new InvalidOperationException("The unknown JSON body lost its identity or was treated as a known binary type.");
        }
        VerifyBusinessModel();
    }

    /// <summary>
    /// 实际服务器读回的 Binary 业务值通过通用 Variant 入口在静态模型和线上发现目录之间互转。
    /// </summary>
    internal static void VerifyRegisteredExtension(UaExtensionObject extension, UaNodeId dataTypeId,
        IReadOnlyList<string> namespaceUris, IUaJsonModelCodec model, UaComplexTypeRegistry registry)
    {
        var generated = new UaTextEncodingContext(namespaceUris, modelCodecs: new[] { model });
        var discovered = new UaTextEncodingContext(namespaceUris, modelCodecs: new IUaJsonModelCodec[] { registry });
        var value = new UaVariant(UaBuiltInType.ExtensionObject, extension);
        foreach (var options in new[] { UaJsonEncodingOptions.Compact, UaJsonEncodingOptions.Verbose, UaJsonEncodingOptions.RawData })
        {
            var bytes = UaJsonEncoding.EncodeVariant(value, generated, options: options);
            using var document = JsonDocument.Parse(bytes);
            var body = document.RootElement.GetProperty("Value");
            if (document.RootElement.GetProperty("UaType").GetByte() != (byte)UaBuiltInType.ExtensionObject
                || body.GetProperty("UaTypeId").GetString() != generated.FormatNodeId(dataTypeId) || body.TryGetProperty("UaBody", out _))
            {
                throw new InvalidOperationException("The registered abstract JSON value lost its type artifacts.");
            }
            var dynamicValue = UaJsonEncoding.DecodeVariant(bytes, discovered);
            var typedValue = UaJsonEncoding.DecodeVariant(UaJsonEncoding.EncodeVariant(dynamicValue, discovered, options: options), generated);
            if (!UaValueOperations.ContentEquals(value, dynamicValue) || !UaValueOperations.ContentEquals(value, typedValue)
                || typedValue.Value is not UaExtensionObject copied || ReferenceEquals(copied.Body, extension.Body))
            {
                throw new InvalidOperationException("Registered JSON conversion changed the wire value or retained borrowed storage.");
            }
        }
    }

    /// <summary>
    /// 源生成业务结构与动态目录分别读取独立JSON文本，源缓冲清空后仍保留准确字段及独占数组。
    /// </summary>
    private static void VerifyBusinessModel()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:unrelated", "urn:TGateway.OpcUa:Validation:Generated" };
        var context = new UaTextEncodingContext(namespaces);
        var model = new ValidationModel(namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var json = Encoding.UTF8.GetBytes("""
            {"UaTypeId":"nsu=urn:TGateway.OpcUa:Validation:Generated;s=Measurement","EncodingMask":1,
             "Sequence":"18446744073709551615","Reading":"NaN","Samples":[1.25,-2.5],
             "Access":"9223372036854775809","Features":{"Value":"AQ==","ValidBits":"AQ=="},"Label":null}
            """);
        var typed = model.DecodeMeasurementJson(json, context);
        var dynamic = registry.DecodeJson(model.MeasurementDataTypeId, json, context);
        Array.Fill(json, (byte)' ');
        if (typed.Sequence != ulong.MaxValue || !double.IsNaN(typed.Reading) || !typed.HasLabel || typed.Label != null
            || typed.Access != (ValidationModel.AccessValue.Read | ValidationModel.AccessValue.High)
            || typed.Features?.GetBit(ValidationModel.FeaturesBit.Primary) != true
            || dynamic["Samples"] is not double[] samples || !samples.AsSpan().SequenceEqual(new[] { 1.25, -2.5 })
            || ReferenceEquals(samples, typed.Samples)
            || !model.DecodeMeasurementJson(registry.EncodeJson(dynamic, context), context).ContentEquals(typed)
            || !registry.Encode(dynamic).Body.AsSpan().SequenceEqual(model.EncodeMeasurement(typed).Body))
        {
            throw new InvalidOperationException("The generated and dynamic business JSON codecs changed precision, ownership, or presence.");
        }
        foreach (var options in new[] { UaJsonEncodingOptions.Compact, UaJsonEncodingOptions.Verbose, UaJsonEncodingOptions.RawData })
        {
            var bytes = model.EncodeMeasurementJson(typed, context, options: options);
            using var document = JsonDocument.Parse(bytes);
            var requireTypeId = !options.SuppressArtifacts;
            var discovered = registry.DecodeJson(model.MeasurementDataTypeId, bytes, context, requireTypeId: requireTypeId);
            var generated = model.DecodeMeasurementJson(registry.EncodeJson(discovered, context, options: options), context, requireTypeId: requireTypeId);
            if (document.RootElement.TryGetProperty("UaTypeId", out _) != requireTypeId || !typed.ContentEquals(generated)
                || !registry.ContentEquals(dynamic, discovered) || ReferenceEquals(typed.Samples, generated.Samples))
            {
                throw new InvalidOperationException("Business JSON modes changed the generated value, metadata, or owned storage.");
            }
        }
    }
}
