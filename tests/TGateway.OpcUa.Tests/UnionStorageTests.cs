using System;
using System.Globalization;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 验证大型 Union 的单分支存储、显式空值、非法访问及实例分配不随休眠字段增长。
/// </summary>
public sealed class UnionStorageTests
{
    /// <summary>
    /// 测试业务模型固定使用标准命名空间之后的第一个应用目录项。
    /// </summary>
    private const ushort ModelNamespaceIndex = 1;

    /// <summary>
    /// 描述器预先建立，实例分配只计容器与选中字段存储，不把共享类型计划重复计入。
    /// </summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(32)]
    [TestCase(1000)]
    [TestCase(10000)]
    [NonParallelizable]
    public void CreatingUnionValuesDoesNotAllocateForEveryInactiveField(int fields)
    {
        const int count = 16;
        const int maximumBytesPerValue = 64;
        var descriptor = CreateDescriptor(fields);
        _ = new UaStructureValue(descriptor);
        var values = new UaStructureValue[count];
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < values.Length; index++) values[index] = new UaStructureValue(descriptor);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(bytes, Is.LessThanOrEqualTo(count * maximumBytesPerValue));
        foreach (var value in values) Assert.That(value.UnionSwitch, Is.Zero);
        GC.KeepAlive(values);
    }

    /// <summary>
    /// 跨首、中、末字段及同一字段重复赋值时，旧值和存在位均不能留在休眠分支。
    /// </summary>
    [Test]
    public void ReplacingSelectedBranchClearsAllOtherLogicalFields()
    {
        var descriptor = CreateDescriptor(1000);
        var value = new UaStructureValue(descriptor);
        foreach (var selected in new[] { 0, 500, 999, 500, 500 })
        {
            var text = "Selected." + selected.ToString(CultureInfo.InvariantCulture);
            value[selected] = text;
            Assert.That(value.UnionSwitch, Is.EqualTo((uint)selected + 1));
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                Assert.That(value.IsPresent(index), Is.EqualTo(index == selected));
                Assert.That(value[index], Is.EqualTo(index == selected ? text : null));
            }
        }
        value[500] = null;
        Assert.That(value.IsPresent(500), Is.True);
        Assert.That(value[500], Is.Null);
        value.Unset("Field0");
        Assert.That(value.UnionSwitch, Is.EqualTo(501));
        Assert.That(value.IsPresent(500), Is.True);
        value.Unset("Field500");
        Assert.That(value.UnionSwitch, Is.Zero);
        Assert.That(value.IsPresent(500), Is.False);
        value[999] = "Reused";
        Assert.That(value[999], Is.EqualTo("Reused"));
        Assert.That(value.UnionSwitch, Is.EqualTo(1000));
    }

    /// <summary>
    /// 索引读写的原有异常类别保持一致，拒绝访问不能清除已经选中的分支。
    /// </summary>
    [TestCase(-1)]
    [TestCase(3)]
    [TestCase(int.MaxValue)]
    public void InvalidIndicesPreserveTheSelectedBranch(int index)
    {
        var value = new UaStructureValue(CreateDescriptor(3)) { [1] = "Retained" };
        Assert.Throws<IndexOutOfRangeException>(() => _ = value[index]);
        Assert.Throws<IndexOutOfRangeException>(() => value.IsPresent(index));
        Assert.Throws<ArgumentOutOfRangeException>(() => value[index] = "Rejected");
        Assert.That(value.UnionSwitch, Is.EqualTo(2));
        Assert.That(value[1], Is.EqualTo("Retained"));
        Assert.That(value.IsPresent(1), Is.True);
    }

    /// <summary>
    /// 大型 Union 的末分支通过 Binary、JSON、XML 和深复制保留独占数组及选中状态。
    /// </summary>
    [TestCase("Binary")]
    [TestCase("Json")]
    [TestCase("Xml")]
    [TestCase("Clone")]
    public void LastMutableBranchRoundTripsWithIndependentOwnership(string format)
    {
        const int count = 1000;
        const string modelNamespace = "urn:tgateway:union-storage";
        var fields = new UaFieldDescriptor[count];
        for (var index = 0; index < fields.Length; index++)
            fields[index] = new UaFieldDescriptor("Field" + index.ToString(CultureInfo.InvariantCulture), UaNodeIds.ByteString);
        var descriptor = new UaTypeDescriptor(new UaNodeId("MutableUnion", ModelNamespaceIndex), new UaNodeId("MutableUnion.Binary", ModelNamespaceIndex),
            "MutableUnion", UaTypeKind.Union, fields, namespaceUri: modelNamespace,
            xmlEncodingId: new UaNodeId("MutableUnion.Xml", ModelNamespaceIndex));
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, modelNamespace });
        byte[] input = [1, 2, 3, 4];
        var value = new UaStructureValue(descriptor) { [count - 1] = input };
        var copy = format switch
        {
            "Binary" => registry.Decode(registry.Encode(value))!,
            "Json" => registry.DecodeJson(descriptor.DataTypeId, registry.EncodeJson(value, context), context),
            "Xml" => registry.DecodeXml(descriptor.DataTypeId, registry.EncodeXml(value, context), context),
            "Clone" => registry.DeepClone(value),
            _ => throw new InvalidOperationException("Unknown union round-trip format.")
        };
        Assert.That(registry.ContentEquals(value, copy), Is.True);
        Assert.That(copy.UnionSwitch, Is.EqualTo(count));
        Assert.That(copy.IsPresent(count - 1), Is.True);
        Assert.That(copy[0], Is.Null);
        var bytes = (byte[])copy[count - 1]!;
        Assert.That(bytes, Is.Not.SameAs(input));
        input[0] = byte.MaxValue;
        Assert.That(bytes, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        Assert.That(registry.ContentEquals(value, copy), Is.False);
        value[0] = null;
        Assert.That(value[count - 1], Is.Null);
        Assert.That(copy[count - 1], Is.SameAs(bytes));
    }

    /// <summary>
    /// 单槽存储降低物理分配，但解码与深复制仍按当前协议合同扣除声明字段的逻辑预算。
    /// </summary>
    [Test]
    public void CompactStorageDoesNotRelaxLogicalAllocationQuotas()
    {
        var descriptor = CreateDescriptor(1000);
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor) { [999] = "Value" };
        var encoded = registry.Encode(value);
        var limits = new UaEncodingLimits(maxMessageLength: 1024, maxByteStringLength: 1024);
        Assert.That(Assert.Throws<UaException>(() => registry.Decode(encoded, limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => registry.DeepClone(value, limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(value.UnionSwitch, Is.EqualTo(1000));
        Assert.That(value[999], Is.EqualTo("Value"));
        Assert.That(registry.Decode(encoded)![999], Is.EqualTo("Value"));
    }

    /// <summary>
    /// 共享计划按真实字段上限建立，全部分支使用同一文本类型以隔离实例存储成本。
    /// </summary>
    private static UaTypeDescriptor CreateDescriptor(int count)
    {
        var fields = new UaFieldDescriptor[count];
        for (var index = 0; index < fields.Length; index++)
            fields[index] = new UaFieldDescriptor("Field" + index.ToString(CultureInfo.InvariantCulture), UaNodeIds.String);
        return new UaTypeDescriptor(new UaNodeId("Union.Storage", ModelNamespaceIndex), new UaNodeId("Union.Storage.Binary", ModelNamespaceIndex),
            "UnionStorage", UaTypeKind.Union, fields);
    }
}
