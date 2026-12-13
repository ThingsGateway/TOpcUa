using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>代码构造的类型模型直接进入地址空间，验证标准定义、编码关系、原子失败及取消，不经过XML模型输入。</summary>
public sealed class DataTypeModelTests
{
    /// <summary>固定业务URI用于检验描述器与地址空间目录一致，不能默默改写会话索引。</summary>
    private const string NamespaceUri = "urn:test:code:model";

    /// <summary>类型、双编码与标量别名在同一事务出现，重复安装保持原实例和值，空安装不推进版本。</summary>
    [Test]
    public async Task TypesAndEncodingsArePublishedAsOneAddressSpaceTransaction()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(NamespaceUri);
        var counter = new UaTypeDescriptor(new("Counter", index), default, "Counter", UaTypeKind.ScalarAlias,
            enumStorage: UaBuiltInType.UInt64, namespaceUri: NamespaceUri);
        var packet = new UaTypeDescriptor(new("Packet", index), new("Packet.Binary", index), "Packet", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Counter", counter.DataTypeId) }, namespaceUri: NamespaceUri, xmlEncodingId: new("Packet.Xml", index));
        var before = space.ModelVersion; var change = UaDataTypeModel.Install(space, new[] { packet, counter });
        Assert.That(change.Version, Is.EqualTo(before + 1)); Assert.That(space.ModelVersion, Is.EqualTo(change.Version));
        Assert.That(space.TryGetNode(packet.DataTypeId, out var type), Is.True);
        var definition = (StructureDefinition)UaMessageEncoding.DecodeExtension((UaExtensionObject)type!.Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!)!;
        Assert.That(definition.BaseDataType, Is.EqualTo(UaNodeIds.Structure)); Assert.That(definition.DefaultEncodingId, Is.EqualTo(packet.BinaryEncodingId));
        Assert.That(definition.Fields, Has.Length.EqualTo(1)); Assert.That(definition.Fields![0].DataType, Is.EqualTo(counter.DataTypeId));
        var encodings = space.Browse(new()
        {
            NodeId = packet.DataTypeId,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasEncoding,
            ResultMask = UaBrowseResultMasks.All
        });
        Assert.That(encodings.Select(item => item.NodeId.NodeId), Is.EquivalentTo(new[] { packet.BinaryEncodingId, packet.XmlEncodingId }));
        Assert.That(encodings.Select(item => item.BrowseName.Name), Is.EquivalentTo(new[] { UaXmlNames.DefaultBinary, UaXmlNames.DefaultXml }));
        Assert.That(encodings.Select(item => item.TypeDefinition.NodeId), Is.All.EqualTo(UaNodeIds.DataTypeEncodingType));
        Assert.That(Assert.Throws<UaException>(() => UaDataTypeModel.Install(space, new[] { packet, counter }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.TryGetNode(packet.DataTypeId, out var original), Is.True); Assert.That(original, Is.SameAs(type));
        Assert.That(space.ModelVersion, Is.EqualTo(change.Version));
        Assert.That(UaDataTypeModel.Install(space, Array.Empty<UaTypeDescriptor>()).Version, Is.EqualTo(change.Version));
    }

    /// <summary>碰撞发生在后续编码对象时，前面的新类型也不发布；删除障碍后同一有效模型可完整安装。</summary>
    [Test]
    public async Task LateEncodingCollisionLeavesNoPartiallyInstalledTypes()
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(NamespaceUri);
        var descriptor = Structure(index); var obstacle = new UaNode(descriptor.BinaryEncodingId, NodeClass.Object, new(index, "Occupied"), default);
        space.AddNode(obstacle); var before = space.ModelVersion;
        Assert.That(Assert.Throws<UaException>(() => UaDataTypeModel.Install(space, new[] { descriptor }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.TryGetNode(descriptor.DataTypeId, out _), Is.False); Assert.That(space.ModelVersion, Is.EqualTo(before));
        Assert.That(space.TryGetNode(obstacle.NodeId, out var current), Is.True); Assert.That(current, Is.SameAs(obstacle));
        space.ApplyUpdate(new(removedNodes: new[] { obstacle.NodeId })); UaDataTypeModel.Install(space, new[] { descriptor });
        Assert.That(space.TryGetNode(descriptor.DataTypeId, out _), Is.True); Assert.That(space.TryGetNode(descriptor.BinaryEncodingId, out _), Is.True);
    }

    /// <summary>依赖和URI错误在图发布之前失败，取消途中枚举也不能消耗模型版本或隐藏已有业务节点。</summary>
    [TestCase("missing-dependency")]
    [TestCase("wrong-uri")]
    [TestCase("cancelled-enumeration")]
    public async Task InvalidOrCancelledModelsPreserveTheCurrentGraph(string fault)
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(NamespaceUri);
        var descriptor = fault switch
        {
            "missing-dependency" => new UaTypeDescriptor(new("Packet", index), new("Packet.Binary", index), "Packet", UaTypeKind.Structure,
                new[] { new UaFieldDescriptor("Missing", new("Absent", index)) }, namespaceUri: NamespaceUri),
            "wrong-uri" => new UaTypeDescriptor(new("Packet", index), new("Packet.Binary", index), "Packet", UaTypeKind.Structure, namespaceUri: "urn:test:wrong"),
            _ => Structure(index)
        };
        var before = space.ModelVersion; using var cancellation = new CancellationTokenSource();
        if (fault == "cancelled-enumeration")
            Assert.Throws<OperationCanceledException>(() => UaDataTypeModel.Install(space, Cancelled(descriptor, cancellation), cancellation.Token));
        else Assert.Throws<ArgumentException>(() => UaDataTypeModel.Install(space, new[] { descriptor }));
        Assert.That(space.TryGetNode(descriptor.DataTypeId, out _), Is.False); Assert.That(space.TryGetNode(descriptor.BinaryEncodingId, out _), Is.False);
        Assert.That(space.ModelVersion, Is.EqualTo(before)); Assert.That(space.TryGetNode(UaNodeIds.ObjectsFolder, out _), Is.True);
        UaDataTypeModel.Install(space, new[] { Structure(index) }); Assert.That(space.TryGetNode(descriptor.DataTypeId, out _), Is.True);
    }

    /// <summary>不能由现代定义完整表达的布局明确拒绝，禁止把宽枚举或可选子类型悄悄缩减成另一线格式。</summary>
    [TestCase("wide-enumeration")]
    [TestCase("optional-subtypes")]
    public async Task UnrepresentableModernDefinitionsAreRejectedBeforePublishing(string layout)
    {
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(NamespaceUri);
        var descriptor = layout == "wide-enumeration"
            ? new UaTypeDescriptor(new("Packet", index), default, "Packet", UaTypeKind.Enumeration, enumStorage: UaBuiltInType.Int64,
                enumMembers: new[] { new UaEnumMember("Maximum", long.MaxValue) }, namespaceUri: NamespaceUri)
            : new UaTypeDescriptor(new("Packet", index), new("Packet.Binary", index), "Packet", UaTypeKind.OptionalStructure,
                new[] { new UaFieldDescriptor("Child", UaNodeIds.Structure, IsOptional: true, AllowSubtypes: true) }, namespaceUri: NamespaceUri);
        var before = space.ModelVersion;
        Assert.That(Assert.Throws<UaException>(() => UaDataTypeModel.Install(space, new[] { descriptor }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(space.TryGetNode(descriptor.DataTypeId, out _), Is.False); Assert.That(space.ModelVersion, Is.EqualTo(before));
    }

    /// <summary>直接定义的枚举与两类OptionSet通过TCP独立发现，最高位及本地化成员元数据不被缩成普通Int32。</summary>
    [TestCase(UaTypeKind.Enumeration)]
    [TestCase(UaTypeKind.IntegerOptionSet)]
    [TestCase(UaTypeKind.OptionSet)]
    public async Task ModernEnumAndOptionSetDefinitionsAreDiscoveredWithExactStorage(UaTypeKind kind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var space = server.AddressSpace; var index = space.RegisterNamespace(NamespaceUri);
        var members = new[] { new UaEnumMember("Highest", kind == UaTypeKind.Enumeration ? int.MaxValue : sizeof(ulong) * 8 - 1,
            new("最高", "zh-CN"), new("Declared maximum", "en")) };
        var descriptor = new UaTypeDescriptor(new("Selection", index), kind == UaTypeKind.OptionSet ? new("Selection.Binary", index) : default,
            "Selection", kind, kind == UaTypeKind.OptionSet ? new[] { new UaFieldDescriptor("Value", UaNodeIds.ByteString),
                new UaFieldDescriptor("ValidBits", UaNodeIds.ByteString) } : null,
            enumStorage: kind == UaTypeKind.IntegerOptionSet ? UaBuiltInType.UInt64 : UaBuiltInType.Int32, enumMembers: members, namespaceUri: NamespaceUri);
        UaDataTypeModel.Install(space, new[] { descriptor });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client); var discovered = await loader.LoadAsync(descriptor.DataTypeId, timeout.Token);
        Assert.That(discovered.Kind, Is.EqualTo(kind)); Assert.That(discovered.EnumStorage, Is.EqualTo(descriptor.EnumStorage));
        Assert.That(discovered.EnumMembers, Is.EqualTo(members)); Assert.That(discovered.BinaryEncodingId, Is.EqualTo(descriptor.BinaryEncodingId));
        if (kind == UaTypeKind.OptionSet) Assert.That(discovered.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Value", "ValidBits" }));
    }

    /// <summary>先返回一个合法描述器再取消，迫使安装器在已准备输入时执行取消边界。</summary>
    private static IEnumerable<UaTypeDescriptor> Cancelled(UaTypeDescriptor descriptor, CancellationTokenSource cancellation)
    {
        yield return descriptor; cancellation.Cancel(); yield return descriptor;
    }

    /// <summary>无字段结构有独立编码身份，可在失败修复后重复用于真实安装。</summary>
    private static UaTypeDescriptor Structure(ushort index) => new(new("Packet", index), new("Packet.Binary", index), "Packet",
        UaTypeKind.Structure, namespaceUri: NamespaceUri);
}
