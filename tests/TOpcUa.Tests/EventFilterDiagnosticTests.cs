using System;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 校验过滤计划延迟创建诊断数组时仍保留每个字段的位置和成功状态。
/// </summary>
public sealed class EventFilterDiagnosticTests
{
    /// <summary>
    /// 首个、末个及中间失败都必须填入原位置，未失败的字段仍以 Good 对齐。
    /// </summary>
    [TestCase(0)]
    [TestCase(2)]
    [TestCase(4)]
    public void FailedSelectionRetainsEveryDiagnosticPosition(int failureIndex)
    {
        var clauses = new SimpleAttributeOperand[5];
        for (var index = 0; index < clauses.Length; index++)
            clauses[index] = new SimpleAttributeOperand
            {
                TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value,
                BrowsePath = new[] { new UaQualifiedName(0, index == failureIndex ? "MissingField" : "Severity") }
            };
        var plan = new UaEventFilterPlan(new EventFilter { SelectClauses = clauses }, new UaAddressSpace("urn:tests:event-filter-diagnostics"));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Result.SelectClauseResults, Has.Length.EqualTo(clauses.Length));
        var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "source", DateTime.UnixEpoch,
            new UaLocalizedText("message"), 700);
        var selected = plan.Select(value);
        Assert.That(plan.Matches(value), Is.True);
        for (var index = 0; index < clauses.Length; index++)
        {
            Assert.That(plan.Result.SelectClauseResults![index], Is.EqualTo(index == failureIndex
                ? UaStatusCodes.BadNodeIdUnknown : UaStatusCodes.Good));
            if (index == failureIndex)
                Assert.That(selected[index].Type, Is.EqualTo(UaBuiltInType.Null));
            else
                Assert.That(selected[index].GetUInt16(), Is.EqualTo(700));
        }
    }

    /// <summary>
    /// 没有条件的合法投影返回空诊断，输入路径改变也不能影响已编译的字段。
    /// </summary>
    [Test]
    public void SuccessfulSelectionKeepsEmptyDiagnosticsAndCapturedFields()
    {
        var path = new[] { new UaQualifiedName(0, "Severity") };
        var plan = new UaEventFilterPlan(new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand
            { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value, BrowsePath = path } }
        }, new UaAddressSpace("urn:tests:event-filter-diagnostics"));
        path[0] = new UaQualifiedName(0, "MissingField");
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(plan.Result.SelectClauseResults, Is.Empty);
        Assert.That(plan.Result.WhereClauseResult.ElementResults, Is.Empty);
        var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "source", DateTime.UnixEpoch,
            new UaLocalizedText("message"), 700);
        Assert.That(plan.Matches(value), Is.True);
        Assert.That(plan.Select(value)[0].GetUInt16(), Is.EqualTo(700));
    }

    /// <summary>
    /// 空选择仍然拒绝事件，复用空工作区不能把原有无效过滤器变成匹配全部。
    /// </summary>
    [Test]
    public void EmptySelectionRemainsInvalid()
    {
        var plan = new UaEventFilterPlan(new EventFilter(), new UaAddressSpace("urn:tests:event-filter-diagnostics"));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        Assert.That(plan.Result.SelectClauseResults, Is.Empty);
        Assert.That(plan.Result.WhereClauseResult.ElementResults, Is.Empty);
        var value = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "source", DateTime.UnixEpoch,
            new UaLocalizedText("message"), 700);
        Assert.That(plan.Matches(value), Is.False);
        Assert.That(plan.Select(value), Is.Empty);
    }

    /// <summary>
    /// 后续元素失败时也必须补齐此前成功元素的操作数诊断，并保持每个原始位置。
    /// </summary>
    [TestCase(0)]
    [TestCase(2)]
    [TestCase(4)]
    public void FailedElementRetainsEveryElementAndOperandPosition(int failureIndex)
    {
        var elements = new ContentFilterElement[5];
        for (var index = 0; index < elements.Length; index++)
        {
            elements[index] = new ContentFilterElement
            {
                FilterOperator = index == failureIndex ? FilterOperator.Not : FilterOperator.Equals,
                FilterOperands = new[]
                {
                    UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromInt32(1) }),
                    UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromInt32(1) })
                }
            };
        }
        var plan = new UaEventFilterPlan(new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "Severity") } } },
            WhereClause = new ContentFilter { Elements = elements }
        }, new UaAddressSpace("urn:tests:event-filter-diagnostics"));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        var results = plan.Result.WhereClauseResult.ElementResults;
        Assert.That(results, Has.Length.EqualTo(elements.Length));
        for (var index = 0; index < elements.Length; index++)
        {
            Assert.That(results![index].StatusCode, Is.EqualTo(index == failureIndex
                ? UaStatusCodes.BadFilterOperandCountMismatch : UaStatusCodes.Good));
            Assert.That(results[index].OperandStatusCodes, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        }
    }

    /// <summary>
    /// 单个操作数失败仅改变其自身位置，空操作数组与成功元素仍返回各自原有长度。
    /// </summary>
    [Test]
    public void FailedOperandKeepsMixedDiagnosticLengths()
    {
        var literal = UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromInt32(1) });
        var missing = UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand
        {
            TypeDefinitionId = UaNodeIds.BaseEventType,
            AttributeId = UaAttributeIds.Value,
            BrowsePath = new[] { new UaQualifiedName(0, "MissingField") }
        });
        var plan = new UaEventFilterPlan(new EventFilter
        {
            SelectClauses = new[] { new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "Severity") } } },
            WhereClause = new ContentFilter
            {
                Elements = new[]
            {
                new ContentFilterElement { FilterOperator = FilterOperator.IsNull, FilterOperands = new[] { literal } },
                new ContentFilterElement { FilterOperator = FilterOperator.Not, FilterOperands = Array.Empty<UaExtensionObject>() },
                new ContentFilterElement { FilterOperator = FilterOperator.Equals, FilterOperands = new[] { literal, missing } }
            }
            }
        }, new UaAddressSpace("urn:tests:event-filter-diagnostics"));
        Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.BadEventFilterInvalid));
        var results = plan.Result.WhereClauseResult.ElementResults;
        Assert.That(results, Has.Length.EqualTo(3));
        Assert.That(results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(results[0].OperandStatusCodes, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadFilterOperandCountMismatch));
        Assert.That(results[1].OperandStatusCodes, Is.Empty);
        Assert.That(results[2].StatusCode, Is.EqualTo(UaStatusCodes.BadFilterOperandInvalid));
        Assert.That(results[2].OperandStatusCodes, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown }));
    }
}
