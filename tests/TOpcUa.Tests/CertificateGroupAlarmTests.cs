using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>配置组告警沿真实条件引擎验证标准模型、UTC边界、事务隔离、预算和生命周期。</summary>
public sealed class CertificateGroupAlarmTests
{
    /// <summary>未启用的可选组只安装声明，全部启用时六个实例均安静登记且使用规范的数值身份。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StandardModelsInstallQuietlyAndOnlyEnabledGroupsConsumeConditionCapacity(bool allGroups)
    {
        using var fixture = new HttpsCertificateGroupFixture();
        await using var server = fixture.CreateServer(users: allGroups);
        var configuration = server.EnableServerConfiguration(allGroups ? fixture.Options() with { EnableUserTokenGroup = true } : new());
        Assert.That(server.Conditions.Count, Is.EqualTo(allGroups ? 6 : 2));
        foreach (var layout in UaCertificateGroupAlarms.Layouts)
        {
            var installed = !layout.Instance || allGroups || layout.Owner == UaServerConfigurationIds.DefaultApplicationGroup;
            Assert.That(server.AddressSpace.TryGetNode(layout.NodeId, out var root), Is.EqualTo(installed));
            if (!installed) continue;
            Assert.That(root!.TypeDefinition, Is.EqualTo(layout.EventType));
            var acknowledge = Node(server, layout.Members["Acknowledge"]);
            Assert.That(acknowledge.Method!.Executable, Is.EqualTo(layout.Instance));
            Assert.That(Node(server, layout.Members["Acknowledge/InputArguments"]).ValueRank, Is.EqualTo(UaValueRanks.OneDimension));
            if (!layout.Instance) continue;
            var condition = Condition(server, layout.NodeId);
            Assert.That(condition.Current.Active, Is.False); Assert.That(condition.Current.Acked, Is.True); Assert.That(condition.Current.Retain, Is.False);
            Assert.That(condition.ModelNodes.All(node => node.NodeId.NamespaceIndex == 0 && layout.Members.Values.Contains(node.NodeId)), Is.True);
            Assert.That(Read(server, layout.Members["Severity"]).GetUInt16(), Is.EqualTo(UaEvent.MinimumSeverity));
        }
        Assert.That(Read(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit).GetDouble(),
            Is.EqualTo(TimeSpan.FromDays(14).TotalMilliseconds));
        if (allGroups)
        {
            Assert.That(Read(server, UaCertificateGroupAlarmIds.UserCertificateExpiredExpirationDate).GetDateTime(), Is.EqualTo(DateTime.MaxValue));
            Assert.That(Read(server, UaCertificateGroupAlarmIds.UserCertificateExpiredCertificate).Value, Is.EqualTo(Array.Empty<byte>()));
        }
        Assert.That(configuration.Alarms.FailureCount, Is.Zero);
    }

    /// <summary>预告窗口前一刻、相等和后一刻分别验证包含边界，告警升级只由服务器实际UTC时钟驱动。</summary>
    [TestCase(-1, false, TestName = "ConfigurationCertificate_BeforeWarning")]
    [TestCase(0, true, TestName = "ConfigurationCertificate_AtWarning")]
    [TestCase(1, true, TestName = "ConfigurationCertificate_AfterWarning")]
    public async Task CertificateWarningIncludesItsExactThreshold(long offset, bool active)
    {
        using var fixture = new SecurityHandshakeFixture();
        var threshold = fixture.ServerCertificate.NotAfter.ToUniversalTime() - TimeSpan.FromDays(14);
        var clock = new CertificateClock(new DateTimeOffset(threshold.AddTicks(offset)));
        await using var server = Server(fixture, clock);
        var configuration = server.EnableServerConfiguration();
        configuration.Alarms.Evaluate();
        var state = Condition(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpired).Current;
        Assert.That(state.Active, Is.EqualTo(active));
        Assert.That(state.Severity, Is.EqualTo(active ? UaCertificateGroupAlarmMonitor.WarningSeverity : UaEvent.MinimumSeverity));
        Assert.That(state.Retain, Is.EqualTo(active));
    }

    /// <summary>尚未到期维持预告，相等及之后提升到标准High；重复周期不生成新的事件身份。</summary>
    [TestCase(-1, false, TestName = "ConfigurationCertificate_BeforeExpiration")]
    [TestCase(0, true, TestName = "ConfigurationCertificate_AtExpiration")]
    [TestCase(1, true, TestName = "ConfigurationCertificate_AfterExpiration")]
    public async Task CertificateExpirationEscalatesOnceAtTheExactInstant(long offset, bool expired)
    {
        using var fixture = new SecurityHandshakeFixture(); var clock = new HandshakeClock();
        await using var server = Server(fixture, clock); var configuration = server.EnableServerConfiguration();
        clock.Advance(fixture.ServerCertificate.NotAfter.ToUniversalTime() - clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(1));
        configuration.Alarms.Evaluate(); var condition = Condition(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpired);
        var warning = condition.Current;
        clock.Advance(TimeSpan.FromDays(1).Add(TimeSpan.FromTicks(offset))); configuration.Alarms.Evaluate();
        var state = condition.Current;
        Assert.That(state.Active, Is.True);
        Assert.That(state.Severity, Is.EqualTo(expired ? UaCertificateGroupAlarmMonitor.ExpiredSeverity : UaCertificateGroupAlarmMonitor.WarningSeverity));
        Assert.That(state.EventId.ToArray().SequenceEqual(warning.EventId.ToArray()), Is.EqualTo(!expired));
        for (var index = 0; index < 8; index++) configuration.Alarms.Evaluate();
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(state.EventId.ToArray()));
    }

    /// <summary>所有预算都在图发布前校验；失败后业务条件仍能使用原额度，不能留下配置根或半套告警。</summary>
    [TestCase("Conditions")]
    [TestCase("Branches")]
    [TestCase("EventIds")]
    public async Task InstallationBudgetFailureLeavesNeitherModelNorReservedCapacity(string budget)
    {
        using var fixture = new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            MaximumConditions = budget == "Conditions" ? 1 : 10,
            MaximumConditionBranches = budget == "Branches" ? 1 : 10,
            MaximumConditionEventIds = budget == "EventIds" ? 255 : 1024
        };
        Assert.That(Assert.Throws<UaException>(() => server.EnableServerConfiguration())!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(server.Configuration, Is.Null); Assert.That(server.Conditions.Count, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(UaServerConfigurationIds.InstanceId, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(UaCertificateGroupAlarmIds.ApplicationCertificateExpired, out _), Is.False);
        var business = server.Conditions.Create(new() { NodeId = new("after-budget-failure", 1), Name = "after-budget-failure", MaximumEventIdsPerBranch = 8 });
        Assert.That(business.SetActive(true).Active, Is.True);
    }

    /// <summary>单条件重激活耗尽分支或别名预算时，后续条件仍能首次激活；确认后原条件可正常恢复。</summary>
    [TestCase("Branches")]
    [TestCase("EventIds")]
    public async Task ExhaustedAlarmDoesNotStarveLaterGroupsAndRecoversAfterAcknowledgement(string budget)
    {
        using var fixture = new SecurityHandshakeFixture(); var clock = new HandshakeClock();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock)
        {
            Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt),
            MaximumConditionBranches = budget == "Branches" ? 2 : 10,
            MaximumConditionEventIds = budget == "EventIds" ? 256 : 1024
        };
        var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        configuration.TrustList.Update(configuration.TrustList.Read()); configuration.ApplyChanges(timeout.Token);
        Write(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateUpdateFrequency, 1);
        Write(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit, double.MaxValue);
        Write(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit, 1);
        var certificate = Condition(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpired);
        var trust = Condition(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDate);
        var inactive = certificate.Current;
        Assert.That(inactive.Active, Is.False); Assert.That(inactive.Acked, Is.False); Assert.That(trust.Current.Active, Is.False);
        clock.Advance(fixture.ServerCertificate.NotAfter.ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
        configuration.Alarms.Refresh();
        Assert.That(trust.Current.Active, Is.True);
        Assert.That(certificate.Current.EventId.ToArray(), Is.EqualTo(inactive.EventId.ToArray()));
        Assert.That(configuration.CertificateAlarmFailureCount, Is.EqualTo(1));
        var delivered = trust.Current;
        configuration.Alarms.Refresh();
        Assert.That(configuration.CertificateAlarmFailureCount, Is.EqualTo(2));
        Assert.That(trust.Current.EventId.ToArray(), Is.EqualTo(delivered.EventId.ToArray()));
        Assert.That((await AlarmTypeTestModel.Call(server, certificate, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredAcknowledge,
            new(UaBuiltInType.ByteString, inactive.EventId.ToArray()), new(UaBuiltInType.LocalizedText, new UaLocalizedText("capacity recovered")))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        configuration.Alarms.Refresh();
        Assert.That(certificate.Current.Active, Is.True); Assert.That(certificate.Current.Acked, Is.False);
        Assert.That(certificate.Current.Severity, Is.EqualTo(UaCertificateGroupAlarmMonitor.ExpiredSeverity));
        Assert.That(configuration.CertificateAlarmFailureCount, Is.EqualTo(2));
    }

    /// <summary>最末端标准字段冲突也必须撤回整个安装，重复尝试仍报告原冲突且不挤占业务条件预算。</summary>
    [Test]
    public async Task AStandardChildCollisionRollsBackTheEntireInstallationWithoutLeakingCapacity()
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture);
        var id = UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateUpdateFrequency;
        server.AddressSpace.AddNode(new(id, NodeClass.Variable, new(0, "collision"), new("collision"), UaNodeIds.Double));
        Assert.That(Assert.Throws<UaException>(() => server.EnableServerConfiguration())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.Conditions.Count, Is.Zero); Assert.That(server.Configuration, Is.Null);
        Assert.That(server.AddressSpace.TryGetNode(UaCertificateGroupAlarmIds.ApplicationCertificateExpired, out _), Is.False);
        Assert.That(Assert.Throws<UaException>(() => server.EnableServerConfiguration())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.Conditions.Create(new() { NodeId = new("after-collision", 1), Name = "after-collision" }).SetActive(true).Active, Is.True);
    }

    /// <summary>非有限Duration必须原子拒绝；只读到期日不能被当作可配置窗口改写。</summary>
    [TestCase(double.NaN, TestName = "ConfigurationDuration_NaN")]
    [TestCase(double.PositiveInfinity, TestName = "ConfigurationDuration_PositiveInfinity")]
    [TestCase(double.NegativeInfinity, TestName = "ConfigurationDuration_NegativeInfinity")]
    public async Task InvalidDurationWritesLeaveTheWindowAndConditionIdentityUnchanged(double duration)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture); server.EnableServerConfiguration();
        var condition = Condition(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpired); var before = condition.Current;
        var window = Node(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit);
        Assert.That(window.Write(new(UaVariant.FromDouble(duration)), fixture.Clock.GetUtcNow().UtcDateTime), Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(window.Read(UaAttributeIds.Value).Value!.Value.GetDouble(), Is.EqualTo(TimeSpan.FromDays(14).TotalMilliseconds));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(Node(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationDate).Write(new(UaVariant.FromDateTime(DateTime.MaxValue)),
            fixture.Clock.GetUtcNow().UtcDateTime), Is.EqualTo(UaStatusCodes.BadNotWritable));
    }

    /// <summary>非正证书窗口回退十四天，而非正目录频率关闭过期；极大合法Duration既不溢出也不提前过期。</summary>
    [TestCase(0d)]
    [TestCase(-1d)]
    public async Task NonPositiveDurationsUseTheCorrectPerAlarmSemantics(double duration)
    {
        using var fixture = new SecurityHandshakeFixture();
        var clock = new CertificateClock(new DateTimeOffset(fixture.ServerCertificate.NotAfter.ToUniversalTime() - TimeSpan.FromDays(14)));
        await using var server = Server(fixture, clock);
        var configuration = server.EnableServerConfiguration();
        Write(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit, duration);
        Assert.That(Condition(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpired).Current.Active, Is.True);
        Write(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateUpdateFrequency, 1);
        Assert.That(Condition(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDate).Current.Active, Is.True);
        Write(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateUpdateFrequency, duration);
        Assert.That(Condition(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDate).Current.Active, Is.False);
        Write(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateUpdateFrequency, double.MaxValue);
        Write(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit, double.MaxValue);
        configuration.Alarms.Evaluate();
        Assert.That(Condition(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDate).Current.Active, Is.False);
        Assert.That(Condition(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpired).Current.Active, Is.True);
    }

    /// <summary>目录期限前一刻及相等时保持正常，只有严格超过才激活；真实提交提供唯一的最近更新时间。</summary>
    [TestCase(-1, false, TestName = "ConfigurationTrust_BeforeDeadline")]
    [TestCase(0, false, TestName = "ConfigurationTrust_AtDeadline")]
    [TestCase(1, true, TestName = "ConfigurationTrust_AfterDeadline")]
    public async Task TrustListRequiresStrictlyExceedingTheCommittedDeadline(long offset, bool active)
    {
        using var fixture = new SecurityHandshakeFixture(); var clock = new HandshakeClock(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = Server(fixture, clock); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        configuration.TrustList.Update(configuration.TrustList.Read()); configuration.ApplyChanges(timeout.Token);
        var updated = Read(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateLastUpdateTime).GetDateTime();
        Assert.That(updated, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Write(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateUpdateFrequency, 1000);
        clock.Advance(TimeSpan.FromSeconds(1).Add(TimeSpan.FromTicks(offset))); configuration.Alarms.Evaluate();
        var state = Condition(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDate).Current;
        Assert.That(state.Active, Is.EqualTo(active));
        Assert.That(state.Severity, Is.EqualTo(active ? UaCertificateGroupAlarmMonitor.WarningSeverity : UaEvent.MinimumSeverity));
    }

    /// <summary>暂存、取消及失败提交不改变告警输入；成功提交安静刷新变量和Refresh快照，仍保留原事件身份。</summary>
    [Test]
    public async Task StagingCancellationFailureAndCommitPublishOnlyTheCommittedMetadata()
    {
        using var fixture = new SecurityHandshakeFixture(); var clock = new HandshakeClock(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = Server(fixture, clock); var configuration = server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var condition = Condition(server, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDate); var before = condition.Current;
        var timeId = UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateLastUpdateTime;
        var original = Read(server, timeId).GetDateTime();
        configuration.TrustList.Update(configuration.TrustList.Read()); configuration.Alarms.Evaluate();
        Assert.That(Read(server, timeId).GetDateTime(), Is.EqualTo(original));
        configuration.CancelChanges(); Assert.That(Read(server, timeId).GetDateTime(), Is.EqualTo(original));
        configuration.TrustList.Update(configuration.TrustList.Read());
        configuration.DeleteCertificate(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType);
        Assert.That(Assert.Throws<UaException>(() => configuration.ApplyChanges())!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(Read(server, timeId).GetDateTime(), Is.EqualTo(original));
        Assert.That(Assert.Throws<UaException>(() => configuration.CancelChanges())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        clock.Advance(TimeSpan.FromSeconds(1)); configuration.TrustList.Update(configuration.TrustList.Read()); configuration.ApplyChanges(timeout.Token);
        var committed = clock.GetUtcNow().UtcDateTime;
        Assert.That(Read(server, timeId).GetDateTime(), Is.EqualTo(committed));
        Assert.That(AlarmTypeTestModel.EventValue(condition.Current, "LastUpdateTime").GetDateTime(), Is.EqualTo(committed));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(AlarmTypeTestModel.EventValue(before, "LastUpdateTime").GetDateTime(), Is.EqualTo(original));
    }

    /// <summary>真实TimerX读取推进后的服务器时钟；停止后不再生成升级事件，也不遗留新调度。</summary>
    [Test]
    public async Task SharedTimerEvaluatesAllGroupsAndStopsWithoutBorrowingCertificateResources()
    {
        using var fixture = new SecurityHandshakeFixture(); var clock = new HandshakeClock(); await using var server = Server(fixture, clock);
        var configuration = server.EnableServerConfiguration(new() { CertificateAlarmCheckInterval = TimeSpan.FromMilliseconds(20) });
        var condition = Condition(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpired);
        clock.Advance(fixture.ServerCertificate.NotAfter.ToUniversalTime() - TimeSpan.FromDays(1) - clock.GetUtcNow().UtcDateTime);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition.Current.Active) await Task.Delay(20, timeout.Token);
        Assert.That(condition.Current.Severity, Is.EqualTo(UaCertificateGroupAlarmMonitor.WarningSeverity));
        configuration.Stop(); var before = condition.Current;
        clock.Advance(TimeSpan.FromDays(2)); configuration.Alarms.Refresh(); await Task.Delay(80, timeout.Token);
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(configuration.Alarms.FailureCount, Is.Zero);
    }

    /// <summary>失去必要标准关系的原字段不能继续作为管理入口，周期和原窗口写入都必须拒绝配置所有权失效。</summary>
    [Test]
    public async Task RemovingARequiredReferencePreventsOldAlarmEvaluationAndWrites()
    {
        using var fixture = new SecurityHandshakeFixture(); var clock = new HandshakeClock(); await using var server = Server(fixture, clock);
        var configuration = server.EnableServerConfiguration(); var condition = Condition(server, UaCertificateGroupAlarmIds.ApplicationCertificateExpired);
        var before = condition.Current; var id = UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit; var original = Node(server, id);
        var relation = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = condition.NodeId,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).Single(reference => reference.NodeId.NodeId == id);
        Assert.That(server.AddressSpace.DeleteReference(new()
        {
            SourceNodeId = condition.NodeId,
            IsForward = true,
            ReferenceTypeId = relation.ReferenceTypeId,
            TargetNodeId = relation.NodeId,
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(fixture.ServerCertificate.NotAfter.ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
        Assert.That(Assert.Throws<UaException>(() => configuration.Alarms.Evaluate())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Assert.Throws<UaException>(() => original.Write(new(UaVariant.FromDouble(1)), clock.GetUtcNow().UtcDateTime))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(condition.Current.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
    }

    /// <summary>本例服务器使用可推进的生产时间来源，安全配置仍由真实签发链夹具提供。</summary>
    private static UaServer Server(SecurityHandshakeFixture fixture, TimeProvider clock)
        => new(SecurityHandshakeFixture.ServerUri, clock) { Security = fixture.ServerOptions(MessageSecurityMode.SignAndEncrypt) };
    /// <summary>读取必须命中真实安装节点，缺少标准字段时不能回退到业务路径。</summary>
    private static UaNode Node(UaServer server, UaNodeId id)
    { Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True, id.ToString()); return node!; }
    /// <summary>读回真实变量，验证值与条件快照使用同一提交状态。</summary>
    private static UaVariant Read(UaServer server, UaNodeId id) => Node(server, id).Read(UaAttributeIds.Value).Value!.Value;
    /// <summary>条件必须已经进入正式目录，不能用仅构造模型的对象代替成功登记。</summary>
    private static UaCondition Condition(UaServer server, UaNodeId id)
    { Assert.That(server.Conditions.TryGet(id, out var condition), Is.True); return condition!; }
    /// <summary>可信宿主仍走受控标准变量的写入校验，未成功提交时立即中断本例。</summary>
    private static void Write(UaServer server, UaNodeId id, double value)
        => Assert.That(Node(server, id).Write(new(UaVariant.FromDouble(value)), server.TimeProvider.GetUtcNow().UtcDateTime), Is.EqualTo(UaStatusCodes.Good));
}
