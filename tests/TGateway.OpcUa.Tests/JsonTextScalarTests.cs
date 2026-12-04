using System;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>直接验证 JSON 文本标量的格式、转义、输入所有权与累计配额，不依赖本库编码器往返。</summary>
public sealed class JsonTextScalarTests
{
    /// <summary>本地与远程目录固定，身份解码不得隐式注册未知本地命名空间。</summary>
    private static readonly UaTextEncodingContext Context = new(
        new[] { UaBinarySchema.UaNamespaceUri, "urn:scalar;模型" }, new[] { "urn:local", "urn:remote" });

    /// <summary>UTC、无偏移及显式偏移都保留百纳秒精度，转义只影响线上文本。</summary>
    [TestCase("\"2026-12-04T03:02:01.1234567Z\"", TestName = "ScalarDate_UtcPrecision")]
    [TestCase("\"2026-12-04T03:02:01.1234567\"", TestName = "ScalarDate_AssumedUtc")]
    [TestCase("\"2026-12-04T11:02:01.1234567+08:00\"", TestName = "ScalarDate_PositiveOffset")]
    [TestCase("\"2026-12-03T22:02:01.1234567-05:00\"", TestName = "ScalarDate_NegativeOffset")]
    [TestCase("\"2026-12-04\\u005403:02:01.1234567\\u005a\"", TestName = "ScalarDate_EscapedSeparators")]
    public void DatesPreservePrecisionAndUtcMeaning(string json)
    {
        var reader = new UaJsonReader(Encoding.UTF8.GetBytes(json));
        var value = reader.ReadDateTime();
        reader.EnsureEnd();
        Assert.That(value, Is.EqualTo(new DateTime(2026, 12, 4, 3, 2, 1, DateTimeKind.Utc).AddTicks(1234567)));
        Assert.That(value.Kind, Is.EqualTo(DateTimeKind.Utc));
    }

    /// <summary>D 格式允许大小写和 JSON 转义，得到相同的原始 GUID 位。</summary>
    [TestCase("\"00112233-4455-6677-8899-aabbccddeeff\"", TestName = "ScalarGuid_Lowercase")]
    [TestCase("\"00112233-4455-6677-8899-AABBCCDDEEFF\"", TestName = "ScalarGuid_Uppercase")]
    [TestCase("\"00112233\\u002d4455-6677-8899-aabbccddeeff\"", TestName = "ScalarGuid_EscapedDash")]
    public void GuidsPreserveTheirBits(string json)
    {
        var reader = new UaJsonReader(Encoding.UTF8.GetBytes(json));
        Assert.That(reader.ReadGuid(), Is.EqualTo(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")));
        reader.EnsureEnd();
    }

    /// <summary>各标量的 null 保持既有默认值，消费后仍能正确读取紧随的下一项。</summary>
    [TestCase(UaBuiltInType.DateTime)]
    [TestCase(UaBuiltInType.Guid)]
    [TestCase(UaBuiltInType.NodeId)]
    [TestCase(UaBuiltInType.ExpandedNodeId)]
    public void NullScalarsPreserveDefaultsAndTheNextToken(UaBuiltInType type)
    {
        var reader = new UaJsonReader("[null,17]"u8, Context);
        Assert.That(reader.ReadArrayLength(0), Is.EqualTo(2));
        var value = ReadScalar(ref reader, type);
        Assert.That(value, Is.EqualTo(type switch
        {
            UaBuiltInType.DateTime => (object)default(DateTime),
            UaBuiltInType.Guid => default(Guid),
            UaBuiltInType.NodeId => default(UaNodeId),
            _ => default(UaExpandedNodeId)
        }));
        Assert.That(reader.ReadInt32(), Is.EqualTo(17));
        reader.EndArray();
        reader.EnsureEnd();
    }

    /// <summary>短格式、额外精度、错误标识和过长非日期正文都必须拒绝，覆盖栈与租用缓冲路径。</summary>
    [TestCase(UaBuiltInType.DateTime, "\"2026-12-04\"", TestName = "ScalarReject_DateOnly")]
    [TestCase(UaBuiltInType.DateTime, "\"2026-12-04t03:02:01Z\"", TestName = "ScalarReject_LowercaseT")]
    [TestCase(UaBuiltInType.DateTime, "\"2026-12-04T03:02:01.12345678Z\"", TestName = "ScalarReject_ExcessPrecision")]
    [TestCase(UaBuiltInType.Guid, "\"00112233445566778899aabbccddeeff\"", TestName = "ScalarReject_GuidWithoutDashes")]
    [TestCase(UaBuiltInType.NodeId, "\"ns=2;i=7\"", TestName = "ScalarReject_UnknownLocalNamespace")]
    [TestCase(UaBuiltInType.ExpandedNodeId, "\"svr=4294967296;ns=1;i=7\"", TestName = "ScalarReject_ServerOverflow")]
    [TestCase(UaBuiltInType.Guid, "long", TestName = "ScalarReject_LongGuid")]
    [TestCase(UaBuiltInType.DateTime, "long", TestName = "ScalarReject_LongDate")]
    public void MalformedScalarsKeepProtocolErrorStatus(UaBuiltInType type, string json)
    {
        if (json == "long") json = "\"" + new string('x', 1024) + "\"";
        Assert.That(ReadFailure(Encoding.UTF8.GetBytes(json), type), Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>即使不再物化临时字符串，每个标量仍按原解码字符数扣除同一消息的累计预算。</summary>
    [TestCase(UaBuiltInType.DateTime, "2026-12-04T03:02:01Z")]
    [TestCase(UaBuiltInType.Guid, "00112233-4455-6677-8899-aabbccddeeff")]
    [TestCase(UaBuiltInType.NodeId, "ns=1;i=4294967295")]
    [TestCase(UaBuiltInType.ExpandedNodeId, "svr=1;ns=1;i=4294967295")]
    public void TypedScalarsCannotBypassTheMessageBudget(UaBuiltInType type, string text)
    {
        var input = Encoding.UTF8.GetBytes("[\"" + text + "\",\"" + text + "\"]");
        var reader = new UaJsonReader(input, Context,
            new UaEncodingLimits(maxMessageLength: input.Length, maxByteStringLength: text.Length));
        Assert.That(reader.ReadArrayLength(0), Is.EqualTo(2));
        Assert.That(ReadScalar(ref reader, type), Is.Not.Null);
        uint? failure = null;
        try { ReadScalar(ref reader, type); }
        catch (UaException exception) { failure = exception.StatusCode; }
        Assert.That(failure, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>长且转义的字符串身份必须复制最终标识，租用缓冲或原输入复用后仍保持有效。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LongEscapedIdentityOwnsItsFinalText(bool expanded)
    {
        var identifier = new string('中', 512) + ";尾部";
        var text = "\"" + (expanded ? "svr=1;" : "") + "nsu=urn:scalar%3B模型;s="
            + new string('中', 512) + ";\\u5c3e部\"";
        var input = Encoding.UTF8.GetBytes(text);
        var reader = new UaJsonReader(input, Context);
        var value = expanded ? reader.ReadExpandedNodeId() : new UaExpandedNodeId(reader.ReadNodeId());
        reader.EnsureEnd();
        input.AsSpan().Fill((byte)' ');
        for (var index = 0; index < 4; index++)
        {
            var other = new UaJsonReader(Encoding.UTF8.GetBytes("\"ns=1;s=" + new string('x', 1600) + "\""), Context);
            Assert.That(other.ReadNodeId().StringIdentifier, Has.Length.EqualTo(1600));
        }
        Assert.That(value.NodeId, Is.EqualTo(new UaNodeId(identifier, 1)));
        Assert.That(value.ServerIndex, Is.EqualTo(expanded ? 1u : 0u));
    }

    /// <summary>解转义后的 UTF8 配额与上下文独立配额都必须检查，不能按线上字符个数代替。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void IdentityChecksReaderAndContextUtf8Limits(bool contextLimit)
    {
        var text = "\"ns=1;s=" + new string('中', 32) + "\"";
        var limited = new UaEncodingLimits(maxMessageLength: 128, maxByteStringLength: 64);
        var context = contextLimit ? new UaTextEncodingContext(Context.NamespaceUris, limits: limited) : Context;
        var reader = new UaJsonReader(Encoding.UTF8.GetBytes(text), context, contextLimit ? null : limited);
        uint? failure = null;
        try { reader.ReadNodeId(); }
        catch (UaException exception) { failure = exception.StatusCode; }
        Assert.That(failure, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>畸形 UTF8 和孤立代理项在格式解析前仍转为协议解码错误。</summary>
    [TestCase(UaBuiltInType.DateTime)]
    [TestCase(UaBuiltInType.Guid)]
    [TestCase(UaBuiltInType.NodeId)]
    [TestCase(UaBuiltInType.ExpandedNodeId)]
    public void TypedScalarsRejectMalformedUnicode(UaBuiltInType type)
    {
        Assert.That(ReadFailure(new byte[] { (byte)'"', 255, (byte)'"' }, type), Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(ReadFailure("\"\\ud800\""u8.ToArray(), type), Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>通过公开读取方法触发真实标量分支，不反射执行或增加生产测试入口。</summary>
    private static object ReadScalar(ref UaJsonReader reader, UaBuiltInType type) => type switch
    {
        UaBuiltInType.DateTime => reader.ReadDateTime(),
        UaBuiltInType.Guid => reader.ReadGuid(),
        UaBuiltInType.NodeId => reader.ReadNodeId(),
        UaBuiltInType.ExpandedNodeId => reader.ReadExpandedNodeId(),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>连同构造阶段的词法错误一起捕获准确状态，便于核对格式与预算异常。</summary>
    private static uint? ReadFailure(byte[] input, UaBuiltInType type)
    {
        try
        {
            var reader = new UaJsonReader(input, Context);
            ReadScalar(ref reader, type);
            reader.EnsureEnd();
            return null;
        }
        catch (UaException exception)
        {
            return exception.StatusCode;
        }
    }
}
