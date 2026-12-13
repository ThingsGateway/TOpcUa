using System;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>证书告警用固定时钟验证预告边界、元数据原子替换和输入所有权，不把证书信任验证混入到期判断。</summary>
public sealed class CertificateAlarmTests
{
    /// <summary>预告阈值之前一个刻度、相等及之后一个刻度分别观察真实活动状态。</summary>
    [TestCase(-1, false, TestName = "CertificateAlarm_BeforeThreshold")]
    [TestCase(0, true, TestName = "CertificateAlarm_AtThreshold")]
    [TestCase(1, true, TestName = "CertificateAlarm_AfterThreshold")]
    public async Task ExpirationWindowIncludesTheExactThreshold(long offset, bool active)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var expiry = clock.GetUtcNow().UtcDateTime.AddDays(1).AddSeconds(10);
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("certificate-boundary", 1),
            Name = "certificate-boundary",
            EventType = UaNodeIds.CertificateExpirationAlarmType,
            CertificateAlarm = new UaCertificateAlarmOptions { ExpirationDate = expiry, ExpirationLimit = TimeSpan.FromDays(1) }
        });
        clock.Advance(TimeSpan.FromSeconds(10).Add(TimeSpan.FromTicks(offset)));
        Assert.That(condition.EvaluateCertificate().Active, Is.EqualTo(active));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "ExpirationDate").GetDateTime(), Is.EqualTo(expiry));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "ExpirationLimit").GetDouble(), Is.EqualTo(TimeSpan.FromDays(1).TotalMilliseconds));
    }

    /// <summary>到期时刻靠近DateTime下界时预告阈值饱和，不因减法溢出拒绝合法证书。</summary>
    [Test]
    public async Task ExpirationThresholdSaturatesAtTheDateTimeLowerBoundary()
    {
        await using var server = new UaServer(timeProvider: new CertificateClock(DateTimeOffset.MinValue));
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("certificate-minimum", 1),
            Name = "certificate-minimum",
            EventType = UaNodeIds.CertificateExpirationAlarmType,
            CertificateAlarm = new UaCertificateAlarmOptions { ExpirationDate = DateTime.MinValue.AddDays(1), ExpirationLimit = TimeSpan.FromDays(2) }
        });
        Assert.That(condition.EvaluateCertificate().Active, Is.True);
    }

    /// <summary>时区标记统一为UTC；未指定时区的设备时刻按UTC解释，不能依赖运行机器的本地时区。</summary>
    [TestCase(DateTimeKind.Utc)]
    [TestCase(DateTimeKind.Local)]
    [TestCase(DateTimeKind.Unspecified)]
    public async Task ExpirationMetadataNormalizesTimeWithoutChangingTheInstant(DateTimeKind kind)
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var expected = clock.GetUtcNow().UtcDateTime.AddDays(90);
        var input = kind == DateTimeKind.Local ? expected.ToLocalTime() : DateTime.SpecifyKind(expected, kind);
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("certificate-utc", 1),
            Name = "certificate-utc",
            EventType = UaNodeIds.CertificateExpirationAlarmType,
            CertificateAlarm = new UaCertificateAlarmOptions { ExpirationDate = input }
        });
        Assert.That(AlarmTypeTestModel.Read(server, condition, "ExpirationDate").GetDateTime(), Is.EqualTo(expected));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "ExpirationDate").GetDateTime().Kind, Is.EqualTo(DateTimeKind.Utc));
        Assert.That(condition.EvaluateCertificate().Active, Is.False);
    }

    /// <summary>证书安装、公开读回及后续更新不串改内部正文，旧事件保留原期限与正文；更新后再按新期限评估。</summary>
    [Test]
    public async Task CertificateUpdatesPreserveIndependentOldSnapshotsAndReplaceAllMetadata()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var bytes = new byte[] { 1, 2 };
        var oldDate = clock.GetUtcNow().UtcDateTime;
        var options = new UaCertificateAlarmOptions { ExpirationDate = oldDate, Certificate = bytes, CertificateType = UaNodeIds.ByteString };
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("certificate-owned", 1),
            Name = "certificate-owned",
            EventType = UaNodeIds.CertificateExpirationAlarmType,
            CertificateAlarm = options
        });
        bytes[0] = 99;
        var old = condition.EvaluateCertificate();
        ((byte[])AlarmTypeTestModel.Read(server, condition, "Certificate").Value!)[0] = 99;
        var replacement = new byte[] { 3, 4 };
        var future = oldDate.AddDays(90);
        var updated = condition.UpdateCertificate(options with
        {
            ExpirationDate = future,
            ExpirationLimit = TimeSpan.FromDays(1),
            Certificate = replacement,
            CertificateType = UaNodeIds.String
        });
        replacement[0] = 99;
        Assert.That(AlarmTypeTestModel.EventValue(old, "Certificate").Value, Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(AlarmTypeTestModel.EventValue(old, "ExpirationDate").GetDateTime(), Is.EqualTo(oldDate));
        Assert.That(AlarmTypeTestModel.EventValue(updated, "Certificate").Value, Is.EqualTo(new byte[] { 3, 4 }));
        Assert.That(AlarmTypeTestModel.EventValue(updated, "CertificateType").Value, Is.EqualTo(UaNodeIds.String));
        ((byte[])AlarmTypeTestModel.Read(server, condition, "Certificate").Value!)[0] = 99;
        Assert.That(condition.EvaluateCertificate().Active, Is.False);
        Assert.That(AlarmTypeTestModel.Read(server, condition, "Certificate").Value, Is.EqualTo(new byte[] { 3, 4 }));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "ExpirationLimit").GetDouble(), Is.EqualTo(TimeSpan.FromDays(1).TotalMilliseconds));
    }

    /// <summary>非法窗口和超额正文在安装或更新前拒绝，不能遗留半实例或把旧日期替换成无效输入。</summary>
    [TestCase(-1, false, TestName = "CertificateAlarm_NegativeLimit")]
    [TestCase(366, false, TestName = "CertificateAlarm_ExcessiveLimit")]
    [TestCase(1, true, TestName = "CertificateAlarm_ExcessiveBody")]
    public async Task InvalidCertificateConfigurationIsRejectedWithoutPartialState(int days, bool body)
    {
        await using var server = new UaServer();
        var valid = new UaCertificateAlarmOptions { ExpirationDate = DateTime.MaxValue, ExpirationLimit = TimeSpan.Zero, Certificate = new byte[] { 8 } };
        var invalid = valid with { ExpirationLimit = TimeSpan.FromDays(days), Certificate = body ? new byte[UaCondition.MaximumBinaryFieldLength + 1] : valid.Certificate };
        var options = new UaConditionOptions
        {
            NodeId = new("certificate-invalid", 1),
            Name = "certificate-invalid",
            EventType = UaNodeIds.CertificateExpirationAlarmType,
            CertificateAlarm = invalid
        };
        if (body) Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        else Assert.Throws<ArgumentOutOfRangeException>(() => server.Conditions.Create(options));
        Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        var condition = server.Conditions.Create(options with { CertificateAlarm = valid });
        var before = condition.Current;
        if (body) Assert.That(Assert.Throws<UaException>(() => condition.UpdateCertificate(invalid))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        else Assert.Throws<ArgumentOutOfRangeException>(() => condition.UpdateCertificate(invalid));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "ExpirationDate").GetDateTime(), Is.EqualTo(DateTime.MaxValue));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "Certificate").Value, Is.EqualTo(new byte[] { 8 }));
        Assert.That(condition.UpdateCertificate(valid with { ExpirationDate = DateTime.MinValue }).EventId.ToArray(), Is.Not.EqualTo(before.EventId.ToArray()));
        Assert.That(condition.EvaluateCertificate().Active, Is.True);
    }

    /// <summary>类型不匹配和未配置监测对象必须明确拒绝；合法宿主仍可以显式提供活动状态。</summary>
    [Test]
    public async Task EvaluationRequiresCertificateTypeAndConfiguredMetadata()
    {
        await using var server = new UaServer();
        var metadata = new UaCertificateAlarmOptions { ExpirationDate = DateTime.MaxValue };
        var options = new UaConditionOptions { NodeId = new("certificate-type", 1), Name = "certificate-type", CertificateAlarm = metadata };
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        var ordinary = server.Conditions.Create(options with { CertificateAlarm = null });
        Assert.That(Assert.Throws<UaException>(() => ordinary.UpdateCertificate(metadata))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(Assert.Throws<UaException>(() => ordinary.EvaluateCertificate())!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        var certificate = server.Conditions.Create(options with
        {
            NodeId = new("certificate-unconfigured", 1),
            Name = "certificate-unconfigured",
            EventType = UaNodeIds.CertificateExpirationAlarmType,
            CertificateAlarm = null
        });
        var before = certificate.Current;
        Assert.That(Assert.Throws<UaException>(() => certificate.EvaluateCertificate())!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(certificate.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(certificate.SetActive(true).Active, Is.True);
        certificate.UpdateCertificate(metadata);
        Assert.That(certificate.EvaluateCertificate().Active, Is.False);
    }
}
