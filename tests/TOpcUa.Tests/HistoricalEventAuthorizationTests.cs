using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>历史事件逐页检查真实类型与来源的当前权限，不将通知节点准入当作字段访问许可。</summary>
public sealed class HistoricalEventAuthorizationTests
{
    /// <summary>业务身份分别对应通知节点、来源、类型及两个独立接收角色。</summary>
    private static readonly UaNodeId Notifier = new("historical-notifier", 1), Source = new("historical-source", 1),
        EventType = new("historical-type", 1), SourceRole = new("historical-source-role", 1), TypeRole = new("historical-type-role", 1),
        Session = new("historical-session", 1);
    /// <summary>固定时间让事件顺序与请求范围独立于系统时钟。</summary>
    private static readonly DateTime Origin = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>内存独占页与网络编码页都在续页重新检查角色及被删除类型，保留旧快照不等于继续授权。</summary>
    [TestCase(false, "source-role", false)]
    [TestCase(false, "type-role", false)]
    [TestCase(false, "source-delete", false)]
    [TestCase(false, "type-delete", false)]
    [TestCase(true, "source-role", false)]
    [TestCase(true, "type-role", false)]
    [TestCase(true, "source-delete", false)]
    [TestCase(true, "type-delete", false)]
    [TestCase(false, "source-role", true)]
    [TestCase(false, "type-role", true)]
    [TestCase(false, "source-delete", true)]
    [TestCase(false, "type-delete", true)]
    [TestCase(true, "source-role", true)]
    [TestCase(true, "type-role", true)]
    [TestCase(true, "source-delete", true)]
    [TestCase(true, "type-delete", true)]
    public async Task MemoryPagesRecheckTypeAndSourceBeforeFiltering(bool encoded, string change, bool sorted)
    {
        await using var server = CreateServer();
        using var store = new UaMemoryHistoryStore();
        await InsertAsync(store, server.AddressSpace);
        var roles = new[] { SourceRole, TypeRole };
        var details = Details();
        if (sorted) details = new ReadEventDetailsSorted
        {
            StartTime = details.StartTime,
            EndTime = details.EndTime,
            Filter = details.Filter,
            SortClause = [new() { EventField = Field("Time"), SortOrder = SortOrderType.Ascending }]
        };
        using var reader = (UaEventHistoryReader)await store.OpenEventReaderAsync(Notifier, details, server.AddressSpace);
        reader.Authorization = Context(server.AddressSpace, new() { ResolveRoles = _ => Volatile.Read(ref roles) });
        var first = await ReadAsync(reader, encoded);
        Assert.That(first.Events!.Select(static item => ((byte[])item.EventFields![0].Value!)[0]), Is.EqualTo(new byte[] { 1 }));
        Assert.That(first.HasMore, Is.True);
        if (change.EndsWith("delete", StringComparison.Ordinal))
            Assert.That(server.AddressSpace.DeleteNode(new()
            {
                NodeId = change == "source-delete" ? Source : EventType,
                DeleteTargetReferences = true
            }), Is.EqualTo(UaStatusCodes.Good));
        else
            Volatile.Write(ref roles, [change == "source-role" ? TypeRole : SourceRole]);
        var second = await ReadAsync(reader, encoded);
        Assert.That(second.Events, Is.Empty);
        Assert.That(second.HasMore, Is.False);
        Assert.That((byte[])first.Events![0].EventFields![0].Value!, Is.EqualTo(new byte[] { 1 }));
    }

    /// <summary>同一事件读取入口执行签名、加密和会话限制，不能被事件类型的标准可见性豁免。</summary>
    [TestCase(false, AccessRestrictionType.SigningRequired, MessageSecurityMode.None, true)]
    [TestCase(true, AccessRestrictionType.SigningRequired, MessageSecurityMode.None, true)]
    [TestCase(false, AccessRestrictionType.EncryptionRequired, MessageSecurityMode.Sign, true)]
    [TestCase(true, AccessRestrictionType.EncryptionRequired, MessageSecurityMode.Sign, true)]
    [TestCase(false, AccessRestrictionType.SessionRequired, MessageSecurityMode.SignAndEncrypt, false)]
    [TestCase(true, AccessRestrictionType.SessionRequired, MessageSecurityMode.SignAndEncrypt, false)]
    public async Task RestrictedEventIdentityCannotExposeHistory(bool restrictType, AccessRestrictionType restriction,
        MessageSecurityMode mode, bool hasSession)
    {
        await using var server = CreateServer();
        var id = restrictType ? EventType : Source;
        var original = server.AddressSpace.TryGetNode(id, out var node) ? node! : throw new InvalidOperationException();
        Assert.That(server.AddressSpace.DeleteNode(new() { NodeId = id, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        server.AddressSpace.AddNode(new UaNode(id, original.NodeClass, original.BrowseName, original.DisplayName,
            options: new() { AccessRestrictions = restriction }));
        if (restrictType) server.AddressSpace.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, id);
        using var store = new UaMemoryHistoryStore();
        await InsertAsync(store, server.AddressSpace);
        using var reader = (UaEventHistoryReader)await store.OpenEventReaderAsync(Notifier, Details(), server.AddressSpace);
        reader.Authorization = Context(server.AddressSpace, new() { ResolveRoles = static _ => new[] { SourceRole, TypeRole } },
            mode, hasSession);
        var page = await reader.ReadAsync(10);
        Assert.That(page.Events, Is.Empty);
        Assert.That(page.HasMore, Is.False);
    }

    /// <summary>不带会话上下文的可信本地读取保持原有能力，缺来源也不绕过外部类型合法性检查。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task TrustedLocalReaderKeepsOriginalVisibility(bool external)
    {
        await using var server = CreateServer();
        using var store = new UaMemoryHistoryStore();
        await InsertAsync(store, server.AddressSpace);
        using var reader = external
            ? UaHistoryProcessing.OpenEvents(new ExternalEventSource([Event(1)]), Details(), server.AddressSpace)
            : await store.OpenEventReaderAsync(Notifier, Details(), server.AddressSpace);
        Assert.That(server.AddressSpace.DeleteNode(new() { NodeId = Source, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        var page = await reader.ReadAsync(1);
        Assert.That(page.Events, Has.Length.EqualTo(1));
        Assert.That((UaNodeId)page.Events![0].EventFields![3].Value!, Is.EqualTo(Source));
    }

    /// <summary>已不存在的类型对网络历史仅滤除；仍存在的非事件类型与可信本地缺类型保持明确错误。</summary>
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public async Task ExternalTypeValidationDistinguishesMissingFromMalformed(bool authorized, bool malformed)
    {
        await using var server = CreateServer();
        var value = malformed ? new UaEvent(UaNodeIds.Int32, Source, "source", Origin.AddSeconds(1), new("private"), 600) : Event(1);
        var source = new ExternalEventSource([value]);
        using var reader = (UaExternalEventHistoryReader)UaHistoryProcessing.OpenEvents(source, Details(), server.AddressSpace);
        if (authorized) reader.Authorization = Context(server.AddressSpace, new() { ResolveRoles = static _ => new[] { SourceRole, TypeRole } });
        if (!malformed)
            Assert.That(server.AddressSpace.DeleteNode(new() { NodeId = EventType, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        if (authorized && !malformed)
        {
            var page = await reader.ReadAsync(1);
            Assert.That(page.Events, Is.Empty);
            Assert.That(page.HasMore, Is.False);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await reader.ReadAsync(1));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        }
        reader.Dispose();
        Assert.That(source.Disposals, Is.EqualTo(1));
    }

    /// <summary>默认合并页模式重用尚未消费的原始页时，也重新授权而不沿用上次预读的许可。</summary>
    [TestCase("source-role")]
    [TestCase("type-role")]
    [TestCase("source-delete")]
    [TestCase("type-delete")]
    public async Task BufferedExternalEventsAreReauthorizedWhenConsumed(string change)
    {
        await using var server = CreateServer();
        var roles = new[] { SourceRole, TypeRole };
        var source = new ExternalEventSource([Event(1), Event(2)], 2);
        using var reader = (UaExternalEventHistoryReader)UaHistoryProcessing.OpenEvents(source, Details(), server.AddressSpace,
            new() { PageSize = 2 });
        reader.Authorization = Context(server.AddressSpace, new() { ResolveRoles = _ => Volatile.Read(ref roles) });
        var first = await reader.ReadAsync(1);
        Assert.That(first.Events, Has.Length.EqualTo(1));
        Assert.That(first.HasMore, Is.True);
        Assert.That(source.Reads, Is.EqualTo(1));
        if (change.EndsWith("delete", StringComparison.Ordinal))
            Assert.That(server.AddressSpace.DeleteNode(new()
            {
                NodeId = change == "source-delete" ? Source : EventType,
                DeleteTargetReferences = true
            }), Is.EqualTo(UaStatusCodes.Good));
        else Volatile.Write(ref roles, [change == "source-role" ? TypeRole : SourceRole]);
        var next = await reader.ReadAsync(1);
        Assert.That(next.Events, Is.Empty);
        Assert.That(next.HasMore, Is.False);
        Assert.That(source.Reads, Is.EqualTo(1));
    }

    /// <summary>事件接收角色的宿主查询失败按拒绝处理，不向调用方返回旧字段。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RoleProviderFailureFiltersEvents(bool external)
    {
        await using var server = CreateServer();
        using var store = new UaMemoryHistoryStore();
        await InsertAsync(store, server.AddressSpace);
        using var reader = external
            ? UaHistoryProcessing.OpenEvents(new ExternalEventSource([Event(1)]), Details(), server.AddressSpace)
            : await store.OpenEventReaderAsync(Notifier, Details(), server.AddressSpace);
        var authorization = Context(server.AddressSpace, new() { ResolveRoles = static _ => throw new InvalidOperationException("role source failed") });
        if (reader is UaEventHistoryReader memory) memory.Authorization = authorization;
        else ((UaExternalEventHistoryReader)reader).Authorization = authorization;
        var page = await reader.ReadAsync(10);
        Assert.That(page.Events, Is.Empty);
        Assert.That(page.HasMore, Is.False);
    }

    /// <summary>来源拒绝必须发生在图条件求值之前，未授权事件不能消耗图工作区或触发图预算错误。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task UnauthorizedEventDoesNotEvaluateItsWhereClause(bool preservePages)
    {
        await using var server = CreateServer();
        var view = new UaNodeId("historical-private-view", 1);
        server.AddressSpace.AddNode(new UaNode(view, NodeClass.View, new(1, "PrivateView"), new("PrivateView")));
        for (var index = 0; index < 64; index++)
        {
            var child = new UaNodeId("historical-view-child-" + index, 1);
            server.AddressSpace.AddNode(new UaNode(child, NodeClass.Object, new(1, "Child"), new("Child")));
            server.AddressSpace.AddReference(view, UaNodeIds.Organizes, child);
        }
        var request = Details();
        request.Filter.WhereClause = new()
        {
            Elements = [new() { FilterOperator = FilterOperator.InView,
            FilterOperands = [UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new(UaBuiltInType.NodeId, view) })] }]
        };
        var value = new UaEvent(EventType, Source, "source", Origin.AddSeconds(1), new("private"), 600, instanceId: Source);
        var source = new ExternalEventSource([value]) { RetainedBytes = 256 };
        using var reader = (UaExternalEventHistoryReader)UaHistoryProcessing.OpenEvents(source, request, server.AddressSpace,
            new() { PreserveEventSourcePages = preservePages, MaximumRetainedBytesPerSession = 4096 });
        reader.Authorization = Context(server.AddressSpace, new() { ResolveRoles = static _ => new[] { TypeRole } });
        var page = await reader.ReadAsync(1);
        Assert.That(page.Events, Is.Empty);
        Assert.That(page.HasMore, Is.False);
        reader.Dispose();
        Assert.That(source.Disposals, Is.EqualTo(1));
        var permittedSource = new ExternalEventSource([value]) { RetainedBytes = 256 };
        using var permitted = (UaExternalEventHistoryReader)UaHistoryProcessing.OpenEvents(permittedSource, request,
            server.AddressSpace, new() { PreserveEventSourcePages = preservePages, MaximumRetainedBytesPerSession = 4096 });
        permitted.Authorization = Context(server.AddressSpace, new() { ResolveRoles = static _ => new[] { SourceRole, TypeRole } });
        var failure = await Assert.ThrowsAsync<UaException>(async () => await permitted.ReadAsync(1));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadNoContinuationPoints));
        Assert.That(permittedSource.Disposals, Is.EqualTo(1));
    }

    /// <summary>归档时未存SourceNode的事件使用通知节点作来源，续页仍检查其接收权限。</summary>
    [Test]
    public async Task MissingStoredSourceUsesNotifierAndStillChecksReceivePermission()
    {
        await using var server = CreateServer();
        using var store = new UaMemoryHistoryStore();
        await InsertAsync(store, server.AddressSpace, omitSource: true);
        using var reader = (UaEventHistoryReader)await store.OpenEventReaderAsync(Notifier, Details(), server.AddressSpace);
        var denied = false;
        var context = Context(server.AddressSpace, new() { ResolveRoles = _ => denied ? new[] { TypeRole } : new[] { SourceRole, TypeRole } });
        reader.Authorization = context;
        var first = await reader.ReadAsync(1);
        Assert.That((UaNodeId)first.Events![0].EventFields![3].Value!, Is.EqualTo(Notifier));
        denied = true;
        var last = await reader.ReadAsync(10);
        Assert.That(last.Events, Is.Empty);
        Assert.That(last.HasMore, Is.False);
    }

    /// <summary>事件原始页服从当前命名空间默认值，已经打开的游标不会保存旧授权结论。</summary>
    [Test]
    public async Task OpenReaderUsesUpdatedNamespaceDefaults()
    {
        await using var server = new UaServer();
        const string uri = "urn:history:namespace-permission";
        var ns = server.AddressSpace.RegisterNamespace(uri);
        var sourceId = new UaNodeId("source", ns);
        server.AddressSpace.AddNode(new UaNode(sourceId, NodeClass.Object, new(ns, "Source"), new("Source")));
        server.NamespaceMetadata.Set(new()
        {
            NamespaceUri = uri,
            DefaultRolePermissions =
            [new() { RoleId = SourceRole, Permissions = PermissionType.ReceiveEvents }]
        });
        var values = Enumerable.Range(1, 2).Select(index => new UaEvent(UaNodeIds.BaseEventType, sourceId, "source",
            Origin.AddSeconds(index), new("private"), 600, eventId: [(byte)index])).ToArray();
        using var reader = (UaExternalEventHistoryReader)UaHistoryProcessing.OpenEvents(new ExternalEventSource(values, 1),
            Details(), server.AddressSpace, new() { PreserveEventSourcePages = true });
        reader.Authorization = Context(server.AddressSpace, new() { ResolveRoles = static _ => new[] { SourceRole } });
        Assert.That((await reader.ReadAsync(1)).Events, Has.Length.EqualTo(1));
        server.NamespaceMetadata.Set(new()
        {
            NamespaceUri = uri,
            DefaultRolePermissions =
            [new() { RoleId = TypeRole, Permissions = PermissionType.ReceiveEvents }]
        });
        var last = await reader.ReadAsync(1);
        Assert.That(last.Events, Is.Empty);
        Assert.That(last.HasMore, Is.False);
    }

    /// <summary>业务节点和角色权限独立创建，通知节点同时具备正常历史准入与接收能力。</summary>
    private static UaServer CreateServer()
    {
        var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(Notifier, NodeClass.Object, new(1, "Notifier"), new("Notifier"),
            eventNotifier: EventNotifierType.HistoryRead, options: new()
            {
                RolePermissions =
                [new() { RoleId = SourceRole, Permissions = PermissionType.ReadHistory | PermissionType.ReceiveEvents }]
            }));
        server.AddressSpace.AddNode(new UaNode(Source, NodeClass.Object, new(1, "Source"), new("Source"),
            options: new() { RolePermissions = [new() { RoleId = SourceRole, Permissions = PermissionType.ReceiveEvents }] }));
        server.AddressSpace.AddNode(new UaNode(EventType, NodeClass.ObjectType, new(1, "PrivateEventType"), new("PrivateEventType"),
            options: new() { RolePermissions = [new() { RoleId = TypeRole, Permissions = PermissionType.ReceiveEvents }] }));
        server.AddressSpace.AddReference(UaNodeIds.BaseEventType, UaNodeIds.HasSubtype, EventType);
        return server;
    }

    /// <summary>采用真实服务身份和安全模式，动态角色由生产授权入口获取。</summary>
    private static UaAuthorizationContext Context(UaAddressSpace space, UaAuthorizationOptions options,
        MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt, bool hasSession = true)
        => new(space, new(options), new(UserTokenType.UserName, "operator", "urn:history-client", hasSession ? Session : default),
            mode, TimeProvider.System);

    /// <summary>固定事件携带稳定标识和敏感字段。</summary>
    private static UaEvent Event(byte index) => new(EventType, Source, "source", Origin.AddSeconds(index), new("private"), 600,
        eventId: [index]);

    /// <summary>选择全部身份字段以验证原始来源归一化与交付所有权。</summary>
    private static ReadEventDetails Details() => new()
    {
        StartTime = Origin,
        EndTime = Origin.AddSeconds(10),
        Filter = new()
        { SelectClauses = [Field("EventId"), Field("Time"), Field("EventType"), Field("SourceNode"), Field("Message")] }
    };

    /// <summary>标准字段身份保持官方命名空间和Value属性。</summary>
    private static SimpleAttributeOperand Field(string name) => new()
    { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value, BrowsePath = [new(0, name)] };

    /// <summary>通过正式写入接口归档三条事件，所有插入状态都必须成功。</summary>
    private static async Task InsertAsync(UaMemoryHistoryStore store, UaAddressSpace space, bool omitSource = false)
    {
        var clauses = Details().Filter.SelectClauses!;
        if (omitSource) clauses = clauses.Where(static item => item.BrowsePath![0].Name != "SourceNode").ToArray();
        var rows = Enumerable.Range(1, 3).Select(index =>
        {
            var value = Event((byte)index);
            return new HistoryEventFieldList
            { EventFields = clauses.Select(clause => UaValueOperations.Clone(value.Read(UaEvent.FieldKey(clause.BrowsePath!, clause.AttributeId)))).ToArray() };
        }).ToArray();
        var result = await store.UpdateEventsAsync(new()
        {
            NodeId = Notifier,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = new() { SelectClauses = clauses },
            EventData = rows
        }, new("operator", Origin.AddDays(1)), space);
        Assert.That(result.OperationResults, Is.EqualTo(Enumerable.Repeat(UaStatusCodes.GoodEntryInserted, rows.Length)));
    }

    /// <summary>两种真实内存读取方式保留同一对外页语义，编码页由标准codec完整解码。</summary>
    private static async ValueTask<UaHistoryPage> ReadAsync(UaEventHistoryReader reader, bool encoded)
    {
        if (!encoded) return await reader.ReadAsync(1);
        var result = reader.ReadEncoded(1);
        var value = (HistoryEvent)UaMessageEncoding.DecodeExtension(result.Body)!;
        return new([], null, result.HasMore) { Events = value.Events };
    }
}
