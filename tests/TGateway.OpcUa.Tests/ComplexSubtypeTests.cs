using System;
using System.Collections.Generic;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>通过真实字段编解码和独立宽声明输入验证子类型约束，未知编码仍保留可转发正文。</summary>
public sealed class ComplexSubtypeTests
{
    /// <summary>测试模型的稳定 URI 不依赖源文件或其它测试实例的目录。</summary>
    private const string ModelUri = "urn:test:subtyped-fields";

    /// <summary>协议格式、容器形状和结构控制字段分别展开，参数身份只使用安全可读的标签。</summary>
    public static IEnumerable<TestCaseData> EncodingsAndShapes()
    {
        foreach (var encoding in new[] { "Binary", "Json", "Xml" })
            foreach (var shape in new[] { "Scalar", "Array", "Matrix" })
                foreach (var kind in new[] { UaTypeKind.Structure, UaTypeKind.OptionalStructure, UaTypeKind.Union })
                    yield return new TestCaseData(encoding, shape, kind).SetName($"KnownSubtype_{encoding}_{shape}_{kind}");
    }

    /// <summary>相同线布局由宽声明构造无关类型输入，准确声明须双向拒绝且不能破坏合法后继。</summary>
    [TestCaseSource(nameof(EncodingsAndShapes))]
    public void KnownSubtypeFieldRejectsUnrelatedEncodingsAndRecovers(string encoding, string shape, UaTypeKind kind)
    {
        var model = CreateModel(shape, kind);
        var producer = CreateModel(shape, kind, broad: true);
        var wrong = model.Registry.Encode(new UaStructureValue(model.Unrelated) { [0] = 71 });
        var invalid = new UaStructureValue(model.Envelope) { [0] = Wrap(shape, wrong) };
        var forged = new UaStructureValue(producer.Envelope) { [0] = Wrap(shape, wrong) };
        var input = Encode(producer.Registry, forged, producer.Context, encoding);
        var original = (byte[])wrong.Body!.Clone();

        Assert.That(Assert.Throws<UaException>(() => Encode(model.Registry, invalid, model.Context, encoding))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => Decode(model.Registry, model.Envelope, input, model.Context, encoding))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(wrong.Body, Is.EqualTo(original));

        var valid = model.Registry.Encode(new UaStructureValue(model.Derived) { [0] = 23, [1] = "retained" });
        var expected = new UaStructureValue(model.Envelope) { [0] = Wrap(shape, valid) };
        var actual = Decode(model.Registry, model.Envelope, Encode(model.Registry, expected, model.Context, encoding), model.Context, encoding);
        Assert.That(model.Registry.ContentEquals(expected, actual), Is.True);
        Assert.That(Unwrap(actual[0]).EncodingId, Is.EqualTo(model.Derived.BinaryEncodingId));
    }

    /// <summary>复制与比较不能成为绕过字段类型检查的旁路，拒绝后保持原数组和正文。</summary>
    [TestCase("Scalar")]
    [TestCase("Array")]
    [TestCase("Matrix")]
    public void SubtypedCloneAndEqualityRejectUnrelatedEncodings(string shape)
    {
        var model = CreateModel(shape, UaTypeKind.Structure);
        var wrong = model.Registry.Encode(new UaStructureValue(model.Unrelated) { [0] = 91 });
        var value = new UaStructureValue(model.Envelope) { [0] = Wrap(shape, wrong) };
        var original = value[0];
        Assert.That(Assert.Throws<UaException>(() => model.Registry.DeepClone(value))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => model.Registry.ContentEquals(value, value))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(value[0], Is.SameAs(original));
        Assert.That(wrong.Body, Is.EqualTo(new byte[] { 91, 0, 0, 0 }));
    }

    /// <summary>真实派生、未知扩展和空扩展在三种编码下保留身份与正文，复制结果独占正文。</summary>
    [TestCase("Scalar")]
    [TestCase("Array")]
    [TestCase("Matrix")]
    public void SubtypedFieldPreservesKnownHierarchyUnknownBytesAndNulls(string shape)
    {
        var model = CreateModel(shape, UaTypeKind.Structure);
        var known = model.Registry.Encode(new UaStructureValue(model.Derived) { [0] = -17, [1] = "derived" });
        var unknown = new UaExtensionObject(new UaNodeId("Unregistered.Binary", 1), (byte)UaExtensionObjectEncodings.Binary,
            new byte[] { 10, 20, 30 });
        foreach (var extension in new[] { known, unknown, default })
        {
            var value = new UaStructureValue(model.Envelope) { [0] = Wrap(shape, extension) };
            foreach (var encoding in new[] { "Binary", "Json", "Xml" })
            {
                var decoded = Decode(model.Registry, model.Envelope, Encode(model.Registry, value, model.Context, encoding), model.Context, encoding);
                Assert.That(model.Registry.ContentEquals(value, decoded), Is.True, encoding);
                var actual = Unwrap(decoded[0]);
                Assert.That(actual.EncodingId, Is.EqualTo(extension.EncodingId), encoding);
                Assert.That(actual.Body, Is.EqualTo(extension.Body), encoding);
            }
            var copy = model.Registry.DeepClone(value);
            Assert.That(model.Registry.ContentEquals(value, copy), Is.True);
            if (extension.Body != null)
                Assert.That(Unwrap(copy[0]).Body, Is.Not.SameAs(extension.Body));
        }
    }

    /// <summary>源生成标准编码目录同样参与约束，标准结构不能因为未登记为自定义类型而冒充其派生类型。</summary>
    [TestCase("Binary")]
    [TestCase("Json")]
    [TestCase("Xml")]
    public void StandardExtensionCannotBypassACustomSubtypeConstraint(string encoding)
    {
        var model = CreateModel("Scalar", UaTypeKind.Structure);
        var producer = CreateModel("Scalar", UaTypeKind.Structure, broad: true);
        var standard = UaMessageEncoding.EncodeExtension(new BuildInfo { ProductName = "standard" });
        var forged = new UaStructureValue(producer.Envelope) { [0] = standard };
        var input = Encode(producer.Registry, forged, producer.Context, encoding);
        var invalid = new UaStructureValue(model.Envelope) { [0] = standard };
        Assert.That(Assert.Throws<UaException>(() => Encode(model.Registry, invalid, model.Context, encoding))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => Decode(model.Registry, model.Envelope, input, model.Context, encoding))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>标准派生结构按生成的父链接受，父类本身和未知正文仍遵循原有保存合同。</summary>
    [TestCase("Binary")]
    [TestCase("Json")]
    [TestCase("Xml")]
    public void StandardExtensionUsesItsDeclaredStandardParent(string encoding)
    {
        var definitionId = new UaNodeId(UaDataTypeIds.DataTypeDefinition);
        var envelope = new UaTypeDescriptor(new UaNodeId("StandardParent", 1), new UaNodeId("StandardParent.Binary", 1),
            "StandardParent", UaTypeKind.Structure, new[] { new UaFieldDescriptor("Definition", definitionId, AllowSubtypes: true) },
            namespaceUri: ModelUri, xmlEncodingId: new UaNodeId("StandardParent.Xml", 1));
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { envelope });
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, ModelUri },
            modelCodecs: new[] { registry }, xmlModelCodecs: new[] { registry });
        var standard = UaMessageEncoding.EncodeExtension(new StructureDefinition { BaseDataType = UaNodeIds.Structure });
        var value = new UaStructureValue(envelope) { [0] = standard };
        var decoded = Decode(registry, envelope, Encode(registry, value, context, encoding), context, encoding);
        Assert.That(registry.ContentEquals(value, decoded), Is.True);
        Assert.That(Unwrap(decoded[0]).EncodingId, Is.EqualTo(standard.EncodingId));
        Assert.That(Unwrap(decoded[0]).Body, Is.EqualTo(standard.Body));
    }

    /// <summary>宽声明只改变字段约束，身份、字段顺序及命名空间与准确接收模型完全相同。</summary>
    private static (UaComplexTypeRegistry Registry, UaTypeDescriptor Envelope, UaTypeDescriptor Derived,
        UaTypeDescriptor Unrelated, UaTextEncodingContext Context) CreateModel(string shape, UaTypeKind kind, bool broad = false)
    {
        var baseId = new UaNodeId("Base", 1);
        var fields = new[] { new UaFieldDescriptor("Value", UaNodeIds.Int32) };
        var basis = new UaTypeDescriptor(baseId, default, "Base", UaTypeKind.Structure, fields,
            namespaceUri: ModelUri, baseDataTypeId: UaNodeIds.Structure, isAbstract: true);
        var intermediate = new UaTypeDescriptor(new UaNodeId("Intermediate", 1), default, "Intermediate", UaTypeKind.Structure, fields,
            namespaceUri: ModelUri, baseDataTypeId: baseId, inheritedFieldCount: fields.Length, isAbstract: true);
        var derived = new UaTypeDescriptor(new UaNodeId("Derived", 1), new UaNodeId("Derived.Binary", 1), "Derived", UaTypeKind.Structure,
            new[] { fields[0], new UaFieldDescriptor("Label", UaNodeIds.String) }, namespaceUri: ModelUri,
            xmlEncodingId: new UaNodeId("Derived.Xml", 1), baseDataTypeId: intermediate.DataTypeId, inheritedFieldCount: fields.Length);
        var unrelated = new UaTypeDescriptor(new UaNodeId("Unrelated", 1), new UaNodeId("Unrelated.Binary", 1), "Unrelated",
            UaTypeKind.Structure, fields, namespaceUri: ModelUri, xmlEncodingId: new UaNodeId("Unrelated.Xml", 1), baseDataTypeId: UaNodeIds.Structure);
        var envelope = new UaTypeDescriptor(new UaNodeId("Envelope", 1), new UaNodeId("Envelope.Binary", 1), "Envelope", kind,
            new[] { new UaFieldDescriptor("Child", broad ? UaNodeIds.Structure : baseId, IsArray: shape != "Scalar",
                IsOptional: kind == UaTypeKind.OptionalStructure, AllowSubtypes: true, ArrayRank: shape == "Matrix" ? 2 : 1) },
            namespaceUri: ModelUri, xmlEncodingId: new UaNodeId("Envelope.Xml", 1));
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { basis, intermediate, derived, unrelated, envelope });
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, ModelUri }, modelCodecs: new[] { registry }, xmlModelCodecs: new[] { registry });
        return (registry, envelope, derived, unrelated, context);
    }

    /// <summary>相同扩展分别进入标量、数组和固定秩矩阵，避免只覆盖首个字段快路径。</summary>
    private static object Wrap(string shape, UaExtensionObject extension) => shape switch
    {
        "Scalar" => extension,
        "Array" => new[] { default, extension },
        "Matrix" => new UaMatrix(new[] { default, extension }, new[] { 1, 2 }),
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };

    /// <summary>读取最后一个实际元素，数组和矩阵的首个空元素不能掩盖错误后项。</summary>
    private static UaExtensionObject Unwrap(object? value) => value switch
    {
        UaExtensionObject scalar => scalar,
        UaExtensionObject[] items => items[^1],
        UaMatrix matrix => ((UaExtensionObject[])matrix.Values)[^1],
        _ => throw new InvalidOperationException("The subtyped value has the wrong shape.")
    };

    /// <summary>只改变外层编码，二进制字段类型身份来自同一实际描述器。</summary>
    private static byte[] Encode(UaComplexTypeRegistry registry, UaStructureValue value, UaTextEncodingContext context, string encoding)
        => encoding switch
        {
            "Binary" => registry.Encode(value).Body!,
            "Json" => registry.EncodeJson(value, context),
            "Xml" => registry.EncodeXml(value, context),
            _ => throw new ArgumentOutOfRangeException(nameof(encoding))
        };

    /// <summary>非法输入通过真实接收入口检查，不能在测试辅助器中提前过滤。</summary>
    private static UaStructureValue Decode(UaComplexTypeRegistry registry, UaTypeDescriptor descriptor, byte[] input,
        UaTextEncodingContext context, string encoding) => encoding switch
        {
            "Binary" => registry.Decode(new UaExtensionObject(descriptor.BinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, input))!,
            "Json" => registry.DecodeJson(descriptor.DataTypeId, input, context),
            "Xml" => registry.DecodeXml(descriptor.DataTypeId, input, context),
            _ => throw new ArgumentOutOfRangeException(nameof(encoding))
        };
}
