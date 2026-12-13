using System;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>声音更新的静音状态、独占正文、标准变量别名及分配上界必须一起成立。</summary>
public sealed class AlarmSoundTests
{
    /// <summary>宿主原数组、当前节点和后续输入均不能修改已经报告或尚未再次报告的声音正文。</summary>
    [Test]
    public async Task SoundUpdatesOwnTheirInputAndPreserveOldEventsAndSourceMetadata()
    {
        await using var server = new UaServer();
        var bytes = new byte[] { 1, 2, 3 };
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("sound-owned", 1),
            Name = "sound-owned",
            AudibleSound = new UaAlarmSound { Data = bytes, ListId = "plant", AgencyId = "operator", VersionId = "v2" }
        });
        bytes[0] = 99;
        var old = condition.SetActive(true);
        Assert.That(AlarmTypeTestModel.EventValue(old, "AudibleSound").Value, Is.EqualTo(new byte[] { 1, 2, 3 }));
        ((byte[])AlarmTypeTestModel.Read(server, condition, "AudibleSound").Value!)[1] = 99;
        Assert.That((await AlarmTypeTestModel.Call(server, condition, UaNodeIds.AlarmConditionTypeSilence)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AudibleSound").Value, Is.EqualTo(new byte[] { 1, 2, 3 }));
        var replacement = new byte[] { 4, 5 };
        var updated = condition.UpdateAudibleState(true, replacement);
        replacement[0] = 99;
        Assert.That(AlarmTypeTestModel.EventValue(updated, "AudibleSound").Value, Is.EqualTo(new byte[] { 4, 5 }));
        Assert.That(AlarmTypeTestModel.EventValue(old, "AudibleSound").Value, Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "SilenceState", "Id").GetBoolean(), Is.False);
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AudibleSound", "ListId").Value, Is.EqualTo("plant"));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AudibleSound", "AgencyId").Value, Is.EqualTo("operator"));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AudibleSound", "VersionId").Value, Is.EqualTo("v2"));
        Assert.That(server.AddressSpace.IsSubtypeOf(UaNodeIds.AudioDataType, UaNodeIds.ByteString), Is.True);
        Assert.That(server.AddressSpace.TryGetNode(AlarmTypeTestModel.Resolve(server, condition.NodeId, "AudibleSound"), out var sound), Is.True);
        Assert.That(sound!.DataType, Is.EqualTo(UaNodeIds.AudioDataType));
        Assert.That(sound.TypeDefinition, Is.EqualTo(UaNodeIds.AudioVariableType));
    }

    /// <summary>相同正文不生成新事件；null保留正文并解除静音，而空正文必须能显式清除。</summary>
    [Test]
    public async Task EqualSoundIsSilentWhileNullPreservesAndEmptyClearsTheBody()
    {
        await using var server = new UaServer();
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("sound-null", 1),
            Name = "sound-null",
            AudibleSound = new UaAlarmSound { Data = new byte[] { 7 } }
        });
        var active = condition.SetActive(true);
        Assert.That(condition.UpdateAudibleState(true, new byte[] { 7 }).EventId.ToArray(), Is.EqualTo(active.EventId.ToArray()));
        Assert.That((await AlarmTypeTestModel.Call(server, condition, UaNodeIds.AlarmConditionTypeSilence)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var silent = condition.Current;
        var resumed = condition.UpdateAudibleState(true);
        Assert.That(resumed.EventId.ToArray(), Is.Not.EqualTo(silent.EventId.ToArray()));
        Assert.That(AlarmTypeTestModel.EventValue(resumed, "AudibleSound").Value, Is.EqualTo(new byte[] { 7 }));
        var cleared = condition.UpdateAudibleState(true, ReadOnlyMemory<byte>.Empty);
        Assert.That(AlarmTypeTestModel.EventValue(cleared, "AudibleSound").Value, Is.Empty);
        Assert.That(condition.UpdateAudibleState(true, ReadOnlyMemory<byte>.Empty).EventId.ToArray(), Is.EqualTo(cleared.EventId.ToArray()));
    }

    /// <summary>关闭声音或本次输入非活动时不替换正文、不解除静音，也不制造新事件。</summary>
    [TestCase(false, true, TestName = "AlarmSound_DisabledInput")]
    [TestCase(true, false, TestName = "AlarmSound_InactiveInput")]
    public async Task DisabledOrInactiveUpdatesHaveNoSideEffects(bool enabled, bool active)
    {
        await using var server = new UaServer();
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("sound-ignored", 1),
            Name = "sound-ignored",
            AudibleEnabled = enabled,
            AudibleSound = new UaAlarmSound { Data = new byte[] { 1 } }
        });
        condition.SetActive(true);
        if (enabled) Assert.That((await AlarmTypeTestModel.Call(server, condition, UaNodeIds.AlarmConditionTypeSilence)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var before = condition.Current;
        Assert.That(condition.UpdateAudibleState(active, new byte[] { 2 }).EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AudibleSound").Value, Is.EqualTo(new byte[] { 1 }));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "SilenceState", "Id").GetBoolean(), Is.EqualTo(enabled));
    }

    /// <summary>超过正文预算的安装和更新都明确拒绝，旧事件身份保持稳定，后继合法更新仍可完成。</summary>
    [Test]
    public async Task OversizedSoundDoesNotInstallOrPartiallyUpdateAnAlarm()
    {
        await using var server = new UaServer();
        var oversized = new byte[UaCondition.MaximumBinaryFieldLength + 1];
        var options = new UaConditionOptions { NodeId = new("sound-capacity", 1), Name = "sound-capacity", AudibleSound = new UaAlarmSound { Data = oversized } };
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        var condition = server.Conditions.Create(options with { AudibleSound = null });
        var before = condition.SetActive(true);
        Assert.That(Assert.Throws<UaException>(() => condition.UpdateAudibleState(true, oversized))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(AlarmTypeTestModel.EventValue(condition.UpdateAudibleState(true, new byte[] { 9 }), "AudibleSound").Value, Is.EqualTo(new byte[] { 9 }));
    }

    /// <summary>声音来源标识同样受预算约束，超限不能留下实例；最大合法长度仍能被真实字段读取。</summary>
    [TestCase(0, TestName = "AlarmSound_ListIdCapacity")]
    [TestCase(1, TestName = "AlarmSound_AgencyIdCapacity")]
    [TestCase(2, TestName = "AlarmSound_VersionIdCapacity")]
    public async Task SourceMetadataHonorsItsTextCapacity(int field)
    {
        await using var server = new UaServer();
        var excessive = new string('s', 4097);
        var sound = new UaAlarmSound { ListId = field == 0 ? excessive : null, AgencyId = field == 1 ? excessive : null, VersionId = field == 2 ? excessive : null };
        var options = new UaConditionOptions { NodeId = new("sound-metadata-capacity", 1), Name = "sound-metadata-capacity", AudibleSound = sound };
        Assert.That(Assert.Throws<UaException>(() => server.Conditions.Create(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        var valid = excessive[..^1];
        var condition = server.Conditions.Create(options with { AudibleSound = new UaAlarmSound { ListId = valid, AgencyId = valid, VersionId = valid } });
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AudibleSound", "ListId").Value, Is.EqualTo(valid));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AudibleSound", "AgencyId").Value, Is.EqualTo(valid));
        Assert.That(AlarmTypeTestModel.Read(server, condition, "AudibleSound", "VersionId").Value, Is.EqualTo(valid));
    }

    /// <summary>每次完整报告只为事件和可公开读取节点各复制一份大正文，避免重新引入事件构造前的第三份临时复制。</summary>
    [TestCase(false, TestName = "AlarmBinaryAllocation_Sound")]
    [TestCase(true, TestName = "AlarmBinaryAllocation_Certificate")]
    public async Task LargeBinaryReportsStayWithinTwoCopiesPlusMetadata(bool certificate)
    {
        await using var server = new UaServer();
        var body = new byte[UaCondition.MaximumBinaryFieldLength];
        body[^1] = 17;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("binary-allocation", 1),
            Name = "binary-allocation",
            EventType = certificate ? UaNodeIds.CertificateExpirationAlarmType : UaNodeIds.OffNormalAlarmType,
            AudibleSound = certificate ? null : new UaAlarmSound { Data = body },
            CertificateAlarm = certificate ? new UaCertificateAlarmOptions { ExpirationDate = DateTime.MaxValue, Certificate = body } : null
        });
        condition.SetActive(true, severity: 600);
        condition.SetActive(true, severity: 601);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = condition.SetActive(true, severity: 602);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(body.Length * 5L / 2));
        var path = certificate ? "Certificate" : "AudibleSound";
        Assert.That(((byte[])AlarmTypeTestModel.EventValue(snapshot, path).Value!)[^1], Is.EqualTo(17));
        Assert.That(((byte[])AlarmTypeTestModel.Read(server, condition, path).Value!).Length, Is.EqualTo(body.Length));
    }
}
