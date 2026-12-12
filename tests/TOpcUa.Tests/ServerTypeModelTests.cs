using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>跨会话导入模型后，以原生结构和物化 JSON 验证同一份准确协议类型。</summary>
public sealed class ServerTypeModelTests
{
    /// <summary>源模型 URI，目标命名空间索引由服务器分配。</summary>
    private const string ModelUri = "urn:test:forwarded-model";

    /// <summary>物化值和 JSON 正文遵守相同的基础类型声明，保留六十四位整数、数组及抽象数值身份。</summary>
    [Test]
    public void MaterializedValuesPreserveDeclaredBuiltInTypes()
    {
        var context = new UaTextEncodingContext(new[] { UaNamespaceMetadataManager.StandardNamespaceUri });
        var cases = new (object Value, uint Type, string Json)[]
        {
            (true, 1, "true"), (-17, 6, "-17"), (ulong.MaxValue, 9, "18446744073709551615"),
            (new[] { long.MinValue, long.MaxValue }, 8, "[-9223372036854775808,9223372036854775807]"),
            (new[] { ulong.MaxValue }, 9, "[18446744073709551615]"),
            (long.MaxValue, 8, "9223372036854775807"),
            (new[] { 0L, -1L, long.MinValue, long.MaxValue }, 8, "[0,-1,-9223372036854775808,9223372036854775807]"),
            (new[] { 0UL, 1UL, ulong.MaxValue }, 9, "[0,1,18446744073709551615]"),
            (new object[] { long.MinValue, -17L, long.MaxValue }, 8, "[-9223372036854775808,-17,9223372036854775807]"),
            (new[] { -17, 0, 17 }, 8, "[-17,0,17]"),
            (Array.Empty<int>(), 6, "[]"), (new[] { 1.25, 2.5 }, 11, "[1.25,2.5]")
        };
        foreach (var item in cases)
        {
            var expected = UaJsonValue.FromJson(System.Text.Json.JsonElement.Parse(item.Json), new(item.Type), context);
            var actual = UaJsonValue.FromJsonValue(item.Value, new(item.Type), context);
            Assert.That(actual.Type, Is.EqualTo(expected.Type));
            Assert.That(UaValueOperations.ContentEquals(actual, expected), Is.True, item.Json);
        }
        var described = new Dictionary<string, object?> { ["UaType"] = 9, ["Value"] = "18446744073709551615" };
        Assert.That(UaJsonValue.FromJsonValue(described, new(28), context).GetUInt64(), Is.EqualTo(ulong.MaxValue));
        described["UaType"] = 11;
        described["Value"] = 1.25;
        Assert.That(Assert.Throws<UaException>(() => UaJsonValue.FromJsonValue(described, new(28), context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>模型中的合法字段名不会被矩阵包装识别覆盖，文本和物化字典均保持标量结构。</summary>
    [Test]
    public async Task StructureFieldsNamedArrayAndDimensionsRemainScalar()
    {
        await using var server = new UaServer();
        var descriptor = new UaTypeDescriptor(new("ArrayFields", 1), new("ArrayFields.Binary", 1), "ArrayFields", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Array", UaNodeIds.Double, IsArray: true),
                new UaFieldDescriptor("Dimensions", UaNodeIds.UInt32, IsArray: true) }, namespaceUri: ModelUri);
        var imported = new UaServerTypeModel(server.AddressSpace);
        var type = imported.Import(new(descriptor.DataTypeId, new[] { UaNamespaceMetadataManager.StandardNamespaceUri, ModelUri }, new[] { descriptor }));
        var values = new Dictionary<string, object?> { ["Array"] = new[] { 1.25, 2.5 }, ["Dimensions"] = new uint[] { 2, 3 } };
        var json = System.Text.Json.JsonElement.Parse("{\"Array\":[1.25,2.5],\"Dimensions\":[2,3]}");
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { imported.GetDescriptor(type)! });
        var scalar = UaJsonValue.FromJson(json, type, imported.TextContext, UaValueRanks.Scalar);
        values["UaTypeId"] = imported.TextContext.FormatNodeId(type);
        var encoded = new[] { scalar, UaJsonValue.FromJsonValue(values, type, imported.TextContext),
            UaJsonValue.FromJsonValue(values, type, imported.TextContext, UaValueRanks.Scalar) };
        foreach (var value in encoded)
        {
            Assert.That(value.IsArray, Is.False);
            var decoded = registry.Decode((UaExtensionObject)value.Value!);
            Assert.That(decoded!["Array"], Is.EqualTo(new[] { 1.25, 2.5 }));
            Assert.That(decoded["Dimensions"], Is.EqualTo(new uint[] { 2, 3 }));
        }
        values.Remove("UaTypeId");
        var bare = UaJsonValue.FromJsonValue(values, type, imported.TextContext, UaValueRanks.Scalar);
        Assert.That(bare.IsArray, Is.False);
        Assert.That(registry.Decode((UaExtensionObject)bare.Value!)!["Array"], Is.EqualTo(new[] { 1.25, 2.5 }));
        var matrix = new Dictionary<string, object?> { ["Array"] = new object[] { values, values }, ["Dimensions"] = new[] { 1, 2 } };
        var matrixValue = UaJsonValue.FromJsonValue(matrix, type, imported.TextContext, 2);
        Assert.That(matrixValue.IsArray, Is.True);
        Assert.That(matrixValue.Dimensions, Is.EqualTo(new[] { 1, 2 }));
        Assert.That(((UaExtensionObject[])matrixValue.Value!).Length, Is.EqualTo(2));
    }

    /// <summary>物化字典不能通过单维包装绕过 JSON 矩阵的至少二维约束。</summary>
    [Test]
    public void MaterializedMatrixRejectsSingleDimension()
    {
        var context = new UaTextEncodingContext(new[] { UaNamespaceMetadataManager.StandardNamespaceUri });
        var value = new Dictionary<string, object?> { ["Array"] = new[] { 1.25, 2.5 }, ["Dimensions"] = new[] { 2 } };
        Assert.That(Assert.Throws<UaException>(() => UaJsonValue.FromJsonValue(value, UaNodeIds.Double, context))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>字段类型、UInt64 极值和 NodeId 在不同命名空间表之间保持一致，客户端仍能按结构读写。</summary>
    [Test]
    public async Task ImportedModelSupportsNativeStructureAndDictionaryValuesOverTcp()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new UaServer();
        server.AddressSpace.RegisterNamespace("urn:test:destination");
        var leaf = new UaTypeDescriptor(new("Leaf", 1), new("Leaf.Binary", 1), "Leaf", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Serial", UaNodeIds.UInt64), new UaFieldDescriptor("Link", UaNodeIds.NodeId) }, namespaceUri: ModelUri);
        var packet = new UaTypeDescriptor(new("Packet", 1), new("Packet.Binary", 1), "Packet", UaTypeKind.OptionalStructure,
            new[] { new UaFieldDescriptor("Child", leaf.DataTypeId), new UaFieldDescriptor("Samples", UaNodeIds.Double, IsArray: true),
                new UaFieldDescriptor("Note", UaNodeIds.String, IsOptional: true) }, namespaceUri: ModelUri);
        var model = new UaComplexTypeSnapshot(packet.DataTypeId, new[] { UaNamespaceMetadataManager.StandardNamespaceUri, ModelUri }, new[] { leaf, packet });
        var imported = new UaServerTypeModel(server.AddressSpace);
        var type = imported.Import(model, budget.Token);
        Assert.That(type.NamespaceIndex, Is.Not.EqualTo(packet.DataTypeId.NamespaceIndex));
        var fields = new Dictionary<string, object?>
        {
            ["Child"] = new Dictionary<string, object?> { ["Serial"] = "18446744073709551615", ["Link"] = "nsu=" + ModelUri + ";s=Machine" },
            ["Samples"] = new object[] { 1.25, 2.5 }
        };
        var value = UaJsonValue.FromJsonValue(fields, type, imported.TextContext, imported.GetDescriptor(type));
        var nodeId = new UaNodeId("Value", type.NamespaceIndex);
        var node = new UaNode(nodeId, NodeClass.Variable, new(type.NamespaceIndex, "Value"), new("Value"), type, new(value), writable: true);
        server.AddressSpace.AddNode(node);
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, nodeId);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, budget.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, budget.Token);
        await client.OpenSessionAsync(budget.Token);
        using var loader = new UaComplexTypeLoader(client);
        var discovered = await loader.LoadAsync(type, budget.Token);
        Assert.That(discovered.Kind, Is.EqualTo(UaTypeKind.OptionalStructure));
        Assert.That(discovered.Fields[2].IsOptional, Is.True);
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
        }, budget.Token);
        var decoded = loader.Registry.Decode((UaExtensionObject)response.Results![0].Value!.Value.Value!);
        var child = (UaStructureValue)decoded!["Child"]!;
        Assert.That(child["Serial"], Is.EqualTo(ulong.MaxValue));
        Assert.That(child["Link"], Is.EqualTo(new UaNodeId("Machine", type.NamespaceIndex)));
        Assert.That(decoded["Samples"], Is.EqualTo(new[] { 1.25, 2.5 }));
        child["Serial"] = 42UL;
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = nodeId, AttributeId = UaAttributeIds.Value,
                Value = new(new(UaBuiltInType.ExtensionObject, loader.Registry.Encode(decoded))) } }
        }, budget.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var current = UaJsonValue.ToJson(node.Read(UaAttributeIds.Value), imported.TextContext, type);
        Assert.That(current.GetProperty("Child").GetProperty("Serial").GetString(), Is.EqualTo("42"));
        Assert.That(current.TryGetProperty("Note", out _), Is.False);
        var empty = UaJsonValue.FromJsonValue(Array.Empty<object>(), type, imported.TextContext);
        Assert.That(empty.IsArray, Is.True);
        Assert.That((UaExtensionObject[])empty.Value!, Is.Empty);
    }

    /// <summary>重复导入复用节点且不重复分配映射；新增依赖不冲突，失败导入保留已发布值及旧编码上下文。</summary>
    [Test]
    public async Task IncrementalImportReusesDefinitionsAndRejectsConflicts()
    {
        await using var server = new UaServer();
        var leaf = new UaTypeDescriptor(new("Leaf", 1), new("Leaf.Binary", 1), "Leaf", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Value", UaNodeIds.Int32) }, namespaceUri: ModelUri);
        var namespaces = new[] { UaNamespaceMetadataManager.StandardNamespaceUri, ModelUri };
        var model = new UaComplexTypeSnapshot(leaf.DataTypeId, namespaces, new[] { leaf });
        var imported = new UaServerTypeModel(server.AddressSpace);
        var type = imported.Import(model);
        var context = imported.TextContext;
        var initial = UaJsonValue.FromJsonValue(new Dictionary<string, object?> { ["Value"] = 17 }, type, context);
        var version = server.AddressSpace.ModelVersion;
        Assert.That(imported.Import(model), Is.EqualTo(type));
        Assert.That(imported.Import(new(leaf.DataTypeId, namespaces, new[] { leaf })), Is.EqualTo(type));
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        for (var index = 0; index < 256; index++) imported.Import(model);
        var allocationStart = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 1024; index++) imported.Import(model);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
        Assert.That(allocated, Is.LessThanOrEqualTo(1024), "Cached imports must not allocate a mapping closure per call.");
        var packet = new UaTypeDescriptor(new("Packet", 1), new("Packet.Binary", 1), "Packet", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Child", leaf.DataTypeId) }, namespaceUri: ModelUri);
        imported.Import(new(packet.DataTypeId, namespaces, new[] { leaf, packet }));
        Assert.That(UaJsonValue.ToJson(new(initial), context, type).GetProperty("Value").GetInt32(), Is.EqualTo(17));
        var changed = new UaTypeDescriptor(leaf.DataTypeId, leaf.BinaryEncodingId, leaf.Name, leaf.Kind,
            new[] { new UaFieldDescriptor("Value", UaNodeIds.Double) }, namespaceUri: ModelUri);
        var before = server.AddressSpace.ModelVersion;
        Assert.That(Assert.Throws<UaException>(() => imported.Import(new(changed.DataTypeId, namespaces, new[] { changed })))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(before));
        Assert.That(UaJsonValue.ToJson(new(initial), imported.TextContext, type).GetProperty("Value").GetInt32(), Is.EqualTo(17));
    }
}
