using System;
using System.Collections.Generic;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过独立预期向量及标准过滤图验证转换词法、范围、身份、数组形状和失败传播。
/// </summary>
public sealed class EventConversionTests
{
    /// <summary>
    /// 转换向量使用固定 GUID，字节预期按 UA 混合字节序独立声明。
    /// </summary>
    private static readonly Guid Identity = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    /// <summary>
    /// BadNodeIdUnknown 的标准高字状态值，用于独立核对 UInt16 与 StatusCode 转换。
    /// </summary>
    private const ushort UnknownNodeStatusValue = 32820;

    /// <summary>
    /// 安全显示名与原始数据分开；涵盖 XML 特殊值、完整整数、舍入、状态值及身份转换。
    /// </summary>
    private static IEnumerable<TestCaseData> Vectors()
    {
        yield return Case("BooleanText", UaVariant.FromBoolean(true), UaNodeIds.String, Text("true"));
        yield return Case("XmlBooleanOne", Text("1"), UaNodeIds.Boolean, UaVariant.FromBoolean(true));
        yield return Case("XmlBooleanZero", Text("0"), UaNodeIds.Boolean, UaVariant.FromBoolean(false));
        yield return Case("InvalidBoolean", Text("True"), UaNodeIds.Boolean, default);
        yield return Case("PositiveInfinity", Text("INF"), UaNodeIds.Double, UaVariant.FromDouble(double.PositiveInfinity));
        yield return Case("NegativeInfinity", UaVariant.FromFloat(float.NegativeInfinity), UaNodeIds.String, Text("-INF"));
        yield return Case("NanText", UaVariant.FromDouble(double.NaN), UaNodeIds.String, Text("NaN"));
        yield return Case("UnsignedMaximum", Text("18446744073709551615"), UaNodeIds.UInt64, UaVariant.FromUInt64(ulong.MaxValue));
        yield return Case("SignedMinimum", Text("-9223372036854775808"), UaNodeIds.Int64, UaVariant.FromInt64(long.MinValue));
        yield return Case("UnsignedNarrowingFailure", UaVariant.FromUInt64(ulong.MaxValue), UaNodeIds.Int64, default);
        yield return Case("NegativeUnsignedFailure", UaVariant.FromInt64(-1), UaNodeIds.UInt64, default);
        yield return Case("UnsignedTextOverflow", Text("18446744073709551616"), UaNodeIds.UInt64, default);
        yield return Case("RoundHalfToEvenLower", UaVariant.FromDouble(2.5), UaNodeIds.Int16, UaVariant.FromInt16(2));
        yield return Case("RoundHalfToEvenUpper", UaVariant.FromFloat(3.5f), UaNodeIds.Byte, UaVariant.FromByte(4));
        yield return Case("LargeExactFloatingInteger", UaVariant.FromDouble(9007199254740992d), UaNodeIds.Int64, UaVariant.FromInt64(9007199254740992));
        yield return Case("NonfiniteIntegerFailure", UaVariant.FromDouble(double.PositiveInfinity), UaNodeIds.Int64, default);
        yield return Case("StatusHighWord", UaVariant.FromStatusCode(UaStatusCodes.BadNodeIdUnknown | UaStatusCodeMasks.Overflow),
            UaNodeIds.UInt16, UaVariant.FromUInt16(UnknownNodeStatusValue));
        yield return Case("StatusUnsigned", UaVariant.FromStatusCode(UaStatusCodes.BadNodeIdUnknown), UaNodeIds.UInt64,
            UaVariant.FromUInt64(UaStatusCodes.BadNodeIdUnknown));
        yield return Case("StatusSignedOverflow", UaVariant.FromStatusCode(UaStatusCodes.BadNodeIdUnknown), UaNodeIds.Int32, default);
        yield return Case("StatusFromShort", UaVariant.FromUInt16(UnknownNodeStatusValue), UaNodeIds.StatusCode, UaVariant.FromStatusCode(UaStatusCodes.BadNodeIdUnknown));
        yield return Case("StatusFromUnsigned", UaVariant.FromUInt64(UaStatusCodes.BadTimeout), UaNodeIds.StatusCode, UaVariant.FromStatusCode(UaStatusCodes.BadTimeout));
        yield return Case("StatusFromNegativeFailure", UaVariant.FromInt32(-1), UaNodeIds.StatusCode, default);
        yield return Case("StatusFromSmallIntegerForbidden", UaVariant.FromByte(1), UaNodeIds.StatusCode, default);
        yield return Case("StatusTextForbidden", UaVariant.FromStatusCode(UaStatusCodes.BadTimeout), UaNodeIds.String, default);
        yield return Case("TextStatusForbidden", Text("2147483648"), UaNodeIds.StatusCode, default);
        yield return Case("TextBytesForbidden", Text("aabb"), UaNodeIds.ByteString, default);
        yield return Case("TextXmlForbidden", Text("<a/>"), UaNodeIds.XmlElement, default);
        yield return Case("XmlTextForbidden", new UaVariant(UaBuiltInType.XmlElement, "<a/>"), UaNodeIds.String, default);
        yield return Case("ByteStringTextForbidden", new UaVariant(UaBuiltInType.ByteString, new byte[] { 1 }), UaNodeIds.String, default);
        yield return Case("DateText", UaVariant.FromDateTime(DateTime.UnixEpoch), UaNodeIds.String, Text("1970-01-01T00:00:00Z"));
        yield return Case("TextDate", Text("1970-01-01T00:00:00Z"), UaNodeIds.DateTime, UaVariant.FromDateTime(DateTime.UnixEpoch));
        yield return Case("TextDateOffset", Text("1970-01-01T08:00:00+08:00"), UaNodeIds.DateTime, UaVariant.FromDateTime(DateTime.UnixEpoch));
        yield return Case("TextDateWithoutZone", Text("1970-01-01T00:00:00"), UaNodeIds.DateTime, UaVariant.FromDateTime(DateTime.UnixEpoch));
        yield return Case("GuidBytes", new UaVariant(UaBuiltInType.Guid, Identity), UaNodeIds.ByteString,
            new UaVariant(UaBuiltInType.ByteString, new byte[] { 0x33, 0x22, 0x11, 0, 0x55, 0x44, 0x77, 0x66, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff }));
        yield return Case("BytesGuid", new UaVariant(UaBuiltInType.ByteString, new byte[] { 0x33, 0x22, 0x11, 0, 0x55, 0x44, 0x77, 0x66, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff }),
            UaNodeIds.Guid, new UaVariant(UaBuiltInType.Guid, Identity));
        yield return Case("ShortBytesGuidFailure", new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2 }), UaNodeIds.Guid, default);
        yield return Case("GuidText", new UaVariant(UaBuiltInType.Guid, Identity), UaNodeIds.String, Text("00112233-4455-6677-8899-aabbccddeeff"));
        yield return Case("TextGuid", Text("00112233-4455-6677-8899-aabbccddeeff"), UaNodeIds.Guid, new UaVariant(UaBuiltInType.Guid, Identity));
        yield return Case("QualifiedText", new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(2, "pump:a")), UaNodeIds.String, Text("2:pump:a"));
        yield return Case("TextQualified", Text("2:pump:a"), UaNodeIds.QualifiedName, new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(2, "pump:a")));
        yield return Case("QualifiedLiteralColon", Text("pump:a"), UaNodeIds.QualifiedName, new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(0, "pump:a")));
        yield return Case("QualifiedLocalized", new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(2, "pump")), UaNodeIds.LocalizedText,
            new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("pump")));
        yield return Case("LocalizedText", new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("泵", "zh")), UaNodeIds.String, Text("泵"));
        yield return Case("TextLocalized", Text("泵"), UaNodeIds.LocalizedText, new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("泵")));
        yield return Case("NodeExpanded", new UaVariant(UaBuiltInType.NodeId, new UaNodeId("pump;x", 2)), UaNodeIds.ExpandedNodeId,
            new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("pump;x", 2))));
        yield return Case("ExpandedLocalNode", new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("pump;x", 2))), UaNodeIds.NodeId,
            new UaVariant(UaBuiltInType.NodeId, new UaNodeId("pump;x", 2)));
        yield return Case("ExpandedRemoteNodeFailure", new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("pump"), ServerIndex: 1)), UaNodeIds.NodeId, default);
        yield return Case("ExpandedUriNodeFailure", new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("pump"), "urn:unknown")), UaNodeIds.NodeId, default);
        yield return Case("ExpandedText", new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("pump;x", 2), "urn:test;a%", 3)),
            UaNodeIds.String, Text("svr=3;nsu=urn:test%3Ba%25;s=pump;x"));
        yield return Case("TextExpanded", Text("svr=3;nsu=urn:test%3Ba%25;s=pump;x"), UaNodeIds.ExpandedNodeId,
            new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("pump;x"), "urn:test;a%", 3)));
        yield return Case("ExpandedUtf8", Text("nsu=urn:%E6%B3%B5;s=pump"), UaNodeIds.ExpandedNodeId,
            new UaVariant(UaBuiltInType.ExpandedNodeId, new UaExpandedNodeId(new UaNodeId("pump"), "urn:泵")));
        yield return Case("ExpandedInvalidUtf8", Text("nsu=urn:%FF;s=pump"), UaNodeIds.ExpandedNodeId, default);
        yield return Case("ExpandedInvalidEscape", Text("nsu=urn:%Z1;s=pump"), UaNodeIds.ExpandedNodeId, default);
        yield return Case("ExpandedTwoNamespaces", Text("nsu=urn:test;ns=1;s=pump"), UaNodeIds.ExpandedNodeId, default);
        yield return Case("UnknownTarget", UaVariant.FromInt32(1), new UaNodeId("unknown-type", 1), default);
        yield return Case("NullInput", default, UaNodeIds.Boolean, default);
        yield return Case("EmptyArrayNull", new UaVariant(UaBuiltInType.Int32, Array.Empty<int>(), true), UaNodeIds.Double, default);
        yield return Case("AbstractNumber", UaVariant.FromInt32(7), UaNodeIds.Number, UaVariant.FromDouble(7));
        yield return Case("AbstractInteger", UaVariant.FromInt16(-7), UaNodeIds.Integer, UaVariant.FromInt64(-7));
        yield return Case("AbstractUnsigned", UaVariant.FromByte(7), UaNodeIds.UInteger, UaVariant.FromUInt64(7));
        yield return Case("Enumeration", Text("7"), UaNodeIds.Enumeration, UaVariant.FromInt32(7));
    }

    /// <summary>
    /// 每个向量核对完整类型、形状与内容；预期为人工确定的协议值，不调用另一实现生成。
    /// </summary>
    [TestCaseSource(nameof(Vectors))]
    public void ScalarConversionsPreserveProtocolMeaning(UaVariant input, UaNodeId target, UaVariant expected)
    {
        var actual = Cast(input, target, new UaAddressSpace("urn:event-conversion-tests"));
        Assert.That(actual.Type, Is.EqualTo(expected.Type));
        Assert.That(actual.IsArray, Is.EqualTo(expected.IsArray));
        Assert.That(UaValueOperations.ContentEquals(actual, expected), Is.True);
    }

    /// <summary>
    /// 单元素数组不能降为标量，矩阵维度独占复制；任一元素失败使整个 Cast 为空。
    /// </summary>
    [Test]
    public void GeneratedArrayConversionsPreserveRankOwnershipAndAtomicFailure()
    {
        var space = new UaAddressSpace("urn:event-conversion-tests");
        var input = new UaVariant(UaBuiltInType.String, new[] { "18446744073709551615" }, true);
        var result = Cast(input, UaNodeIds.UInt64, space);
        Assert.That(result.IsArray, Is.True);
        Assert.That(result.Value, Is.TypeOf<ulong[]>().And.EqualTo(new[] { ulong.MaxValue }));
        var shape = new[] { 2, 2 };
        var numbers = new short[] { -3, 2, 7, 9 };
        result = Cast(new UaVariant(UaBuiltInType.Int16, numbers, true, shape), UaNodeIds.Double, space);
        Assert.That(result.Value, Is.TypeOf<double[]>().And.EqualTo(new[] { -3d, 2d, 7d, 9d }));
        Assert.That(result.Dimensions, Is.EqualTo(new[] { 2, 2 }).And.Not.SameAs(shape));
        shape[0] = 1;
        ((double[])result.Value!)[0] = 99;
        Assert.That(numbers[0], Is.EqualTo(-3));
        Assert.That(result.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        Assert.That(Cast(new UaVariant(UaBuiltInType.String, new[] { "3", "256" }, true), UaNodeIds.Byte, space).Type,
            Is.EqualTo(UaBuiltInType.Null));
        var mixed = new UaVariant(UaBuiltInType.Variant, new[] { UaVariant.FromInt16(-2), Text("9") }, true);
        Assert.That(Cast(mixed, UaNodeIds.Int32, space).Value, Is.EqualTo(new[] { -2, 9 }));
    }

    /// <summary>
    /// 数组转换耗用共享元素预算，边界允许成功；预算耗尽后拒绝后继转换，原类型借用不重复消耗。
    /// </summary>
    [Test]
    public void ArrayConversionBudgetIsSharedAndPreservesTheExactBoundary()
    {
        var space = new UaAddressSpace("urn:event-conversion-tests");
        var value = new UaVariant(UaBuiltInType.Int32, new[] { 3, 5 }, true);
        var budget = 2;
        var result = UaFilterConversions.Cast(value, UaNodeIds.Double, space, ref budget);
        Assert.That(result.Value, Is.EqualTo(new[] { 3d, 5d }));
        Assert.That(budget, Is.Zero);
        Assert.That(UaFilterConversions.Cast(value, UaNodeIds.Int32, space, ref budget).Value, Is.SameAs(value.Value));
        var error = Assert.Throws<UaException>(() => UaFilterConversions.Cast(value, UaNodeIds.UInt16, space, ref budget));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadQueryTooComplex));
        Assert.That(budget, Is.Zero);
        Assert.That(value.Value, Is.EqualTo(new[] { 3, 5 }));
    }

    /// <summary>
    /// Cast 与后继条件使用标准编码过滤图；自定义派生类型的目标随实际模型解析。
    /// </summary>
    [Test]
    public void GeneratedFiltersResolveDerivedTargetsAndXmlLexicalValues()
    {
        var space = new UaAddressSpace("urn:event-conversion-tests");
        var custom = new UaNodeId("derived-boolean", 1);
        space.AddNode(new UaNode(custom, NodeClass.DataType, new UaQualifiedName(1, "DerivedBoolean"), new UaLocalizedText("DerivedBoolean")));
        space.AddReference(UaNodeIds.Boolean, UaNodeIds.HasSubtype, custom);
        var filter = new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                BrowsePath = new[] { new UaQualifiedName(0, "Severity") }, AttributeId = UaAttributeIds.Value } },
            WhereClause = new ContentFilter
            {
                Elements = new[]
            {
                new ContentFilterElement { FilterOperator = FilterOperator.Equals, FilterOperands = new[]
                {
                    UaMessageEncoding.EncodeExtension(new ElementOperand { Index = 1 }),
                    UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(true) })
                } },
                new ContentFilterElement { FilterOperator = FilterOperator.Cast, FilterOperands = new[]
                {
                    UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = Text("1") }),
                    UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, custom) })
                } }
            }
            }
        };
        var plan = new UaEventFilterPlan(filter, space);
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "pump", DateTime.UnixEpoch, new UaLocalizedText("test"), 500);
        Assert.That(plan.Matches(value), Is.True);
        filter.WhereClause.Elements![1].FilterOperands![0] = UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = Text("True") });
        Assert.That(new UaEventFilterPlan(filter, space).Matches(value), Is.False);
    }

    /// <summary>
    /// 生成器测试数据名称固定，不能让 URI、控制字符或数组正文进入运行器显示名。
    /// </summary>
    private static TestCaseData Case(string name, UaVariant input, UaNodeId target, UaVariant expected)
    {
        return new TestCaseData(input, target, expected).SetName("EventCast_" + name);
    }

    /// <summary>
    /// 文本向量固定为标量 String，避免测试构造时发生隐式类型推断。
    /// </summary>
    private static UaVariant Text(string text) => new(UaBuiltInType.String, text);

    /// <summary>
    /// 每个独立向量使用生产缺省元素预算，跨转换共享预算另有边界测试。
    /// </summary>
    private static UaVariant Cast(UaVariant value, UaNodeId target, UaAddressSpace space)
    {
        var budget = UaEncodingLimits.Default.MaxArrayLength;
        return UaFilterConversions.Cast(value, target, space, ref budget);
    }
}
