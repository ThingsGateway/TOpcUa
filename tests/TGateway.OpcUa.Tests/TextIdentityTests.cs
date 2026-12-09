using System;
using System.Collections.Generic;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 用独立文本向量核对URI身份转义、索引重绑和非法输入，不以单纯往返代替协议预期。
/// </summary>
public sealed class TextIdentityTests
{
    /// <summary>
    /// 同时包含协议分隔符、百分号、大小写与中文，格式化不能规范化URI。
    /// </summary>
    private const string ModelUri = "urn:Plant;Line%Case/中文";

    /// <summary>
    /// 黄金文本只转义两个协议保留字符，URI中的Unicode原样保留。
    /// </summary>
    private const string EscapedModelUri = "urn:Plant%3BLine%25Case/中文";

    /// <summary>
    /// 远程服务器目录与namespace目录独立映射。
    /// </summary>
    private const string RemoteServerUri = "urn:Server;Remote%One";

    /// <summary>
    /// 故意构造孤立高代理项验证严格Unicode拒绝，不把非法测试数据写进用例名称。
    /// </summary>
    private const char UnpairedHighSurrogate = '\uD800';

    /// <summary>
    /// 四种标识使用独立期望文本，零或空正文在非标准namespace中不得变成null。
    /// </summary>
    [TestCase("Numeric", TestName = "TextIdentity_NumericMaximum")]
    [TestCase("String", TestName = "TextIdentity_StringDelimiters")]
    [TestCase("Guid", TestName = "TextIdentity_Guid")]
    [TestCase("Opaque", TestName = "TextIdentity_Opaque")]
    [TestCase("Zero", TestName = "TextIdentity_NumericZero")]
    [TestCase("EmptyString", TestName = "TextIdentity_EmptyString")]
    [TestCase("EmptyGuid", TestName = "TextIdentity_EmptyGuid")]
    [TestCase("EmptyOpaque", TestName = "TextIdentity_EmptyOpaque")]
    public void FourIdentifierFormsPreserveTheirExplicitNamespace(string scenario)
    {
        var context = CreateContext();
        var (node, identifier) = scenario switch
        {
            "Numeric" => (new UaNodeId(uint.MaxValue, 1), "i=4294967295"),
            "String" => (new UaNodeId("设备;ns=9;s=raw%25", 1), "s=设备;ns=9;s=raw%25"),
            "Guid" => (new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 1), "g=00112233-4455-6677-8899-aabbccddeeff"),
            "Opaque" => (new UaNodeId(new byte[] { 1, 2, 255 }, 1), "b=AQL/"),
            "Zero" => (new UaNodeId(0, 1), "i=0"),
            "EmptyString" => (new UaNodeId(string.Empty, 1), "s="),
            "EmptyGuid" => (new UaNodeId(Guid.Empty, 1), "g=00000000-0000-0000-0000-000000000000"),
            _ => (new UaNodeId(ReadOnlySpan<byte>.Empty, 1), "b=")
        };
        var expected = "nsu=" + EscapedModelUri + ";" + identifier;
        Assert.That(context.FormatNodeId(node), Is.EqualTo(expected));
        Assert.That(context.ParseNodeId(expected), Is.EqualTo(node));
        Assert.That(context.ParseNodeId(expected).IsNull, Is.False);
        Assert.That(context.FormatNodeId(node, false), Is.EqualTo("ns=1;" + identifier));
        Assert.That(context.ParseNodeId("ns=1;" + identifier), Is.EqualTo(node));
        Assert.That(context.ParseExpandedNodeId(expected), Is.EqualTo(new UaExpandedNodeId(node)));
        Assert.That(context.ResolveNodeId(new UaExpandedNodeId(node, ModelUri)), Is.EqualTo(node));
    }

    /// <summary>
    /// 相同URI在另一会话重排后绑定新索引，目录数组的后继修改不影响任一上下文。
    /// </summary>
    [Test]
    public void UriSnapshotsRebindWithoutMutatingSourceTables()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, ModelUri, "urn:Other" };
        var servers = new[] { "urn:Local", RemoteServerUri };
        var first = new UaTextEncodingContext(namespaces, servers);
        namespaces[1] = "urn:Mutated";
        servers[1] = "urn:MutatedServer";
        var second = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:Other", ModelUri },
            new[] { "urn:Local", "urn:OtherServer", RemoteServerUri });
        var text = first.FormatExpandedNodeId(new UaExpandedNodeId(new UaNodeId("Value", 1), ServerIndex: 1));
        Assert.That(text, Is.EqualTo("svu=urn:Server%3BRemote%25One;nsu=" + EscapedModelUri + ";s=Value"));
        Assert.That(second.ParseExpandedNodeId(text), Is.EqualTo(new UaExpandedNodeId(new UaNodeId("Value", 2), ServerIndex: 2)));
        Assert.That(first.NamespaceUris[1], Is.EqualTo(ModelUri));
        Assert.That(first.ServerUris[1], Is.EqualTo(RemoteServerUri));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)first.NamespaceUris)[1] = "urn:Changed");
        Assert.Throws<NotSupportedException>(() => ((IList<string>)first.ServerUris)[1] = "urn:Changed");
        Assert.That(first.ParseNodeId("nsu=" + EscapedModelUri + ";s=Value"), Is.EqualTo(new UaNodeId("Value", 1)));
        Assert.That(second.ParseNodeId("nsu=" + EscapedModelUri + ";s=Value"), Is.EqualTo(new UaNodeId("Value", 2)));
    }

    /// <summary>
    /// 已知与未知绝对身份各自保持语义，uint最大服务器索引不能因有符号转换变成本地。
    /// </summary>
    [Test]
    public void RemoteAndUnknownAbsoluteIdentitiesKeepTheirOwnership()
    {
        var context = CreateContext();
        const string unknown = "svr=4294967295;nsu=urn:Unknown%3BNamespace;s=Remote;Value";
        var parsed = context.ParseExpandedNodeId(unknown);
        Assert.That(parsed.ServerIndex, Is.EqualTo(uint.MaxValue));
        Assert.That(parsed.NamespaceUri, Is.EqualTo("urn:Unknown;Namespace"));
        Assert.That(parsed.NodeId, Is.EqualTo(new UaNodeId("Remote;Value")));
        Assert.That(context.FormatExpandedNodeId(parsed), Is.EqualTo(unknown));
        Assert.Throws<ArgumentException>(() => context.ResolveNodeId(parsed));
        var localUnknown = context.ParseExpandedNodeId("nsu=urn:Unknown;i=0");
        Assert.That(localUnknown.NamespaceUri, Is.EqualTo("urn:Unknown"));
        Assert.That(localUnknown.NodeId, Is.EqualTo(default(UaNodeId)));
        Assert.That(context.FormatExpandedNodeId(localUnknown), Is.EqualTo("nsu=urn:Unknown;i=0"));
        Assert.Throws<FormatException>(() => context.ResolveNodeId(localUnknown));
        var indexed = context.ParseExpandedNodeId("svr=4294967295;ns=65535;i=0");
        Assert.That(indexed.NodeId, Is.EqualTo(new UaNodeId(0, ushort.MaxValue)));
        Assert.That(context.FormatExpandedNodeId(indexed), Is.EqualTo("svr=4294967295;ns=65535;i=0"));
        Assert.That(context.FormatExpandedNodeId(new UaExpandedNodeId(new UaNodeId("Value", 1), ServerIndex: 1), false),
            Is.EqualTo("svr=1;ns=1;s=Value"));
    }

    /// <summary>
    /// 标准namespace显式URI与索引形式一致，本地null和非标准namespace中的零不能混淆。
    /// </summary>
    [Test]
    public void StandardNamespaceAndSinglePassPercentDecodingRemainDistinct()
    {
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:literal%3B", "urn:测试" });
        Assert.That(context.ParseNodeId("nsu=" + UaBinarySchema.UaNamespaceUri + ";i=0"), Is.EqualTo(default(UaNodeId)));
        Assert.That(context.FormatNodeId(default), Is.EqualTo("i=0"));
        Assert.That(context.ParseNodeId("nsu=urn:literal%253B;i=0"), Is.EqualTo(new UaNodeId(0, 1)));
        Assert.Throws<FormatException>(() => context.ParseNodeId("nsu=urn:literal%3B;i=0"));
        Assert.That(context.ParseNodeId("nsu=urn:%E6%B5%8B%E8%AF%95;s=Value"), Is.EqualTo(new UaNodeId("Value", 2)));
        Assert.That(context.FormatNodeId(new UaNodeId("Value", 2)), Is.EqualTo("nsu=urn:测试;s=Value"));
    }

    /// <summary>
    /// percent字节超过栈缓冲容量时仍按一次严格UTF-8解码，小写十六进制与大写语义一致。
    /// </summary>
    [Test]
    public void LongEscapedUriRunsKeepTheirFullUtf8Identity()
    {
        var name = new string('中', 100);
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:" + name, "urn:Mixed;Case%One" });
        var text = "nsu=urn:" + string.Concat(System.Linq.Enumerable.Repeat("%e4%b8%ad", name.Length)) + ";s=Value";
        Assert.That(context.ParseNodeId(text), Is.EqualTo(new UaNodeId("Value", 1)));
        Assert.That(context.FormatNodeId(new UaNodeId("Value", 1)), Is.EqualTo("nsu=urn:" + name + ";s=Value"));
        Assert.That(context.ParseQualifiedName("nsu=urn:Mixed%3bCase%25One;Name"), Is.EqualTo(new UaQualifiedName(2, "Name")));
        Assert.That(context.FormatQualifiedName(new UaQualifiedName(2, "Name")), Is.EqualTo("nsu=urn:Mixed%3BCase%25One;Name"));
    }

    /// <summary>
    /// QualifiedName的namespace零名称可含冒号或类似URI前缀，只有歧义形态添加0:。
    /// </summary>
    [TestCase("Temperature", "Temperature", TestName = "QualifiedText_Plain")]
    [TestCase("", "", TestName = "QualifiedText_Empty")]
    [TestCase("2:Temperature", "0:2:Temperature", TestName = "QualifiedText_NumericPrefix")]
    [TestCase("nsu=urn:literal;Name", "0:nsu=urn:literal;Name", TestName = "QualifiedText_UriPrefix")]
    [TestCase("nsu=literal", "nsu=literal", TestName = "QualifiedText_IncompleteUriName")]
    [TestCase("设备:温度", "设备:温度", TestName = "QualifiedText_OrdinaryColon")]
    [TestCase("١:温度", "١:温度", TestName = "QualifiedText_UnicodeDigitName")]
    [TestCase("A;B%25", "A;B%25", TestName = "QualifiedText_ReservedNameCharacters")]
    public void NamespaceZeroNamesDoNotAccidentallyBecomeQualified(string name, string expected)
    {
        var context = CreateContext();
        var value = new UaQualifiedName(0, name);
        Assert.That(context.FormatQualifiedName(value), Is.EqualTo(expected));
        Assert.That(context.ParseQualifiedName(expected), Is.EqualTo(value));
    }

    /// <summary>
    /// 非零namespace空名称仍携带URI，缺失名称只在namespace零可表达。
    /// </summary>
    [Test]
    public void QualifiedNamesPreserveNullEmptyAndCurrentUriIndex()
    {
        var context = CreateContext();
        Assert.That(context.FormatQualifiedName(default), Is.Null);
        Assert.That(context.ParseQualifiedName(null), Is.EqualTo(default(UaQualifiedName)));
        Assert.That(context.FormatQualifiedName(new UaQualifiedName(1, "")), Is.EqualTo("nsu=" + EscapedModelUri + ";"));
        Assert.That(context.ParseQualifiedName("nsu=" + EscapedModelUri + ";"), Is.EqualTo(new UaQualifiedName(1, "")));
        Assert.That(context.FormatQualifiedName(new UaQualifiedName(1, "Name"), false), Is.EqualTo("1:Name"));
        Assert.That(context.ParseQualifiedName("1:Name"), Is.EqualTo(new UaQualifiedName(1, "Name")));
        Assert.Throws<ArgumentException>(() => context.FormatQualifiedName(new UaQualifiedName(1, null)));
        Assert.Throws<ArgumentException>(() => context.FormatQualifiedName(new UaQualifiedName(ushort.MaxValue, "Name")));
        Assert.Throws<FormatException>(() => context.ParseQualifiedName("65536:Name"));
        Assert.Throws<FormatException>(() => context.ParseQualifiedName("3:Name"));
        Assert.Throws<FormatException>(() => context.ParseQualifiedName("nsu=urn:Unknown;Name"));
    }

    /// <summary>
    /// 非法percent及UTF-8、未知URI和重复前缀明确失败，后继合法解析仍使用原目录。
    /// </summary>
    [TestCase("MissingDelimiter", TestName = "InvalidTextIdentity_MissingDelimiter")]
    [TestCase("EmptyUri", TestName = "InvalidTextIdentity_EmptyUri")]
    [TestCase("UnknownUri", TestName = "InvalidTextIdentity_UnknownUri")]
    [TestCase("LonePercent", TestName = "InvalidTextIdentity_LonePercent")]
    [TestCase("ShortHex", TestName = "InvalidTextIdentity_ShortHex")]
    [TestCase("NonHex", TestName = "InvalidTextIdentity_NonHex")]
    [TestCase("InvalidContinuation", TestName = "InvalidTextIdentity_InvalidContinuation")]
    [TestCase("OverlongUtf8", TestName = "InvalidTextIdentity_OverlongUtf8")]
    [TestCase("SurrogateUtf8", TestName = "InvalidTextIdentity_SurrogateUtf8")]
    [TestCase("UnterminatedUtf8", TestName = "InvalidTextIdentity_UnterminatedUtf8")]
    [TestCase("NamespaceOverflow", TestName = "InvalidTextIdentity_NamespaceOverflow")]
    [TestCase("NegativeNamespace", TestName = "InvalidTextIdentity_NegativeNamespace")]
    [TestCase("DuplicateNamespace", TestName = "InvalidTextIdentity_DuplicateNamespace")]
    [TestCase("DuplicateServer", TestName = "InvalidTextIdentity_DuplicateServer")]
    [TestCase("UnknownServer", TestName = "InvalidTextIdentity_UnknownServer")]
    [TestCase("ServerOverflow", TestName = "InvalidTextIdentity_ServerOverflow")]
    [TestCase("NegativeServer", TestName = "InvalidTextIdentity_NegativeServer")]
    [TestCase("LocalIndexUnknown", TestName = "InvalidTextIdentity_LocalIndexUnknown")]
    public void InvalidIdentitiesCannotMutateOrSilentlyRebindTheTables(string scenario)
    {
        var context = CreateContext();
        var text = scenario switch
        {
            "MissingDelimiter" => "nsu=urn:Plant",
            "EmptyUri" => "nsu=;i=0",
            "UnknownUri" => "nsu=urn:Unknown;i=0",
            "LonePercent" => "nsu=urn:%;i=0",
            "ShortHex" => "nsu=urn:%2;i=0",
            "NonHex" => "nsu=urn:%GG;i=0",
            "InvalidContinuation" => "nsu=urn:%80;i=0",
            "OverlongUtf8" => "nsu=urn:%C0%AF;i=0",
            "SurrogateUtf8" => "nsu=urn:%ED%A0%80;i=0",
            "UnterminatedUtf8" => "nsu=urn:%E4%B8;i=0",
            "NamespaceOverflow" => "ns=65536;i=0",
            "NegativeNamespace" => "ns=-1;i=0",
            "DuplicateNamespace" => "nsu=" + EscapedModelUri + ";ns=1;i=0",
            "DuplicateServer" => "svr=1;svr=2;i=0",
            "UnknownServer" => "svu=urn:Unknown;i=0",
            "ServerOverflow" => "svr=4294967296;i=0",
            "NegativeServer" => "svr=-1;i=0",
            _ => "ns=65535;i=0"
        };
        if (scenario is "UnknownUri" or "LocalIndexUnknown")
        {
            Assert.Throws<FormatException>(() => context.ParseNodeId(text));
        }
        else if (scenario is "NamespaceOverflow" or "NegativeNamespace" or "DuplicateNamespace" or "DuplicateServer")
        {
            var exception = Assert.Throws<UaNodeIdParseException>(() => context.ParseExpandedNodeId(text))!;
            var expected = scenario is "NamespaceOverflow" or "NegativeNamespace"
                ? UaNodeIdParseError.InvalidNamespaceIndex : UaNodeIdParseError.IdentifierMissing;
            Assert.That(exception.Error, Is.EqualTo(expected));
        }
        else
        {
            Assert.Throws<FormatException>(() => context.ParseExpandedNodeId(text));
        }
        Assert.That(context.NamespaceUris, Has.Count.EqualTo(2));
        Assert.That(context.ServerUris, Has.Count.EqualTo(2));
        Assert.That(context.ParseNodeId("nsu=" + EscapedModelUri + ";s=Recovery"), Is.EqualTo(new UaNodeId("Recovery", 1)));
        Assert.That(context.ParseExpandedNodeId("svr=1;i=0").ServerIndex, Is.EqualTo(1));
    }

    /// <summary>
    /// 字节预算按UTF-8而不是UTF-16长度计算，达到边界可用，超过一字节拒绝。
    /// </summary>
    [Test]
    public void Utf8QuotasAndMalformedUnicodeAreEnforcedAtBothBoundaries()
    {
        const int quota = 64;
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri }, limits: new UaEncodingLimits(128, quota, 4));
        var exact = "s=" + new string('x', quota - 2);
        Assert.That(Encoding.UTF8.GetByteCount(exact), Is.EqualTo(quota));
        Assert.That(context.FormatNodeId(context.ParseNodeId(exact)), Is.EqualTo(exact));
        Assert.That(Assert.Throws<UaException>(() => context.ParseNodeId(exact + "x"))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => context.FormatNodeId(new UaNodeId(new string('x', quota - 1))))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var chinese = new string('中', 22);
        Assert.That(chinese.Length, Is.LessThan(quota));
        Assert.Throws<UaException>(() => context.ParseQualifiedName(chinese));
        var malformed = "s=" + UnpairedHighSurrogate;
        Assert.Throws<FormatException>(() => context.ParseNodeId(malformed));
        Assert.Throws<FormatException>(() => context.FormatNodeId(new UaNodeId(malformed)));
        Assert.Throws<FormatException>(() => context.ParseQualifiedName(malformed));
        Assert.That(context.ParseNodeId("s=Recovery"), Is.EqualTo(new UaNodeId("Recovery")));
    }

    /// <summary>
    /// URI目录不可包含冲突身份、空URI或错误零索引，数量预算在复制前检查。
    /// </summary>
    [Test]
    public void InvalidOrExcessiveTablesAreRejectedBeforeUse()
    {
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(Array.Empty<string>()));
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(new[] { "urn:Wrong", UaBinarySchema.UaNamespaceUri }));
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, ModelUri, ModelUri }));
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "" }));
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri }, new[] { "urn:Local", "urn:Local" }));
        var limits = new UaEncodingLimits(128, 64, 1);
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:Other" }, limits: limits));
        Assert.Throws<ArgumentException>(() => new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri }, new[] { "urn:Local", "urn:Remote" }, limits));
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri }, new[] { "urn:Local" }, limits);
        Assert.That(context.ParseExpandedNodeId("svr=4294967295;i=0").ServerIndex, Is.EqualTo(uint.MaxValue));
        Assert.Throws<ArgumentException>(() => context.FormatNodeId(new UaNodeId("Unknown", 1)));
    }

    /// <summary>
    /// 所有测试使用独立固定目录，解析不得向其中追加失败输入。
    /// </summary>
    private static UaTextEncodingContext CreateContext()
    {
        return new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, ModelUri }, new[] { "urn:Local", RemoteServerUri });
    }
}
