using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 直接消费已编译的诊断投影，核对数值线类型、完整位模式及可变结果所有权。
/// </summary>
public sealed class DiagnosticProjectionTests
{
    /// <summary>
    /// 各诊断模型的标量必须保持标准线类型，枚举不能作为 CLR 枚举对象进入 Variant。
    /// </summary>
    [Test]
    public void ScalarProjectionsKeepTheirExactProtocolTypesAndBytes()
    {
        var summary = new ServerDiagnosticsSummaryDataType { RejectedRequestsCount = uint.MaxValue };
        var count = UaDiagnosticProjection.Read(summary, nameof(summary.RejectedRequestsCount));
        Assert.That(count.GetUInt32(), Is.EqualTo(uint.MaxValue));
        RequireBytes(count, UaBuiltInType.UInt32, "FFFFFFFF");
        var subscription = new SubscriptionDiagnosticsDataType { Priority = byte.MaxValue, PublishingEnabled = true };
        var priority = UaDiagnosticProjection.Read(subscription, nameof(subscription.Priority));
        Assert.That(priority.GetByte(), Is.EqualTo(byte.MaxValue));
        RequireBytes(priority, UaBuiltInType.Byte, "FF");
        var enabled = UaDiagnosticProjection.Read(subscription, nameof(subscription.PublishingEnabled));
        Assert.That(enabled.GetBoolean(), Is.True);
        RequireBytes(enabled, UaBuiltInType.Boolean, "01");
        subscription.PublishingEnabled = false;
        RequireBytes(UaDiagnosticProjection.Read(subscription, nameof(subscription.PublishingEnabled)), UaBuiltInType.Boolean, "00");
        var security = new SessionSecurityDiagnosticsDataType { SecurityMode = MessageSecurityMode.SignAndEncrypt };
        var mode = UaDiagnosticProjection.Read(security, nameof(security.SecurityMode));
        Assert.That(mode.GetInt32(), Is.EqualTo((int)MessageSecurityMode.SignAndEncrypt));
        RequireBytes(mode, UaBuiltInType.Int32, "03000000");
        var session = new SessionDiagnosticsDataType { CurrentPublishRequestsInQueue = uint.MaxValue };
        RequireBytes(UaDiagnosticProjection.Read(session, nameof(session.CurrentPublishRequestsInQueue)), UaBuiltInType.UInt32, "FFFFFFFF");
    }

    /// <summary>
    /// 报告身份与浮点格式分离，非有限值和负零仍作为真实输入进入生成投影。
    /// </summary>
    public static IEnumerable<TestCaseData> DoubleCases()
    {
        yield return new TestCaseData(-0d).SetName("DiagnosticProjection_DoubleNegativeZero");
        yield return new TestCaseData(double.NaN).SetName("DiagnosticProjection_DoubleNaN");
        yield return new TestCaseData(double.PositiveInfinity).SetName("DiagnosticProjection_DoublePositiveInfinity");
        yield return new TestCaseData(double.NegativeInfinity).SetName("DiagnosticProjection_DoubleNegativeInfinity");
        yield return new TestCaseData(double.MaxValue).SetName("DiagnosticProjection_DoubleMaximum");
    }

    /// <summary>
    /// 两种 Duration 字段保留全部浮点位，不能经字符串、整数或精度较低的中间值转换。
    /// </summary>
    [TestCaseSource(nameof(DoubleCases))]
    public void DurationProjectionsPreserveFloatingPointBits(double value)
    {
        var subscription = new SubscriptionDiagnosticsDataType { PublishingInterval = value };
        var session = new SessionDiagnosticsDataType { ActualSessionTimeout = value };
        var expected = new byte[sizeof(double)];
        BinaryPrimitives.WriteInt64LittleEndian(expected, BitConverter.DoubleToInt64Bits(value));
        foreach (var projected in new[] { UaDiagnosticProjection.Read(subscription, nameof(subscription.PublishingInterval)),
                     UaDiagnosticProjection.Read(session, nameof(session.ActualSessionTimeout)) })
        {
            Assert.That(BitConverter.DoubleToInt64Bits(projected.GetDouble()), Is.EqualTo(BitConverter.DoubleToInt64Bits(value)));
            RequireBytes(projected, UaBuiltInType.Double, Convert.ToHexString(expected));
        }
    }

    /// <summary>
    /// 日期输入覆盖完整 CLR 范围和时间种类，显示名不依赖本机时间格式。
    /// </summary>
    public static IEnumerable<TestCaseData> DateCases()
    {
        yield return new TestCaseData(DateTime.MinValue, "0000000000000000").SetName("DiagnosticProjection_DateMinimum");
        yield return new TestCaseData(DateTime.MaxValue, "FFFFFFFFFFFFFF7F").SetName("DiagnosticProjection_DateMaximum");
        var instant = DateTime.FromFileTimeUtc(1);
        yield return new TestCaseData(instant, "0100000000000000").SetName("DiagnosticProjection_DateUtc");
        yield return new TestCaseData(DateTime.SpecifyKind(instant, DateTimeKind.Unspecified), "0100000000000000")
            .SetName("DiagnosticProjection_DateUnspecified");
        yield return new TestCaseData(instant.ToLocalTime(), "0100000000000000").SetName("DiagnosticProjection_DateLocal");
    }

    /// <summary>
    /// 投影保留日期种类及 ticks，线上编码才按 UA 规则转换 UTC 和协议边界。
    /// </summary>
    [TestCaseSource(nameof(DateCases))]
    public void DateProjectionsKeepKindAndProtocolBoundary(DateTime value, string body)
    {
        var session = new SessionDiagnosticsDataType { ClientConnectionTime = value, ClientLastContactTime = value };
        foreach (var field in new[] { nameof(session.ClientConnectionTime), nameof(session.ClientLastContactTime) })
        {
            var projected = UaDiagnosticProjection.Read(session, field);
            Assert.That(projected.GetDateTime().Ticks, Is.EqualTo(value.Ticks));
            Assert.That(projected.GetDateTime().Kind, Is.EqualTo(value.Kind));
            RequireBytes(projected, UaBuiltInType.DateTime, body);
        }
    }

    /// <summary>
    /// 安全数组和会话数组每次交付独立存储，修改任一结果不能污染原结构或另一份投影。
    /// </summary>
    [Test]
    public void ArrayAndNestedProjectionsRemainIndependentOfSourcesAndOtherReads()
    {
        var security = new SessionSecurityDiagnosticsDataType
        {
            ClientUserIdHistory = new[] { "operator", "auditor" },
            ClientCertificate = new byte[] { 1, 2, 3 }
        };
        var history = UaDiagnosticProjection.Read(security, nameof(security.ClientUserIdHistory));
        var certificate = UaDiagnosticProjection.Read(security, nameof(security.ClientCertificate));
        Assert.That(history.Type, Is.EqualTo(UaBuiltInType.String));
        Assert.That(history.IsArray, Is.True);
        Assert.That(certificate.Type, Is.EqualTo(UaBuiltInType.ByteString));
        Assert.That(certificate.IsArray, Is.False);
        ((string?[])history.Value!)[0] = "changed";
        ((byte[])certificate.Value!)[0] = 99;
        Assert.That(security.ClientUserIdHistory, Is.EqualTo(new[] { "operator", "auditor" }));
        Assert.That(security.ClientCertificate, Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(UaDiagnosticProjection.Read(security, nameof(security.ClientUserIdHistory)).Value,
            Is.EqualTo(new[] { "operator", "auditor" }));
        Assert.That(UaDiagnosticProjection.Read(security, nameof(security.ClientCertificate)).Value,
            Is.EqualTo(new byte[] { 1, 2, 3 }));
        var session = new SessionDiagnosticsDataType
        {
            LocaleIds = new[] { "zh-CN", "en-US" },
            TotalRequestCount = new ServiceCounterDataType { TotalCount = uint.MaxValue, ErrorCount = 17 }
        };
        var locales = UaDiagnosticProjection.Read(session, nameof(session.LocaleIds));
        ((string?[])locales.Value!)[0] = "changed";
        Assert.That(session.LocaleIds, Is.EqualTo(new[] { "zh-CN", "en-US" }));
        var nested = UaDiagnosticProjection.Read(session, nameof(session.TotalRequestCount));
        Assert.That(nested.Type, Is.EqualTo(UaBuiltInType.ExtensionObject));
        var original = (UaExtensionObject)nested.Value!;
        Assert.That(original.EncodingId, Is.EqualTo(new UaNodeId(UaBinaryEncodingIds.ServiceCounterDataType)));
        Assert.That(Convert.ToHexString(original.Body!), Is.EqualTo("FFFFFFFF11000000"));
        session.TotalRequestCount.TotalCount = 1;
        Assert.That(((ServiceCounterDataType)UaMessageEncoding.DecodeExtension(original)!).TotalCount, Is.EqualTo(uint.MaxValue));
        original.Body![0] = 0;
        var next = (UaExtensionObject)UaDiagnosticProjection.Read(session, nameof(session.TotalRequestCount)).Value!;
        Assert.That(((ServiceCounterDataType)UaMessageEncoding.DecodeExtension(next)!).TotalCount, Is.EqualTo(1));
    }

    /// <summary>
    /// 未知字段和错误所属模型必须明确拒绝，不能返回默认值或命中另一模型同名字段。
    /// </summary>
    [Test]
    public void UnknownAndMismatchedFieldsKeepTheirProtocolRejection()
    {
        var values = new IUaEncodable[] { new ServerDiagnosticsSummaryDataType(), new SessionDiagnosticsDataType(),
            new SessionSecurityDiagnosticsDataType(), new SubscriptionDiagnosticsDataType() };
        foreach (var value in values)
            Assert.That(Assert.Throws<UaException>(() => UaDiagnosticProjection.Read(value, "MissingField"))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        Assert.That(Assert.Throws<UaException>(() => UaDiagnosticProjection.Read(values[0], nameof(SubscriptionDiagnosticsDataType.Priority)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
    }

    /// <summary>
    /// 使用独立期望正文核对最终 Variant 类型字节、形状和完整输出，避免仅比较自己解码的结果。
    /// </summary>
    private static void RequireBytes(UaVariant value, UaBuiltInType type, string body)
    {
        Assert.That(value.Type, Is.EqualTo(type));
        Assert.That(value.IsArray, Is.False);
        Assert.That(value.Dimensions, Is.Null);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(value);
        Assert.That(Convert.ToHexString(output.WrittenSpan), Is.EqualTo(((byte)type).ToString("X2") + body));
    }
}
