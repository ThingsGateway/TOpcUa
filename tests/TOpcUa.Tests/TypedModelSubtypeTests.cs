using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using TOpcUa.Models;
using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>通过真实生成的绑定入口校验已知子类型，独立宽声明仅负责构造接收端非法输入。</summary>
public sealed class TypedModelSubtypeTests
{
    /// <summary>命名空间按与源声明不同的顺序绑定，验证不能依赖源索引判定继承。</summary>
    private static readonly string[] NamespaceUris = { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };

    /// <summary>强类型写入和接收必须拒绝已知无关结构，之后仍能正常处理合法派生对象。</summary>
    [TestCase("Scalar", "Custom", "Encode")]
    [TestCase("Array", "Custom", "Encode")]
    [TestCase("Matrix", "Custom", "Encode")]
    [TestCase("Scalar", "Standard", "Encode")]
    [TestCase("Array", "Standard", "Encode")]
    [TestCase("Matrix", "Standard", "Encode")]
    [TestCase("Scalar", "Custom", "Decode")]
    [TestCase("Array", "Custom", "Decode")]
    [TestCase("Matrix", "Custom", "Decode")]
    [TestCase("Scalar", "Standard", "Decode")]
    [TestCase("Array", "Standard", "Decode")]
    [TestCase("Matrix", "Standard", "Decode")]
    public void BoundBinaryRejectsKnownUnrelatedTypesAndRecovers(string shape, string source, string operation)
        => VerifyUnrelated(shape, source, operation, "Binary");

    /// <summary>文本入口使用准确根和相同已知编码，不能借助 Binary 转换放松字段声明。</summary>
    [TestCaseSource(nameof(TextCases))]
    public void BoundTextRejectsKnownUnrelatedTypesAndRecovers(string shape, string source, string operation, string encoding)
        => VerifyUnrelated(shape, source, operation, encoding);

    /// <summary>同族参数只使用安全场景名，编码、来源、形状和两个方向在报告中保留独立身份。</summary>
    private static IEnumerable<TestCaseData> TextCases()
    {
        foreach (var encoding in new[] { "Json", "Xml" })
            foreach (var shape in new[] { "Scalar", "Array", "Matrix" })
                foreach (var source in new[] { "Custom", "Standard" })
                    foreach (var operation in new[] { "Encode", "Decode" })
                        yield return new TestCaseData(shape, source, operation, encoding);
    }

    /// <summary>宽声明写入器保留线布局，生成绑定负责唯一的被测拒绝边界，拒绝后继续核对合法后继。</summary>
    private static void VerifyUnrelated(string shape, string source, string operation, string encoding)
    {
        var model = new CSharpModel(NamespaceUris);
        var external = new CSharpExternalModel(NamespaceUris);
        var wrong = source == "Custom" ? encoding == "Binary" ? external.EncodeExternal(new CSharpExternalModel.ExternalValue())
            : model.EncodeConstrained(new CSharpModel.ConstrainedValue())
            : UaMessageEncoding.EncodeExtension(new BuildInfo { ProductName = "unrelated" });
        var invalid = Value(shape, wrong);
        var (registry, broad, producer) = BroadModel(model, external, model.Constrained);
        var forged = new UaStructureValue(broad) { [Index(shape)] = Payload(shape, wrong) };
        var input = Encode(registry, forged, producer, encoding);
        var context = new UaTextEncodingContext(NamespaceUris, modelCodecs: new IUaJsonModelCodec[] { model, external },
            xmlModelCodecs: new IUaXmlModelCodec[] { model, external });
        var original = wrong.Body!.AsSpan().ToArray();

        var failure = operation == "Encode" ? Assert.Throws<UaException>(() => Encode(model, invalid, context, encoding))
            : Assert.Throws<UaException>(() => Decode(model, input, context, encoding));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch), failure.Message);
        Assert.That(wrong.Body, Is.EqualTo(original));
        var valid = model.EncodeFrame(new CSharpModel.FrameValue { Sequence = 43 });
        var expected = Value(shape, valid);
        var actual = Decode(model, Encode(model, expected, context, encoding), context, encoding);
        Assert.That(actual.ContentEquals(expected), Is.True);
    }

    /// <summary>跨模型的标量、数组和矩阵均把约束带入内联子结构，静态正文能构造的非法输入不能被绑定入口接受。</summary>
    [TestCase("Scalar")]
    [TestCase("Array")]
    [TestCase("Matrix")]
    public void NestedBindingsRejectInvalidChildrenAndPreserveOmittedValues(string shape)
    {
        var model = new CSharpModel(NamespaceUris);
        var outer = new CSharpNestedModel(NamespaceUris);
        var wrong = UaMessageEncoding.EncodeExtension(new BuildInfo());
        var invalid = new CSharpNestedModel.ConstrainedOuterValue
        {
            Child = shape == "Scalar" ? Value("Scalar", wrong) : new(),
            Children = shape == "Array" ? new[] { Value("Scalar", wrong) } : null,
            Grid = shape == "Matrix" ? new UaMatrix(new[] { Value("Scalar", wrong) }, new[] { 1, 1 }) : null
        };
        var raw = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(raw);
        CSharpNestedModel.WriteConstrainedOuterBody(ref writer, invalid);
        var extension = new UaExtensionObject(outer.ConstrainedOuterBinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, raw.WrittenSpan.ToArray());
        Assert.That(Assert.Throws<UaException>(() => outer.EncodeConstrainedOuter(invalid))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => outer.DecodeConstrainedOuter(extension))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var omitted = Value("Scalar", wrong);
        omitted.HasScalar = false;
        var valid = new CSharpNestedModel.ConstrainedOuterValue { Child = omitted };
        Assert.That(outer.DecodeConstrainedOuter(outer.EncodeConstrainedOuter(valid)).Child!.HasScalar, Is.False);
    }

    /// <summary>Union 只验证当前分支，非法具体编码失败后空分支与合法派生分支仍可继续使用。</summary>
    [TestCase("Scalar")]
    [TestCase("Array")]
    [TestCase("Matrix")]
    public void UnionBindingsValidateTheSelectedBranch(string shape)
    {
        var model = new CSharpModel(NamespaceUris);
        var wrong = UaMessageEncoding.EncodeExtension(new BuildInfo());
        var value = new CSharpModel.ConstrainedChoiceValue
        {
            Selection = shape switch
            {
                "Scalar" => CSharpModel.ConstrainedChoiceSelection.Scalar,
                "Array" => CSharpModel.ConstrainedChoiceSelection.Array,
                _ => CSharpModel.ConstrainedChoiceSelection.Matrix
            },
            Scalar = wrong,
            Array = new[] { wrong },
            Matrix = new UaMatrix(new[] { wrong }, new[] { 1, 1 })
        };
        var (registry, broad, _) = BroadModel(model, new CSharpExternalModel(NamespaceUris), model.ConstrainedChoice);
        var input = registry.Encode(new UaStructureValue(broad) { [Index(shape)] = Payload(shape, wrong) });
        Assert.That(Assert.Throws<UaException>(() => model.EncodeConstrainedChoice(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => model.DecodeConstrainedChoice(input))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        value.Selection = CSharpModel.ConstrainedChoiceSelection.None;
        Assert.That(model.DecodeConstrainedChoice(model.EncodeConstrainedChoice(value)).Selection, Is.EqualTo(CSharpModel.ConstrainedChoiceSelection.None));
    }

    /// <summary>未知具体编码保持原始字节，空扩展和空数组在小消息预算下不能被额外遍历预算误拒绝。</summary>
    [TestCase("Scalar")]
    [TestCase("Array")]
    [TestCase("Matrix")]
    public void UnknownEncodingsAndExactBinaryBudgetsRemainUsable(string shape)
    {
        var model = new CSharpModel(NamespaceUris);
        var unknown = new UaExtensionObject(new UaNodeId("Unknown.Binary", 2), (byte)UaExtensionObjectEncodings.Binary, new byte[] { 3, 9 });
        var value = Value(shape, unknown);
        var body = model.EncodeConstrained(value);
        var limits = new UaEncodingLimits(maxMessageLength: body.Body!.Length, maxByteStringLength: body.Body.Length);
        var bounded = model.EncodeConstrained(value, limits);
        Assert.That(bounded.Body, Is.EqualTo(body.Body));
        Assert.That(model.DecodeConstrained(bounded).ContentEquals(value), Is.True);
        var empty = Value(shape, default);
        if (shape == "Array") empty.Array = Array.Empty<UaExtensionObject>();
        var encoded = model.EncodeConstrained(empty);
        var exactLength = Math.Max(UaEncodingLimits.MinimumMessageLength, encoded.Body!.Length);
        var exact = new UaEncodingLimits(maxMessageLength: exactLength, maxByteStringLength: exactLength);
        var emptyBounded = model.EncodeConstrained(empty, exact);
        Assert.That(emptyBounded.Body, Is.EqualTo(encoded.Body));
        Assert.That(model.DecodeConstrained(emptyBounded).ContentEquals(empty), Is.True);
    }

    /// <summary>注册后的扩展转换同样检查内层声明，直接根的约束不能在 JSON/XML 与 Binary 转换时被绕过。</summary>
    [TestCase("Json", "Scalar")]
    [TestCase("Json", "Array")]
    [TestCase("Json", "Matrix")]
    [TestCase("Xml", "Scalar")]
    [TestCase("Xml", "Array")]
    [TestCase("Xml", "Matrix")]
    public void RegisteredConversionsRejectUnrelatedFieldsAndRecover(string encoding, string shape)
    {
        var model = new CSharpModel(NamespaceUris);
        var external = new CSharpExternalModel(NamespaceUris);
        var (registry, broad, producer) = BroadModel(model, external, model.Constrained);
        var wrong = UaMessageEncoding.EncodeExtension(new BuildInfo());
        var extension = registry.Encode(new UaStructureValue(broad) { [Index(shape)] = Payload(shape, wrong) });
        var text = EncodeExtension(extension, producer, encoding);
        var context = new UaTextEncodingContext(NamespaceUris, modelCodecs: new IUaJsonModelCodec[] { model, external },
            xmlModelCodecs: new IUaXmlModelCodec[] { model, external });
        Assert.That(Assert.Throws<UaException>(() => EncodeExtension(extension, context, encoding))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => DecodeExtension(text, context, encoding))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var expected = Value(shape, model.EncodeFrame(new CSharpModel.FrameValue { Sequence = 59 }));
        var valid = model.EncodeConstrained(expected);
        var actual = DecodeExtension(EncodeExtension(valid, context, encoding), context, encoding);
        Assert.That(model.DecodeConstrained(actual).ContentEquals(expected), Is.True);
    }

    /// <summary>外层扩展编码调用公开文本写入器，实际模型转换来自显式注册的生成绑定。</summary>
    private static byte[] EncodeExtension(UaExtensionObject value, UaTextEncodingContext context, string encoding)
    {
        if (encoding == "Json")
        {
            using var writer = new UaJsonWriter(context);
            writer.WriteExtensionObject(value);
            return writer.GetEncodedBytes();
        }
        using var xml = new UaXmlWriter(context);
        xml.WriteExtensionObject("Value", value);
        return xml.GetEncodedBytes();
    }

    /// <summary>文本读取与后续 Binary 重建保持真实读写配额，完整消费之外的尾随输入仍由读取器拒绝。</summary>
    private static UaExtensionObject DecodeExtension(byte[] input, UaTextEncodingContext context, string encoding)
    {
        if (encoding == "Json")
        {
            var reader = new UaJsonReader(input, context);
            var value = reader.ReadExtensionObject();
            reader.EnsureEnd();
            return value;
        }
        using var xml = new UaXmlReader(input, context);
        var result = xml.ReadExtensionObject("Value");
        xml.EnsureEnd();
        return result;
    }

    /// <summary>同一模型目录只放宽待测父类型，不改变其他定义、编码身份和文本命名空间。</summary>
    private static (UaComplexTypeRegistry Registry, UaTypeDescriptor Broad, UaTextEncodingContext Context) BroadModel(
        CSharpModel model, CSharpExternalModel external, UaTypeDescriptor descriptor)
    {
        var broad = new UaTypeDescriptor(descriptor.DataTypeId, descriptor.BinaryEncodingId, descriptor.Name, descriptor.Kind,
            descriptor.Fields.Select(field => field with { DataTypeId = UaNodeIds.Structure }).ToArray(),
            namespaceUri: descriptor.NamespaceUri, xmlEncodingId: descriptor.XmlEncodingId, xmlNamespaceUri: descriptor.XmlNamespaceUri);
        var registry = new UaComplexTypeRegistry();
        registry.Register(model.Descriptors.Where(item => item != descriptor).Concat(external.Descriptors).Append(broad));
        var context = new UaTextEncodingContext(NamespaceUris, modelCodecs: new[] { registry }, xmlModelCodecs: new[] { registry });
        return (registry, broad, context);
    }

    /// <summary>独立宽声明按对应传输编码生成非法接收正文，Binary 身份仍由调用者准确持有。</summary>
    private static byte[] Encode(UaComplexTypeRegistry registry, UaStructureValue value, UaTextEncodingContext context, string encoding)
        => encoding switch
        {
            "Binary" => registry.Encode(value).Body!,
            "Json" => registry.EncodeJson(value, context),
            "Xml" => registry.EncodeXml(value, context),
            _ => throw new ArgumentException("Unknown encoding.")
        };

    /// <summary>绑定后写入入口是被测边界，正文写入器不代替声明验证。</summary>
    private static byte[] Encode(CSharpModel model, CSharpModel.ConstrainedValue value, UaTextEncodingContext context, string encoding)
        => encoding switch
        {
            "Binary" => model.EncodeConstrained(value).Body!,
            "Json" => model.EncodeConstrainedJson(value, context),
            "Xml" => model.EncodeConstrainedXml(value, context),
            _ => throw new ArgumentException("Unknown encoding.")
        };

    /// <summary>接收端使用准确模型而非宽声明，完整正文和编码身份仍由原入口检查。</summary>
    private static CSharpModel.ConstrainedValue Decode(CSharpModel model, byte[] input, UaTextEncodingContext context, string encoding)
        => encoding switch
        {
            "Binary" => model.DecodeConstrained(new UaExtensionObject(model.ConstrainedBinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, input)),
            "Json" => model.DecodeConstrainedJson(input, context),
            "Xml" => model.DecodeConstrainedXml(input, context),
            _ => throw new ArgumentException("Unknown encoding.")
        };

    /// <summary>每次只启用一个可选字段，确保相应容器路径真实参与协议处理。</summary>
    private static CSharpModel.ConstrainedValue Value(string shape, UaExtensionObject value) => new()
    {
        HasScalar = shape == "Scalar",
        Scalar = value,
        HasArray = shape == "Array",
        Array = new[] { value },
        HasMatrix = shape == "Matrix",
        Matrix = new UaMatrix(new[] { value }, new[] { 1, 1 })
    };

    /// <summary>宽声明只改变字段类型，字段顺序与存在掩码保持和生成模型一致。</summary>
    private static int Index(string shape) => shape switch { "Scalar" => 0, "Array" => 1, "Matrix" => 2, _ => throw new ArgumentException("Unknown shape.") };

    /// <summary>接收端非法输入保留同一正文与矩阵维度，不借用被测强类型写入器。</summary>
    private static object Payload(string shape, UaExtensionObject value) => shape switch
    {
        "Scalar" => value,
        "Array" => new[] { value },
        "Matrix" => new UaMatrix(new[] { value }, new[] { 1, 1 }),
        _ => throw new ArgumentException("Unknown shape.")
    };
}
