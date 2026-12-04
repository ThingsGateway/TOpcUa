using System;
using System.Buffers;
using System.Numerics;
using System.Text;

using NUnit.Framework;

using TGateway.OpcUa.Models;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// Decimal 业务字段及别名同时经过真实源生成 CLR 模型和动态描述器，核对跨编码、数组、矩阵及身份拒绝。
/// </summary>
public sealed class DecimalModelTests
{
    /// <summary>
    /// 源模型使用 URI 绑定，不依赖测试客户端分配的具体业务索引。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:decimal" };

    /// <summary>
    /// Decimal 与其别名沿用扩展正文而不是内联 DTO；静态和动态编解码互相消费同一数据。
    /// </summary>
    [Test]
    public void GeneratedAndDynamicDecimalFieldsShareExactWireAndTextContracts()
    {
        var model = new DecimalModel(Namespaces);
        var amount = UaMessageEncoding.EncodeExtension(new UaDecimal((BigInteger.One << 170) + 1, 5));
        var alias = UaMessageEncoding.EncodeExtension(new UaDecimal(-129, -4));
        var value = new DecimalModel.EnvelopeValue
        {
            Amount = amount, Aliased = alias, Values = new[] { amount, default },
            Grid = new UaMatrix(new[] { alias, amount }, new[] { 1, 2 })
        };
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var encoded = model.EncodeEnvelope(value);
        var dynamicValue = registry.Decode(encoded)!;
        Assert.That(((UaExtensionObject)dynamicValue["Amount"]!).Body, Is.EqualTo(amount.Body));
        Assert.That(((UaExtensionObject)dynamicValue["Aliased"]!).Body, Is.EqualTo(alias.Body));
        Assert.That(((UaExtensionObject[])dynamicValue["Values"]!)[1].EncodingId.IsNull, Is.True);
        Assert.That(((UaMatrix)dynamicValue["Grid"]!).Dimensions.ToArray(), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(registry.Encode(dynamicValue).Body, Is.EqualTo(encoded.Body));
        var context = new UaTextEncodingContext(Namespaces);
        var json = model.EncodeEnvelopeJson(value, context);
        Assert.That(registry.Encode(registry.DecodeJson(model.EnvelopeDataTypeId, json, context)).Body, Is.EqualTo(encoded.Body));
        Assert.That(model.EncodeEnvelope(model.DecodeEnvelopeJson(registry.EncodeJson(dynamicValue, context), context)).Body, Is.EqualTo(encoded.Body));
        var xml = model.EncodeEnvelopeXml(value, context);
        Assert.That(registry.Encode(registry.DecodeXml(model.EnvelopeDataTypeId, xml, context)).Body, Is.EqualTo(encoded.Body));
        Assert.That(model.EncodeEnvelope(model.DecodeEnvelopeXml(registry.EncodeXml(dynamicValue, context), context)).Body, Is.EqualTo(encoded.Body));
    }

    /// <summary>
    /// 裸字段、别名、数组和矩阵均不能接受普通结构；错误不能改变之前生成的有效正文。
    /// </summary>
    [TestCase("Amount", TestName = "Decimal_FieldRejectsOrdinaryStructure")]
    [TestCase("Aliased", TestName = "Decimal_AliasRejectsOrdinaryStructure")]
    [TestCase("Values", TestName = "Decimal_ArrayRejectsOrdinaryStructure")]
    [TestCase("Grid", TestName = "Decimal_MatrixRejectsOrdinaryStructure")]
    public void ConcreteFieldsRejectWrongExtensionIdentity(string field)
    {
        var model = new DecimalModel(Namespaces);
        var valid = UaMessageEncoding.EncodeExtension(new UaDecimal(17, 2));
        var value = new DecimalModel.EnvelopeValue { Amount = valid, Aliased = valid };
        var encoded = model.EncodeEnvelope(value);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var dynamicValue = registry.Decode(encoded)!;
        var wrong = UaMessageEncoding.EncodeExtension(new DecimalDataType { Scale = 2, Value = new byte[] { 17 } });
        switch (field)
        {
            case "Amount": value.Amount = wrong; dynamicValue[field] = wrong; break;
            case "Aliased": value.Aliased = wrong; dynamicValue[field] = wrong; break;
            case "Values": value.Values = new[] { valid, wrong }; dynamicValue[field] = value.Values; break;
            case "Grid": value.Grid = new UaMatrix(new[] { wrong }, new[] { 1, 1 }); dynamicValue[field] = value.Grid; break;
        }
        Assert.That(Assert.Throws<UaException>(() => model.EncodeEnvelope(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(dynamicValue))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var context = new UaTextEncodingContext(Namespaces);
        Assert.Throws<UaException>(() => model.EncodeEnvelopeJson(value, context));
        Assert.Throws<UaException>(() => registry.EncodeJson(dynamicValue, context));
        Assert.Throws<UaException>(() => model.EncodeEnvelopeXml(value, context));
        Assert.Throws<UaException>(() => registry.EncodeXml(dynamicValue, context));
        Assert.That(model.DecodeEnvelope(encoded).Amount.Body, Is.EqualTo(valid.Body));
    }

    /// <summary>
    /// 来自网络的错误结构必须由读取端再次拒绝，不能仅依赖本地写入器阻止错误输入。
    /// </summary>
    [Test]
    public void StaticAndDynamicReadersRejectAnOrdinaryStructureInDecimalFields()
    {
        var model = new DecimalModel(Namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var wrong = UaMessageEncoding.EncodeExtension(new DecimalDataType { Scale = 2, Value = new byte[] { 17 } });
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteExtensionObject(wrong);
        writer.WriteExtensionObject(default);
        writer.WriteArrayLength(-1);
        writer.WriteArrayLength(-1);
        var binary = new UaExtensionObject(model.EnvelopeBinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, buffer.WrittenSpan.ToArray());
        Assert.Throws<UaException>(() => model.DecodeEnvelope(binary));
        Assert.Throws<UaException>(() => registry.Decode(binary));
        var context = new UaTextEncodingContext(Namespaces);
        var json = Encoding.UTF8.GetBytes("{\"UaTypeId\":\"" + context.FormatNodeId(model.EnvelopeDataTypeId) + "\",\"Amount\":"
            + Encoding.UTF8.GetString(UaJsonEncoding.EncodeMessage(new DecimalDataType { Scale = 2, Value = new byte[] { 17 } })) + "}");
        Assert.Throws<UaException>(() => model.DecodeEnvelopeJson(json, context));
        Assert.Throws<UaException>(() => registry.DecodeJson(model.EnvelopeDataTypeId, json, context));
        using var xmlWriter = new UaXmlWriter(context);
        xmlWriter.StartElement("Envelope", Namespaces[1]);
        xmlWriter.WriteExtensionObject("Amount", wrong, Namespaces[1]);
        xmlWriter.EndElement();
        var xml = xmlWriter.GetEncodedBytes();
        Assert.Throws<UaException>(() => model.DecodeEnvelopeXml(xml, context));
        Assert.Throws<UaException>(() => registry.DecodeXml(model.EnvelopeDataTypeId, xml, context));
    }
}
