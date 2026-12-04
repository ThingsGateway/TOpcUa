using System;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过源生成过滤模型验证事件选择与静态条件计划，预期数值和字段位置独立于实现计算。
/// </summary>
public sealed class EventFilterTests
{
    /// <summary>
    /// 自定义事件类型与业务字段使用独立字符串身份。
    /// </summary>
    private static readonly UaNodeId EventType = new("test-event-type", 1);

    /// <summary>
    /// 输入路径、数组和输出数组均不能串改已经创建的事件，完整限定名和属性也不能碰撞。
    /// </summary>
    [Test]
    public void EventSnapshotsKeepQualifiedPathsAndIndependentValues()
    {
        var path = new[] { new UaQualifiedName(1, "Samples") };
        var input = new[] { 10, 20, 30 };
        var value = Event(new[] { new UaEventField(path, new UaVariant(UaBuiltInType.Int32, input, true)) });
        path[0] = new UaQualifiedName(0, "Severity");
        input[1] = -1;
        var plan = new UaEventFilterPlan(new EventFilter { SelectClauses = new[] { Field("Samples", 1) } }, Model());
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        var selected = plan.Select(value);
        Assert.That(selected[0].Value, Is.EqualTo(new[] { 10, 20, 30 }));
        ((int[])selected[0].Value!)[0] = -1;
        Assert.That(plan.Select(value)[0].Value, Is.EqualTo(new[] { 10, 20, 30 }));
        Assert.That(UaEvent.FieldKey(new[] { new UaQualifiedName(1, "a/2:1:b") }, UaAttributeIds.Value),
            Is.Not.EqualTo(UaEvent.FieldKey(new[] { new UaQualifiedName(1, "a"), new UaQualifiedName(2, "b") }, UaAttributeIds.Value)));
        Assert.That(Assert.Throws<ArgumentException>(() => Event(new[]
        {
            new UaEventField(new[] { new UaQualifiedName(0, "Severity") }, UaVariant.FromUInt16(1))
        })), Is.Not.Null);
    }

    /// <summary>
    /// 有效选择允许部分失败，坏位置为空；继承声明、范围与未实例化事件身份分别验证。
    /// </summary>
    [Test]
    public void SelectClausesPreservePositionsInheritanceAndRanges()
    {
        var samples = Field("Samples", 1);
        samples.IndexRange = "1:2";
        var plan = new UaEventFilterPlan(new EventFilter
        {
            SelectClauses = new[]
            {
                Field("Severity"), Field("Absent", 1), samples,
                new SimpleAttributeOperand { TypeDefinitionId = EventType, AttributeId = UaAttributeIds.NodeId }
            }
        }, Model());
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Result.SelectClauseResults, Is.EqualTo(new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.Good, UaStatusCodes.Good
        }));
        var value = Event(new[] { new UaEventField(new[] { new UaQualifiedName(1, "Samples") }, new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3 }, true)) });
        var fields = plan.Select(value);
        Assert.That(fields[0].GetUInt16(), Is.EqualTo(700));
        Assert.That(fields[1].Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That(fields[2].Value, Is.EqualTo(new[] { 2, 3 }));
        Assert.That(fields[3].Type, Is.EqualTo(UaBuiltInType.Null));
        var instance = Event(instance: new UaNodeId("condition", 1));
        Assert.That(plan.Select(instance)[3].Value, Is.EqualTo(new UaNodeId("condition", 1)));
    }

    /// <summary>
    /// 大于双精度连续整数范围的相邻 UInt64 必须仍然可区分，不能因转成 double 而错误命中。
    /// </summary>
    [TestCase(FilterOperator.Equals, false, TestName = "EventInteger_ExactEquality")]
    [TestCase(FilterOperator.GreaterThan, true, TestName = "EventInteger_StrictGreater")]
    [TestCase(FilterOperator.LessThanOrEqual, false, TestName = "EventInteger_UpperBoundary")]
    public void NumericFiltersPreserveFullUnsignedPrecision(FilterOperator operation, bool expected)
    {
        const ulong lower = 9007199254740992;
        var plan = Plan(operation, Encode(Field("Counter", 1)), Literal(UaVariant.FromUInt64(lower)));
        var value = Event(new[] { new UaEventField(new[] { new UaQualifiedName(1, "Counter") }, UaVariant.FromUInt64(lower + 1)) });
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Matches(value), Is.EqualTo(expected));
    }

    /// <summary>
    /// 比较、闭区间和集合分别核对相等边界及不命中，不能只检查条件计划可以创建。
    /// </summary>
    [TestCase(FilterOperator.Equals, 700, true, TestName = "EventCompare_Equals")]
    [TestCase(FilterOperator.GreaterThan, 700, false, TestName = "EventCompare_GreaterBoundary")]
    [TestCase(FilterOperator.GreaterThanOrEqual, 700, true, TestName = "EventCompare_GreaterInclusive")]
    [TestCase(FilterOperator.LessThan, 701, true, TestName = "EventCompare_LessInterior")]
    [TestCase(FilterOperator.LessThanOrEqual, 699, false, TestName = "EventCompare_LessOutside")]
    public void ComparisonOperatorsUseActualFieldValues(FilterOperator operation, int right, bool expected)
    {
        Assert.That(Plan(operation, Encode(Field("Severity")), Literal(UaVariant.FromInt32(right))).Matches(Event()), Is.EqualTo(expected));
    }

    /// <summary>
    /// 条件共享元素只求值一次且允许重复引用，区间上下边界与集合中的其他成员不会丢失。
    /// </summary>
    [Test]
    public void ElementReferencesCombineIntervalsListsAndTypes()
    {
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("Severity") },
            WhereClause = new ContentFilter
            {
                Elements = new[]
                {
                    Element(FilterOperator.And, Encode(new ElementOperand { Index = 1 }), Encode(new ElementOperand { Index = 2 })),
                    Element(FilterOperator.Between, Encode(Field("Severity")), Literal(UaVariant.FromUInt16(700)), Literal(UaVariant.FromUInt16(800))),
                    Element(FilterOperator.InList, Encode(Field("Severity")), Literal(UaVariant.FromUInt16(1)), Literal(UaVariant.FromUInt16(700)))
                }
            }
        };
        var plan = new UaEventFilterPlan(filter, Model());
        Assert.That(plan.Matches(Event()), Is.True);
        Assert.That(plan.Matches(Event(severity: 800)), Is.False);
        Assert.That(plan.Matches(Event(severity: 699)), Is.False);
        Assert.That(Plan(FilterOperator.OfType, Literal(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType))).Matches(Event()), Is.True);
        Assert.That(Plan(FilterOperator.OfType, Literal(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.EventQueueOverflowEventType))).Matches(Event()), Is.False);
    }

    /// <summary>
    /// 未提供的已声明字段产生空值，And/Or/Not 按三值逻辑处理，不能把非空包装对象视为 true。
    /// </summary>
    [Test]
    public void MissingFieldsUseThreeValuedBooleanLogic()
    {
        var missing = Encode(Field("Maybe", 1));
        Assert.That(Plan(FilterOperator.IsNull, missing).Matches(Event()), Is.True);
        Assert.That(Plan(FilterOperator.Not, missing).Matches(Event()), Is.False);
        Assert.That(Plan(FilterOperator.Or, missing, Literal(UaVariant.FromBoolean(true))).Matches(Event()), Is.True);
        Assert.That(Plan(FilterOperator.And, missing, Literal(UaVariant.FromBoolean(true))).Matches(Event()), Is.False);
        var where = new EventFilter
        {
            SelectClauses = new[] { Field("Severity") },
            WhereClause = new ContentFilter
            {
                Elements = new[]
                {
                    Element(FilterOperator.Not, Encode(new ElementOperand { Index = 1 })),
                    Element(FilterOperator.And, missing, Literal(UaVariant.FromBoolean(false)))
                }
            }
        };
        Assert.That(new UaEventFilterPlan(where, Model()).Matches(Event()), Is.True);
    }

    /// <summary>
    /// 字符串模式覆盖零长通配、单个补充平面字符、范围、否定集合与字面转义。
    /// </summary>
    [TestCase("pump", "p%", true, TestName = "EventLike_Percent")]
    [TestCase("pump", "pump%", true, TestName = "EventLike_EmptySuffix")]
    [TestCase("p😀", "p_", true, TestName = "EventLike_UnicodeScalar")]
    [TestCase("pump7", "%[0-9]", true, TestName = "EventLike_Range")]
    [TestCase("pumpx", "%[^0-9]", true, TestName = "EventLike_NegatedRange")]
    [TestCase("pump7", "%[^0-9]", false, TestName = "EventLike_NegatedMiss")]
    [TestCase("p%", "p\\%", true, TestName = "EventLike_EscapedWildcard")]
    [TestCase("pump", "%q%", false, TestName = "EventLike_NoMatch")]
    public void LikeMatchesQualifiedStringOperands(string source, string pattern, bool expected)
    {
        Assert.That(Plan(FilterOperator.Like, Encode(Field("SourceName")), Literal(new UaVariant(UaBuiltInType.String, pattern)))
            .Matches(Event(sourceName: source)), Is.EqualTo(expected));
    }

    /// <summary>
    /// 显式数值转换与位运算结果可被后继条件消费，超界转换只能产生空值。
    /// </summary>
    [Test]
    public void CastAndBitwiseResultsCanFeedParentElements()
    {
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("Severity") },
            WhereClause = new ContentFilter
            {
                Elements = new[]
                {
                    Element(FilterOperator.Equals, Encode(new ElementOperand { Index = 1 }), Literal(UaVariant.FromUInt16(4))),
                    Element(FilterOperator.BitwiseAnd, Encode(new ElementOperand { Index = 2 }), Literal(UaVariant.FromUInt16(7))),
                    Element(FilterOperator.Cast, Literal(new UaVariant(UaBuiltInType.String, "700")), Literal(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.UInt16)))
                }
            }
        };
        Assert.That(new UaEventFilterPlan(filter, Model()).Matches(Event()), Is.True);
        filter.WhereClause.Elements![0] = Element(FilterOperator.IsNull, Encode(new ElementOperand { Index = 1 }));
        filter.WhereClause.Elements[1] = Element(FilterOperator.Cast, Literal(UaVariant.FromUInt64(ulong.MaxValue)), Literal(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Int64)));
        filter.WhereClause.Elements = filter.WhereClause.Elements[..2];
        Assert.That(new UaEventFilterPlan(filter, Model()).Matches(Event()), Is.True);
    }

    /// <summary>
    /// 无效选择、向前引用、自环、错误数量和未知操作保留具体诊断，不退化为所有事件均匹配。
    /// </summary>
    [Test]
    public void InvalidFiltersRetainPerElementAndPerClauseErrors()
    {
        var invalidSelect = new UaEventFilterPlan(new EventFilter { SelectClauses = new[] { Field("Absent") } }, Model());
        Assert.That(invalidSelect.Status, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        Assert.That(invalidSelect.Result.SelectClauseResults, Is.EqualTo(new[] { UaStatusCodes.BadNodeIdUnknown }));
        var self = Plan(FilterOperator.Not, Encode(new ElementOperand { Index = 0 }));
        Assert.That(self.Status, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        Assert.That(self.Result.WhereClauseResult.ElementResults![0].OperandStatusCodes, Is.EqualTo(new[] { UaStatusCodes.BadFilterOperandInvalid }));
        var count = Plan(FilterOperator.Equals, Literal(UaVariant.FromInt32(1)));
        Assert.That(count.Result.WhereClauseResult.ElementResults![0].StatusCode, Is.EqualTo(UaStatusCodes.BadFilterOperandCountMismatch));
        var operation = Plan((FilterOperator)int.MaxValue);
        Assert.That(operation.Result.WhereClauseResult.ElementResults![0].StatusCode, Is.EqualTo(UaStatusCodes.BadFilterOperatorInvalid));
        Assert.That(operation.Matches(Event()), Is.False);
    }

    /// <summary>
    /// 同类型空数组与 null 数组相等，单独判空仍为真；不兼容的非空类型为 false，取反后必须为 true。
    /// </summary>
    [Test]
    public void EmptyArraysNullBuiltInsAndIncompatibleTypesFollowProtocolRules()
    {
        var empty = Literal(new UaVariant(UaBuiltInType.Int32, Array.Empty<int>(), true));
        var absent = Literal(new UaVariant(UaBuiltInType.Int32, null, true));
        Assert.That(Plan(FilterOperator.IsNull, empty).Matches(Event()), Is.True);
        Assert.That(Plan(FilterOperator.Equals, empty, absent).Matches(Event()), Is.True);
        Assert.That(Plan(FilterOperator.InList, empty, absent, Literal(UaVariant.FromInt32(7))).Matches(Event()), Is.True);
        Assert.That(Plan(FilterOperator.IsNull, Literal(new UaVariant(UaBuiltInType.Guid, Guid.Empty))).Matches(Event()), Is.True);
        Assert.That(Plan(FilterOperator.IsNull, Literal(UaVariant.FromInt32(0))).Matches(Event()), Is.False);
        var filter = new EventFilter
        {
            SelectClauses = new[] { Field("Severity") },
            WhereClause = new ContentFilter
            {
                Elements = new[]
                {
                    Element(FilterOperator.Not, Encode(new ElementOperand { Index = 1 })),
                    Element(FilterOperator.LessThan, Literal(UaVariant.FromInt32(7)), Literal(new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "a"))))
                }
            }
        };
        Assert.That(new UaEventFilterPlan(filter, Model()).Matches(Event()), Is.True);
    }

    /// <summary>
    /// 非法字面模式在安装前逐操作数拒绝，不能等到某次事件文本恰巧未命中才暴露错误。
    /// </summary>
    [TestCase("abc[", TestName = "EventPattern_UnclosedClass")]
    [TestCase("abc\\", TestName = "EventPattern_TrailingEscape")]
    [TestCase("[]", TestName = "EventPattern_EmptyClass")]
    [TestCase("[z-a]", TestName = "EventPattern_ReversedRange")]
    [TestCase("[a^z]", TestName = "EventPattern_MisplacedNegation")]
    public void InvalidLiteralPatternsHaveOperandDiagnostics(string pattern)
    {
        var plan = Plan(FilterOperator.Like, Encode(Field("SourceName")), Literal(new UaVariant(UaBuiltInType.String, pattern)));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        Assert.That(plan.Result.WhereClauseResult.ElementResults![0].OperandStatusCodes![1], Is.EqualTo(UaStatusCodes.BadFilterOperandInvalid));
        Assert.That(plan.Matches(Event()), Is.False);
    }

    /// <summary>
    /// 多个 LIKE 共用有限工作预算，重复长前缀回退耗尽时为未知，Not 也不能把超预算变为匹配。
    /// </summary>
    [Test]
    public void LikeBudgetAndUnreachableElementsRemainBounded()
    {
        var pattern = "%" + new string('a', 1000) + "b";
        var where = new EventFilter
        {
            SelectClauses = new[] { Field("Severity") },
            WhereClause = new ContentFilter
            {
                Elements = new[]
                {
                    Element(FilterOperator.Not, Encode(new ElementOperand { Index = 1 })),
                    Element(FilterOperator.Like, Encode(Field("SourceName")), Literal(new UaVariant(UaBuiltInType.String, pattern)))
                }
            }
        };
        Assert.That(new UaEventFilterPlan(where, Model()).Matches(Event(sourceName: new string('a', 3000))), Is.False);
        where.WhereClause.Elements = new[]
        {
            Element(FilterOperator.Like, Encode(Field("SourceName")), Literal(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("a%")))),
            Element(FilterOperator.Like, Encode(Field("SourceName")), Literal(new UaVariant(UaBuiltInType.String, pattern)))
        };
        Assert.That(new UaEventFilterPlan(where, Model()).Matches(Event(sourceName: new string('a', 3000))), Is.True);
        Assert.That(Plan(FilterOperator.Like, Literal(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("motor"))),
            Literal(new UaVariant(UaBuiltInType.String, "m%"))).Matches(Event()), Is.True);
    }

    /// <summary>
    /// 构造独立事件层级和真实业务声明，继承解析不依赖测试替换的字段解析器。
    /// </summary>
    private static UaAddressSpace Model()
    {
        var space = new UaAddressSpace("urn:event-filter-tests");
        space.AddNode(new UaNode(EventType, NodeClass.ObjectType, new UaQualifiedName(1, "TestEventType"), new UaLocalizedText("TestEventType")));
        space.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, EventType);
        foreach (var field in new[] { ("Counter", UaNodeIds.UInt64), ("Samples", UaNodeIds.Int32), ("Maybe", UaNodeIds.Boolean) })
        {
            var id = new UaNodeId("event-field-" + field.Item1, 1);
            space.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, field.Item1), new UaLocalizedText(field.Item1), field.Item2));
            space.AddReference(EventType, UaNodeIds.HasProperty, id);
        }
        return space;
    }

    /// <summary>
    /// 事件使用固定 UTC 时间及给定字段，不把测试输入插入显示名称。
    /// </summary>
    private static UaEvent Event(UaEventField[]? fields = null, ushort severity = 700, string sourceName = "pump", UaNodeId instance = default)
    {
        return new UaEvent(EventType, UaNodeIds.Server, sourceName, DateTime.UnixEpoch, new UaLocalizedText("message"), severity,
            fields ?? Array.Empty<UaEventField>(), instance);
    }

    /// <summary>
    /// 标准字段从 BaseEventType 选择，业务字段从实际自定义类型选择。
    /// </summary>
    private static SimpleAttributeOperand Field(string name, ushort ns = 0)
    {
        return new SimpleAttributeOperand
        {
            TypeDefinitionId = ns == 0 ? UaNodeIds.BaseEventType : EventType,
            AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(ns, name) }
        };
    }

    /// <summary>
    /// 一元素过滤器仍经标准模型编码及计划解码，不直接调用条件实现获得预期。
    /// </summary>
    private static UaEventFilterPlan Plan(FilterOperator operation, params UaExtensionObject[] operands)
    {
        return new UaEventFilterPlan(new EventFilter
        {
            SelectClauses = new[] { Field("Severity") },
            WhereClause = new ContentFilter { Elements = new[] { Element(operation, operands) } }
        }, Model());
    }

    /// <summary>
    /// 条件元素参数保持服务端实际使用的扩展对象边界。
    /// </summary>
    private static ContentFilterElement Element(FilterOperator operation, params UaExtensionObject[] operands)
    {
        return new ContentFilterElement { FilterOperator = operation, FilterOperands = operands };
    }

    /// <summary>
    /// 字面量使用标准生成类型，保留原始数值位及空值形状。
    /// </summary>
    private static UaExtensionObject Literal(UaVariant value) => Encode(new LiteralOperand { Value = value });

    /// <summary>
    /// 扩展操作数只通过生产源生成编码入口构造。
    /// </summary>
    private static UaExtensionObject Encode(IUaEncodable value) => UaMessageEncoding.EncodeExtension(value);
}
