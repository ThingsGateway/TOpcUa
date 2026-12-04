using System;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 验证 AOT 描述器在可选字段、Union、嵌套及未知枚举数值下的线语义。
/// </summary>
public sealed class ComplexTypeTests
{
    /// <summary>
    /// 必填自引用的默认结构没有有限 Binary 表示，必须在配额内拒绝，不能栈溢出或无界创建默认容器。
    /// </summary>
    [Test]
    public void RequiredRecursiveDefaultsStopAtTheStructureDepthLimit()
    {
        var typeId = new UaNodeId("RequiredLoop", 1);
        var descriptor = new UaTypeDescriptor(typeId, new UaNodeId("RequiredLoop.Binary", 1), "RequiredLoop", UaTypeKind.Structure,
            new UaFieldDescriptor[] { new("Next", typeId) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor);
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(value, new UaEncodingLimits(maxDepth: 4)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var valid = new UaTypeDescriptor(new UaNodeId("Empty", 1), new UaNodeId("Empty.Binary", 1), "Empty", UaTypeKind.Structure);
        registry.Register(new[] { valid });
        Assert.That(registry.Encode(new UaStructureValue(valid)).Body, Is.Empty);
        Assert.That(value["Next"], Is.Null);
    }

    /// <summary>
    /// 缺少的可选字段与显式 null 保留不同存在位，继承后的固定字段顺序不改变。
    /// </summary>
    [Test]
    public void OptionalStructureDistinguishesAbsentAndNull()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId(100, 2), new UaNodeId(101, 2), "Sample", UaTypeKind.OptionalStructure,
            new[]
            {
                new UaFieldDescriptor("Id", UaNodeIds.UInt32),
                new UaFieldDescriptor("Name", UaNodeIds.String, IsOptional: true),
                new UaFieldDescriptor("Data", UaNodeIds.ByteString, IsOptional: true)
            });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor)
        {
            ["Id"] = 7u,
            ["Name"] = null
        };
        var encoded = registry.Encode(value);
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo("0100000007000000FFFFFFFF"));
        var decoded = registry.Decode(encoded)!;
        Assert.That(decoded.IsPresent(1), Is.True);
        Assert.That(decoded["Name"], Is.Null);
        Assert.That(decoded.IsPresent(2), Is.False);
        value.Unset("Name");
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("0000000007000000"));
    }

    /// <summary>
    /// Union 切换只编码选中字段，并清除旧分支强引用。
    /// </summary>
    [Test]
    public void UnionSwitchesAndRejectsUnknownBranch()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId(200, 2), new UaNodeId(201, 2), "Choice", UaTypeKind.Union,
            new[] { new UaFieldDescriptor("Text", UaNodeIds.String), new UaFieldDescriptor("Number", UaNodeIds.Int32) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor)
        {
            ["Text"] = "previous",
            ["Number"] = 42
        };
        Assert.That(value["Text"], Is.Null);
        Assert.That(value.UnionSwitch, Is.EqualTo(2));
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("020000002A000000"));
        var decoded = registry.Decode(registry.Encode(value))!;
        Assert.That(decoded["Number"], Is.EqualTo(42));
        Assert.Throws<UaException>(() => registry.Decode(new UaExtensionObject(descriptor.BinaryEncodingId, 1, new byte[] { 3, 0, 0, 0 })));
    }

    /// <summary>
    /// 嵌套结构数组、已知枚举的未知数值和 UInt64 极值同时保真。
    /// </summary>
    [Test]
    public void NestedArraysAndUnknownEnumValuesArePreserved()
    {
        var enumeration = new UaTypeDescriptor(new UaNodeId(300, 2), default, "Mode", UaTypeKind.Enumeration,
            enumMembers: new[] { new UaEnumMember("Known", 1) });
        var child = new UaTypeDescriptor(new UaNodeId(301, 2), new UaNodeId(302, 2), "Child", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Mode", enumeration.DataTypeId), new UaFieldDescriptor("Counter", UaNodeIds.UInt64) });
        var parent = new UaTypeDescriptor(new UaNodeId(303, 2), new UaNodeId(304, 2), "Parent", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Children", child.DataTypeId, true) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { parent, child, enumeration });
        var value = new UaStructureValue(parent)
        {
            [0] = new[]
            {
                new UaStructureValue(child)
                {
                    [0] = -99,
                    [1] = ulong.MaxValue
                }
            }
        };
        var decoded = registry.Decode(registry.Encode(value))!;
        var items = (UaStructureValue[])decoded[0]!;
        Assert.That(items[0][0], Is.EqualTo(-99));
        Assert.That(items[0][1], Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 类型批量注册失败时不得留下半个模型，错误依赖不能静默降级成 Variant。
    /// </summary>
    [Test]
    public void MissingDependencyRejectsEntireRegistration()
    {
        var valid = new UaTypeDescriptor(new UaNodeId(400, 2), new UaNodeId(401, 2), "Valid", UaTypeKind.Structure);
        var invalid = new UaTypeDescriptor(new UaNodeId(402, 2), new UaNodeId(403, 2), "Invalid", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Missing", new UaNodeId(999, 2)) });
        var registry = new UaComplexTypeRegistry();
        Assert.Throws<ArgumentException>(() => registry.Register(new[] { valid, invalid }));
        Assert.That(registry.TryGet(valid.DataTypeId, out _), Is.False);
    }

    /// <summary>
    /// 未知编码正文不破坏，嵌套结构使用同一深度配额避免无限递归。
    /// </summary>
    [Test]
    public void UnknownEncodingIsRetainedAndRecursiveValuesAreBounded()
    {
        var recursive = new UaTypeDescriptor(new UaNodeId(500, 2), new UaNodeId(501, 2), "Recursive", UaTypeKind.OptionalStructure,
            new[] { new UaFieldDescriptor("Next", new UaNodeId(500, 2), IsOptional: true) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { recursive });
        var value = new UaStructureValue(recursive);
        value[0] = value;
        Assert.Throws<UaException>(() => registry.Encode(value, new UaEncodingLimits(maxDepth: 5)));
        var unknown = new UaExtensionObject(new UaNodeId(999, 2), 1, new byte[] { 1, 2, 3 });
        Assert.That(registry.Decode(unknown), Is.Null);
        Assert.That(unknown.Body, Is.EqualTo(new byte[] { 1, 2, 3 }));
    }

    /// <summary>
    /// 非法索引不能清空当前 Union 值，失败操作必须保留原分支状态。
    /// </summary>
    [Test]
    public void InvalidUnionIndexPreservesSelectedValue()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId(600, 2), new UaNodeId(601, 2), "Choice", UaTypeKind.Union,
            new[] { new UaFieldDescriptor("Text", UaNodeIds.String) });
        var value = new UaStructureValue(descriptor) { [0] = "retained" };
        Assert.Throws<ArgumentOutOfRangeException>(() => value[1] = "invalid");
        Assert.That(value.UnionSwitch, Is.EqualTo(1));
        Assert.That(value[0], Is.EqualTo("retained"));
        Assert.That(value.IsPresent(0), Is.True);
    }

    /// <summary>
    /// 子类型字段保留未知扩展正文，不强制预先注册其声明的抽象类型。
    /// </summary>
    [Test]
    public void SubtypedFieldsRetainUnknownEncodingAndRejectWrongValues()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId(610, 2), new UaNodeId(611, 2), "Subtyped", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Child", new UaNodeId(999, 2), AllowSubtypes: true) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var unknown = new UaExtensionObject(new UaNodeId(990, 2), 1, new byte[] { 10, 20, 30 });
        var value = new UaStructureValue(descriptor) { [0] = unknown };
        var decoded = (UaExtensionObject)registry.Decode(registry.Encode(value))![0]!;
        Assert.That(decoded.EncodingId, Is.EqualTo(unknown.EncodingId));
        Assert.That(decoded.Body, Is.EqualTo(new byte[] { 10, 20, 30 }));
        value[0] = 42;
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>
    /// 清除注册表后旧值不能再次提交，同编号但不同字段布局的描述器也不能混入。
    /// </summary>
    [Test]
    public void RegistryRejectsStaleAndForeignDescriptors()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId(620, 2), new UaNodeId(621, 2), "Empty", UaTypeKind.Structure);
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var foreign = new UaTypeDescriptor(descriptor.DataTypeId, descriptor.BinaryEncodingId, "Other", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Value", UaNodeIds.Int32) });
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(new UaStructureValue(foreign)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var value = new UaStructureValue(descriptor);
        registry.Clear();
        Assert.Throws<UaException>(() => registry.Encode(value));
        Assert.That(registry.TryGet(descriptor.DataTypeId, out _), Is.False);
    }

    /// <summary>
    /// 结构矩阵的维度位于元素前，元素没有数组长度前缀；空与 null 矩阵分别保留。
    /// </summary>
    [Test]
    public void StructureMatrixUsesInlineWireLayoutAndPreservesEmptyAndNull()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId(630, 2), new UaNodeId(631, 2), "Matrix", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Values", UaNodeIds.Int32, IsArray: true, ArrayRank: 2) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var value = new UaStructureValue(descriptor) { [0] = new UaMatrix(new[] { 1, 2, 3, 4, 5, 6 }, new[] { 2, 3 }) };
        var encoded = registry.Encode(value);
        Assert.That(Convert.ToHexString(encoded.Body!), Is.EqualTo("020000000200000003000000010000000200000003000000040000000500000006000000"));
        var decoded = (UaMatrix)registry.Decode(encoded)![0]!;
        Assert.That(decoded.Dimensions.ToArray(), Is.EqualTo(new[] { 2, 3 }));
        Assert.That(decoded.Values, Is.EqualTo(new[] { 1, 2, 3, 4, 5, 6 }));
        value[0] = new UaMatrix(Array.Empty<int>(), new[] { 0, 3 });
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("020000000000000003000000"));
        Assert.That(((UaMatrix)registry.Decode(registry.Encode(value))![0]!).Values, Is.Empty);
        value[0] = null;
        Assert.That(Convert.ToHexString(registry.Encode(value).Body!), Is.EqualTo("FFFFFFFF"));
        Assert.That(registry.Decode(registry.Encode(value))![0], Is.Null);
    }

    /// <summary>
    /// 错误矩阵秩、乘积溢出、截断正文与超额元素数都不能触发无界分配。
    /// </summary>
    [Test]
    public void StructureMatrixRejectsMalformedDimensionsAndTruncatedElements()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId(640, 2), new UaNodeId(641, 2), "Matrix", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Values", UaNodeIds.Int32, IsArray: true, ArrayRank: 2) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var invalid = new[]
        {
            "0100000002000000",
            "02000000FFFFFF7F02000000",
            "02000000020000000200000001000000",
            "02000000E8030000E8030000"
        };
        foreach (var body in invalid)
            Assert.Throws<UaException>(() => registry.Decode(new UaExtensionObject(descriptor.BinaryEncodingId, 1, Convert.FromHexString(body))));
        var value = new UaStructureValue(descriptor) { [0] = new UaMatrix(new[] { 1, 2 }, new[] { 1, 1, 2 }) };
        Assert.Throws<UaException>(() => registry.Encode(value));
    }

    /// <summary>
    /// 结构内矩阵的非正维度表示空，仍校验其余维度乘积，防止空轴绕过读写配额。
    /// </summary>
    [Test]
    public void EmptyStructureMatrixNormalizesNegativeDimensionsAndStillEnforcesShapeQuota()
    {
        var descriptor = new UaTypeDescriptor(new UaNodeId(650, 2), new UaNodeId(651, 2), "Matrix", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Values", UaNodeIds.Int32, IsArray: true, ArrayRank: 3) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { descriptor });
        var extension = new UaExtensionObject(descriptor.BinaryEncodingId, 1,
            Convert.FromHexString("03000000FFFFFFFF0200000003000000"));
        var decoded = registry.Decode(extension)!;
        var matrix = (UaMatrix)decoded[0]!;
        Assert.That(matrix.Dimensions.ToArray(), Is.EqualTo(new[] { 0, 2, 3 }));
        Assert.That(matrix.Values, Is.Empty);
        Assert.That(Convert.ToHexString(registry.Encode(decoded).Body!), Is.EqualTo("03000000000000000200000003000000"));
        var oversized = new UaExtensionObject(descriptor.BinaryEncodingId, 1,
            Convert.FromHexString("0300000000000000E9030000E8030000"));
        Assert.That(Assert.Throws<UaException>(() => registry.Decode(oversized))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var overflowing = new UaExtensionObject(descriptor.BinaryEncodingId, 1,
            Convert.FromHexString("03000000000000000000010000000100"));
        Assert.That(Assert.Throws<UaException>(() => registry.Decode(overflowing))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var value = new UaStructureValue(descriptor) { [0] = new UaMatrix(Array.Empty<int>(), new[] { -1, 1001, 1000 }) };
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.Throws<ArgumentException>(() => new UaMatrix(Array.Empty<int>(), new[] { 0, 65536, 65536 }));
    }
}
