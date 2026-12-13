using System;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>外部拥有的NamespaceMetadata必须影响真实授权，不能只安装可浏览但不起作用的默认属性。</summary>
public sealed class ImportedNamespaceAuthorizationTests
{
    /// <summary>导入URI与元数据节点所在命名空间不同，授权必须按NamespaceUri匹配。</summary>
    private const string ModelUri = "urn:metadata:imported-authorization";
    /// <summary>当前主体的可信附加角色与无关角色用于验证两层按相同角色求交。</summary>
    private static readonly UaNodeId Reader = new("imported-reader", 1), Other = new("imported-other", 1);

    /// <summary>真正NodeSet输入的标准属性控制现有上下文，模型替换和卸载不能留下此前导入的显式零。</summary>
    [Test]
    public async Task RuntimeNodeSetMetadataControlsAuthorizationAcrossReplacementAndUnload()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        space.InstallNodeSets(new[] { Document(0) }); var index = space.RegisterNamespace(ModelUri);
        Assert.That(space.TryGetNode(new("Business", index), out var node), Is.True);
        var context = new UaAuthorizationContext(space, new UaAuthorizationPolicy(new() { DefaultAccessRestrictions = AccessRestrictionType.EncryptionRequired }),
            new(UserTokenType.Anonymous, "anonymous", "urn:client", new("session")), MessageSecurityMode.None, TimeProvider.System);
        Assert.That(context.Check(node!, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        space.InstallNodeSets(new[] { Document(AccessRestrictionType.EncryptionRequired) });
        Assert.That(space.TryGetNode(new("Business", index), out var replacement), Is.True);
        Assert.That(context.Check(replacement!, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        space.InstallNodeSets(new[] { Document(0) });
        Assert.That(space.TryGetNode(new("Business", index), out var restored), Is.True);
        Assert.That(context.Check(restored!, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        space.RemoveNodeSets(new[] { ModelUri }); var later = Variable(space, index);
        Assert.That(context.Check(later, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.False);
    }

    /// <summary>同一上下文实时读取外部默认表，普通值更新和原地正文变更都不能被旧编译缓存掩盖。</summary>
    [Test]
    public async Task ExistingAuthorizationObservesImportedRoleUpdatesIncludingInPlaceBodyChanges()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var root = NamespaceMetadataPublicationTests.Imported(space, "ExternalMetadata", ModelUri);
        var values = Roles(PermissionType.Read); var roles = Property(space, root, "DefaultRolePermissions", UaNodeIds.RolePermissionType, new(UaBuiltInType.ExtensionObject, values, true), UaValueRanks.OneDimension);
        var node = Variable(space, index); var context = Context(space);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        var denied = Roles(PermissionType.Browse); denied[0].Body!.CopyTo(values[0].Body!, 0);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        roles.UpdateValue(new(new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true)));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.False);
    }

    /// <summary>两层许可不能拼接不同角色，显式节点规则优先；安全位的显式零与缺省含义保持区别。</summary>
    [Test]
    public async Task ImportedUserPermissionsAndRestrictionZeroRespectNodeAndServerPrecedence()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var root = NamespaceMetadataPublicationTests.Imported(space, "ExternalMetadata", ModelUri);
        Property(space, root, "DefaultRolePermissions", UaNodeIds.RolePermissionType, new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true), UaValueRanks.OneDimension);
        var user = Property(space, root, "DefaultUserRolePermissions", UaNodeIds.RolePermissionType, new(UaBuiltInType.ExtensionObject, new[] {
            UaMessageEncoding.EncodeExtension(new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse }),
            UaMessageEncoding.EncodeExtension(new RolePermissionType { RoleId = Other, Permissions = PermissionType.Read }) }, true), UaValueRanks.OneDimension);
        var restrictions = Property(space, root, "DefaultAccessRestrictions", UaNodeIds.AccessRestrictionType, UaVariant.FromUInt16(0));
        var node = Variable(space, index); var explicitNode = Variable(space, index, "Explicit", new()
        {
            AccessRestrictions = 0,
            RolePermissions = new[] { Grant(PermissionType.Read) },
            UserRolePermissions = new[] { Grant(PermissionType.Read) }
        });
        var context = Context(space, AccessRestrictionType.EncryptionRequired);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.Check(explicitNode, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        user.UpdateValue(new(new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true)));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        restrictions.UpdateValue(new(UaVariant.FromUInt16((ushort)AccessRestrictionType.EncryptionRequired)));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        Assert.That(context.Check(node, PermissionType.Browse), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.Check(explicitNode, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>图中的可选属性增删和原节点替换即时重新索引，删除外部根后恢复宿主默认且不沿用失效许可。</summary>
    [Test]
    public async Task OptionalFieldAndRootLifecycleInvalidatesImportedBindingsWithoutRecreatingTheContext()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var root = NamespaceMetadataPublicationTests.Imported(space, "ExternalMetadata", ModelUri);
        var node = Variable(space, index); var context = Context(space);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var roles = Property(space, root, "DefaultRolePermissions", UaNodeIds.RolePermissionType, new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true), UaValueRanks.OneDimension);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        var replacement = new UaNode(roles.NodeId, NodeClass.Variable, roles.BrowseName, default, UaNodeIds.RolePermissionType,
            new(new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Browse), true)), valueRank: UaValueRanks.OneDimension);
        space.ApplyUpdate(new(new[] { replacement }, new[] { roles.NodeId }, new[] { new UaModelReference(root.NodeId, UaNodeIds.HasProperty, replacement.NodeId) }));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        replacement.UpdateValue(new(new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true)));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        space.ApplyUpdate(new(removedNodes: new[] { root.NodeId }));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(space.TryGetNode(replacement.NodeId, out var remaining), Is.True); Assert.That(remaining, Is.SameAs(replacement));
    }

    /// <summary>删除已用于授权的外部根和角色属性后，即使服务器空闲，二者也随原图退场。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RemovedImportedNodesAreCollectibleBeforeTheNextAuthorization(bool batch)
    {
        await using var server = new UaServer();
        var index = server.AddressSpace.RegisterNamespace(ModelUri);
        var node = Variable(server.AddressSpace, index);
        var context = Context(server.AddressSpace);
        var (root, roles) = AuthorizeAndRemove(server.AddressSpace, context, node, batch);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(root.TryGetTarget(out _), Is.False, "The retired metadata root is still retained.");
        Assert.That(roles.TryGetTarget(out _), Is.False, "The retired role property is still retained.");
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        GC.KeepAlive(server);
    }

    /// <summary>在独立栈帧中建立真实许可并提交删除，返回的弱引用只观察原节点是否仍被服务端目录持有。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<UaNode> Root, WeakReference<UaNode> Roles) AuthorizeAndRemove(
        UaAddressSpace space, UaAuthorizationContext context, UaNode node, bool batch)
    {
        var root = NamespaceMetadataPublicationTests.Imported(space, "Retired", ModelUri);
        var roles = Property(space, root, "DefaultRolePermissions", UaNodeIds.RolePermissionType,
            new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true), UaValueRanks.OneDimension);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        if (batch)
            space.ApplyUpdate(new(removedNodes: new[] { root.NodeId, roles.NodeId }));
        else
        {
            Assert.That(space.DeleteNode(new() { NodeId = root.NodeId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
            Assert.That(space.DeleteNode(new() { NodeId = roles.NodeId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        }
        return (new(root), new(roles));
    }

    /// <summary>URI身份改变不能沿用旧索引；显式同步后新URI取得外部默认值，旧命名空间回到宿主规则。</summary>
    [Test]
    public async Task UriIdentityChangesRequireSynchronizationAndNeverGrantTheOldNamespace()
    {
        const string nextUri = "urn:metadata:imported-next";
        await using var server = new UaServer(); var space = server.AddressSpace;
        var index = space.RegisterNamespace(ModelUri); var nextIndex = space.RegisterNamespace(nextUri);
        var root = NamespaceMetadataPublicationTests.Imported(space, "ExternalMetadata", ModelUri);
        Property(space, root, "DefaultRolePermissions", UaNodeIds.RolePermissionType, new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true), UaValueRanks.OneDimension);
        var node = Variable(space, index); var next = Variable(space, nextIndex); var context = Context(space);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        NamespaceMetadataTests.Field(space, root.NodeId, "NamespaceUri").UpdateValue(new(new(UaBuiltInType.String, nextUri)));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(context.Check(next, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>相同URI的第二个描述在冷索引和已缓存目录上都拒绝，移除歧义后恢复最初的合法许可。</summary>
    [Test]
    public async Task DuplicateImportedDescriptionsCannotReuseCachedPermissionsAndRecoverAfterRemoval()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var root = NamespaceMetadataPublicationTests.Imported(space, "ExternalMetadata", ModelUri);
        Property(space, root, "DefaultRolePermissions", UaNodeIds.RolePermissionType, new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true), UaValueRanks.OneDimension);
        var node = Variable(space, index); var context = Context(space);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        var duplicate = NamespaceMetadataPublicationTests.Imported(space, "Duplicate", ModelUri);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        space.ApplyUpdate(new(removedNodes: new[] { duplicate.NodeId }));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>准确角色数组上限可编译且保持实际权限，超限用例不能把一个过紧预算误认为正确实现。</summary>
    [Test]
    public async Task ExactImportedRoleCountLimitRemainsUsable()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var root = NamespaceMetadataPublicationTests.Imported(space, "ExternalMetadata", ModelUri);
        var values = new UaExtensionObject[UaRolePermissions.MaximumRoles]; Array.Fill(values, Roles(PermissionType.Read)[0]);
        Property(space, root, "DefaultRolePermissions", UaNodeIds.RolePermissionType, new(UaBuiltInType.ExtensionObject, values, true), UaValueRanks.OneDimension);
        var node = Variable(space, index); var context = Context(space);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(context.Check(node, PermissionType.Write), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>不合法字段不能继续使用旧许可；精确故障移除后相同上下文可恢复，不永久缓存拒绝。</summary>
    [TestCase("bad-status", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("wrong-type", UaStatusCodes.BadDecodingError)]
    [TestCase("unknown-encoding", UaStatusCodes.BadDecodingError)]
    [TestCase("invalid-mask", UaStatusCodes.BadNodeAttributesInvalid)]
    [TestCase("too-many-roles", UaStatusCodes.BadEncodingLimitsExceeded)]
    public async Task InvalidImportedDefaultsNeverReuseAnEarlierAllowingSnapshotAndCanRecover(string fault, uint status)
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(ModelUri);
        var root = NamespaceMetadataPublicationTests.Imported(space, "ExternalMetadata", ModelUri);
        var roles = Property(space, root, "DefaultRolePermissions", UaNodeIds.RolePermissionType, new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true), UaValueRanks.OneDimension);
        var node = Variable(space, index); var context = Context(space);
        var explicitNode = Variable(space, index, "Explicit", new()
        {
            AccessRestrictions = 0,
            RolePermissions = new[] { Grant(PermissionType.Read) },
            UserRolePermissions = new[] { Grant(PermissionType.Read) }
        });
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        var invalid = fault switch
        {
            "bad-status" => new UaDataValue(null, UaStatusCodes.BadNotReadable),
            "wrong-type" => new(UaVariant.FromInt32(7)),
            "unknown-encoding" => new(new(UaBuiltInType.ExtensionObject, new[] { new UaExtensionObject(new("UnknownEncoding", 1), (byte)UaExtensionObjectEncodings.Binary, new byte[] { 0 }) }, true)),
            "invalid-mask" => new(new(UaBuiltInType.ExtensionObject, Roles((PermissionType)uint.MaxValue), true)),
            _ => new(new(UaBuiltInType.ExtensionObject, new UaExtensionObject[UaRolePermissions.MaximumRoles + 1], true))
        };
        roles.UpdateValue(invalid);
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(status));
        Assert.That(context.Check(explicitNode, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
        roles.UpdateValue(new(new(UaBuiltInType.ExtensionObject, Roles(PermissionType.Read), true)));
        Assert.That(context.Check(node, PermissionType.Read), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>仅在代码模型中未注册默认目录的URI参与导入解析，主体和默认规则均由可信宿主建立。</summary>
    private static UaAuthorizationContext Context(UaAddressSpace space, AccessRestrictionType restrictions = default)
        => new(space, new UaAuthorizationPolicy(new()
        {
            ResolveRoles = _ => new[] { Reader, Other },
            DefaultRolePermissions = new[] { Grant(PermissionType.Browse) },
            DefaultAccessRestrictions = restrictions
        }),
            new(UserTokenType.UserName, "reader", "urn:client", new("imported-session")), MessageSecurityMode.None, TimeProvider.System);

    /// <summary>业务节点本身允许读，拒绝来自授权表或通道限制，避免静态访问位掩盖目标分支。</summary>
    private static UaNode Variable(UaAddressSpace space, ushort index, string name = "Business", UaNodeOptions? options = null)
    {
        var node = new UaNode(new(name, index), NodeClass.Variable, new(index, name), default, UaNodeIds.Int32, new(UaVariant.FromInt32(17)), options: options);
        space.AddNode(node); return node;
    }

    /// <summary>标准属性属于外部对象，按实际HasProperty入图，删除权不转给运行时元数据管理器。</summary>
    private static UaNode Property(UaAddressSpace space, UaNode root, string name, UaNodeId type, UaVariant value, int rank = UaValueRanks.Scalar)
    {
        var node = new UaNode(new("External/" + name, 1), NodeClass.Variable, new(0, name), default, type, new(value), valueRank: rank, typeDefinition: UaNodeIds.PropertyType);
        space.AddNode(node); space.AddReference(root.NodeId, UaNodeIds.HasProperty, node.NodeId); return node;
    }

    /// <summary>独立编码的权限正文作为输入，缓存必须独占而不能借用此数组或内部字节。</summary>
    private static UaExtensionObject[] Roles(PermissionType permission) => new[] { UaMessageEncoding.EncodeExtension(Grant(permission)) };
    /// <summary>测试主体的权限使用标准生成结构，不模拟私有编译表。</summary>
    private static RolePermissionType Grant(PermissionType permission) => new() { RoleId = Reader, Permissions = permission };

    /// <summary>标准NodeSet只携带外部描述的URI和安全默认值，不经过运行时元数据目录的Set入口。</summary>
    private static UaNodeSet Document(AccessRestrictionType restrictions) => UaNodeSet.Parse(Encoding.UTF8.GetBytes($"""
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
          <NamespaceUris><Uri>{ModelUri}</Uri></NamespaceUris>
          <Models><Model ModelUri="{ModelUri}" Version="1" /></Models>
          <UAObject NodeId="ns=1;s=Metadata" BrowseName="1:Metadata"><References>
            <Reference ReferenceType="{UaNodeIds.HasTypeDefinition}">{UaNodeIds.NamespaceMetadataType}</Reference>
            <Reference ReferenceType="{UaNodeIds.HasComponent}" IsForward="false">{UaNodeIds.ServerNamespaces}</Reference>
            <Reference ReferenceType="{UaNodeIds.HasProperty}">ns=1;s=Uri</Reference>
            <Reference ReferenceType="{UaNodeIds.HasProperty}">ns=1;s=Restrictions</Reference>
          </References></UAObject>
          <UAVariable NodeId="ns=1;s=Uri" BrowseName="NamespaceUri" DataType="{UaNodeIds.String}"><Value><uax:String>{ModelUri}</uax:String></Value></UAVariable>
          <UAVariable NodeId="ns=1;s=Restrictions" BrowseName="DefaultAccessRestrictions" DataType="{UaNodeIds.AccessRestrictionType}"><Value><uax:UInt16>{(ushort)restrictions}</uax:UInt16></Value></UAVariable>
          <UAVariable NodeId="ns=1;s=Business" BrowseName="1:Business" DataType="{UaNodeIds.Int32}"><Value><uax:Int32>17</uax:Int32></Value></UAVariable>
        </UANodeSet>
        """));
}
