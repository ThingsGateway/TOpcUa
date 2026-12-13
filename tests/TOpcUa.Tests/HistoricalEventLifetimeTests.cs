using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>异步外部页必须使用等待结束后的权限，并按原会话归属处理取消和释放。</summary>
public sealed class HistoricalEventLifetimeTests
{
    /// <summary>通知准入角色与事件来源角色独立，避免撤权先在通知节点被拦而漏测事件授权。</summary>
    private static readonly UaNodeId Notifier = new("awaiting-notifier", 1), Source = new("awaiting-source", 1),
        NotifierRole = new("awaiting-notifier-role", 1), SourceRole = new("awaiting-source-role", 1),
        EventType = new("awaiting-type", 1), TypeRole = new("awaiting-type-role", 1), Session = new("awaiting-session", 1);
    /// <summary>真实事件页使用固定UTC范围。</summary>
    private static readonly DateTime Origin = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>当前页正在等待数据库时，来源或类型撤权及删除都不能泄漏返回的字段。</summary>
    [TestCase("source-role")]
    [TestCase("type-role")]
    [TestCase("source-delete")]
    [TestCase("type-delete")]
    [TestCase("session-retire")]
    [TestCase("cancel")]
    public async Task PendingPageUsesCurrentAuthorizationAndReleasesItsSource(string change)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var options = new UaHistoryOptions { PageSize = 1, PreserveEventSourcePages = true };
        var source = new PausedEventHistorySource([Event(1), Event(2)]);
        var store = new HistoricalEventStore(() => source, options);
        await using var server = new UaServer { HistoryStore = store, HistoryOptions = options };
        server.AddressSpace.AddNode(new UaNode(Notifier, NodeClass.Object, new(1, "Notifier"), new("Notifier"),
            eventNotifier: EventNotifierType.HistoryRead, options: new()
            {
                RolePermissions =
                [new() { RoleId = NotifierRole, Permissions = PermissionType.ReadHistory }]
            }));
        server.AddressSpace.AddNode(new UaNode(Source, NodeClass.Object, new(1, "Source"), new("Source"),
            options: new() { RolePermissions = [new() { RoleId = SourceRole, Permissions = PermissionType.ReceiveEvents }] }));
        server.AddressSpace.AddNode(new UaNode(EventType, NodeClass.ObjectType, new(1, "PrivateType"), new("PrivateType"),
            options: new() { RolePermissions = [new() { RoleId = TypeRole, Permissions = PermissionType.ReceiveEvents }] }));
        server.AddressSpace.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, EventType);
        var roles = new[] { NotifierRole, SourceRole, TypeRole };
        var authorization = new UaAuthorizationContext(server.AddressSpace,
            new(new() { ResolveRoles = _ => Volatile.Read(ref roles) }),
            new(UserTokenType.UserName, "operator", "urn:history-lifetime-client", Session), MessageSecurityMode.None, TimeProvider.System);
        using var history = new UaHistorySession(server, static (value, _, _) => value, authorization);
        var request = Request();
        var first = (await history.ReadAsync(request, timeout.Token)).Results![0];
        Assert.That(first.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.ContinuationPoint, Is.Not.Empty);
        Assert.That(((HistoryEvent)UaMessageEncoding.DecodeExtension(first.HistoryData)!).Events, Has.Length.EqualTo(1));
        request.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var pending = history.ReadAsync(request, cancellation.Token).AsTask();
        await source.Entered.Task.WaitAsync(timeout.Token);
        if (change.EndsWith("delete", StringComparison.Ordinal))
            Assert.That(server.AddressSpace.DeleteNode(new()
            {
                NodeId = change == "source-delete" ? Source : EventType,
                DeleteTargetReferences = true
            }), Is.EqualTo(UaStatusCodes.Good));
        else if (change == "session-retire") authorization.Retire();
        else if (change == "cancel") cancellation.Cancel();
        else Volatile.Write(ref roles, [NotifierRole, change == "source-role" ? TypeRole : SourceRole]);
        source.Resume.TrySetResult();
        if (change == "cancel")
        {
            var error = await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
            Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        }
        else
        {
            var second = (await pending).Results![0];
            Assert.That(second.ContinuationPoint, Is.Null.Or.Empty);
            Assert.That(second.StatusCode, Is.EqualTo(change == "session-retire" ? UaStatusCodes.BadSessionClosed : UaStatusCodes.GoodNoData));
            if (change == "session-retire") Assert.That(second.HistoryData.EncodingId.IsNull, Is.True);
            else Assert.That(((HistoryEvent)UaMessageEncoding.DecodeExtension(second.HistoryData)!).Events, Is.Empty);
        }
        Assert.That(source.Disposals, Is.EqualTo(1));
        request.ReleaseContinuationPoints = true;
        var stale = (await history.ReadAsync(request, timeout.Token)).Results![0];
        Assert.That(stale.StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
    }

    /// <summary>恢复后的会话以新身份重新授权移交游标，旧上下文退休不会沿用旧许可或关闭新游标。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ResumedSessionReplacesTheEventAuthorizationContext(bool external)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = new UaHistoryOptions { PageSize = 1, PreserveEventSourcePages = true };
        var events = new[] { Event(1), Event(2) };
        using var memory = new UaMemoryHistoryStore(options);
        var source = new ExternalEventSource(events, 1);
        IUaHistoryStore store = external ? new HistoricalEventStore(() => source, options) : memory;
        await using var server = new UaServer { HistoryStore = store, HistoryOptions = options };
        server.AddressSpace.AddNode(new UaNode(Notifier, NodeClass.Object, new(1, "Notifier"), new("Notifier"),
            eventNotifier: EventNotifierType.HistoryRead));
        server.AddressSpace.AddNode(new UaNode(Source, NodeClass.Object, new(1, "Source"), new("Source"),
            options: new() { RolePermissions = [new() { RoleId = SourceRole, Permissions = PermissionType.ReceiveEvents }] }));
        server.AddressSpace.AddNode(new UaNode(EventType, NodeClass.ObjectType, new(1, "PrivateType"), new("PrivateType"),
            options: new() { RolePermissions = [new() { RoleId = TypeRole, Permissions = PermissionType.ReceiveEvents }] }));
        server.AddressSpace.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, EventType);
        if (!external)
        {
            var fields = new[] { "EventId", "EventType", "SourceNode", "Time", "Message" }.Select(static name =>
                new SimpleAttributeOperand
                {
                    TypeDefinitionId = UaNodeIds.BaseEventType,
                    AttributeId = UaAttributeIds.Value,
                    BrowsePath = [new(0, name)]
                }).ToArray();
            var plan = new UaEventFilterPlan(new() { SelectClauses = fields }, server.AddressSpace);
            var inserted = await memory.UpdateEventsAsync(new()
            {
                NodeId = Notifier,
                PerformInsertReplace = PerformUpdateType.Insert,
                Filter = new() { SelectClauses = fields },
                EventData = events.Select(value =>
                    new HistoryEventFieldList { EventFields = plan.Select(value) }).ToArray()
            },
                new("operator", Origin.AddDays(1)), server.AddressSpace, timeout.Token);
            Assert.That(inserted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted, UaStatusCodes.GoodEntryInserted }));
        }
        var user = new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:history-resume-client", Session);
        var previous = new UaAuthorizationContext(server.AddressSpace, new(new()
        { ResolveRoles = static _ => new[] { SourceRole, TypeRole } }), user, MessageSecurityMode.None, TimeProvider.System);
        using var firstSession = new UaHistorySession(server, static (value, _, _) => value, previous);
        var request = Request();
        var first = (await firstSession.ReadAsync(request, timeout.Token)).Results![0];
        Assert.That(first.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.ContinuationPoint, Is.Not.Empty);
        Assert.That(((HistoryEvent)UaMessageEncoding.DecodeExtension(first.HistoryData)!).Events, Has.Length.EqualTo(1));
        previous.Retire();
        var current = new UaAuthorizationContext(server.AddressSpace, new(new()
        { ResolveRoles = static _ => new[] { TypeRole } }), user, MessageSecurityMode.None, TimeProvider.System);
        using var resumed = firstSession.Resume(static (value, _, _) => value, current);
        firstSession.Dispose();
        request.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var last = (await resumed.ReadAsync(request, timeout.Token)).Results![0];
        Assert.That(last.StatusCode, Is.EqualTo(UaStatusCodes.GoodNoData));
        Assert.That(last.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(((HistoryEvent)UaMessageEncoding.DecodeExtension(last.HistoryData)!).Events, Is.Empty);
        if (external) Assert.That(source.Disposals, Is.EqualTo(1));
    }

    /// <summary>只构造普通标准历史请求，续点通过真实请求项传回。</summary>
    private static HistoryReadRequest Request() => new()
    {
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = [new() { NodeId = Notifier }],
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadEventDetails
        {
            StartTime = Origin,
            EndTime = Origin.AddSeconds(3),
            Filter = new()
            {
                SelectClauses =
                [new() { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, "Message")] }]
            }
        })
    };

    /// <summary>两个输入页都含可见敏感字段，空输出只能由撤权产生。</summary>
    private static UaEvent Event(int second) => new(EventType, Source, "source", Origin.AddSeconds(second), new("private"), 600,
        eventId: [(byte)second]);
}
