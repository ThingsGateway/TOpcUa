using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>命名空间默认值必须影响现有授权、导入模型及真实订阅缓存，不能只有可浏览元数据外观。</summary>
public sealed class NamespaceAuthorizationTests
{
    /// <summary>独立业务模型和两个角色用于揭示错误的跨角色权限求交。</summary>
    private const string ModelUri = "urn:namespace:authorization";
    /// <summary>角色不是请求自行声明的字段，由测试宿主的可信授权回调明确授予。</summary>
    private static readonly UaNodeId Reader = new("namespace-reader", 1), OtherRole = new("namespace-other", 1), Session = new("namespace-session");

    /// <summary>已有上下文立即采用新默认值，节点显式许可保留优先级，另一命名空间仍采用原服务器默认。</summary>
    [Test]
    public async Task ExistingAuthorizationUsesCurrentNamespaceDefaultsAndPreservesExplicitNodeContracts()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var ordinary = Variable(index, "inherited");
        var explicitNode = Variable(index, "explicit", new() { RolePermissions = new[] { Grant(Reader, PermissionType.Read) } });
        var other = Variable(1, "other"); space.AddNode(ordinary); space.AddNode(explicitNode); space.AddNode(other);
        var context = Context(space, MessageSecurityMode.None, new UaAuthorizationOptions { DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Read) } });
        Assert.That(context.Check(ordinary, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Browse) } });
        Assert.That(context.Check(ordinary, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.Check(explicitNode, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(other, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.NamespaceMetadata.Set(new()
        {
            NamespaceUri = ModelUri,
            DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Read) },
            DefaultUserRolePermissions = new[] { Grant(Reader, PermissionType.Browse), Grant(OtherRole, PermissionType.Read) }
        });
        Assert.That(context.Check(ordinary, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.UserPermissions(ordinary).Select(static item => UaMessageEncoding.DecodeExtension(item)).OfType<RolePermissionType>()
            .Single(role => role.RoleId == Reader).Permissions, Is.EqualTo(default(PermissionType)));
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.True);
        Assert.That(context.Check(ordinary, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>明确零覆盖宿主加密要求，节点自身零保持最高优先级；浏览仅在指定ApplyRestrictionsToBrowse时受限。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task RestrictionPrecedenceAndBrowseApplicabilityRemainExact(MessageSecurityMode mode)
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var inherited = Variable(index, "restricted"); var explicitZero = Variable(index, "zero", new() { AccessRestrictions = 0 });
        space.AddNode(inherited); space.AddNode(explicitZero);
        var context = Context(space, mode, new() { DefaultAccessRestrictions = AccessRestrictionType.EncryptionRequired });
        Assert.That(context.Check(inherited, PermissionType.Read), Is.EqualTo(mode == MessageSecurityMode.SignAndEncrypt ? UaStatusCodes.Good : UaStatusCodes.BadSecurityModeInsufficient));
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, DefaultAccessRestrictions = 0 });
        Assert.That(context.Check(inherited, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, DefaultAccessRestrictions = AccessRestrictionType.EncryptionRequired });
        Assert.That(context.Check(explicitZero, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(inherited, PermissionType.Browse), Is.EqualTo(UaStatusCodes.Good));
        server.NamespaceMetadata.Set(new()
        {
            NamespaceUri = ModelUri,
            DefaultAccessRestrictions = AccessRestrictionType.EncryptionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse
        });
        Assert.That(context.Check(inherited, PermissionType.Browse), Is.EqualTo(mode == MessageSecurityMode.SignAndEncrypt ? UaStatusCodes.Good : UaStatusCodes.BadSecurityModeInsufficient));
    }

    /// <summary>NodeSet模型默认保留来源，可由运行时命名空间默认替换；显式节点权限和安全零不被错误覆盖。</summary>
    [Test]
    public async Task ImportedModelDefaultsRemainDistinctFromExplicitNodeDeclarations()
    {
        var document = $"""
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>urn:namespace:authorization</Uri></NamespaceUris>
              <Models><Model ModelUri="urn:namespace:authorization" Version="1" PublicationDate="2026-12-01T00:00:00Z" AccessRestrictions="{(ushort)AccessRestrictionType.EncryptionRequired}">
                <RolePermissions><RolePermission Permissions="{(uint)PermissionType.Read}">{UaNodeIds.WellKnownRoleAnonymous}</RolePermission></RolePermissions>
              </Model></Models>
              <UAVariable NodeId="ns=1;s=default" BrowseName="1:Default" DataType="{UaNodeIds.Int32}"><Value><Int32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">17</Int32></Value></UAVariable>
              <UAVariable NodeId="ns=1;s=explicit" BrowseName="1:Explicit" DataType="{UaNodeIds.Int32}" AccessRestrictions="0">
                <RolePermissions><RolePermission Permissions="{(uint)PermissionType.Read}">{UaNodeIds.WellKnownRoleAnonymous}</RolePermission></RolePermissions>
                <Value><Int32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">23</Int32></Value>
              </UAVariable>
            </UANodeSet>
            """;
        await using var server = new UaServer(); var space = server.AddressSpace;
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(document)) });
        var index = space.RegisterNamespace(ModelUri);
        Assert.That(space.TryGetNode(new("default", index), out var inherited), Is.True);
        Assert.That(space.TryGetNode(new("explicit", index), out var explicitNode), Is.True);
        var context = new UaAuthorizationContext(space, null, new(UserTokenType.Anonymous, "anonymous", "urn:client", Session), MessageSecurityMode.None, TimeProvider.System);
        Assert.That(context.Check(inherited!, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        Assert.That(context.Check(explicitNode!, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.NamespaceMetadata.Set(new()
        {
            NamespaceUri = ModelUri,
            DefaultAccessRestrictions = 0,
            DefaultRolePermissions = new[] { Grant(UaNodeIds.WellKnownRoleAnonymous, PermissionType.Browse) }
        });
        Assert.That(context.Check(inherited!, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.Check(explicitNode!, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        server.NamespaceMetadata.Remove(ModelUri);
        Assert.That(context.Check(inherited!, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        Assert.That(context.Check(explicitNode!, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>原根删除或同编号替代立即停止应用旧默认权限，目录清理不能让替代对象继承旧所有权。</summary>
    [Test]
    public async Task ReplacedMetadataRootsCannotKeepApplyingStaleAuthorizationDefaults()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var node = Variable(index, "secret"); space.AddNode(node);
        var metadata = server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Read) } });
        var context = Context(space, MessageSecurityMode.None, new() { DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Browse) } });
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        var replacement = new UaNode(metadata.NodeId, NodeClass.Object, new(1, "replacement"), default);
        space.ApplyUpdate(new(new[] { replacement }, new[] { metadata.NodeId }));
        Assert.That(server.NamespaceMetadata.TryGet(ModelUri, out _), Is.False);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.NamespaceMetadata.Remove(ModelUri);
        Assert.That(space.TryGetNode(replacement.NodeId, out var current), Is.True); Assert.That(current, Is.SameAs(replacement));
    }

    /// <summary>默认权限属性的原实例被替代后旧许可立即失效，显式清理不删除替代节点且同上下文可正常恢复。</summary>
    [TestCase("DefaultRolePermissions")]
    [TestCase("DefaultUserRolePermissions")]
    [TestCase("DefaultAccessRestrictions")]
    public async Task ReplacedOwnedAuthorizationFieldsCannotKeepApplyingAnOldAllowingSnapshot(string name)
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var node = Variable(index, "secret-field"); space.AddNode(node);
        var metadata = server.NamespaceMetadata.Set(new()
        {
            NamespaceUri = ModelUri,
            DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Read) },
            DefaultUserRolePermissions = new[] { Grant(Reader, PermissionType.Read) },
            DefaultAccessRestrictions = 0
        });
        var context = Context(space, MessageSecurityMode.None, new() { DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Browse) } });
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        var field = NamespaceMetadataTests.Field(space, metadata.NodeId, name);
        var replacement = new UaNode(field.NodeId, NodeClass.Variable, field.BrowseName, default, field.DataType,
            field.Read(UaAttributeIds.Value), valueRank: field.ValueRank, typeDefinition: UaNodeIds.PropertyType);
        space.ApplyUpdate(new(new[] { replacement }, new[] { field.NodeId }, new[] { new UaModelReference(metadata.NodeId, UaNodeIds.HasProperty, replacement.NodeId) }));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.True);
        Assert.That(space.TryGetNode(replacement.NodeId, out var retained), Is.True); Assert.That(retained, Is.SameAs(replacement));
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Read) } }, new("recovered-defaults", 1));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>同一已创建订阅在命名空间撤权后清除队列和重传秘密，恢复后产生当前值，不能只验证新会话。</summary>
    [Test]
    public async Task NamespaceRevocationRetiresQueuedAndReplayPayloadsAndRecoversTheExistingSubscription()
    {
        var clock = new HandshakeClock(); await using var server = new UaServer(timeProvider: clock);
        var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri); var value = Variable(index, "monitored"); space.AddNode(value);
        var configuration = new UaNamespaceMetadata { NamespaceUri = ModelUri, DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Read | PermissionType.Browse) } };
        server.NamespaceMetadata.Set(configuration);
        using var manager = new UaSubscriptionManager(space, clock, new UaSubscriptionOptions());
        var owner = new UaSubscriptionOwner(UserTokenType.UserName, "reader", true);
        var authorization = Context(space, MessageSecurityMode.None, new(), clock);
        var subscription = manager.Create(new CreateSubscriptionRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, owner, authorization).SubscriptionId;
        var item = manager.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            SubscriptionId = subscription,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new() { NodeId = value.NodeId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = 37, SamplingInterval = 0, QueueSize = 8, DiscardOldest = true } } }
        });
        Assert.That(item.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(20)); manager.ProcessDueWork();
        var first = await manager.Publish(new PublishRequest { RequestHeader = new() { AuthenticationToken = Session } }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(Change(first).Value!.Value.GetInt32(), Is.EqualTo(17));
        value.UpdateValue(new(UaVariant.FromInt32(29)));
        clock.Advance(TimeSpan.FromMilliseconds(20)); manager.ProcessDueWork();
        server.NamespaceMetadata.Set(configuration with { DefaultRolePermissions = new[] { Grant(Reader, PermissionType.Browse) } });
        var denied = await manager.Publish(new PublishRequest { RequestHeader = new() { AuthenticationToken = Session } }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(Change(denied).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(Change(denied).Value, Is.Null);
        var replay = new RepublishRequest
        {
            RequestHeader = new() { AuthenticationToken = Session },
            SubscriptionId = subscription,
            RetransmitSequenceNumber = first.NotificationMessage.SequenceNumber
        };
        Assert.That(Assert.Throws<UaException>(() => manager.Republish(replay))!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.NamespaceMetadata.Set(configuration); value.UpdateValue(new(UaVariant.FromInt32(41)));
        clock.Advance(TimeSpan.FromMilliseconds(20)); manager.ProcessDueWork();
        var restored = await manager.Publish(new PublishRequest { RequestHeader = new() { AuthenticationToken = Session } }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(Change(restored).Value!.Value.GetInt32(), Is.EqualTo(41));
        Assert.That(Assert.Throws<UaException>(() => manager.Republish(replay))!.StatusCode, Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
    }

    /// <summary>所有测试的原始变量都可静态读写，拒绝必须来自当前授权默认值。</summary>
    private static UaNode Variable(ushort index, string name, UaNodeOptions? options = null)
        => new(new(name, index), NodeClass.Variable, new(index, name), default, UaNodeIds.Int32, new(UaVariant.FromInt32(17)), writable: true, options: options);
    /// <summary>既有内部授权语义用于直接观察默认值换代，主体在上下文创建前已由宿主确认。</summary>
    private static UaAuthorizationContext Context(UaAddressSpace space, MessageSecurityMode mode, UaAuthorizationOptions options, TimeProvider? clock = null)
        => new(space, new UaAuthorizationPolicy(new UaAuthorizationOptions
        {
            ResolveRoles = _ => new[] { Reader, OtherRole },
            DefaultRolePermissions = options.DefaultRolePermissions,
            DefaultUserRolePermissions = options.DefaultUserRolePermissions,
            DefaultAccessRestrictions = options.DefaultAccessRestrictions
        }),
            new(UserTokenType.UserName, "reader", "urn:client", Session), mode, clock ?? TimeProvider.System);
    /// <summary>角色声明使用协议源生成DTO，所有权由生产编译边界复制。</summary>
    private static RolePermissionType Grant(UaNodeId role, PermissionType permissions) => new() { RoleId = role, Permissions = permissions };
    /// <summary>验证真实通知结构及唯一监控项，保活或其他事件不能冒充受测秘密值。</summary>
    private static UaDataValue Change(PublishResponse response)
    {
        Assert.That(response.NotificationMessage.NotificationData, Has.Length.EqualTo(1));
        var change = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData![0]) as DataChangeNotification;
        Assert.That(change, Is.Not.Null); Assert.That(change!.MonitoredItems, Has.Length.EqualTo(1));
        Assert.That(change.MonitoredItems![0].ClientHandle, Is.EqualTo(37)); return change.MonitoredItems[0].Value;
    }
}
