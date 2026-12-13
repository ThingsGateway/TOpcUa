using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>标准命名空间模型、完整UInt32范围、独占输入、事务与资源所有权的直接行为验证。</summary>
public sealed class NamespaceMetadataTests
{
    /// <summary>不同命名空间及自定义对象身份用于证明URI索引与模型所属位置彼此独立。</summary>
    private const string ModelUri = "urn:namespace:metadata";
    /// <summary>宿主自定义元数据对象保持稳定身份，不借用任何标准数值标识。</summary>
    private static readonly UaNodeId Root = new("metadata-root", 1);

    /// <summary>声明在监听前可发现，namespace0明确公布子集，7个必选属性采用准确类型、身份和建模规则。</summary>
    [Test]
    public async Task StandardGraphPublishesExactFieldsRulesAndAnHonestNamespaceSubset()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        Assert.That(space.ModelVersion, Is.Zero);
        Assert.That(space.Browse(new BrowseDescription { NodeId = UaNodeIds.Server, ReferenceTypeId = UaNodeIds.HasComponent })
            .Select(item => item.NodeId.NodeId), Does.Contain(UaNodeIds.ServerNamespaces));
        Assert.That(space.TryGetNode(UaNodeIds.ServerNamespaces, out var directory), Is.True);
        Assert.That(directory!.TypeDefinition, Is.EqualTo(UaNodeIds.NamespacesType));
        Assert.That(server.NamespaceMetadata.TryGet(UaNamespaceMetadataManager.StandardNamespaceUri, out var standard), Is.True);
        Assert.That(standard!.NodeId, Is.EqualTo(UaNodeIds.OPCUANamespaceMetadata));
        Assert.That(standard.Metadata.IsNamespaceSubset, Is.True);
        Assert.That(standard.Metadata.StaticNumericNodeIdRange, Is.EqualTo(new[] { "0:4294967295" }));
        Assert.That(Fields(space, standard.NodeId), Has.Length.EqualTo(7));
        foreach (var field in UaNamespaceMetadataLayout.Fields)
        {
            Assert.That(space.TryGetNode(field.TypeId, out var declaration), Is.True);
            Assert.That(declaration!.DataType, Is.EqualTo(field.DataType));
            Assert.That(declaration.ValueRank, Is.EqualTo(field.Rank));
            var rules = space.Browse(new BrowseDescription { NodeId = field.TypeId, ReferenceTypeId = UaNodeIds.HasModellingRule });
            Assert.That(rules.Single().NodeId.NodeId, Is.EqualTo(field.Optional ? UaNodeIds.ModellingRuleOptional : UaNodeIds.ModellingRuleMandatory));
            Assert.That(space.TryGetNode(field.PlaceholderId, out var placeholder), Is.True);
            Assert.That(placeholder!.DataType, Is.EqualTo(declaration.DataType));
            if (field.Optional) Assert.That(space.TryGetNode(field.StandardId, out _), Is.False);
            else Assert.That(Read(space, field.StandardId).Type, Is.EqualTo(field.Name == "StaticNodeIdTypes" ? UaBuiltInType.Int32
                : field.Name == "StaticNumericNodeIdRange" ? UaBuiltInType.String : field.Name == "NamespacePublicationDate" ? UaBuiltInType.DateTime
                : field.Name == "IsNamespaceSubset" ? UaBuiltInType.Boolean : UaBuiltInType.String));
        }
    }

    /// <summary>输入、公开快照和字段响应分别拥有数组及角色对象，任何一份被修改都不污染已发布目录。</summary>
    [Test]
    public async Task PublishedMetadataAndWireResponsesOwnTheirMutableValues()
    {
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        var config = Configuration();
        var registration = server.NamespaceMetadata.Set(config, Root);
        config.StaticNodeIdTypes[0] = IdType.Opaque;
        config.StaticNumericNodeIdRange[0] = "999";
        config.DefaultRolePermissions![0].Permissions = PermissionType.Write;
        var snapshot = registration.Metadata;
        Assert.That(snapshot.StaticNodeIdTypes, Is.EqualTo(new[] { IdType.Numeric, IdType.String }));
        Assert.That(snapshot.StaticNumericNodeIdRange, Is.EqualTo(new[] { "0:4294967295", "17", "200:300" }));
        Assert.That(snapshot.DefaultRolePermissions![0].Permissions, Is.EqualTo(PermissionType.Read | PermissionType.Browse));
        snapshot.StaticNumericNodeIdRange[0] = "changed"; snapshot.DefaultRolePermissions[0].Permissions = 0;
        Assert.That(registration.Metadata.DefaultRolePermissions![0].Permissions, Is.EqualTo(PermissionType.Read | PermissionType.Browse));
        var range = Field(server.AddressSpace, Root, "StaticNumericNodeIdRange");
        var values = (string[])Read(server.AddressSpace, range.NodeId).Value!; values[0] = "changed-wire";
        Assert.That((string[])Read(server.AddressSpace, range.NodeId).Value!, Is.EqualTo(new[] { "0:4294967295", "17", "200:300" }));
        var permissions = Field(server.AddressSpace, Root, "DefaultRolePermissions");
        var body = (UaExtensionObject[])Read(server.AddressSpace, permissions.NodeId).Value!;
        body[0].Body![0] ^= byte.MaxValue;
        var later = (UaExtensionObject[])Read(server.AddressSpace, permissions.NodeId).Value!;
        Assert.That(((RolePermissionType)UaMessageEncoding.DecodeExtension(later[0])!).Permissions, Is.EqualTo(PermissionType.Read | PermissionType.Browse));
    }

    /// <summary>更新保留必选和仍存在的可选节点，仅原子增删可选字段；字段读取观察新版本，不依赖重新建订阅。</summary>
    [Test]
    public async Task UpdatesKeepStableNodesAndAtomicallyChangeOptionalFields()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; space.RegisterNamespace(ModelUri);
        var registration = server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, NamespaceVersion = "first" }, Root);
        var version = Field(space, Root, "NamespaceVersion");
        var second = server.NamespaceMetadata.Set(Configuration() with { NamespaceVersion = "second", ModelVersion = "1.2.3-rc.1+build.07" });
        Assert.That(second, Is.SameAs(registration)); Assert.That(Field(space, Root, "NamespaceVersion"), Is.SameAs(version));
        Assert.That(Read(space, version.NodeId).Value, Is.EqualTo("second"));
        Assert.That(Fields(space, Root), Has.Length.EqualTo(12));
        var optional = Field(space, Root, "ModelVersion");
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, NamespaceVersion = "third" });
        Assert.That(Fields(space, Root), Has.Length.EqualTo(7)); Assert.That(optional.IsDeleted, Is.True);
        Assert.That(Read(space, version.NodeId).Value, Is.EqualTo("third"));
        Assert.That(registration.Metadata.ModelVersion, Is.Null);
    }

    /// <summary>每种非法配置具有准确报告身份，拒绝后原配置和字段图均保持可用。</summary>
    [TestCase("null-uri")]
    [TestCase("relative-uri")]
    [TestCase("whitespace-uri")]
    [TestCase("long-text")]
    [TestCase("null-character")]
    [TestCase("unpaired-high-surrogate")]
    [TestCase("unpaired-low-surrogate")]
    [TestCase("local-date")]
    [TestCase("null-kinds")]
    [TestCase("duplicate-kinds")]
    [TestCase("unknown-kind")]
    [TestCase("null-ranges")]
    [TestCase("too-many-ranges")]
    [TestCase("range-overflow")]
    [TestCase("range-reversed")]
    [TestCase("range-negative")]
    [TestCase("range-matrix")]
    [TestCase("range-empty")]
    [TestCase("range-space")]
    [TestCase("null-range")]
    [TestCase("reserved-restriction")]
    [TestCase("invalid-role")]
    [TestCase("invalid-permission")]
    [TestCase("semver-short")]
    [TestCase("semver-leading-zero")]
    [TestCase("semver-numeric-prerelease")]
    [TestCase("semver-empty-build")]
    [TestCase("semver-unicode")]
    public async Task InvalidConfigurationDoesNotPublishAnyPartialState(string fault)
    {
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        var previous = server.NamespaceMetadata.Set(Configuration(), Root);
        var config = fault switch
        {
            "null-uri" => Configuration() with { NamespaceUri = null! },
            "relative-uri" => Configuration() with { NamespaceUri = "relative" },
            "whitespace-uri" => Configuration() with { NamespaceUri = " " + ModelUri },
            "long-text" => Configuration() with { NamespaceVersion = new string('x', UaNamespaceMetadataSnapshot.MaximumTextLength + 1) },
            "null-character" => Configuration() with { NamespaceVersion = "bad\0value" },
            "unpaired-high-surrogate" => Configuration() with { NamespaceVersion = "bad\ud800" },
            "unpaired-low-surrogate" => Configuration() with { StaticStringNodeIdPattern = "\udc00bad" },
            "local-date" => Configuration() with { NamespacePublicationDate = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Local) },
            "null-kinds" => Configuration() with { StaticNodeIdTypes = null! },
            "duplicate-kinds" => Configuration() with { StaticNodeIdTypes = new[] { IdType.Numeric, IdType.Numeric } },
            "unknown-kind" => Configuration() with { StaticNodeIdTypes = new[] { (IdType)(-1) } },
            "null-ranges" => Configuration() with { StaticNumericNodeIdRange = null! },
            "too-many-ranges" => Configuration() with { StaticNumericNodeIdRange = Enumerable.Repeat("1", UaNamespaceMetadataSnapshot.MaximumNumericRanges + 1).ToArray() },
            "range-overflow" => Configuration() with { StaticNumericNodeIdRange = new[] { "0:4294967296" } },
            "range-reversed" => Configuration() with { StaticNumericNodeIdRange = new[] { "3:2" } },
            "range-negative" => Configuration() with { StaticNumericNodeIdRange = new[] { "-1" } },
            "range-matrix" => Configuration() with { StaticNumericNodeIdRange = new[] { "1:2,3:4" } },
            "range-empty" => Configuration() with { StaticNumericNodeIdRange = new[] { "" } },
            "range-space" => Configuration() with { StaticNumericNodeIdRange = new[] { " 1:2" } },
            "null-range" => Configuration() with { StaticNumericNodeIdRange = new string[] { null! } },
            "reserved-restriction" => Configuration() with { DefaultAccessRestrictions = (AccessRestrictionType)ushort.MaxValue },
            "invalid-role" => Configuration() with { DefaultRolePermissions = new[] { new RolePermissionType() } },
            "invalid-permission" => Configuration() with { DefaultRolePermissions = new[] { new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = (PermissionType)uint.MaxValue } } },
            "semver-short" => Configuration() with { ModelVersion = "1.2" },
            "semver-leading-zero" => Configuration() with { ModelVersion = "01.2.3" },
            "semver-numeric-prerelease" => Configuration() with { ModelVersion = "1.2.3-01" },
            "semver-empty-build" => Configuration() with { ModelVersion = "1.2.3+" },
            _ => Configuration() with { ModelVersion = "1.2.3-版本" }
        };
        if (fault is "reserved-restriction" or "invalid-role" or "invalid-permission")
            Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.Set(config))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeAttributesInvalid));
        else Assert.Throws<ArgumentException>(() => server.NamespaceMetadata.Set(config));
        Assert.That(server.NamespaceMetadata.TryGet(ModelUri, out var current), Is.True); Assert.That(current, Is.SameAs(previous));
        Assert.That(current!.Metadata.ModelVersion, Is.EqualTo("1.2.3"));
        Assert.That(Fields(server.AddressSpace, Root), Has.Length.EqualTo(12));
        Assert.That(Read(server.AddressSpace, Field(server.AddressSpace, Root, "NamespaceVersion").NodeId).Value, Is.EqualTo("human-v1"));
    }

    /// <summary>最后一个合法文本字符、范围和四种IdType都可发布，UInt32最大端点及合法预发布不被有符号边界错误拒绝。</summary>
    [Test]
    public async Task ExactTextRangeAndIdentifierKindBoundariesRemainUsable()
    {
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        var config = Configuration() with
        {
            NamespaceVersion = new string('v', UaNamespaceMetadataSnapshot.MaximumTextLength),
            StaticNodeIdTypes = new[] { IdType.Numeric, IdType.String, IdType.Guid, IdType.Opaque },
            StaticNumericNodeIdRange = Enumerable.Repeat("4294967295:4294967295", UaNamespaceMetadataSnapshot.MaximumNumericRanges).ToArray(),
            ModelVersion = "123456789012345678901234567890.0.1-rc-1.0+build.007",
            StaticStringNodeIdPattern = "["
        };
        var result = server.NamespaceMetadata.Set(config, Root).Metadata;
        Assert.That(result.NamespaceVersion.Length, Is.EqualTo(UaNamespaceMetadataSnapshot.MaximumTextLength));
        Assert.That(result.StaticNumericNodeIdRange, Has.Length.EqualTo(UaNamespaceMetadataSnapshot.MaximumNumericRanges));
        Assert.That(result.StaticNumericNodeIdRange[^1], Is.EqualTo("4294967295:4294967295"));
        Assert.That(result.StaticNodeIdTypes, Is.EqualTo(config.StaticNodeIdTypes));
        Assert.That(result.StaticStringNodeIdPattern, Is.EqualTo("["), "The server stores declarations without executing regular expressions.");
    }

    /// <summary>容量计入namespace0，更新不占新名额，移除释放名额而不删除业务节点或命名空间URI。</summary>
    [Test]
    public async Task CapacityRemovalAndCancellationPreserveTheNamespaceAndBusinessModel()
    {
        await using var server = new UaServer { MaximumNamespaceMetadata = 2 }; var space = server.AddressSpace;
        var index = space.RegisterNamespace(ModelUri); space.RegisterNamespace("urn:other-metadata");
        var business = new UaNode(new("business", index), NodeClass.Object, new(index, "Business"), default); space.AddNode(business);
        server.NamespaceMetadata.Set(Configuration(), Root);
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.Set(new() { NamespaceUri = "urn:other-metadata" }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => server.NamespaceMetadata.Remove(ModelUri, cancelled.Token));
        Assert.That(server.NamespaceMetadata.TryGet(ModelUri, out _), Is.True);
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.True); Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.False);
        Assert.That(space.TryGetNode(business.NodeId, out var retained), Is.True); Assert.That(retained, Is.SameAs(business));
        Assert.That(space.RegisterNamespace(ModelUri), Is.EqualTo(index));
        Assert.That(server.NamespaceMetadata.Set(new() { NamespaceUri = "urn:other-metadata" }).Metadata.NamespaceUri, Is.EqualTo("urn:other-metadata"));
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.Remove(UaNamespaceMetadataManager.StandardNamespaceUri))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>外部同编号替代不能被旧注册更新或清理，失败批不会额外添加可选字段且后继新注册可恢复。</summary>
    [Test]
    public async Task ExternalReplacementAndNodeCollisionRejectTheWholePublication()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; space.RegisterNamespace(ModelUri);
        var registration = server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri }, Root);
        var field = Field(space, Root, "NamespaceVersion");
        var replacement = new UaNode(field.NodeId, NodeClass.Variable, field.BrowseName, default, UaNodeIds.String,
            new UaDataValue(new UaVariant(UaBuiltInType.String, "external")), typeDefinition: UaNodeIds.PropertyType);
        space.ApplyUpdate(new(addedNodes: new[] { replacement }, removedNodes: new[] { field.NodeId }));
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.Set(Configuration()))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(registration.Metadata.ModelVersion, Is.Null);
        Assert.That(space.TryGetNode(new(Root + "/ModelVersion", Root.NamespaceIndex), out _), Is.False);
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.True);
        Assert.That(space.TryGetNode(replacement.NodeId, out var surviving), Is.True); Assert.That(surviving, Is.SameAs(replacement));
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.Set(Configuration(), replacement.NodeId))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.NamespaceMetadata.TryGet(ModelUri, out _), Is.False);
        var next = server.NamespaceMetadata.Set(Configuration(), new("restored-metadata", 1));
        Assert.That(next.Metadata.ModelVersion, Is.EqualTo("1.2.3"));
    }

    /// <summary>未登记URI及停止后的发布不改变任何目录，停止前合法配置仍可独占读取。</summary>
    [Test]
    public async Task UnknownUrisAndStoppedServersCannotAdmitNewMetadata()
    {
        await using var server = new UaServer();
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.Set(Configuration(), Root))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdInvalid));
        server.AddressSpace.RegisterNamespace(ModelUri); var registration = server.NamespaceMetadata.Set(Configuration(), Root);
        await server.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => server.NamespaceMetadata.Set(Configuration()));
        Assert.Throws<ObjectDisposedException>(() => server.NamespaceMetadata.Remove(ModelUri));
        Assert.That(registration.Metadata.NamespaceVersion, Is.EqualTo("human-v1"));
    }

    /// <summary>完整配置覆盖全部12属性，角色和静态范围使用彼此不同的可识别值。</summary>
    private static UaNamespaceMetadata Configuration() => new()
    {
        NamespaceUri = ModelUri,
        NamespaceVersion = "human-v1",
        NamespacePublicationDate = new(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc),
        IsNamespaceSubset = true,
        StaticNodeIdTypes = new[] { IdType.Numeric, IdType.String },
        StaticNumericNodeIdRange = new[] { "0:4294967295", "17", "200:300" },
        StaticStringNodeIdPattern = "^设备/.*$",
        DefaultRolePermissions = new[] { new RolePermissionType {
            RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = PermissionType.Read | PermissionType.Browse } },
        DefaultUserRolePermissions = Array.Empty<RolePermissionType>(),
        DefaultAccessRestrictions = 0,
        ConfigurationVersion = uint.MaxValue,
        ModelVersion = "1.2.3"
    };

    /// <summary>浏览实际模型中的属性，不根据实现内部字符串拼接猜测字段身份。</summary>
    internal static ReferenceDescription[] Fields(UaAddressSpace space, UaNodeId root) => space.Browse(new BrowseDescription
    {
        NodeId = root,
        ReferenceTypeId = UaNodeIds.HasProperty,
        BrowseDirection = BrowseDirection.Forward,
        ResultMask = UaBrowseResultMasks.All
    }).ToArray();
    /// <summary>字段通过实际标准BrowseName定位，防止测试与实现共享错误数字身份而假通过。</summary>
    internal static UaNode Field(UaAddressSpace space, UaNodeId root, string name)
    {
        var id = Fields(space, root).Single(item => item.BrowseName == new UaQualifiedName(0, name)).NodeId.NodeId;
        Assert.That(space.TryGetNode(id, out var node), Is.True); return node!;
    }
    /// <summary>真实节点读取必须返回Good及存在值，不把错误或空DataValue当作默认成功。</summary>
    private static UaVariant Read(UaAddressSpace space, UaNodeId id)
    {
        Assert.That(space.TryGetNode(id, out var node), Is.True); var value = node!.Read(UaAttributeIds.Value);
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(value.Value, Is.Not.Null); return value.Value!.Value;
    }
}
