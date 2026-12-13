using System;
using System.Linq;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>会话诊断快路径保留实际拥有者、主目录顺序和返回正文的独立性。</summary>
public sealed class SessionDiagnosticLookupTests
{
    /// <summary>转移订阅使用稳定的已认证身份，不依赖匿名会话的特殊限制。</summary>
    private static readonly UaSubscriptionOwner Owner = new(UserTokenType.UserName, "diagnostic-user", true);

    /// <summary>空、单和多订阅都通过真实目录读取，其他会话的订阅不进入结果。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(3)]
    public void SessionSelectionAndPermissionsStayIndependent(int owned)
    {
        var space = new UaAddressSpace("urn:test:session-diagnostics");
        using var manager = CreateManager(space);
        var target = new UaNodeId("target");
        var foreign = new UaNodeId("foreign");
        var expected = Enumerable.Range(0, owned).Select(_ => Create(manager, target)).ToArray();
        for (var index = 0; index < 16; index++) Create(manager, foreign);
        Assert.That(Ids(manager.CaptureDiagnosticArray(null, target)), Is.EqualTo(expected));
        var allowed = Context(space, target);
        Assert.That(Ids(manager.CaptureDiagnosticArray(allowed, target)), Is.EqualTo(expected));
        Assert.That(manager.CaptureDiagnosticArray(Context(space, foreign), target), Is.Empty);
        Assert.That(manager.CaptureDiagnosticArray(null, new UaNodeId("missing")), Is.Empty);
        Assert.That(manager.CaptureDiagnosticArray(null), Has.Length.EqualTo(owned + 16));
    }

    /// <summary>转出再转回改变会话列表顺序，诊断数组仍遵守原主目录次序。</summary>
    [Test]
    public void TransferAndDeletionPreserveMainDirectoryOrderAndCurrentMembership()
    {
        var space = new UaAddressSpace("urn:test:session-diagnostic-transfer");
        using var manager = CreateManager(space);
        var target = new UaNodeId("target");
        var foreign = new UaNodeId("foreign");
        var first = Create(manager, target);
        Create(manager, foreign);
        var second = Create(manager, target);
        Transfer(manager, first, foreign);
        Assert.That(Ids(manager.CaptureDiagnosticArray(null, target)), Is.EqualTo(new[] { second }));
        Transfer(manager, first, target);
        Assert.That(Ids(manager.CaptureDiagnosticArray(null, target)), Is.EqualTo(new[] { first, second }));
        Assert.That(manager.Delete(new DeleteSubscriptionsRequest
        {
            RequestHeader = new() { AuthenticationToken = target },
            SubscriptionIds = new[] { first }
        }).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(Ids(manager.CaptureDiagnosticArray(null, target)), Is.EqualTo(new[] { second }));
        manager.RemoveSession(target, false);
        Assert.That(manager.CaptureDiagnosticArray(null, target), Is.Empty);
        Assert.That(Ids(manager.CaptureDiagnosticArray(null, default(UaNodeId))), Is.EqualTo(new[] { second }));
        Assert.That(manager.CaptureDiagnosticArray(Context(space, target), default(UaNodeId)), Is.Empty);
    }

    /// <summary>返回的编码正文归调用方，修改旧结果不能污染下一次实时诊断快照。</summary>
    [Test]
    public void SingleSubscriptionReturnsIndependentBodies()
    {
        var space = new UaAddressSpace("urn:test:session-diagnostic-body");
        using var manager = CreateManager(space);
        var target = new UaNodeId("target");
        var id = Create(manager, target);
        var first = manager.CaptureDiagnosticArray(null, target);
        first[0].Body.AsSpan().Fill(0);
        Assert.That(Ids(manager.CaptureDiagnosticArray(null, target)), Is.EqualTo(new[] { id }));
    }

    /// <summary>保留真实计数和目录生命周期，较长周期使定向断言不受后台调度影响。</summary>
    private static UaSubscriptionManager CreateManager(UaAddressSpace space) => new(space, TimeProvider.System,
        new UaSubscriptionOptions { MinimumInterval = 600000, MaximumInterval = 600000 });

    /// <summary>所有测试订阅通过标准创建入口发布到主目录和会话目录。</summary>
    private static uint Create(UaSubscriptionManager manager, UaNodeId target) => manager.Create(new CreateSubscriptionRequest
    {
        RequestHeader = new() { AuthenticationToken = target },
        RequestedPublishingInterval = 600000,
        RequestedMaxKeepAliveCount = 2,
        RequestedLifetimeCount = 100,
        PublishingEnabled = true
    }, Owner).SubscriptionId;

    /// <summary>转移使用相同身份，结果必须确认成功后才继续检查目录视图。</summary>
    private static void Transfer(UaSubscriptionManager manager, uint id, UaNodeId target) => Assert.That(manager.Transfer(
        new TransferSubscriptionsRequest { RequestHeader = new() { AuthenticationToken = target }, SubscriptionIds = new[] { id } }, Owner)
        .Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));

    /// <summary>按线上返回的编码正文读取身份，避免仅验证数组长度。</summary>
    private static uint[] Ids(UaExtensionObject[] values) => values.Select(static value =>
        UaMessageEncoding.DecodeExtension(value) is SubscriptionDiagnosticsDataType snapshot ? snapshot.SubscriptionId
            : throw new InvalidOperationException("The diagnostic body type is invalid.")).ToArray();

    /// <summary>普通用户只能读取自身会话诊断；不以可信宿主上下文代替权限断言。</summary>
    private static UaAuthorizationContext Context(UaAddressSpace space, UaNodeId token) => new(space, null,
        new UaAuthenticatedUser(UserTokenType.UserName, "diagnostic-user", "urn:test:application", token),
        MessageSecurityMode.SignAndEncrypt, TimeProvider.System);
}
