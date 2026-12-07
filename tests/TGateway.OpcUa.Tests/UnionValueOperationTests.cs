using System;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// Union 复制与比较始终消费实际选中字段，并保留独占数组、递归深度和逻辑预算。
/// </summary>
public sealed class UnionValueOperationTests
{
    /// <summary>
    /// 应用类型位于标准命名空间后的首个命名空间。
    /// </summary>
    private const ushort ModelNamespaceIndex = 1;

    /// <summary>
    /// 空 Union、选中 null 以及首末可变分支分别验证，比较不能修改原值或合并选择状态。
    /// </summary>
    [TestCase("Empty")]
    [TestCase("Null")]
    [TestCase("First")]
    [TestCase("Last")]
    public void SelectedBranchKeepsOwnershipAndPresence(string shape)
    {
        var descriptor = CreateDescriptor();
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor);
        byte[] source = [3, 5, 8];
        if (shape != "Empty") value[shape == "First" ? 0 : 2] = shape == "Null" ? null : source;
        var copy = registry.DeepClone(value);
        Assert.That(copy, Is.Not.SameAs(value));
        Assert.That(copy.UnionSwitch, Is.EqualTo(value.UnionSwitch));
        Assert.That(registry.ContentEquals(value, copy), Is.True);
        for (var index = 0; index < descriptor.Fields.Count; index++)
            Assert.That(copy.IsPresent(index), Is.EqualTo(value.IsPresent(index)));
        if (shape is "First" or "Last")
        {
            var index = shape == "First" ? 0 : 2;
            var bytes = (byte[])copy[index]!;
            Assert.That(bytes, Is.Not.SameAs(source));
            Assert.That(bytes, Is.EqualTo(source));
            bytes[0] = byte.MaxValue;
            Assert.That(source[0], Is.EqualTo(3));
            Assert.That(registry.ContentEquals(value, copy), Is.False);
        }
        var alternate = new UaStructureValue(descriptor) { [1] = null };
        Assert.That(registry.ContentEquals(value, alternate), Is.False);
    }

    /// <summary>
    /// 相同对象仍按实际 Union 子结构递归，循环不能凭引用相同跳过深度检查。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RecursiveSelectedBranchEnforcesDepthAndRecovers(bool compare)
    {
        var typeId = new UaNodeId("RecursiveUnion", ModelNamespaceIndex);
        var descriptor = new UaTypeDescriptor(typeId, new UaNodeId("RecursiveUnion.Binary", ModelNamespaceIndex),
            "RecursiveUnion", UaTypeKind.Union, new[] { new UaFieldDescriptor("Next", typeId) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor);
        value[0] = value;
        var limits = new UaEncodingLimits(maxDepth: 3);
        var exception = compare
            ? Assert.Throws<UaException>(() => registry.ContentEquals(value, value, limits))
            : Assert.Throws<UaException>(() => registry.DeepClone(value, limits));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        value.Unset("Next");
        var copy = registry.DeepClone(value, limits);
        Assert.That(registry.ContentEquals(value, copy, limits), Is.True);
    }

    /// <summary>
    /// 未选分支仍计入既有逻辑预算，选中字段的无效存储也必须由真实字段校验拒绝。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SelectedBranchRetainsBudgetAndTypeValidation(bool compare)
    {
        var descriptor = CreateDescriptor();
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor) { [2] = new byte[] { 1 } };
        var limits = new UaEncodingLimits(maxMessageLength: 100, maxByteStringLength: 100);
        var quota = compare
            ? Assert.Throws<UaException>(() => registry.ContentEquals(value, value, limits))
            : Assert.Throws<UaException>(() => registry.DeepClone(value, limits));
        Assert.That(quota!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        value[2] = "Invalid ByteString storage";
        var invalid = compare
            ? Assert.Throws<UaException>(() => registry.ContentEquals(value, value))
            : Assert.Throws<UaException>(() => registry.DeepClone(value));
        Assert.That(invalid!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        value[2] = null;
        Assert.That(registry.ContentEquals(value, registry.DeepClone(value)), Is.True);
    }

    /// <summary>
    /// 三个同型分支允许首末切换，模型实例在一次测试中由同一个注册器持有。
    /// </summary>
    private static UaTypeDescriptor CreateDescriptor()
        => new(new UaNodeId("ByteChoice", ModelNamespaceIndex), new UaNodeId("ByteChoice.Binary", ModelNamespaceIndex),
            "ByteChoice", UaTypeKind.Union, new[] { new UaFieldDescriptor("First", UaNodeIds.ByteString),
                new UaFieldDescriptor("Middle", UaNodeIds.ByteString), new UaFieldDescriptor("Last", UaNodeIds.ByteString) });
}
