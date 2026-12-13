using System;
using System.Linq;
using System.Text;
using System.Xml.Linq;

using NUnit.Framework;

using TOpcUa.Models;
using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 独立 XML 黄金正文约束生成模型和动态目录，覆盖准确身份、可选位、Union、矩阵、所有权和失效恢复。
/// </summary>
public sealed class BusinessXmlCodecTests
{
    /// <summary>
    /// 实际会话顺序与源模型不同，身份始终通过 URI 绑定。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:generated:graph",
        "urn:test:generated:metadata", "urn:test:generated:base", "urn:test:generated:main" };

    /// <summary>
    /// 黄金字段顺序故意与声明不同，标量宽度、枚举符号、数组元素和显式 null 分别由外部文本约束。
    /// </summary>
    private const string GoldenFrame = """
        <Frame xmlns="urn:test:generated:main" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd"
          xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <Note xsi:nil="true"/><Counter>18446744073709551615</Counter>
          <Samples><uax:Int32>1</uax:Int32><uax:Int32>-1</uax:Int32></Samples>
          <Choice><Values><uax:Int32>42</uax:Int32></Values><SwitchField>2</SwitchField></Choice>
          <State>Failure_-2</State><Sequence>258</Sequence><EncodingMask>1</EncodingMask>
        </Frame>
        """;

    /// <summary>
    /// 两条字段路径分别消费独立黄金正文，输入覆盖后结果仍保持完整，输出交叉读取后具有相同 Binary 合同。
    /// </summary>
    [Test]
    public void GeneratedAndDynamicFieldsReadGoldenXmlAndOwnResults()
    {
        var model = new FixtureModel(Namespaces);
        var context = new UaTextEncodingContext(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var bytes = Encoding.UTF8.GetBytes(GoldenFrame);
        var typed = model.DecodeFrameXml(bytes, context);
        var dynamic = registry.DecodeXml(model.FrameDataTypeId, bytes, context);
        Array.Fill(bytes, (byte)' ');
        Assert.That(typed.Sequence, Is.EqualTo(258));
        Assert.That(typed.State, Is.EqualTo(FixtureModel.ModeValue.Failure));
        Assert.That(typed.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(typed.Choice!.Selection, Is.EqualTo(FixtureModel.ChoiceSelection.Values));
        Assert.That(typed.Choice.Values, Is.EqualTo(new[] { 42 }));
        Assert.That(typed.Samples, Is.EqualTo(new[] { 1, -1 }));
        Assert.That(typed.HasNote, Is.True);
        Assert.That(typed.Note, Is.Null);
        Assert.That(dynamic["Counter"], Is.EqualTo(ulong.MaxValue));
        Assert.That(dynamic["State"], Is.EqualTo(-2));
        Assert.That(dynamic["Samples"], Is.EqualTo(typed.Samples).And.Not.SameAs(typed.Samples));
        Assert.That(dynamic.IsPresent(model.Frame.GetFieldIndex("Note")), Is.True);
        var staticBytes = model.EncodeFrameXml(typed, context);
        var dynamicBytes = registry.EncodeXml(dynamic, context);
        Assert.That(registry.Encode(registry.DecodeXml(model.FrameDataTypeId, staticBytes, context)).Body,
            Is.EqualTo(model.EncodeFrame(typed).Body));
        Assert.That(model.EncodeFrame(model.DecodeFrameXml(dynamicBytes, context)).Body, Is.EqualTo(model.EncodeFrame(typed).Body));
        var root = XElement.Parse(Encoding.UTF8.GetString(staticBytes));
        XNamespace ns = "urn:test:generated:main";
        Assert.That(root.Name, Is.EqualTo(ns + "Frame"));
        Assert.That(root.Element(ns + "State")!.Value, Is.EqualTo("Failure_-2"));
        Assert.That(root.Element(ns + "Samples")!.Elements().Select(element => element.Name),
            Is.All.EqualTo(XName.Get("Int32", UaXmlNames.TypesNamespace)));
    }

    /// <summary>
    /// 掩码冲突、重复、越界选择器和多分支均在两条路径拒绝，随后同一模型仍可处理合法消息。
    /// </summary>
    [TestCase("<EncodingMask>0</EncodingMask><Note/>", TestName = "BusinessXml_OptionalConflictsWithMask")]
    [TestCase("<EncodingMask>2</EncodingMask>", TestName = "BusinessXml_OptionalRejectsUnknownBits")]
    [TestCase("<EncodingMask>1</EncodingMask>", TestName = "BusinessXml_OptionalRejectsMissingPresentField")]
    [TestCase("<Sequence>1</Sequence><Sequence>2</Sequence>", TestName = "BusinessXml_DuplicateCannotOverwrite")]
    [TestCase("<Choice><SwitchField>3</SwitchField></Choice>", TestName = "BusinessXml_UnionRejectsUnknownBranch")]
    [TestCase("<Choice><SwitchField>1</SwitchField><Text/><Values/></Choice>", TestName = "BusinessXml_UnionRejectsMultipleBranches")]
    [TestCase("<Choice><SwitchField>1</SwitchField><Values/></Choice>", TestName = "BusinessXml_UnionRejectsConflictingBranch")]
    [TestCase("<Choice><SwitchField>1</SwitchField></Choice>", TestName = "BusinessXml_UnionRejectsMissingBranch")]
    [TestCase("<State>Unknown_2147483648</State>", TestName = "BusinessXml_EnumerationRejectsOverflow")]
    [TestCase("<EncodingMask>0</EncodingMask><EncodingMask>1</EncodingMask>", TestName = "BusinessXml_DuplicateControlCannotOverwrite")]
    public void InvalidFieldsRejectAndRecover(string fields)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var context = new UaTextEncodingContext(Namespaces);
        var input = Encoding.UTF8.GetBytes("<Frame xmlns=\"urn:test:generated:main\">" + fields + "</Frame>");
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrameXml(input, context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Assert.Throws<UaException>(() => registry.DecodeXml(model.FrameDataTypeId, input, context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(model.DecodeFrameXml(Encoding.UTF8.GetBytes(GoldenFrame), context).Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(registry.DecodeXml(model.FrameDataTypeId, Encoding.UTF8.GetBytes(GoldenFrame), context)["Counter"], Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 空数组、nil 数组、空 Union 和选中 null 分支保持不同状态，不能被缺省字段合并。
    /// </summary>
    [TestCase(false, false, TestName = "BusinessXml_NullArrayAndEmptyUnion")]
    [TestCase(true, false, TestName = "BusinessXml_EmptyArrayAndEmptyUnion")]
    [TestCase(false, true, TestName = "BusinessXml_NullArrayAndSelectedNullUnion")]
    [TestCase(true, true, TestName = "BusinessXml_EmptyArrayAndSelectedNullUnion")]
    public void NullEmptyAndSelectedNullRemainDistinct(bool empty, bool selected)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var context = new UaTextEncodingContext(Namespaces);
        var fields = "<Samples" + (empty ? "/>" : " xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:nil=\"true\"/>")
            + "<Choice><SwitchField>" + (selected ? "1" : "0") + "</SwitchField>"
            + (selected ? "<Text xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:nil=\"true\"/>" : string.Empty) + "</Choice>";
        var bytes = Encoding.UTF8.GetBytes("<Frame xmlns=\"urn:test:generated:main\">" + fields + "</Frame>");
        var typed = model.DecodeFrameXml(bytes, context);
        var dynamic = registry.DecodeXml(model.FrameDataTypeId, bytes, context);
        Assert.That(typed.Samples, empty ? Is.Empty : Is.Null);
        Assert.That(dynamic["Samples"], empty ? Is.Empty : Is.Null);
        Assert.That((uint)typed.Choice!.Selection, Is.EqualTo(selected ? 1u : 0u));
        Assert.That(((UaStructureValue)dynamic["Choice"]!).UnionSwitch, Is.EqualTo(selected ? 1u : 0u));
        Assert.That(model.DecodeFrameXml(registry.EncodeXml(dynamic, context), context).Choice!.Selection, Is.EqualTo(typed.Choice.Selection));
    }

    /// <summary>
    /// 通用标准服务中的业务扩展对象使用 XML 编码节点，读取后恢复准确 Binary 身份和独占正文。
    /// </summary>
    [TestCase(false, TestName = "BusinessXml_GeneratedRegisteredServiceKeepsIdentity")]
    [TestCase(true, TestName = "BusinessXml_DynamicRegisteredServiceKeepsIdentity")]
    public void RegisteredServiceExtensionsKeepIdentityAndOwnedBodies(bool dynamic)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var context = new UaTextEncodingContext(Namespaces, xmlModelCodecs: dynamic
            ? new IUaXmlModelCodec[] { registry } : new IUaXmlModelCodec[] { model });
        var binary = model.EncodeFrame(model.DecodeFrameXml(Encoding.UTF8.GetBytes(GoldenFrame), context));
        var service = new ReadResponse { Results = new[] { new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, binary)) } };
        var bytes = UaXmlEncoding.EncodeMessage(service, context);
        XNamespace ns = UaXmlNames.TypesNamespace;
        var root = XElement.Parse(Encoding.UTF8.GetString(bytes));
        Assert.That(root.Descendants(ns + "TypeId").Single().Element(ns + "Identifier")!.Value,
            Is.EqualTo(model.FrameXmlEncodingId.ToString()));
        Assert.That(root.Descendants(XName.Get("Frame", "urn:test:generated:main")).Count(), Is.EqualTo(1));
        var restored = (ReadResponse)UaXmlEncoding.DecodeMessage(bytes, context);
        var extension = (UaExtensionObject)restored.Results![0].Value!.Value.Value!;
        Array.Fill(bytes, (byte)' ');
        Assert.That(extension.EncodingId, Is.EqualTo(model.FrameBinaryEncodingId));
        Assert.That(extension.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Binary));
        Assert.That(extension.Body, Is.EqualTo(binary.Body).And.Not.SameAs(binary.Body));
        Assert.That(model.DecodeFrame(extension).Counter, Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 内置和结构矩阵的 XML 展平顺序、准确元素名称、维度与独占存储在静态动态间交叉核对。
    /// </summary>
    [Test]
    public void PrimitiveAndStructureMatricesKeepShapeAndElementOwnership()
    {
        var graph = new TypedGraphModel(Namespaces);
        var registry = Registry(graph.Descriptors.Concat(new FixtureModel(Namespaces).Descriptors)
            .Concat(new BaseLibraryModel(Namespaces).Descriptors).ToArray());
        var context = new UaTextEncodingContext(Namespaces);
        var input = Encoding.UTF8.GetBytes("""
            <Envelope xmlns="urn:test:generated:graph" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
              <Matrix><uax:Dimensions><uax:Int32>2</uax:Int32><uax:Int32>2</uax:Int32></uax:Dimensions>
                <uax:Elements><uax:Int32>1</uax:Int32><uax:Int32>2</uax:Int32><uax:Int32>3</uax:Int32><uax:Int32>4</uax:Int32></uax:Elements></Matrix>
              <TreeMatrix><uax:Dimensions><uax:Int32>1</uax:Int32><uax:Int32>2</uax:Int32></uax:Dimensions>
                <uax:Elements><Link><Counter>7</Counter><EncodingMask>0</EncodingMask></Link><Link><Counter>8</Counter><EncodingMask>0</EncodingMask></Link></uax:Elements></TreeMatrix>
            </Envelope>
            """);
        var typed = graph.DecodeEnvelopeXml(input, context);
        var dynamic = registry.DecodeXml(graph.EnvelopeDataTypeId, input, context);
        Assert.That(typed.Matrix!.Dimensions.ToArray(), Is.EqualTo(new[] { 2, 2 }));
        Assert.That(typed.Matrix.Values, Is.EqualTo(new[] { 1, 2, 3, 4 }));
        Assert.That(((TypedGraphModel.LinkValue[])typed.TreeMatrix!.Values).Select(item => item.Counter), Is.EqualTo(new[] { 7u, 8u }));
        var dynamicMatrix = (UaMatrix)dynamic["Matrix"]!;
        Assert.That(dynamicMatrix.Values, Is.EqualTo(typed.Matrix.Values).And.Not.SameAs(typed.Matrix.Values));
        var restored = graph.DecodeEnvelopeXml(registry.EncodeXml(dynamic, context), context);
        Assert.That(restored.Matrix!.Dimensions.ToArray(), Is.EqualTo(typed.Matrix.Dimensions.ToArray()));
        Assert.That(((TypedGraphModel.LinkValue[])restored.TreeMatrix!.Values).Select(item => item.Counter), Is.EqualTo(new[] { 7u, 8u }));
    }

    /// <summary>
    /// 消息预算、真实递归深度和目录代次分别拒绝，后续独立消息可继续使用合法目录。
    /// </summary>
    [Test]
    public void QuotasAndRetiredRegistrationsRejectWithoutPoisoningCurrentMessages()
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var context = new UaTextEncodingContext(Namespaces, xmlModelCodecs: new IUaXmlModelCodec[] { registry });
        var bytes = Encoding.UTF8.GetBytes(GoldenFrame);
        var low = new UaEncodingLimits(bytes.Length - 1, bytes.Length - 1, 20);
        Assert.That(Assert.Throws<UaException>(() => model.DecodeFrameXml(bytes, context, low))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var binary = model.EncodeFrame(model.DecodeFrameXml(bytes, context));
        registry.Clear();
        registry.Register(new FixtureModel(Namespaces).Descriptors);
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.ExtensionObject, binary), context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var current = new UaTextEncodingContext(Namespaces, xmlModelCodecs: new IUaXmlModelCodec[] { registry });
        var value = UaXmlEncoding.DecodeVariant(UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.ExtensionObject, binary), current), current);
        Assert.That(model.DecodeFrame((UaExtensionObject)value.Value!).Counter, Is.EqualTo(ulong.MaxValue));
        var graph = new TypedGraphModel(Namespaces);
        var loop = new TypedGraphModel.LinkValue { HasNext = true };
        loop.Next = loop;
        Assert.That(Assert.Throws<UaException>(() => graph.EncodeLinkXml(loop, new UaTextEncodingContext(Namespaces),
            new UaEncodingLimits(8192, 8192, 100, 5)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>
    /// BSD 的 signed 全宽枚举、跨 URI 嵌套和数组通过直接字段与动态描述器交叉读取。
    /// </summary>
    [Test]
    public void BsdModelsKeepFullWidthEnumerationsAndRegisteredXmlIdentity()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:bsd:main", "urn:test:bsd:external" };
        var model = new BsdLibraryModel(uris);
        var external = new BsdExternalModel(uris);
        var registry = Registry(model.Descriptors.Concat(external.Descriptors).ToArray());
        var context = new UaTextEncodingContext(uris, xmlModelCodecs: new IUaXmlModelCodec[] { model, external });
        var bytes = Encoding.UTF8.GetBytes("""
            <Derived xmlns="urn:test:bsd:main" xmlns:e="urn:test:bsd:external" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
              <Sequence>258</Sequence><State>Fault_-2</State><SmallCode>Minimum_-32768</SmallCode>
              <TinyCode>Minimum_-128</TinyCode><WideCode>Minimum_-9223372036854775808</WideCode>
              <Samples><uax:Int32>7</uax:Int32></Samples><Blocks/>
              <External><e:Label>external</e:Label></External>
            </Derived>
            """);
        var typed = model.DecodeDerivedXml(bytes, context);
        var dynamic = registry.DecodeXml(model.DerivedDataTypeId, bytes, context);
        Assert.That(typed.WideCode, Is.EqualTo(BsdLibraryModel.WideValue.Minimum));
        Assert.That(typed.TinyCode, Is.EqualTo(BsdLibraryModel.TinyValue.Minimum));
        Assert.That(typed.SmallCode, Is.EqualTo(BsdLibraryModel.SmallValue.Minimum));
        Assert.That(typed.External!.Label, Is.EqualTo("external"));
        Assert.That(dynamic["WideCode"], Is.EqualTo(long.MinValue));
        Assert.That(model.DecodeDerivedXml(registry.EncodeXml(dynamic, context), context).ContentEquals(typed), Is.True);
        var binary = model.EncodeDerived(typed);
        var xml = UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, context);
        Assert.That(xml.EncodingId, Is.EqualTo(model.DerivedXmlEncodingId));
        Assert.That(UaXmlEncoding.ConvertExtension(xml, (byte)UaExtensionObjectEncodings.Binary, context).Body, Is.EqualTo(binary.Body));
    }

    /// <summary>
    /// C# 的显式 XML schema URI 与节点 URI 分开，父字段、宽枚举、可选 null 和编码节点均不能静默重绑。
    /// </summary>
    [Test]
    public void CSharpDeclarationsKeepXmlSchemaNamespaceAndBinaryIdentity()
    {
        var uris = new[] { UaBinarySchema.UaNamespaceUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };
        var model = new CSharpModel(uris);
        var external = new CSharpExternalModel(uris);
        var registry = Registry(model.Descriptors.Concat(external.Descriptors).ToArray());
        var context = new UaTextEncodingContext(uris, modelCodecs: new IUaJsonModelCodec[] { model, external },
            xmlModelCodecs: new IUaXmlModelCodec[] { model, external });
        var bytes = Encoding.UTF8.GetBytes("""
            <Frame xmlns="urn:test:csharp:xml" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <Sequence>18446744073709551615</Sequence><TinyCode>Minimum_-128</TinyCode><ShortCode>Minimum_-32768</ShortCode>
              <StateCode>Minimum_-2147483648</StateCode><WideCode>Minimum_-9223372036854775808</WideCode>
              <EncodingMask>1</EncodingMask><Label xsi:nil="true"/>
            </Frame>
            """);
        var typed = model.DecodeFrameXml(bytes, context);
        var dynamic = registry.DecodeXml(model.FrameDataTypeId, bytes, context);
        Assert.That(typed.Sequence, Is.EqualTo(ulong.MaxValue));
        Assert.That(typed.WideCode, Is.EqualTo(CSharpModel.WideValue.Minimum));
        Assert.That(typed.HasLabel, Is.True);
        Assert.That(typed.Label, Is.Null);
        Assert.That(typed.HasMode, Is.False);
        Assert.That(dynamic["TinyCode"], Is.EqualTo(sbyte.MinValue));
        Assert.That(model.DecodeFrameXml(registry.EncodeXml(dynamic, context), context).ContentEquals(typed), Is.True);
        Assert.That(model.Frame.XmlNamespaceUri, Is.EqualTo("urn:test:csharp:xml"));
        var binary = model.EncodeFrame(typed);
        var xml = UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, context);
        Assert.That(xml.EncodingId, Is.EqualTo(model.FrameXmlEncodingId));
        Assert.That(XElement.Parse(Encoding.UTF8.GetString(xml.Body!)).Name, Is.EqualTo(XName.Get("Frame", "urn:test:csharp:xml")));
        Assert.That(UaXmlEncoding.ConvertExtension(xml, (byte)UaExtensionObjectEncodings.Binary, context).Body, Is.EqualTo(binary.Body));
    }

    /// <summary>
    /// 全部内置字段经业务生成调用点与动态目录交叉校验，类型相同的 CLR 别名仍保存准确 XML 结构。
    /// </summary>
    [Test]
    public void EveryBuiltInBusinessFieldKeepsItsActualXmlSemantics()
    {
        var graph = new TypedGraphModel(Namespaces);
        var registry = Registry(graph.Descriptors.Concat(new FixtureModel(Namespaces).Descriptors)
            .Concat(new BaseLibraryModel(Namespaces).Descriptors).ToArray());
        var context = new UaTextEncodingContext(Namespaces);
        var typed = new TypedGraphModel.ScalarsValue
        {
            BooleanValue = true,
            SByteValue = sbyte.MinValue,
            ByteValue = byte.MaxValue,
            Int16Value = short.MinValue,
            UInt16Value = ushort.MaxValue,
            Int32Value = int.MinValue,
            UInt32Value = uint.MaxValue,
            Int64Value = long.MinValue,
            UInt64Value = ulong.MaxValue,
            FloatValue = 0.125f,
            DoubleValue = -0.125,
            StringValue = "雪<&",
            DateTimeValue = DateTime.UnixEpoch.AddTicks(1234567),
            GuidValue = Guid.Parse("73b011aa-d763-4b25-a72a-0c4c8153725b"),
            ByteStringValue = new byte[] { 0, byte.MaxValue },
            XmlValue = "<vendor xmlns=\"urn:vendor\">雪</vendor>",
            NodeValue = new UaNodeId("Owned", 4),
            ExpandedValue = new UaExpandedNodeId(new UaNodeId("Remote"), "urn:remote"),
            StatusValue = UaStatusCodes.Uncertain,
            QualifiedValue = new UaQualifiedName(4, "Qualified"),
            LocalizedValue = new UaLocalizedText("文本", "zh-CN"),
            ExtensionValue = new UaExtensionObject(new UaNodeId("Unknown.Binary", 4), (byte)UaExtensionObjectEncodings.Binary, new byte[] { 1, 2, 3 }),
            DataValueValue = new UaDataValue(new UaVariant(UaBuiltInType.UInt64, ulong.MaxValue), UaStatusCodes.BadTypeMismatch),
            VariantValue = new UaVariant(UaBuiltInType.UInt64, new[] { 1UL, ulong.MaxValue }, true),
            DiagnosticValue = new UaDiagnosticInfo { AdditionalInfo = "detail", InnerStatusCode = UaStatusCodes.BadTypeMismatch }
        };
        var bytes = graph.EncodeScalarsXml(typed, context);
        var dynamic = registry.DecodeXml(graph.ScalarsDataTypeId, bytes, context);
        var restored = graph.DecodeScalarsXml(registry.EncodeXml(dynamic, context), context);
        Assert.That(restored.ContentEquals(typed), Is.True);
        Assert.That(restored.ByteStringValue, Is.Not.SameAs(typed.ByteStringValue));
        Assert.That(restored.ExtensionValue.Body, Is.Not.SameAs(typed.ExtensionValue.Body));
        var root = XElement.Parse(Encoding.UTF8.GetString(bytes));
        XNamespace ns = "urn:test:generated:graph";
        Assert.That(root.Element(ns + "StatusValue")!.Element(XName.Get("Code", UaXmlNames.TypesNamespace))!.Value,
            Is.EqualTo(UaStatusCodes.Uncertain.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.That(root.Element(ns + "XmlValue")!.Elements().Single().Name, Is.EqualTo(XName.Get("vendor", "urn:vendor")));
    }

    /// <summary>
    /// 将给定类型描述器发布到独立目录，供 XML 字段编解码时解析。
    /// </summary>
    private static UaComplexTypeRegistry Registry(params UaTypeDescriptor[] descriptors)
    {
        var registry = new UaComplexTypeRegistry();
        registry.Register(descriptors);
        return registry;
    }

    /// <summary>
    /// 跨 URI 继承字段始终属于父模型，派生可选掩码和自身字段属于派生模型，Binary 正文不受 XML 前缀影响。
    /// </summary>
    [Test]
    public void InheritedFieldsKeepTheirDeclaringXmlNamespaces()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:generated:derived", "urn:test:generated:base" };
        var model = new DerivedLibraryModel(namespaces);
        var parent = new BaseLibraryModel(namespaces);
        var registry = Registry(model.Descriptors.Concat(parent.Descriptors).ToArray());
        var context = new UaTextEncodingContext(namespaces);
        var bytes = Encoding.UTF8.GetBytes("""
            <DerivedVector xmlns="urn:test:generated:derived" xmlns:b="urn:test:generated:base">
              <b:Counter>18446744073709551615</b:Counter><EncodingMask>1</EncodingMask><Note>雪</Note>
            </DerivedVector>
            """);
        var typed = model.DecodeDerivedVectorXml(bytes, context);
        var dynamic = registry.DecodeXml(model.DerivedVectorDataTypeId, bytes, context);
        Assert.That(typed.Counter, Is.EqualTo(ulong.MaxValue));
        Assert.That(typed.HasNote, Is.True);
        Assert.That(typed.Note, Is.EqualTo("雪"));
        Assert.That(registry.Encode(dynamic).Body, Is.EqualTo(model.EncodeDerivedVector(typed).Body));
        var root = XElement.Parse(Encoding.UTF8.GetString(registry.EncodeXml(dynamic, context)));
        Assert.That(root.Element(XName.Get("Counter", namespaces[2]))!.Value, Is.EqualTo(ulong.MaxValue.ToString()));
        Assert.That(root.Element(XName.Get("Counter", namespaces[1])), Is.Null);
        Assert.That(model.DecodeDerivedVectorXml(model.EncodeDerivedVectorXml(typed, context), context).ContentEquals(typed), Is.True);
    }

    /// <summary>
    /// 抽象父结构保留声明元数据和独立 schema URI，实例只使用具体派生编码，不能把父元数据当作可写值。
    /// </summary>
    [Test]
    public void AbstractBaseMetadataKeepsSeparateSchemaNamespacesAndConcreteIdentity()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:xml:abstract", "urn:test:xml:inheritance" };
        var model = new XmlInheritanceModel(namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        var context = new UaTextEncodingContext(namespaces, modelCodecs: new IUaJsonModelCodec[] { model }, xmlModelCodecs: new IUaXmlModelCodec[] { model });
        var bytes = Encoding.UTF8.GetBytes("""
            <Packet xmlns="urn:test:xml:schema:derived" xmlns:b="urn:test:xml:schema:base">
              <b:Counter>4294967295</b:Counter><Text>雪</Text>
            </Packet>
            """);
        var typed = model.DecodePacketXml(bytes, context);
        Assert.That(typed.Counter, Is.EqualTo(uint.MaxValue));
        Assert.That(typed.Text, Is.EqualTo("雪"));
        Assert.That(registry.Encode(registry.DecodeXml(model.PacketDataTypeId, bytes, context)).Body,
            Is.EqualTo(model.EncodePacket(typed).Body));
        Assert.Throws<ArgumentException>(() => new UaStructureValue(model.AbstractBase));
        var xml = UaXmlEncoding.ConvertExtension(model.EncodePacket(typed), (byte)UaExtensionObjectEncodings.Xml, context);
        Assert.That(xml.EncodingId, Is.EqualTo(model.PacketXmlEncodingId));
        Assert.That(UaXmlEncoding.ConvertExtension(xml, (byte)UaExtensionObjectEncodings.Binary, context).Body,
            Is.EqualTo(model.EncodePacket(typed).Body));
        var exported = XElement.Parse(Encoding.UTF8.GetString(UaNodeSetExporter.Export(registry.GetDescriptors(), namespaces)));
        XNamespace ns = UaNodeSetExporter.NodeSetNamespace;
        var parent = exported.Elements(ns + "UADataType").Single(element => (string?)element.Attribute("NodeId") == model.AbstractBaseDataTypeId.ToString());
        Assert.That((string?)parent.Attribute("IsAbstract"), Is.EqualTo("true"));
        Assert.That(exported.Elements(ns + "Models").Single().Elements(ns + "Model").Select(element => (string?)element.Attribute("XmlSchemaUri")),
            Is.EquivalentTo(new[] { "urn:test:xml:schema:derived", "urn:test:xml:schema:base" }));
    }

    /// <summary>
    /// 即使父字段只包含内置值，单独替换或移除父模型仍必须拒绝；整批重建后旧 XML 注册不能跨代使用。
    /// </summary>
    [Test]
    public void InheritedModelReplacementIsAtomicAndRetiresXmlRegistrations()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:xml:abstract", "urn:test:xml:inheritance" };
        var model = new XmlInheritanceModel(namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.InstallModels(model.Descriptors.GroupBy(type => type.NamespaceUri)
            .Select(group => new UaComplexTypeModel(group.Key, "1", group)));
        var snapshot = registry.GetModels();
        var old = new UaTextEncodingContext(namespaces, xmlModelCodecs: new IUaXmlModelCodec[] { registry });
        var binary = model.EncodePacket(new XmlInheritanceModel.PacketValue { Counter = uint.MaxValue, Text = "雪" });
        var next = new XmlInheritanceModel(namespaces);
        Assert.Throws<InvalidOperationException>(() => registry.InstallModels(new[]
        {
            new UaComplexTypeModel(next.AbstractBase.NamespaceUri, "2", new[] { next.AbstractBase })
        }));
        Assert.That(Assert.Throws<UaException>(() => registry.RemoveModels(new[] { model.AbstractBase.NamespaceUri }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(registry.GetModels().Select(item => item.Version), Is.All.EqualTo("1"));
        Assert.That(UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, old).EncodingId, Is.EqualTo(model.PacketXmlEncodingId));
        registry.InstallModels(next.Descriptors.GroupBy(type => type.NamespaceUri)
            .Select(group => new UaComplexTypeModel(group.Key, "2", group)));
        Assert.That(snapshot.Select(item => item.Version), Is.All.EqualTo("1"));
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, old))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var current = new UaTextEncodingContext(namespaces, xmlModelCodecs: new IUaXmlModelCodec[] { registry });
        var xml = UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, current);
        Assert.That(UaXmlEncoding.ConvertExtension(xml, (byte)UaExtensionObjectEncodings.Binary, current).Body, Is.EqualTo(binary.Body));
    }

    /// <summary>
    /// 注册冲突按跨格式完整身份检查，错误根和 schema URI 不能凭准确 XML 编码节点冒充合法正文。
    /// </summary>
    [TestCase(false, TestName = "BusinessXml_GeneratedRejectsWrongRootAndNamespace")]
    [TestCase(true, TestName = "BusinessXml_DynamicRejectsWrongRootAndNamespace")]
    public void RegistrationsAndWrongRootIdentitiesRejectWithoutPoisoningValidBodies(bool dynamic)
    {
        var model = new FixtureModel(Namespaces);
        var registry = Registry(model.Descriptors.ToArray());
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(Namespaces,
            xmlModelCodecs: new IUaXmlModelCodec[] { model, model }));
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(Namespaces,
            modelCodecs: new IUaJsonModelCodec[] { new FixtureModel(Namespaces) }, xmlModelCodecs: new IUaXmlModelCodec[] { model }));
        var context = new UaTextEncodingContext(Namespaces, xmlModelCodecs: dynamic
            ? new IUaXmlModelCodec[] { registry } : new IUaXmlModelCodec[] { model });
        foreach (var text in new[] { "<Choice xmlns=\"urn:test:generated:main\"/>", "<Frame xmlns=\"urn:test:wrong:schema\"/>" })
        {
            var extension = new UaExtensionObject(model.FrameXmlEncodingId, (byte)UaExtensionObjectEncodings.Xml, Encoding.UTF8.GetBytes(text));
            Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.ConvertExtension(extension,
                (byte)UaExtensionObjectEncodings.Binary, context))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        }
        var expected = model.EncodeFrame(model.DecodeFrameXml(Encoding.UTF8.GetBytes(GoldenFrame), context));
        var xml = UaXmlEncoding.ConvertExtension(expected, (byte)UaExtensionObjectEncodings.Xml, context);
        Assert.That(UaXmlEncoding.ConvertExtension(xml, (byte)UaExtensionObjectEncodings.Binary, context).Body, Is.EqualTo(expected.Body));
    }

    /// <summary>
    /// XML 注册的类型总量和 codec 数量均在精确边界拒绝超额，发布上下文不借用调用方的目录及注册数组。
    /// </summary>
    [Test]
    public void XmlRegistrationLimitsAndCallerOwnershipRemainIndependent()
    {
        var definitions = Enumerable.Range(0, Namespaces.Length + 1).Select(index => new UaTypeDescriptor(
            new UaNodeId("Packet" + index, 1), new UaNodeId("Packet.Binary" + index, 1), "Packet" + index,
            UaTypeKind.Structure, namespaceUri: Namespaces[1], xmlEncodingId: new UaNodeId("Packet.Xml" + index, 1))).ToArray();
        var limits = new UaEncodingLimits(maxArrayLength: Namespaces.Length);
        var registry = Registry(definitions.Take(Namespaces.Length).ToArray());
        var namespaces = (string[])Namespaces.Clone();
        var codecs = new IUaXmlModelCodec[] { registry };
        var context = new UaTextEncodingContext(namespaces, limits: limits, xmlModelCodecs: codecs);
        codecs[0] = Registry(definitions.Last());
        namespaces[1] = "urn:changed";
        var binary = registry.Encode(new UaStructureValue(definitions[0]));
        var xml = UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, context);
        Assert.That(xml.EncodingId, Is.EqualTo(definitions[0].XmlEncodingId));
        Assert.That(context.NamespaceUris[1], Is.EqualTo(Namespaces[1]));
        Assert.That(UaXmlEncoding.ConvertExtension(xml, (byte)UaExtensionObjectEncodings.Binary, context).Body, Is.Empty);
        Assert.That(Assert.Throws<UaException>(() => new UaTextEncodingContext(Namespaces, limits: limits,
            xmlModelCodecs: new IUaXmlModelCodec[] { Registry(definitions) }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => new UaTextEncodingContext(Namespaces, limits: limits,
            xmlModelCodecs: Enumerable.Repeat<IUaXmlModelCodec>(registry, Namespaces.Length + 1).ToArray()))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, context).Body, Is.EqualTo(xml.Body));
    }

    /// <summary>
    /// 同身份布局替换和移除后，旧 XML 上下文的两个转换方向均拒绝；只有重新注册才能使用当前字段合同。
    /// </summary>
    [Test]
    public void ReplacedAndRemovedXmlModelsRejectBothDirectionsAndRecover()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, "urn:test:xml:version" };
        var first = new UaTypeDescriptor(new UaNodeId("Packet", 1), new UaNodeId("Packet.Binary", 1), "Packet",
            UaTypeKind.Structure, new[] { new UaFieldDescriptor("Counter", UaNodeIds.UInt64) },
            namespaceUri: namespaces[1], xmlEncodingId: new UaNodeId("Packet.Xml", 1));
        var registry = new UaComplexTypeRegistry();
        registry.InstallModels(new[] { new UaComplexTypeModel(namespaces[1], "1", new[] { first }) });
        var old = new UaTextEncodingContext(namespaces, xmlModelCodecs: new IUaXmlModelCodec[] { registry });
        var binary = registry.Encode(new UaStructureValue(first) { ["Counter"] = ulong.MaxValue });
        var xml = UaXmlEncoding.ConvertExtension(binary, (byte)UaExtensionObjectEncodings.Xml, old);
        var next = new UaTypeDescriptor(first.DataTypeId, first.BinaryEncodingId, "Packet", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Counter", UaNodeIds.String) }, namespaceUri: namespaces[1], xmlEncodingId: first.XmlEncodingId);
        registry.InstallModels(new[] { new UaComplexTypeModel(namespaces[1], "2", new[] { next }) });
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.ConvertExtension(binary,
            (byte)UaExtensionObjectEncodings.Xml, old))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.ConvertExtension(xml,
            (byte)UaExtensionObjectEncodings.Binary, old))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var current = new UaTextEncodingContext(namespaces, xmlModelCodecs: new IUaXmlModelCodec[] { registry });
        var replacement = registry.Encode(new UaStructureValue(next) { ["Counter"] = "new 雪" });
        var changed = UaXmlEncoding.ConvertExtension(replacement, (byte)UaExtensionObjectEncodings.Xml, current);
        var restored = UaXmlEncoding.ConvertExtension(changed, (byte)UaExtensionObjectEncodings.Binary, current);
        Assert.That(registry.Decode(restored)!["Counter"], Is.EqualTo("new 雪"));
        registry.RemoveModels(new[] { namespaces[1] });
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.ConvertExtension(replacement,
            (byte)UaExtensionObjectEncodings.Xml, current))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => UaXmlEncoding.ConvertExtension(changed,
            (byte)UaExtensionObjectEncodings.Binary, current))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        registry.InstallModels(new[] { new UaComplexTypeModel(namespaces[1], "3", new[] { next }) });
        var recovered = new UaTextEncodingContext(namespaces, xmlModelCodecs: new IUaXmlModelCodec[] { registry });
        Assert.That(UaXmlEncoding.ConvertExtension(changed, (byte)UaExtensionObjectEncodings.Binary, recovered).Body,
            Is.EqualTo(replacement.Body));
    }
}
