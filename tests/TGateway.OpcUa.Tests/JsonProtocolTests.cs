using System;
using System.Text;
using System.Text.Json;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 从独立服务文本验证真实生成codec，协议身份、继承字段及嵌套值不能只靠本库往返证明。
/// </summary>
public sealed class JsonProtocolTests
{
    /// <summary>
    /// 业务节点使用稳定URI，黄金文本和模型共享目录而不共享字段编码逻辑。
    /// </summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:json:protocol" });

    /// <summary>
    /// 独立Read请求以数据类型身份而非Binary编码身份包裹，黄金字段顺序刻意不同于声明。
    /// </summary>
    [Test]
    public void ReadRequestMatchesIndependentServiceFieldsAndTypeIdentity()
    {
        const string golden = """
            {"NodesToRead":[{"DataEncoding":"Default Binary","AttributeId":13,"NodeId":"nsu=urn:json:protocol;s=Counter","IndexRange":"1:2"}],
             "TimestampsToReturn":2,"MaxAge":1.25,"RequestHeader":{"TimeoutHint":3000,"RequestHandle":7},"UaTypeId":"i=629"}
            """;
        var request = (ReadRequest)UaJsonEncoding.DecodeMessage(Encoding.UTF8.GetBytes(golden), Context);
        Assert.That(request.RequestHeader.RequestHandle, Is.EqualTo(7u));
        Assert.That(request.RequestHeader.TimeoutHint, Is.EqualTo(3000u));
        Assert.That(request.MaxAge, Is.EqualTo(1.25));
        Assert.That(request.TimestampsToReturn, Is.EqualTo(TimestampsToReturn.Both));
        Assert.That(request.NodesToRead, Has.Length.EqualTo(1));
        var node = request.NodesToRead![0];
        Assert.That(node.NodeId, Is.EqualTo(new UaNodeId("Counter", 1)));
        Assert.That(node.AttributeId, Is.EqualTo(UaAttributeIds.Value));
        Assert.That(node.IndexRange, Is.EqualTo("1:2"));
        Assert.That(node.DataEncoding, Is.EqualTo(new UaQualifiedName(0, "Default Binary")));
        AssertSameJson(UaJsonEncoding.EncodeMessage(request, Context), golden);
        var binary = UaMessageEncoding.EncodeMessage(request);
        var binaryReader = new UaBinaryReader(binary);
        Assert.That(binaryReader.ReadNodeId(), Is.EqualTo(new UaNodeId(request.BinaryEncodingId)));
        var restored = UaProtocolCodec.ReadReadRequest(ref binaryReader);
        binaryReader.EnsureEnd();
        Assert.That(restored.NodesToRead![0].NodeId, Is.EqualTo(node.NodeId));
        Assert.That(restored.RequestHeader.RequestHandle, Is.EqualTo(7u));
    }

    /// <summary>
    /// 标准Read响应同时保留UInt64精度、品质信息位、双时标、诊断索引和独占数组。
    /// </summary>
    [Test]
    public void ReadResponseKeepsDataValuesDiagnosticsAndOwnedResults()
    {
        var status = UaStatusCodes.BadTypeMismatch | UaStatusCodeMasks.Overflow;
        var golden = "{\"UaTypeId\":\"i=632\",\"ResponseHeader\":{\"RequestHandle\":9,\"StringTable\":[\"field\"]},"
            + "\"Results\":[{\"UaType\":9,\"Value\":\"18446744073709551615\",\"Status\":{\"Code\":" + status
            + "},\"SourceTimestamp\":\"2026-12-01T00:00:00.0000001Z\",\"ServerTimestamp\":\"2026-12-01T00:00:00.0000002Z\","
            + "\"SourcePicoseconds\":1,\"ServerPicoseconds\":9999}],\"DiagnosticInfos\":[{\"SymbolicId\":0,\"AdditionalInfo\":\"detail\"}]}";
        var bytes = Encoding.UTF8.GetBytes(golden);
        var response = (ReadResponse)UaJsonEncoding.DecodeMessage(bytes);
        Array.Fill(bytes, (byte)' ');
        Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(9u));
        Assert.That(response.ResponseHeader.StringTable, Is.EqualTo(new[] { "field" }));
        Assert.That(response.Results, Has.Length.EqualTo(1));
        var result = response.Results![0];
        Assert.That(result.Value!.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(result.StatusCode, Is.EqualTo(status));
        Assert.That(result.SourceTimestamp, Is.EqualTo(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1)));
        Assert.That(result.ServerTimestamp, Is.EqualTo(result.SourceTimestamp!.Value.AddTicks(1)));
        Assert.That((result.SourcePicoseconds, result.ServerPicoseconds), Is.EqualTo(((ushort)1, UaDataValue.MaximumPicoseconds)));
        Assert.That(response.DiagnosticInfos![0]!.SymbolicId, Is.Zero);
        Assert.That(response.DiagnosticInfos[0]!.AdditionalInfo, Is.EqualTo("detail"));
        AssertSameJson(UaJsonEncoding.EncodeMessage(response), golden);
    }

    /// <summary>
    /// Write请求的数据值在Value内直接携带矩阵字段，不生成旧式嵌套Variant信封。
    /// </summary>
    [Test]
    public void WriteRequestKeepsMatrixShapeInItsDataValue()
    {
        const string golden = """
            {"UaTypeId":"i=671","RequestHeader":{"RequestHandle":17},"NodesToWrite":[
             {"NodeId":"nsu=urn:json:protocol;s=Matrix","AttributeId":13,
              "Value":{"Dimensions":[2,2],"Value":["0","1","2","18446744073709551615"],"UaType":9}}]}
            """;
        var request = (WriteRequest)UaJsonEncoding.DecodeMessage(Encoding.UTF8.GetBytes(golden), Context);
        Assert.That(request.RequestHeader.RequestHandle, Is.EqualTo(17u));
        var item = request.NodesToWrite![0];
        Assert.That(item.NodeId, Is.EqualTo(new UaNodeId("Matrix", 1)));
        Assert.That(item.AttributeId, Is.EqualTo(UaAttributeIds.Value));
        var value = item.Value.Value!.Value;
        Assert.That(value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(value.IsArray, Is.True);
        Assert.That(value.Value, Is.EqualTo(new ulong[] { 0, 1, 2, ulong.MaxValue }));
        Assert.That(value.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        AssertSameJson(UaJsonEncoding.EncodeMessage(request, Context), golden);
    }

    /// <summary>
    /// Browse的视图、方向和掩码按标准字段消费，枚举名称提示不能覆盖其数值后缀。
    /// </summary>
    [Test]
    public void BrowseRequestUsesNumericEnumerationMeaningAndUnknownMembers()
    {
        const string golden = """
            {"UaTypeId":"i=525","RequestHeader":{"RequestHandle":1},"View":{"ViewId":"nsu=urn:json:protocol;s=View"},
             "RequestedMaxReferencesPerNode":8,"NodesToBrowse":[{"NodeId":"i=85","BrowseDirection":"Ignored_2",
             "ReferenceTypeId":"i=33","IncludeSubtypes":true,"ResultMask":63}]}
            """;
        var request = (BrowseRequest)UaJsonEncoding.DecodeMessage(Encoding.UTF8.GetBytes(golden), Context);
        Assert.That(request.View.ViewId, Is.EqualTo(new UaNodeId("View", 1)));
        Assert.That(request.RequestedMaxReferencesPerNode, Is.EqualTo(8u));
        var item = request.NodesToBrowse![0];
        Assert.That(item.NodeId, Is.EqualTo(UaNodeIds.ObjectsFolder));
        Assert.That(item.BrowseDirection, Is.EqualTo(BrowseDirection.Both));
        Assert.That(item.ReferenceTypeId, Is.EqualTo(UaNodeIds.HierarchicalReferences));
        Assert.That(item.IncludeSubtypes, Is.True);
        Assert.That(item.ResultMask, Is.EqualTo(UaBrowseResultMasks.All));
        var reader = new UaJsonReader("{\"BrowseDirection\":2147483647}"u8);
        Assert.That((int)UaJsonProtocolCodec.ReadBrowseDescription(ref reader).BrowseDirection, Is.EqualTo(int.MaxValue));
        reader.EnsureEnd();
        Assert.That(Assert.Throws<UaException>(() => ReadBrowseDirectionOverflow())!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 继承的PolicyId与子类二进制密码都在同一对象中，未知字段和其合法重复兄弟可以跳过。
    /// </summary>
    [Test]
    public void DerivedIdentityTokenKeepsBaseFieldsAndBinaryPassword()
    {
        const string golden = """
            {"Password":"AP8B","UserName":"user","PolicyId":"policy","EncryptionAlgorithm":"urn:algorithm","UaTypeId":"i=322"}
            """;
        var token = (UserNameIdentityToken)UaJsonEncoding.DecodeMessage(Encoding.UTF8.GetBytes(golden));
        Assert.That(token.PolicyId, Is.EqualTo("policy"));
        Assert.That(token.UserName, Is.EqualTo("user"));
        Assert.That(token.Password, Is.EqualTo(new byte[] { 0, 255, 1 }));
        Assert.That(token.EncryptionAlgorithm, Is.EqualTo("urn:algorithm"));
        AssertSameJson(UaJsonEncoding.EncodeMessage(token), golden);
        var extension = UaMessageEncoding.EncodeExtension(token);
        using var writer = new UaJsonWriter();
        writer.WriteExtensionObject(extension);
        AssertSameJson(writer.GetEncodedBytes(), golden);
    }

    /// <summary>
    /// 节点属性的基类字段、标量Variant、负秩和数组声明通过标准ExtensionObject静态恢复。
    /// </summary>
    [Test]
    public void InheritedNodeAttributesDecodeFromAnInlineExtensionObject()
    {
        const string golden = """
            {"UaTypeId":"i=355","DisplayName":{"Text":"Counter","Locale":"en"},"WriteMask":1,
             "Value":{"UaType":9,"Value":"18446744073709551615"},"DataType":"i=9","ValueRank":-1,
             "ArrayDimensions":[2,3],"AccessLevel":3,"Historizing":true}
            """;
        var reader = new UaJsonReader(Encoding.UTF8.GetBytes(golden));
        var extension = reader.ReadExtensionObject();
        reader.EnsureEnd();
        var attributes = (VariableAttributes)UaMessageEncoding.DecodeExtension(extension)!;
        Assert.That(attributes.DisplayName, Is.EqualTo(new UaLocalizedText("Counter", "en")));
        Assert.That(attributes.WriteMask, Is.EqualTo(1u));
        Assert.That(attributes.Value.GetUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(attributes.DataType, Is.EqualTo(UaNodeIds.UInt64));
        Assert.That(attributes.ValueRank, Is.EqualTo(UaValueRanks.Scalar));
        Assert.That(attributes.ArrayDimensions, Is.EqualTo(new uint[] { 2, 3 }));
        Assert.That(attributes.AccessLevel, Is.EqualTo(3));
        Assert.That(attributes.Historizing, Is.True);
        AssertSameJson(UaJsonEncoding.EncodeMessage(attributes), golden);
    }

    /// <summary>
    /// Compact省略null数组但保留显式空数组和空字符串，不把调用方的空集合变成缺失。
    /// </summary>
    [Test]
    public void CompactDefaultsKeepEmptyStringsAndNormalizeEmptyArrays()
    {
        var reader = new UaJsonReader("{\"PolicyId\":\"\",\"Discovery\":[{\"A\":1},{\"A\":2}]}"u8);
        var token = UaJsonProtocolCodec.ReadAnonymousIdentityToken(ref reader);
        reader.EnsureEnd();
        using var writer = new UaJsonWriter();
        UaJsonProtocolCodec.WriteAnonymousIdentityToken(writer, token);
        AssertSameJson(writer.GetEncodedBytes(), "{\"PolicyId\":\"\"}");
        var arrayReader = new UaJsonReader("{\"NodesToRead\":null}"u8);
        var request = UaJsonProtocolCodec.ReadReadRequest(ref arrayReader);
        arrayReader.EnsureEnd();
        Assert.That(request.NodesToRead, Is.Null);
        request.NodesToRead = Array.Empty<ReadValueId>();
        using var defaults = new UaJsonWriter();
        UaJsonProtocolCodec.WriteReadRequest(defaults, request);
        AssertSameJson(defaults.GetEncodedBytes(), "{\"NodesToRead\":[]}");
        var nullReader = new UaJsonReader("null"u8);
        var empty = UaJsonProtocolCodec.ReadRequestHeader(ref nullReader);
        nullReader.EnsureEnd();
        Assert.That(empty.AuthenticationToken.IsNull, Is.True);
        Assert.That(empty.RequestHandle, Is.Zero);
    }

    /// <summary>
    /// 已知消息正文的重复字段、类型错误及整数越界必须失败，不能返回字段被覆盖的成功消息。
    /// </summary>
    [TestCase("{\"UaTypeId\":\"i=629\",\"MaxAge\":1,\"MaxAge\":2}", TestName = "JsonService_DuplicateField")]
    [TestCase("{\"UaTypeId\":\"i=629\",\"RequestHeader\":{\"RequestHandle\":1,\"RequestHandle\":2}}", TestName = "JsonService_DuplicateNestedField")]
    [TestCase("{\"UaTypeId\":\"i=629\",\"NodesToRead\":[{\"AttributeId\":4294967296}]}", TestName = "JsonService_FieldOverflow")]
    [TestCase("{\"UaTypeId\":\"i=629\",\"TimestampsToReturn\":2147483648}", TestName = "JsonService_EnumOverflow")]
    [TestCase("{\"UaTypeId\":\"i=629\",\"NodesToRead\":{}}", TestName = "JsonService_ArrayType")]
    public void MalformedServiceFieldsFailAndDoNotPoisonLaterMessages(string text)
    {
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeMessage(Encoding.UTF8.GetBytes(text)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        var recovered = (ReadRequest)UaJsonEncoding.DecodeMessage("{\"UaTypeId\":\"i=629\",\"RequestHeader\":{\"RequestHandle\":7}}"u8);
        Assert.That(recovered.RequestHeader.RequestHandle, Is.EqualTo(7u));
    }

    /// <summary>
    /// 未注册类型和缺失身份明确报告不支持，Binary编码身份不能冒充JSON数据类型身份。
    /// </summary>
    [TestCase("{}", TestName = "JsonService_MissingIdentity")]
    [TestCase("{\"UaTypeId\":\"i=631\"}", TestName = "JsonService_BinaryIdentity")]
    [TestCase("{\"UaTypeId\":\"i=4294967295\"}", TestName = "JsonService_UnknownIdentity")]
    [TestCase("{\"UaTypeId\":\"nsu=urn:json:protocol;s=Custom\"}", TestName = "JsonService_UnregisteredModel")]
    public void UnregisteredMessageIdentityIsAnExplicitUnsupportedEncoding(string text)
    {
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeMessage(Encoding.UTF8.GetBytes(text), Context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDataEncodingUnsupported));
    }

    /// <summary>
    /// 同一消息的结构数组和内联Binary转换共享预算，拒绝后新消息仍可独立解码。
    /// </summary>
    [Test]
    public void StandardObjectsAndBinaryConversionShareTheAllocationBudget()
    {
        const string range = "{\"UaTypeId\":\"i=884\",\"Low\":1,\"High\":2}";
        var payload = "{\"UaType\":22,\"Value\":[" + string.Join(',', range, range, range) + "]}";
        Assert.That(Encoding.UTF8.GetByteCount(payload), Is.LessThan(256));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(payload),
            limits: new UaEncodingLimits(256, 256, 10)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var restored = UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(payload));
        Assert.That(restored.Value, Is.TypeOf<UaExtensionObject[]>().And.Length.EqualTo(3));
        Assert.That(((UaExtensionObject[])restored.Value!)[0].Body, Is.Not.SameAs(((UaExtensionObject[])restored.Value)[1].Body));
        var xml = "{\"UaType\":22,\"Value\":{\"UaTypeId\":null,\"UaEncoding\":2,\"UaBody\":\"" + new string('X', 90) + "\"}}";
        Assert.That(Encoding.UTF8.GetByteCount(xml), Is.LessThan(256));
        Assert.That(Assert.Throws<UaException>(() => UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(xml),
            limits: new UaEncodingLimits(256, 256, 10)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var xmlValue = (UaExtensionObject)UaJsonEncoding.DecodeVariant(Encoding.UTF8.GetBytes(xml)).Value!;
        Assert.That(xmlValue.Body, Is.EqualTo(Encoding.UTF8.GetBytes(new string('X', 90))));
    }

    /// <summary>
    /// 黄金文本由测试独立声明，比较JSON语义以允许合法属性顺序和Unicode转义差异。
    /// </summary>
    private static void AssertSameJson(byte[] actual, string expected)
    {
        using var actualDocument = JsonDocument.Parse(actual);
        using var expectedDocument = JsonDocument.Parse(expected);
        Assert.That(JsonElement.DeepEquals(actualDocument.RootElement, expectedDocument.RootElement), Is.True,
            Encoding.UTF8.GetString(actual));
    }

    /// <summary>
    /// ref结构读取器留在同步辅助方法内，通过真实枚举codec触发宽度拒绝。
    /// </summary>
    private static void ReadBrowseDirectionOverflow()
    {
        var reader = new UaJsonReader("{\"BrowseDirection\":2147483648}"u8);
        UaJsonProtocolCodec.ReadBrowseDescription(ref reader);
    }
}
