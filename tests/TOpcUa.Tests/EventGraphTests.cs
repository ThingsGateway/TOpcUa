using System;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 使用真实地址空间验证视图、精确/无限跳数、关系链及完整相对属性目标，不替换图查询接口。
/// </summary>
public sealed class EventGraphTests
{
    /// <summary>
    /// 测试模型的类型、实例和引用均使用明确的命名空间身份。
    /// </summary>
    private static readonly UaNodeId SourceType = new("source-type", 1), MiddleType = new("middle-type", 1), TargetType = new("target-type", 1),
        DerivedType = new("derived-type", 1), Source = new("source", 1), Middle = new("middle", 1), Target = new("target", 1),
        View = new("view", 1), Other = new("other", 1), Relation = new("relation", 1), Samples = new("samples", 1);

    /// <summary>
    /// 视图成员使用事件实例，SourceNode 相同的瞬态或其他实例不能误命中；循环和菱形仍可结束。
    /// </summary>
    [Test]
    public void InViewUsesTheEventInstanceAndCurrentViewGraph()
    {
        var space = Model();
        var plan = Plan(space, Element(FilterOperator.InView, Node(View)));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Matches(Event(Source)), Is.True);
        Assert.That(plan.Matches(Event(Target)), Is.True);
        Assert.That(plan.Matches(Event(Other)), Is.False);
        Assert.That(plan.Matches(Event(default)), Is.False);
        Assert.That(Plan(space, Element(FilterOperator.InView, Node(Source))).Matches(Event(Source)), Is.False);
        space.AddReference(View, UaNodeIds.Organizes, Other);
        Assert.That(plan.Matches(Event(Other)), Is.True);
    }

    /// <summary>
    /// 正跳数是精确距离，零跳数搜索任意正长度；类型与引用子类的两个标志独立生效。
    /// </summary>
    [TestCase(2, true, true, true, TestName = "EventRelation_TwoHops")]
    [TestCase(1, true, true, false, TestName = "EventRelation_ExactDistance")]
    [TestCase(0, true, true, true, TestName = "EventRelation_AnyDistance")]
    [TestCase(2, false, true, false, TestName = "EventRelation_ExactType")]
    [TestCase(2, true, false, false, TestName = "EventRelation_ExactReference")]
    [TestCase(-1, true, true, false, TestName = "EventRelation_NegativeHops")]
    public void RelatedToHonorsDistanceAndIndependentSubtypeFlags(int hops, bool types, bool references, bool expected)
    {
        var plan = Plan(Model(), Related(SourceType, Node(TargetType), UaVariant.FromInt32(hops),
            UaVariant.FromBoolean(types), UaVariant.FromBoolean(references)));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Matches(Event(Source)), Is.EqualTo(expected));
        Assert.That(plan.Matches(Event(Other)), Is.False);
    }

    /// <summary>
    /// 可空操作数采用标准默认值，后继 RelatedTo 从前一跳的实际节点继续，而非重新从原事件出发。
    /// </summary>
    [Test]
    public void RelatedChainsKeepTheirIntermediateNodeAndNullDefaults()
    {
        var plan = Plan(Model(),
            Related(SourceType, Encode(new ElementOperand { Index = 1 }), default, default, default),
            Related(MiddleType, Node(TargetType), default, default, default));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Matches(Event(Source)), Is.True);
        Assert.That(plan.Matches(Event(Middle)), Is.False);
        Assert.That(plan.Matches(Event(default)), Is.False);
        var missing = Plan(Model(), Related(SourceType, Node(TargetType), default, default, default));
        Assert.That(missing.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(missing.Matches(Event(Source)), Is.False);
        var wrongCount = Plan(Model(), Element(FilterOperator.RelatedTo, Node(SourceType)));
        Assert.That(wrongCount.Result.WhereClauseResult.ElementResults![0].StatusCode, Is.EqualTo(UaStatusCodes.BadFilterOperandCountMismatch));
    }

    /// <summary>
    /// 相对属性支持类型上下文、限定名、引用子类和数组范围，输出为空时不能凭节点存在即匹配。
    /// </summary>
    [Test]
    public void AttributeOperandsReadQualifiedPathsRangesAndInverseReferences()
    {
        var space = Model();
        var attribute = new AttributeOperand
        {
            NodeId = SourceType,
            AttributeId = UaAttributeIds.Value,
            IndexRange = "1:2",
            BrowsePath = new RelativePath { Elements = new[] { Step("middle"), Step("target"), Step("samples", UaNodeIds.HasProperty) } }
        };
        var plan = Plan(space, Element(FilterOperator.Equals, Encode(attribute), Literal(new UaVariant(UaBuiltInType.Int32, new[] { 20, 30 }, true))));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Matches(Event(Source)), Is.True);
        Assert.That(plan.Matches(Event(Target)), Is.False);
        attribute.IndexRange = "9";
        Assert.That(Plan(space, Element(FilterOperator.IsNull, Encode(attribute))).Matches(Event(Source)), Is.True);
        var reverse = new AttributeOperand
        {
            NodeId = TargetType,
            AttributeId = UaAttributeIds.NodeId,
            BrowsePath = new RelativePath
            {
                Elements = new[] { new RelativePathElement
            {
                IsInverse = true, IncludeSubtypes = true, ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new UaQualifiedName(1, "middle")
            } }
            }
        };
        Assert.That(Plan(space, Element(FilterOperator.Equals, Encode(reverse), Node(Middle))).Matches(Event(Target)), Is.True);
        reverse.BrowsePath.Elements![0].IsInverse = false;
        Assert.That(Plan(space, Element(FilterOperator.IsNull, Encode(reverse))).Matches(Event(Target)), Is.True);
    }

    /// <summary>
    /// 绝对起点不要求事件实例，多个同名目标不能由插入顺序决定真假；属性与范围错误保留诊断。
    /// </summary>
    [Test]
    public void AttributeAmbiguityAndInvalidConfigurationDoNotChooseAnArbitraryNode()
    {
        var space = Model();
        var absolute = new AttributeOperand { NodeId = Samples, AttributeId = UaAttributeIds.Value, IndexRange = "0" };
        Assert.That(Plan(space, Element(FilterOperator.Equals, Encode(absolute), Literal(new UaVariant(UaBuiltInType.Int32, new[] { 10 }, true)))).Matches(Event(default)), Is.True);
        var duplicate = new UaNodeId("second-middle", 1);
        space.AddNode(new UaNode(duplicate, NodeClass.Object, new UaQualifiedName(1, "middle"), new UaLocalizedText("second"), typeDefinition: MiddleType));
        space.AddReference(Source, UaNodeIds.HasComponent, duplicate);
        var ambiguous = new AttributeOperand
        {
            NodeId = SourceType,
            AttributeId = UaAttributeIds.NodeId,
            BrowsePath = new RelativePath { Elements = new[] { Step("middle") } }
        };
        Assert.That(Plan(space, Element(FilterOperator.IsNull, Encode(ambiguous))).Matches(Event(Source)), Is.True);
        absolute.AttributeId = UaAttributeIds.DisplayName;
        var invalid = Plan(space, Element(FilterOperator.IsNull, Encode(absolute)));
        Assert.That(invalid.Status, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        Assert.That(invalid.Result.WhereClauseResult.ElementResults![0].OperandStatusCodes![0], Is.EqualTo(UaStatusCodes.BadIndexRangeInvalid));
    }

    /// <summary>
    /// 简单 AttributeOperand 从不可变事件快照读取，常规瞬态事件不必为每个字段创建运行时节点。
    /// </summary>
    [Test]
    public void AttributeEventFieldsUseSnapshotsWithoutAnInstance()
    {
        var field = new AttributeOperand
        {
            NodeId = UaNodeIds.BaseEventType,
            AttributeId = UaAttributeIds.Value,
            BrowsePath = new RelativePath { Elements = new[] { new RelativePathElement { TargetName = new UaQualifiedName(0, "Severity") } } }
        };
        Assert.That(Plan(Model(), Element(FilterOperator.Equals, Encode(field), Literal(UaVariant.FromUInt16(500)))).Matches(Event(default)), Is.True);
        field.BrowsePath.Elements![0].ReferenceTypeId = UaNodeIds.HasProperty;
        Assert.That(Plan(Model(), Element(FilterOperator.Equals, Encode(field), Literal(UaVariant.FromUInt16(500)))).Matches(Event(default)), Is.True);
        field.BrowsePath.Elements[0].ReferenceTypeId = UaNodeIds.HasComponent;
        Assert.That(Plan(Model(), Element(FilterOperator.Equals, Encode(field), Literal(UaVariant.FromUInt16(500)))).Status,
            Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
    }

    /// <summary>
    /// 关系的可空参数允许标量转换，但数组不能被当作标量读取而使事件报告抛出异常。
    /// </summary>
    [Test]
    public void RelatedScalarOptionsRejectArrayValuesWithoutThrowing()
    {
        var space = Model();
        var flags = new UaVariant(UaBuiltInType.Boolean, new[] { true }, true);
        Assert.That(Plan(space, Related(SourceType, Node(MiddleType), default, flags, default)).Matches(Event(Source)), Is.False);
        var hops = new UaVariant(UaBuiltInType.Int32, new[] { 1 }, true);
        Assert.That(Plan(space, Related(SourceType, Node(MiddleType), hops, default, default)).Matches(Event(Source)), Is.False);
        Assert.That(Plan(space, Related(SourceType, Node(MiddleType), default, default, flags)).Matches(Event(Source)), Is.False);
    }

    /// <summary>
    /// 超预算不是 Boolean false 的成功计算，外层 Not 不能将超预算转成接纳；工作区结束后可以正常复用。
    /// </summary>
    [Test]
    public void CyclicRelationWorkIsBoundedAndCannotBeNegatedIntoAMatch()
    {
        var space = Model();
        var plan = Plan(space,
            Element(FilterOperator.Not, Encode(new ElementOperand { Index = 1 })),
            Related(SourceType, Node(MiddleType), UaVariant.FromInt32(100000), default, default));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Matches(Event(Source)), Is.False);
        Assert.That(plan.Matches(Event(Other)), Is.True);
        Assert.That(plan.Matches(Event(Source)), Is.False);
    }

    /// <summary>
    /// 模型含类型继承、引用继承、菱形、循环以及无关节点，所有边均通过生产 AddReference 安装。
    /// </summary>
    private static UaAddressSpace Model()
    {
        var space = new UaAddressSpace("urn:event-graph-tests");
        foreach (var type in new[] { SourceType, MiddleType, TargetType, DerivedType })
        {
            space.AddNode(new UaNode(type, NodeClass.ObjectType, new UaQualifiedName(1, type.StringIdentifier), new UaLocalizedText(type.StringIdentifier)));
            space.AddReference(type == DerivedType ? TargetType : UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, type);
        }
        foreach (var item in new[] { (Source, SourceType), (Middle, MiddleType), (Target, DerivedType), (Other, TargetType) })
            space.AddNode(new UaNode(item.Item1, NodeClass.Object, new UaQualifiedName(1, item.Item1.StringIdentifier),
                new UaLocalizedText(item.Item1.StringIdentifier), typeDefinition: item.Item2));
        space.AddNode(new UaNode(View, NodeClass.View, new UaQualifiedName(1, "view"), new UaLocalizedText("view")));
        space.AddNode(new UaNode(Relation, NodeClass.ReferenceType, new UaQualifiedName(1, "relation"), new UaLocalizedText("relation")));
        space.AddReference(UaNodeIds.HasComponent, UaNodeIds.HasSubtype, Relation);
        space.AddNode(new UaNode(Samples, NodeClass.Variable, new UaQualifiedName(1, "samples"), new UaLocalizedText("samples"), UaNodeIds.Int32,
            new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 10, 20, 30 }, true)), valueRank: UaValueRanks.OneDimension));
        space.AddReference(Source, UaNodeIds.HasComponent, Middle);
        space.AddReference(Middle, Relation, Target);
        space.AddReference(Target, UaNodeIds.HasComponent, Source);
        space.AddReference(Target, UaNodeIds.HasProperty, Samples);
        space.AddReference(View, UaNodeIds.Organizes, Source);
        space.AddReference(View, UaNodeIds.Organizes, Middle);
        return space;
    }

    /// <summary>
    /// 所有图条件都经过生成的扩展对象编解码入口，而非直接替换已编译操作数。
    /// </summary>
    private static UaEventFilterPlan Plan(UaAddressSpace space, params ContentFilterElement[] elements) => new(new EventFilter
    {
        SelectClauses = new[] { new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
            BrowsePath = new[] { new UaQualifiedName(0, "Severity") } } },
        WhereClause = new ContentFilter { Elements = elements }
    }, space);

    /// <summary>
    /// 事件来源始终为 Server，使实例与来源不能被实现混用。
    /// </summary>
    private static UaEvent Event(UaNodeId instance) => new(UaNodeIds.BaseEventType, UaNodeIds.Server, "Server", DateTime.UnixEpoch,
        new UaLocalizedText("graph"), 500, instanceId: instance);

    /// <summary>
    /// 条件固定使用 HasComponent，操作数分别控制跳数、类型子类及引用子类。
    /// </summary>
    private static ContentFilterElement Related(UaNodeId sourceType, UaExtensionObject target, UaVariant hops, UaVariant types, UaVariant references)
        => Element(FilterOperator.RelatedTo, Node(sourceType), target, Node(UaNodeIds.HasComponent), Literal(hops), Literal(types), Literal(references));

    /// <summary>
    /// 路径默认匹配 HasComponent 及其子类，标准属性步骤显式指定 HasProperty。
    /// </summary>
    private static RelativePathElement Step(string name, UaNodeId reference = default) => new()
    {
        ReferenceTypeId = reference.IsNull ? UaNodeIds.HasComponent : reference,
        IncludeSubtypes = true,
        TargetName = new UaQualifiedName(1, name)
    };

    /// <summary>
    /// 元素只保存标准 DTO，编码和合法性检查均由实际生产入口执行。
    /// </summary>
    private static ContentFilterElement Element(FilterOperator operation, params UaExtensionObject[] args) => new() { FilterOperator = operation, FilterOperands = args };
    /// <summary>
    /// 图身份用显式 NodeId 标签，避免被转换为普通字符串。
    /// </summary>
    private static UaExtensionObject Node(UaNodeId node) => Literal(new UaVariant(UaBuiltInType.NodeId, node));
    /// <summary>
    /// 默认 Variant 被编码为合法空字面量，用于标准可空参数。
    /// </summary>
    private static UaExtensionObject Literal(UaVariant value) => Encode(new LiteralOperand { Value = value });
    /// <summary>
    /// 测试操作数经源生成 codec 往返，覆盖实际生产模型形状。
    /// </summary>
    private static UaExtensionObject Encode(IUaEncodable value) => UaMessageEncoding.EncodeExtension(value);
}
