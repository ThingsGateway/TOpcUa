using System;

using NUnit.Framework;

using TOpcUa.Models;

namespace TOpcUa.Tests;

/// <summary>
/// 运行时描述器的深复制和比较固定当前模型快照，与生成 codec 交叉验证内容与所有权。
/// </summary>
public sealed class ComplexValueOperationTests
{
    /// <summary>
    /// 单个目录覆盖生成模型所需的完整跨文件 URI 闭包。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:generated:main", "urn:test:generated:metadata" };

    /// <summary>
    /// 运行时复制保留嵌套 Union、整数边界及可选存在位，修改副本数组不能改变原始线正文。
    /// </summary>
    [Test]
    public void RuntimeClonePreservesWireContentAndOwnsNestedArrays()
    {
        var model = new FixtureModel(Namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var original = model.EncodeFrame(new FixtureModel.FrameValue
        {
            Sequence = 42,
            State = (FixtureModel.ModeValue)int.MinValue,
            Counter = ulong.MaxValue,
            Choice = new FixtureModel.ChoiceValue { Selection = FixtureModel.ChoiceSelection.Values, Values = new[] { 1, 2 } },
            Samples = Array.Empty<int>(),
            HasNote = true,
            Note = null
        });
        var value = registry.Decode(original)!;
        var clone = registry.DeepClone(value);
        Assert.That(registry.ContentEquals(value, clone), Is.True);
        Assert.That(registry.Encode(clone).Body, Is.EqualTo(original.Body));
        Assert.That(clone, Is.Not.SameAs(value));
        Assert.That(clone["Choice"], Is.Not.SameAs(value["Choice"]));
        var copyArray = (int[])((UaStructureValue)clone["Choice"]!)["Values"]!;
        Assert.That(copyArray, Is.Not.SameAs(((UaStructureValue)value["Choice"]!)["Values"]));
        copyArray[0] = 99;
        Assert.That(registry.ContentEquals(value, clone), Is.False);
        Assert.That(registry.Encode(value).Body, Is.EqualTo(original.Body));
        clone["Choice"] = new UaStructureValue(model.Choice) { ["Values"] = new[] { 1, 2 } };
        clone.Unset("Note");
        Assert.That(registry.ContentEquals(value, clone), Is.False);
        clone["Note"] = null;
        Assert.That(registry.ContentEquals(value, clone), Is.True);
        Assert.That(registry.ContentEquals(null, null), Is.True);
        Assert.That(registry.ContentEquals(value, null), Is.False);
    }

    /// <summary>
    /// 结构矩阵与嵌套 Variant 都获得独占正文，并且不额外占用描述器普通标量的递归层数。
    /// </summary>
    [Test]
    public void RuntimeMatricesAndWrappersUseTheSharedOperationContext()
    {
        var leafId = new UaNodeId("Leaf", 1);
        var leaf = new UaTypeDescriptor(leafId, new UaNodeId("Leaf.Binary", 1), "Leaf", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Bytes", UaNodeIds.ByteString) });
        var root = new UaTypeDescriptor(new UaNodeId("Root", 1), new UaNodeId("Root.Binary", 1), "Root", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Leaves", leafId, true, ArrayRank: 2), new UaFieldDescriptor("Numbers", UaNodeIds.UInt64, true, ArrayRank: 2),
                new UaFieldDescriptor("Raw", UaNodeIds.BaseDataType) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { leaf, root });
        var bytes = new byte[] { 1, 2 };
        var value = new UaStructureValue(root)
        {
            ["Leaves"] = new UaMatrix(new[] { new UaStructureValue(leaf) { ["Bytes"] = bytes } }, new[] { 1, 1 }),
            ["Numbers"] = new UaMatrix(new[] { ulong.MaxValue, 7UL }, new[] { 1, 2 }),
            ["Raw"] = new UaVariant(UaBuiltInType.ByteString, bytes)
        };
        var clone = registry.DeepClone(value, new UaEncodingLimits(maxDepth: 2));
        Assert.That(registry.ContentEquals(value, clone, new UaEncodingLimits(maxDepth: 2)), Is.True);
        var copiedLeaf = ((UaStructureValue[])((UaMatrix)clone["Leaves"]!).Values)[0];
        Assert.That(copiedLeaf["Bytes"], Is.Not.SameAs(bytes));
        Assert.That(((UaVariant)clone["Raw"]!).Value, Is.Not.SameAs(bytes));
        ((byte[])copiedLeaf["Bytes"]!)[0] = 99;
        Assert.That(bytes, Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(registry.ContentEquals(value, clone), Is.False);
        clone["Leaves"] = value["Leaves"];
        clone["Numbers"] = new UaMatrix(new[] { ulong.MaxValue, 7UL }, new[] { 2, 1 });
        Assert.That(registry.ContentEquals(value, clone), Is.False);
    }

    /// <summary>
    /// 位集合的元数据不参与正文变换，UInt64 最高位和两个字节串保持准确存储。
    /// </summary>
    [Test]
    public void RuntimeOptionSetCloneKeepsFlagsAndRawBitValidity()
    {
        var model = new OptionSetsModel(new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:options" });
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var value = registry.Decode(model.EncodePacket(new OptionSetsModel.PacketValue
        {
            Long = (OptionSetsModel.LongFlagsValue)ulong.MaxValue,
            Longs = new[] { OptionSetsModel.LongFlagsValue.High },
            Extended = new OptionSetsModel.ExtendedFlagsValue { Value = new byte[] { 128 }, ValidBits = null }
        }))!;
        var clone = registry.DeepClone(value);
        Assert.That(registry.ContentEquals(value, clone), Is.True);
        Assert.That(clone["Long"], Is.EqualTo(ulong.MaxValue));
        Assert.That(clone["Longs"], Is.Not.SameAs(value["Longs"]));
        ((UaStructureValue)clone["Extended"]!)["ValidBits"] = Array.Empty<byte>();
        Assert.That(registry.ContentEquals(value, clone), Is.False);
        Assert.That(((UaStructureValue)value["Extended"]!)["ValidBits"], Is.Null);
    }

    /// <summary>
    /// 失效值不能用于新目录的复制或比较，错误内联结构和错误数组存储也不能被静默接受。
    /// </summary>
    [Test]
    public void StaleAndMismatchedDescriptorsAreRejected()
    {
        var model = new FixtureModel(Namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors);
        var value = new UaStructureValue(model.Frame) { ["Choice"] = new UaStructureValue(model.Base) };
        Assert.That(Assert.Throws<UaException>(() => registry.DeepClone(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        value["Choice"] = new UaStructureValue(model.Choice);
        value["Samples"] = new long[] { 1 };
        Assert.That(Assert.Throws<UaException>(() => registry.DeepClone(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        value["Samples"] = null;
        var clone = registry.DeepClone(value);
        registry.Clear();
        registry.Register(new FixtureModel(Namespaces).Descriptors);
        Assert.That(Assert.Throws<UaException>(() => registry.DeepClone(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.ContentEquals(value, clone))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// 循环结构必须受深度限制，多个单独合法的 ByteString 也不能绕过累计复制和扫描预算。
    /// </summary>
    [Test]
    public void RuntimeCyclesAndAggregateBudgetsAreBounded()
    {
        var nodeId = new UaNodeId("Recursive", 1);
        var descriptor = new UaTypeDescriptor(nodeId, new UaNodeId("Recursive.Binary", 1), "Recursive", UaTypeKind.OptionalStructure,
            new[] { new UaFieldDescriptor("Next", nodeId, IsOptional: true), new UaFieldDescriptor("First", UaNodeIds.ByteString),
                new UaFieldDescriptor("Second", UaNodeIds.ByteString) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor);
        value["Next"] = value;
        Assert.That(Assert.Throws<UaException>(() => registry.DeepClone(value, new UaEncodingLimits(maxDepth: 3)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => registry.ContentEquals(value, value, new UaEncodingLimits(maxDepth: 3)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        value.Unset("Next");
        value["First"] = new byte[40];
        value["Second"] = new byte[40];
        var limits = new UaEncodingLimits(maxMessageLength: 200, maxByteStringLength: 64);
        Assert.That(Assert.Throws<UaException>(() => registry.DeepClone(value, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => registry.ContentEquals(value, value, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(registry.ContentEquals(value, registry.DeepClone(value)), Is.True);
    }
}
