using System;

using TGateway.OpcUa.Validation.Models;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// 使用真实源生成绑定展示注册表的模型版本切换、旧值拒绝和独立移除。
/// </summary>
internal static class SampleModelLifecycle
{
    /// <summary>
    /// 描述器绑定当前 URI 表；替换重新创建计划，旧目录快照保持完整，移除释放两个身份索引。
    /// </summary>
    internal static void Verify()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:sample:application", SampleCSharpModel.NamespaceUri };
        var initial = new CSharpBindings(namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.InstallModels(new[] { new UaComplexTypeModel(SampleCSharpModel.NamespaceUri, "1.0", initial.Descriptors) });
        var value = new CSharpBindings.CSharpMeasurementValue { Sequence = ulong.MaxValue, Samples = Array.Empty<double>(), HasLabel = true, Label = null };
        var original = initial.EncodeCSharpMeasurement(value);
        var previous = registry.Decode(original)!;
        var snapshot = registry.GetModels();
        var next = new CSharpBindings(namespaces);
        registry.InstallModels(new[] { new UaComplexTypeModel(SampleCSharpModel.NamespaceUri, "2.0", next.Descriptors) });
        if (snapshot[0].Version != "1.0" || registry.GetModels()[0].Version != "2.0")
        {
            throw new InvalidOperationException("Model version snapshots changed unexpectedly.");
        }
        var rejected = false;
        try
        {
            registry.Encode(previous);
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadTypeMismatch)
        {
            rejected = true;
        }
        if (!rejected)
        {
            throw new InvalidOperationException("A retired value descriptor was accepted after replacement.");
        }
        var current = registry.Decode(next.EncodeCSharpMeasurement(value))!;
        if (current["Sequence"] is not ulong sequence || sequence != ulong.MaxValue
            || !current.IsPresent(current.Descriptor.GetFieldIndex("Label")) || current["Label"] != null
            || registry.Encode(current).Body is not { } body || !body.AsSpan().SequenceEqual(original.Body))
        {
            throw new InvalidOperationException("The replacement model lost its value or presence contract.");
        }
        registry.RemoveModels(new[] { SampleCSharpModel.NamespaceUri });
        if (registry.GetModels().Count != 0 || registry.TryGet(next.CSharpMeasurementDataTypeId, out _) || registry.Decode(original) != null)
        {
            throw new InvalidOperationException("Model removal retained a type or encoding identity.");
        }
        var stableIdentity = new UaTextEncodingContext(namespaces).FormatNodeId(initial.CSharpMeasurementDataTypeId);
        var reorderedNamespaces = new[] { UaBinarySchema.UaNamespaceUri, SampleCSharpModel.NamespaceUri, "urn:sample:application" };
        var rebound = new CSharpBindings(reorderedNamespaces);
        var textContext = new UaTextEncodingContext(reorderedNamespaces);
        if (textContext.ParseNodeId(stableIdentity) != rebound.CSharpMeasurementDataTypeId)
        {
            throw new InvalidOperationException("A stable type URI did not resolve to the rebound session index.");
        }
        registry.InstallModels(new[] { new UaComplexTypeModel(SampleCSharpModel.NamespaceUri, "3.0", rebound.Descriptors) });
        var reboundValue = registry.Decode(rebound.EncodeCSharpMeasurement(value));
        if (registry.Decode(original) != null || reboundValue?["Sequence"] is not ulong reboundSequence || reboundSequence != ulong.MaxValue)
        {
            throw new InvalidOperationException("Rebinding reused a retired encoding identity or lost the current value.");
        }
        registry.RemoveModels(new[] { SampleCSharpModel.NamespaceUri });
    }
}
