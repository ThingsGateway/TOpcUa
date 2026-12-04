using System;
using System.Text.Json.Nodes;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>JSON DOM直接绑定的数值保真、准确数组、标准包装和失败原子性，不以JSON文本往返代替节点行为。</summary>
public sealed class JsonNodeValueBindingTests
{
    /// <summary>标准包装中的URI与索引固定在业务目录，不能按数字文本猜测命名空间。</summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaNamespaceMetadataManager.StandardNamespaceUri, "urn:test:json:values" });

    /// <summary>手工DOM与真实解析边界分别执行，整数宽度、浮点小数与标准特殊值均保留准确UA类型。</summary>
    [TestCase("int-to-ulong", false)]
    [TestCase("int-to-ulong", true)]
    [TestCase("ulong-max", false)]
    [TestCase("ulong-max", true)]
    [TestCase("long-min", false)]
    [TestCase("long-min", true)]
    [TestCase("short-min", false)]
    [TestCase("short-min", true)]
    [TestCase("float-fraction", false)]
    [TestCase("float-fraction", true)]
    [TestCase("double-fraction", false)]
    [TestCase("double-fraction", true)]
    [TestCase("positive-infinity", false)]
    [TestCase("positive-infinity", true)]
    [TestCase("nan", false)]
    [TestCase("nan", true)]
    public void NumericValuesPreserveTheirDeclaredStorage(string scenario, bool parsed)
    {
        var (type, input, expected) = scenario switch
        {
            "int-to-ulong" => (UaBuiltInType.UInt64, (JsonNode?)JsonValue.Create(7), (object)7UL),
            "ulong-max" => (UaBuiltInType.UInt64, JsonValue.Create(ulong.MaxValue), (object)ulong.MaxValue),
            "long-min" => (UaBuiltInType.Int64, JsonValue.Create(long.MinValue), (object)long.MinValue),
            "short-min" => (UaBuiltInType.Int16, JsonValue.Create((int)short.MinValue), (object)short.MinValue),
            "float-fraction" => (UaBuiltInType.Float, JsonValue.Create(0.1f), (object)0.1f),
            "double-fraction" => (UaBuiltInType.Double, JsonValue.Create(0.1), (object)0.1),
            "positive-infinity" => (UaBuiltInType.Double, JsonValue.Create("Infinity"), (object)double.PositiveInfinity),
            _ => (UaBuiltInType.Float, JsonValue.Create("NaN"), (object)float.NaN)
        };
        if (parsed) input = JsonNode.Parse(input!.ToJsonString());
        var binding = UaJsonNodeValueBinding.BuiltIn(type);
        var node = UaNode.CreateVariable(new("Numeric", 1), new(1, "Numeric"), default, input, binding);
        var actual = node.Read(UaAttributeIds.Value).Value!.Value;
        Assert.That(node.DataType, Is.EqualTo(new UaNodeId((uint)type)));
        Assert.That(actual.Type, Is.EqualTo(type)); Assert.That(actual.IsArray, Is.False);
        Assert.That(actual.Value, Is.TypeOf(expected.GetType())); Assert.That(actual.Value, Is.EqualTo(expected));
    }

    /// <summary>解析器的高精度小数与指数不能先经Decimal或Double舍入后变成合法整数；拒绝后还可正常更新。</summary>
    [TestCase("1.5", UaBuiltInType.Int32)]
    [TestCase("-1", UaBuiltInType.UInt64)]
    [TestCase("18446744073709551616", UaBuiltInType.UInt64)]
    [TestCase("1.0000000000000000000000000000000001", UaBuiltInType.Int32)]
    [TestCase("1e-999", UaBuiltInType.Int32)]
    [TestCase("9007199254740993", UaBuiltInType.Double)]
    [TestCase("16777217", UaBuiltInType.Float)]
    [TestCase("1e999", UaBuiltInType.Double)]
    [TestCase("\"1.0\"", UaBuiltInType.Double)]
    [TestCase("null", UaBuiltInType.Int32)]
    [TestCase("true", UaBuiltInType.Int32)]
    public void InvalidNumbersDoNotReplaceTheCurrentValue(string input, UaBuiltInType type)
    {
        var binding = UaJsonNodeValueBinding.BuiltIn(type);
        var node = UaNode.CreateVariable(new("Numeric", 1), new(1, "Numeric"), default, (JsonNode?)JsonValue.Create(7), binding);
        var before = node.Read(UaAttributeIds.Value);
        var error = Assert.Throws<UaException>(() => node.UpdateValue(JsonNode.Parse(input), binding));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(node.Read(UaAttributeIds.Value), Is.EqualTo(before));
        node.UpdateValue((JsonNode?)JsonValue.Create(8), binding);
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(8));
    }

    /// <summary>解析后的整数形式与整数指数允许准确转换，零小数不会被当作缺值。</summary>
    [TestCase("1.0", 1)]
    [TestCase("1e2", 100)]
    [TestCase("0.000", 0)]
    public void ExactIntegralJsonFormsRemainNumbers(string input, int expected)
    {
        var value = UaJsonNodeValueBinding.BuiltIn(UaBuiltInType.Int32).Encode(JsonNode.Parse(input));
        Assert.That(value.Type, Is.EqualTo(UaBuiltInType.Int32)); Assert.That(value.GetInt32(), Is.EqualTo(expected));
    }

    /// <summary>浮点负零在JSON使用整数词法形式时也必须保留符号，不能先按Int64读取而归一成正零。</summary>
    [TestCase(UaBuiltInType.Float)]
    [TestCase(UaBuiltInType.Double)]
    public void ParsedNegativeZeroPreservesItsFloatingPointSign(UaBuiltInType type)
    {
        var value = UaJsonNodeValueBinding.BuiltIn(type).Encode(JsonNode.Parse("-0"));
        if (type == UaBuiltInType.Float) Assert.That(BitConverter.SingleToInt32Bits(value.GetFloat()), Is.EqualTo(int.MinValue));
        else Assert.That(BitConverter.DoubleToInt64Bits(value.GetDouble()), Is.EqualTo(long.MinValue));
    }

    /// <summary>数组建立准确CLR存储并独占输入，null和空数组保留各自状态，错误元素不会部分发布。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ArraysOwnTheirValuesAndPreserveNullAndEmpty(bool parsed)
    {
        JsonNode? source = new JsonArray(1, 2, 3); if (parsed) source = JsonNode.Parse(source.ToJsonString());
        var binding = UaJsonNodeValueBinding.BuiltIn(UaBuiltInType.Int16, UaValueRanks.OneDimension);
        var node = UaNode.CreateVariable(new("Array", 1), new(1, "Array"), default, source, binding);
        source![0] = 99;
        var value = node.Read(UaAttributeIds.Value).Value!.Value;
        Assert.That(value.IsArray, Is.True); Assert.That(value.Value, Is.TypeOf<short[]>());
        Assert.That(value.Value, Is.EqualTo(new short[] { 1, 2, 3 }));
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue((JsonNode?)new JsonArray(1, "bad", 3), binding))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new short[] { 1, 2, 3 }));
        node.UpdateValue((JsonNode?)null, binding); Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.Null);
        node.UpdateValue((JsonNode?)new JsonArray(), binding); Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.TypeOf<short[]>().And.Empty);
    }

    /// <summary>矩阵只接受准确形状，null矩阵保持声明秩，零维度与错误元素数量分开校验。</summary>
    [Test]
    public void MatricesPreserveShapeAndRecoverAfterInvalidUpdates()
    {
        var binding = UaJsonNodeValueBinding.BuiltIn(UaBuiltInType.Double, 2);
        var initial = JsonNode.Parse("""{"Array":[1,2,3,4],"Dimensions":[2,2]}""");
        var node = UaNode.CreateVariable(new("Matrix", 1), new(1, "Matrix"), default, initial, binding);
        var actual = node.Read(UaAttributeIds.Value).Value!.Value;
        Assert.That(actual.Value, Is.EqualTo(new[] { 1.0, 2.0, 3.0, 4.0 })); Assert.That(actual.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue(JsonNode.Parse("""{"Array":[1,2],"Dimensions":[2,2]}"""), binding))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(actual.Value));
        node.UpdateValue((JsonNode?)null, binding); Assert.That(node.ValueRank, Is.EqualTo(2));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.Null);
        node.UpdateValue(JsonNode.Parse("""{"Array":[],"Dimensions":[0,2]}"""), binding);
        actual = node.Read(UaAttributeIds.Value).Value!.Value;
        Assert.That(actual.Value, Is.TypeOf<double[]>().And.Empty); Assert.That(actual.Dimensions, Is.EqualTo(new[] { 0, 2 }));
    }

    /// <summary>标准身份、文本和二进制采用既有JSON协议表示，不能把所有标准包装一概保留为字符串变量。</summary>
    [TestCase("node-id")]
    [TestCase("qualified-name")]
    [TestCase("localized-text")]
    [TestCase("byte-string")]
    [TestCase("date-time")]
    [TestCase("status-code")]
    public void StandardWrappersProduceTheirActualUaStorage(string scenario)
    {
        var (type, input, expected) = scenario switch
        {
            "node-id" => (UaBuiltInType.NodeId, (JsonNode?)JsonValue.Create("nsu=urn:test:json:values;s=Pump"), (object)new UaNodeId("Pump", 1)),
            "qualified-name" => (UaBuiltInType.QualifiedName, JsonValue.Create("1:Pressure"), (object)new UaQualifiedName(1, "Pressure")),
            "localized-text" => (UaBuiltInType.LocalizedText, new JsonObject { ["Text"] = "压力", ["Locale"] = "zh-CN" }, (object)new UaLocalizedText("压力", "zh-CN")),
            "byte-string" => (UaBuiltInType.ByteString, JsonValue.Create("AQID"), (object)new byte[] { 1, 2, 3 }),
            "date-time" => (UaBuiltInType.DateTime, JsonValue.Create("2026-12-02T08:00:00Z"), (object)new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc)),
            _ => (UaBuiltInType.StatusCode, new JsonObject { ["Code"] = UaStatusCodes.BadNodeIdUnknown }, (object)UaStatusCodes.BadNodeIdUnknown)
        };
        var value = UaJsonNodeValueBinding.BuiltIn(type, context: Context).Encode(input);
        Assert.That(value.Type, Is.EqualTo(type)); Assert.That(value.Value, Is.TypeOf(expected.GetType()));
        Assert.That(value.Value, Is.EqualTo(expected));
    }

    /// <summary>数组和字符串配额在发布前执行，错误UTF16和自定义对象不能通过ToString或反射序列化变成成功结果。</summary>
    [Test]
    public void BudgetsUnicodeAndOpaqueObjectsFailWithoutChangingValues()
    {
        var binding = UaJsonNodeValueBinding.BuiltIn(UaBuiltInType.String);
        var node = UaNode.CreateVariable(new("Text", 1), new(1, "Text"), default, (JsonNode?)JsonValue.Create("ok"), binding);
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue((JsonNode?)JsonValue.Create("\uD800"), binding))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue((JsonNode?)JsonValue.Create("too long"), binding,
            new(maxMessageLength: 128, maxByteStringLength: 4)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue((JsonNode?)new JsonObject { ["x"] = 1 }, binding))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var array = UaJsonNodeValueBinding.BuiltIn(UaBuiltInType.Int32, UaValueRanks.OneDimension);
        Assert.That(Assert.Throws<UaException>(() => array.Encode(new JsonArray(1, 2), new(maxArrayLength: 1)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("ok"));
        node.UpdateValue((JsonNode?)JsonValue.Create("next"), binding);
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("next"));
    }
}
