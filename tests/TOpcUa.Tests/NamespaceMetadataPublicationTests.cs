using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>自动目录通过真实地址空间和TCP验证版本来源、单批原子性及导入对象所有权。</summary>
public sealed class NamespaceMetadataPublicationTests
{
    /// <summary>代码模型与交换模型彼此独立，未知代码模型不能被伪造为NodeSet版本。</summary>
    private const string CodeUri = "urn:metadata:code", ModelUri = "urn:metadata:exchange";

    /// <summary>监听成功后的首个会话能发现全部URI，软件版本和交换模型版本分别来自实际来源。</summary>
    [Test]
    public async Task StartupPublishesApplicationCodeAndNodeSetNamespacesBeforeTheFirstSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer("urn:metadata:application")
        {
            Information = new()
            {
                SoftwareVersion = "9.8.7",
                BuildDate = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc)
            }
        };
        server.AddressSpace.RegisterNamespace(CodeUri);
        server.AddressSpace.InstallNodeSets(new[] { Model("2.4.6") });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var metadata = new UaNamespaceMetadataClient(client);
        var application = await metadata.ReadAsync(await metadata.FindAsync(server.ApplicationUri, timeout.Token), timeout.Token);
        Assert.That(application.NamespaceVersion, Is.EqualTo("9.8.7"));
        Assert.That(application.NamespacePublicationDate, Is.EqualTo(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc)));
        var code = await metadata.ReadAsync(await metadata.FindAsync(CodeUri, timeout.Token), timeout.Token);
        Assert.That(code.NamespaceVersion, Is.Empty); Assert.That(code.NamespacePublicationDate, Is.EqualTo(DateTime.MinValue));
        var model = await metadata.ReadAsync(await metadata.FindAsync(ModelUri, timeout.Token), timeout.Token);
        Assert.That(model.NamespaceVersion, Is.EqualTo("2.4.6"));
        Assert.That(model.NamespacePublicationDate, Is.EqualTo(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.That(model.IsNamespaceSubset, Is.True); Assert.That(code.IsNamespaceSubset, Is.True);
        Assert.That(Directory(server.AddressSpace), Has.Length.EqualTo(4));
    }

    /// <summary>同步只发布一个图事务，值刷新保留原实例且不伪造图版本，显式配置停止自动跟随。</summary>
    [Test]
    public async Task RepeatedSynchronizationKeepsNodesAndExplicitConfigurationStopsAutomaticRefresh()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        space.InstallNodeSets(new[] { Model("first") }); var before = space.ModelVersion;
        server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(space.ModelVersion, Is.EqualTo(before + 1));
        Assert.That(server.NamespaceMetadata.TryGet(ModelUri, out var registration), Is.True);
        var field = NamespaceMetadataTests.Field(space, registration!.NodeId, "NamespaceVersion");
        server.NamespaceMetadata.PublishRegisteredNamespaces(); Assert.That(space.ModelVersion, Is.EqualTo(before + 1));
        space.InstallNodeSets(new[] { Model("second") }); var updated = space.ModelVersion;
        server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(space.ModelVersion, Is.EqualTo(updated));
        Assert.That(NamespaceMetadataTests.Field(space, registration.NodeId, "NamespaceVersion"), Is.SameAs(field));
        Assert.That(field.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("second"));
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, NamespaceVersion = "host", IsNamespaceSubset = false });
        space.InstallNodeSets(new[] { Model("third") }); server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(registration.Metadata.NamespaceVersion, Is.EqualTo("host")); Assert.That(registration.Metadata.IsNamespaceSubset, Is.False);
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.True); server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(server.NamespaceMetadata.TryGet(ModelUri, out var automatic), Is.True);
        space.RemoveNodeSets(new[] { ModelUri }); server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(automatic!.Metadata.NamespaceVersion, Is.Empty); Assert.That(automatic.Metadata.NamespacePublicationDate, Is.EqualTo(DateTime.MinValue));
        Assert.That(automatic.Metadata.IsNamespaceSubset, Is.True);
    }

    /// <summary>最后一个URI的节点碰撞不能泄漏先前URI的对象或目录项，修复碰撞后同一目录可以恢复。</summary>
    [Test]
    public async Task ACollisionInTheLastNamespaceRollsBackTheWholeBatchAndCanRecover()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        space.RegisterNamespace(CodeUri); space.RegisterNamespace(ModelUri);
        var collision = new UaNode(new("Namespaces/" + ModelUri, 1), NodeClass.Object, new(1, "External"), default);
        space.AddNode(collision); var before = space.ModelVersion;
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.ModelVersion, Is.EqualTo(before)); Assert.That(Directory(space), Has.Length.EqualTo(1));
        Assert.That(server.NamespaceMetadata.TryGet(server.ApplicationUri, out _), Is.False);
        Assert.That(server.NamespaceMetadata.TryGet(CodeUri, out _), Is.False);
        Assert.That(space.TryGetNode(collision.NodeId, out var retained), Is.True); Assert.That(retained, Is.SameAs(collision));
        space.ApplyUpdate(new(removedNodes: new[] { collision.NodeId })); server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(Directory(space), Has.Length.EqualTo(4)); Assert.That(server.NamespaceMetadata.TryGet(CodeUri, out _), Is.True);
    }

    /// <summary>配额、取消、非法URI及停止均在整批发布前拒绝，不把已验证的前半部分暴露给客户端。</summary>
    [TestCase("capacity")]
    [TestCase("cancelled")]
    [TestCase("invalid-uri")]
    [TestCase("stopped")]
    public async Task RejectedPublicationDoesNotExposePartialMetadata(string fault)
    {
        await using var server = new UaServer { MaximumNamespaceMetadata = fault == "capacity" ? 2 : 1024 };
        var space = server.AddressSpace; space.RegisterNamespace(CodeUri);
        if (fault == "invalid-uri") space.RegisterNamespace("relative-namespace");
        using var cancellation = new CancellationTokenSource(); if (fault == "cancelled") cancellation.Cancel();
        if (fault == "stopped") await server.DisposeAsync();
        var before = space.ModelVersion;
        if (fault == "capacity") Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces())!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        else if (fault == "cancelled") Assert.Throws<OperationCanceledException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces(cancellation.Token));
        else if (fault == "invalid-uri") Assert.Throws<ArgumentException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces());
        else Assert.Throws<ObjectDisposedException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces());
        Assert.That(space.ModelVersion, Is.EqualTo(before)); Assert.That(Directory(space), Has.Length.EqualTo(1));
        Assert.That(server.NamespaceMetadata.TryGet(CodeUri, out _), Is.False);
    }

    /// <summary>外部导入的同URI描述保留真实节点和值，目录只补齐缺失URI，不取得导入对象的删除权。</summary>
    [Test]
    public async Task ImportedNamespaceDescriptionsArePreservedWithoutDuplicateOwnership()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; space.RegisterNamespace(ModelUri);
        var root = Imported(space, "Imported", ModelUri); server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(Directory(space), Has.Length.EqualTo(3)); Assert.That(server.NamespaceMetadata.TryGet(ModelUri, out _), Is.False);
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.False);
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.TryGetNode(root.NodeId, out var current), Is.True); Assert.That(current, Is.SameAs(root));
        Assert.That(NamespaceMetadataTests.Field(space, root.NodeId, "NamespaceVersion").Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo("imported-version"));
    }

    /// <summary>重复描述、重复URI字段和无效字段不能隐藏在导入对象中导致自动索引任意选中一个身份。</summary>
    [TestCase("duplicate-object")]
    [TestCase("duplicate-field")]
    [TestCase("invalid-field")]
    public async Task AmbiguousImportedDescriptionsRejectPublicationAndKeepOriginalNodes(string fault)
    {
        await using var server = new UaServer(); var space = server.AddressSpace; space.RegisterNamespace(ModelUri);
        var root = Imported(space, "First", ModelUri);
        if (fault == "duplicate-object") Imported(space, "Second", ModelUri);
        else if (fault == "duplicate-field")
        {
            var duplicate = new UaNode(new("DuplicateUri", 1), NodeClass.Variable, new(0, "NamespaceUri"), default, UaNodeIds.String, new(new(UaBuiltInType.String, ModelUri)));
            space.AddNode(duplicate); space.AddReference(root.NodeId, UaNodeIds.HasProperty, duplicate.NodeId);
        }
        else NamespaceMetadataTests.Field(space, root.NodeId, "NamespaceUri").UpdateValue(new(UaVariant.FromInt32(7)));
        var before = space.ModelVersion;
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces())!.StatusCode,
            Is.EqualTo(fault == "invalid-field" ? UaStatusCodes.BadTypeMismatch : UaStatusCodes.BadNodeIdExists));
        Assert.That(space.ModelVersion, Is.EqualTo(before)); Assert.That(server.NamespaceMetadata.TryGet(server.ApplicationUri, out _), Is.False);
        Assert.That(space.TryGetNode(root.NodeId, out var current), Is.True); Assert.That(current, Is.SameAs(root));
    }

    /// <summary>未监听的运行时登记可显式同步，自动项的原字段被替代后整批失败且不吞掉替代对象。</summary>
    [Test]
    public async Task RuntimeSynchronizationRejectsReplacedOwnedFieldsAndLeavesLaterNamespacesUnpublished()
    {
        await using var server = new UaServer(); var space = server.AddressSpace;
        space.RegisterNamespace(CodeUri); server.NamespaceMetadata.PublishRegisteredNamespaces();
        Assert.That(server.NamespaceMetadata.TryGet(CodeUri, out var registration), Is.True);
        var field = NamespaceMetadataTests.Field(space, registration!.NodeId, "NamespaceVersion");
        var replacement = new UaNode(field.NodeId, NodeClass.Variable, field.BrowseName, default, UaNodeIds.String, new(new(UaBuiltInType.String, "external")));
        space.ApplyUpdate(new(new[] { replacement }, new[] { field.NodeId })); space.RegisterNamespace(ModelUri);
        var before = space.ModelVersion;
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.ModelVersion, Is.EqualTo(before)); Assert.That(server.NamespaceMetadata.TryGet(ModelUri, out _), Is.False);
        Assert.That(space.TryGetNode(field.NodeId, out var retained), Is.True); Assert.That(retained, Is.SameAs(replacement));
    }

    /// <summary>真实动态URI读取期间发生取消或另一模型事务时，整批拒绝陈旧准备结果，后继同步仍能正常完成。</summary>
    [TestCase("cancelled")]
    [TestCase("model-changed")]
    public async Task ChangesDuringImportedUriReadCannotPublishAnOutdatedBatch(string fault)
    {
        await using var server = new UaServer(); var space = server.AddressSpace; space.RegisterNamespace(ModelUri);
        var root = Imported(space, "Imported", ModelUri); var uri = NamespaceMetadataTests.Field(space, root.NodeId, "NamespaceUri");
        using var cancellation = new CancellationTokenSource(); var change = true;
        var dynamic = new UaNode(uri.NodeId, NodeClass.Variable, uri.BrowseName, default, UaNodeIds.String, options: new()
        {
            ValueReader = () =>
        {
            if (change)
            {
                change = false;
                if (fault == "cancelled") cancellation.Cancel();
                else space.ApplyUpdate(new(addedNodes: new[] { new UaNode(new("Concurrent", 1), NodeClass.Object, new(1, "Concurrent"), default) }));
            }
            return new(new(UaBuiltInType.String, ModelUri));
        }
        });
        space.ApplyUpdate(new(new[] { dynamic }, new[] { uri.NodeId }, new[] { new UaModelReference(root.NodeId, UaNodeIds.HasProperty, dynamic.NodeId) }));
        if (fault == "cancelled") Assert.Throws<OperationCanceledException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces(cancellation.Token));
        else Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.PublishRegisteredNamespaces())!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(server.NamespaceMetadata.TryGet(server.ApplicationUri, out _), Is.False);
        server.NamespaceMetadata.PublishRegisteredNamespaces(); Assert.That(server.NamespaceMetadata.TryGet(server.ApplicationUri, out _), Is.True);
        Assert.That(space.TryGetNode(root.NodeId, out var retained), Is.True); Assert.That(retained, Is.SameAs(root));
    }

    /// <summary>交换文档只提供模型版本与一个业务节点，自动发布不能要求文档自行携带元数据对象。</summary>
    private static UaNodeSet Model(string version) => UaNodeSet.Parse(Encoding.UTF8.GetBytes($"""
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
          <NamespaceUris><Uri>{ModelUri}</Uri></NamespaceUris>
          <Models><Model ModelUri="{ModelUri}" Version="{version}" PublicationDate="2026-12-01T00:00:00Z" /></Models>
          <UAObject NodeId="ns=1;s=Business" BrowseName="1:Business" />
        </UANodeSet>
        """));

    /// <summary>外部拥有的标准对象使用任意身份，字段保持标准BrowseName，值与自动项明显不同。</summary>
    internal static UaNode Imported(UaAddressSpace space, string name, string uri)
    {
        var root = new UaNode(new(name, 1), NodeClass.Object, new(1, name), default, typeDefinition: UaNodeIds.NamespaceMetadataType);
        space.AddNode(root); space.AddReference(UaNodeIds.ServerNamespaces, UaNodeIds.HasComponent, root.NodeId);
        var snapshot = new UaNamespaceMetadataSnapshot(new() { NamespaceUri = uri, NamespaceVersion = "imported-version", IsNamespaceSubset = false });
        foreach (var field in UaNamespaceMetadataLayout.Fields.Where(static field => !field.Optional))
        {
            var node = new UaNode(new(name + "/" + field.Name, 1), NodeClass.Variable, new(0, field.Name), default,
                field.DataType, new(UaNamespaceMetadataLayout.Read(snapshot, field.Name)), valueRank: field.Rank, typeDefinition: UaNodeIds.PropertyType);
            space.AddNode(node); space.AddReference(root.NodeId, UaNodeIds.HasProperty, node.NodeId);
        }
        return root;
    }

    /// <summary>目录的对象级实际结果用于核对原子发布，不以内部注册数量替代可见图。</summary>
    private static ReferenceDescription[] Directory(UaAddressSpace space) => space.Browse(new()
    {
        NodeId = UaNodeIds.ServerNamespaces,
        ReferenceTypeId = UaNodeIds.HasComponent,
        BrowseDirection = BrowseDirection.Forward,
        NodeClassMask = (uint)NodeClass.Object,
        ResultMask = UaBrowseResultMasks.All
    });
}
