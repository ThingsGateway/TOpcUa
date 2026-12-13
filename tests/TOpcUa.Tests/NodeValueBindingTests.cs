using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Models;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>原始class与JSON直接构建和更新UA变量，验证独占正文、完整宽度、模型发现和失败原子性。</summary>
public sealed class NodeValueBindingTests
{
    /// <summary>业务变量与类型身份分开，不使用协议裸数字。</summary>
    private static readonly UaNodeId Variable = new("CurrentPacket", 2);

    /// <summary>已编译绑定从当前目录获得准确身份，直接安装类型不需要NodeSet或XML输入。</summary>
    private static NodeValueModel Model(UaServer server)
    {
        server.AddressSpace.RegisterNamespace("urn:test:unrelated"); server.AddressSpace.RegisterNamespace(BoundPacket.NamespaceUri);
        var model = new NodeValueModel(server.AddressSpace.TextEncodingContext.NamespaceUris);
        UaDataTypeModel.Install(server.AddressSpace, model.Descriptors);
        return model;
    }

    /// <summary>原始应用对象及所有可变子值在编码后可自由修改，初始化和后继更新始终保留各自快照。</summary>
    [Test]
    public async Task OriginalClassInitializesAndUpdatesAnOwnedStructuredVariable()
    {
        await using var server = new UaServer(); var model = Model(server); var binding = model.CreateBoundPacketClassBinding();
        var original = Packet(); var node = UaNode.CreateVariable(Variable, new(2, "Packet"), new("业务包"), original, binding);
        server.AddressSpace.AddNode(node);
        original.Samples![0] = 99; original.Reading!.Measurement = 99; original.Readings![0].Measurement = 99; original.Grid![0, 0] = 99;
        var before = model.DecodeBoundPacket(Body(node));
        Assert.That(before.Sequence, Is.EqualTo(ulong.MaxValue)); Assert.That(before.Samples, Is.EqualTo(new[] { 1.5, -2.5 }));
        Assert.That(before.Reading!.Value, Is.EqualTo(3.5)); Assert.That(before.Readings![0]!.Value, Is.EqualTo(4.5));
        Assert.That((double[])before.Grid!.Values, Is.EqualTo(new[] { 1.0, 2.0, 3.0, 4.0 }));
        Assert.That(before.Grid.Dimensions.ToArray(), Is.EqualTo(new[] { 2, 2 }));
        Assert.That(before.HasNote, Is.True); Assert.That(before.Note, Is.Null); Assert.That(before.HasCount, Is.False);
        var update = Packet(); update.Sequence = 7; update.Count = int.MinValue; update.HasNote = false; update.Samples = Array.Empty<double>();
        node.UpdateValue(update, binding); update.Sequence = 8;
        var after = model.DecodeBoundPacket(Body(node));
        Assert.That(after.Sequence, Is.EqualTo(7)); Assert.That(after.Samples, Is.Empty); Assert.That(after.HasCount, Is.True);
        Assert.That(after.Count, Is.EqualTo(int.MinValue)); Assert.That(after.HasNote, Is.False); Assert.That(before.Sequence, Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>JSON明确使用同一结构声明，完整整数、嵌套、数组、矩阵及存在的null在线值与class结果一致。</summary>
    [Test]
    public async Task JsonObjectUsesTheDeclaredStructureAndNeverBecomesAStringNode()
    {
        await using var server = new UaServer(); var model = Model(server); var registry = new UaComplexTypeRegistry(); registry.Register(model.Descriptors);
        var binding = UaJsonNodeValueBinding.Structure(registry, model.BoundPacketDataTypeId, server.AddressSpace.TextEncodingContext);
        var source = Json(); var node = UaNode.CreateVariable(Variable, new(2, "Packet"), default, (JsonNode?)source, binding);
        server.AddressSpace.AddNode(node); source["Sequence"] = 7; source["Samples"]![0] = 100;
        var before = model.DecodeBoundPacket(Body(node));
        Assert.That(node.DataType, Is.EqualTo(model.BoundPacketDataTypeId)); Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Type, Is.EqualTo(UaBuiltInType.ExtensionObject));
        Assert.That(before.Sequence, Is.EqualTo(ulong.MaxValue)); Assert.That(before.Samples, Is.EqualTo(new[] { 1.5, -2.5 }));
        Assert.That(before.HasNote, Is.True); Assert.That(before.Note, Is.Null); Assert.That(before.HasCount, Is.False);
        Assert.That(before.Reading!.Value, Is.EqualTo(3.5)); Assert.That(before.Readings![0]!.Value, Is.EqualTo(4.5));
        Assert.That((double[])before.Grid!.Values, Is.EqualTo(new[] { 1.0, 2.0, 3.0, 4.0 }));
        source["Count"] = int.MaxValue; source.Remove("Note"); node.UpdateValue((JsonNode?)source, binding);
        var next = model.DecodeBoundPacket(Body(node)); Assert.That(next.Sequence, Is.EqualTo(7)); Assert.That(next.Count, Is.EqualTo(int.MaxValue));
        Assert.That(next.HasNote, Is.False); Assert.That(next.HasCount, Is.True);
    }

    /// <summary>空、文本null、Int64边界和非法Union选择均按显式分支处理，未选中分支不会加入线正文。</summary>
    [Test]
    public async Task ClassAndJsonUnionsPreserveTheExplicitSelectedBranch()
    {
        await using var server = new UaServer(); var model = Model(server); var binding = model.CreateBoundChoiceClassBinding();
        var node = UaNode.CreateVariable(new("Choice", 2), new(2, "Choice"), default,
            new BoundChoice { Selection = 1, Text = null, Numbers = new[] { long.MaxValue } }, binding);
        var selected = model.DecodeBoundChoice(Body(node)); Assert.That(selected.Selection, Is.EqualTo(NodeValueModel.BoundChoiceSelection.Text));
        Assert.That(selected.Text, Is.Null); Assert.That(selected.Numbers, Is.Null);
        node.UpdateValue(new BoundChoice { Selection = 2, Numbers = new[] { long.MinValue, long.MaxValue } }, binding);
        Assert.That(model.DecodeBoundChoice(Body(node)).Numbers, Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue(new BoundChoice { Selection = 3 }, binding))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var registry = new UaComplexTypeRegistry(); registry.Register(model.Descriptors);
        var json = UaJsonNodeValueBinding.Structure(registry, model.BoundChoiceDataTypeId, server.AddressSpace.TextEncodingContext);
        node.UpdateValue((JsonNode?)new JsonObject(), json); Assert.That(model.DecodeBoundChoice(Body(node)).Selection, Is.EqualTo(NodeValueModel.BoundChoiceSelection.None));
        node.UpdateValue((JsonNode?)new JsonObject { ["Text"] = null }, json); Assert.That(model.DecodeBoundChoice(Body(node)).Selection, Is.EqualTo(NodeValueModel.BoundChoiceSelection.Text));
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue((JsonNode?)new JsonObject { ["Text"] = null, ["Numbers"] = new JsonArray() }, json))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
    }

    /// <summary>JSON错误字段、丢失必填、错误宽度和形状都在发布之前失败，原正文按实际字节保持且后继有效更新成功。</summary>
    [TestCase("unknown-field")]
    [TestCase("missing-required")]
    [TestCase("null-number")]
    [TestCase("overflow")]
    [TestCase("wrong-number")]
    [TestCase("wrong-array")]
    [TestCase("wrong-matrix")]
    [TestCase("wrong-nested")]
    public async Task InvalidJsonCannotPublishPartialOrDefaultValues(string fault)
    {
        await using var server = new UaServer(); var model = Model(server); var registry = new UaComplexTypeRegistry(); registry.Register(model.Descriptors);
        var binding = UaJsonNodeValueBinding.Structure(registry, model.BoundPacketDataTypeId, server.AddressSpace.TextEncodingContext);
        var node = UaNode.CreateVariable(Variable, new(2, "Packet"), default, (JsonNode?)Json(), binding); var before = Body(node).Body!.ToArray();
        var input = Json();
        switch (fault)
        {
            case "unknown-field": input["extra"] = 1; break;
            case "missing-required": input.Remove("Reading"); break;
            case "null-number": input["Sequence"] = null; break;
            case "overflow": input["Sequence"] = "18446744073709551616"; break;
            case "wrong-number": input["Sequence"] = 1.5; break;
            case "wrong-array": input["Samples"] = true; break;
            case "wrong-matrix": input["Grid"]!["Dimensions"]![0] = 3; break;
            default: input["Reading"] = "wrong"; break;
        }
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue((JsonNode?)input, binding))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Body(node).Body, Is.EqualTo(before)); node.UpdateValue((JsonNode?)Json(), binding);
        Assert.That(model.DecodeBoundPacket(Body(node)).Sequence, Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>编码超限、绑定错配或模型登记失效时，节点保留原值，随后仍可接受合法更新。</summary>
    [Test]
    public async Task BudgetsOldModelsAndMismatchedBindingsPreserveTheCurrentValue()
    {
        await using var server = new UaServer(); var model = Model(server); var binding = model.CreateBoundPacketClassBinding();
        var node = UaNode.CreateVariable(Variable, new(2, "Packet"), default, Packet(), binding); var before = Body(node).Body!.ToArray();
        var cycle = Packet(); cycle.Next = cycle; cycle.HasNext = true;
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue(cycle, binding, new(maxMessageLength: 4096, maxByteStringLength: 1024, maxDepth: 4)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue(Packet(), binding, new(maxMessageLength: 256, maxByteStringLength: 128, maxArrayLength: 1)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue(new BoundChoice(), model.CreateBoundChoiceClassBinding()))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var registry = new UaComplexTypeRegistry(); registry.Register(model.Descriptors);
        var json = UaJsonNodeValueBinding.Structure(registry, model.BoundPacketDataTypeId, server.AddressSpace.TextEncodingContext);
        registry.Clear();
        Assert.That(Assert.Throws<UaException>(() => node.UpdateValue((JsonNode?)Json(), json))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Body(node).Body, Is.EqualTo(before)); node.UpdateValue(Packet(), binding);
    }

    /// <summary>真正TCP客户端独立发现代码安装的模型，class和JSON后继值保留相同结构身份，客户端可按标准结构写回。</summary>
    [Test]
    public async Task DirectModelAndObjectUpdatesAreDiscoveredAndReadOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var model = Model(server);
        var node = UaNode.CreateVariable(Variable, new(2, "Packet"), new("Packet"), Packet(), model.CreateBoundPacketClassBinding(), writable: true);
        server.AddressSpace.AddNode(node); server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Variable);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client); var discovered = await loader.LoadAsync(model.BoundPacketDataTypeId, timeout.Token);
        Assert.That(discovered.Fields.Select(field => field.Name), Is.EqualTo(model.BoundPacket.Fields.Select(field => field.Name)));
        var before = await ReadAsync(client, timeout.Token); Assert.That(loader.Registry.Decode(before)!["Sequence"], Is.EqualTo(ulong.MaxValue));
        var json = Json(); json["Sequence"] = 42UL;
        var registry = new UaComplexTypeRegistry(); registry.Register(model.Descriptors);
        node.UpdateValue((JsonNode?)json, UaJsonNodeValueBinding.Structure(registry, model.BoundPacketDataTypeId, server.AddressSpace.TextEncodingContext));
        Assert.That(loader.Registry.Decode(await ReadAsync(client, timeout.Token))!["Sequence"], Is.EqualTo(42UL));
        var write = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = Variable, AttributeId = UaAttributeIds.Value,
            Value = new(new(UaBuiltInType.ExtensionObject, before)) } }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(loader.Registry.Decode(await ReadAsync(client, timeout.Token))!["Sequence"], Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>父class字段与派生字段的黄金正文独立确定，直接安装后在线发现仍保留父身份与继承前缀。</summary>
    [Test]
    public async Task InheritedClassesPreserveTheParentPrefixAndOnlineDefinition()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var model = Model(server);
        var value = new BoundInheritedCounter { Counter = ulong.MaxValue, Reading = int.MinValue };
        var node = UaNode.CreateVariable(new("Inherited", 2), new(2, "Inherited"), default, value, model.CreateBoundInheritedCounterClassBinding());
        server.AddressSpace.AddNode(node);
        Assert.That(Body(node).Body, Is.EqualTo(Convert.FromHexString("FFFFFFFFFFFFFFFF00000080")));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client); var descriptor = await loader.LoadAsync(model.BoundInheritedCounterDataTypeId, timeout.Token);
        Assert.That(descriptor.BaseDataTypeId, Is.EqualTo(model.BoundCounterDataTypeId));
        Assert.That(descriptor.InheritedFieldCount, Is.EqualTo(1)); Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Counter", "Reading" }));
        var decoded = model.DecodeBoundInheritedCounter(Body(node));
        Assert.That(decoded.Counter, Is.EqualTo(ulong.MaxValue)); Assert.That(decoded.Reading, Is.EqualTo(int.MinValue));
    }

    /// <summary>转换在外部等待时原节点可退役，但迟到结果不能写入退役实例，也不能影响同编号后继节点。</summary>
    [Test]
    public async Task ACompletedConversionCannotPublishIntoARetiredNode()
    {
        await using var server = new UaServer(); var model = Model(server); var generated = model.CreateBoundPacketClassBinding();
        var original = UaNode.CreateVariable(Variable, new(2, "Packet"), default, Packet(), generated); server.AddressSpace.AddNode(original);
        using var converted = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var delayed = new UaNodeValueBinding<BoundPacket>(model.BoundPacketDataTypeId, (value, limits) =>
        {
            var encoded = generated.Encode(value, limits); converted.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The bound update was not released.");
            return encoded;
        });
        var next = Packet(); next.Sequence = 7;
        var update = Task.Run(() => Assert.Throws<UaException>(() => original.UpdateValue(next, delayed)));
        try
        {
            Assert.That(converted.Wait(TimeSpan.FromSeconds(10)), Is.True);
            var replacement = UaNode.CreateVariable(Variable, new(2, "Replacement"), default, Packet(), generated);
            server.AddressSpace.ApplyUpdate(new(new[] { replacement }, new[] { Variable }));
            release.Set(); Assert.That((await update)!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
            Assert.That(model.DecodeBoundPacket(Body(replacement)).Sequence, Is.EqualTo(ulong.MaxValue));
            replacement.UpdateValue(next, generated); Assert.That(model.DecodeBoundPacket(Body(replacement)).Sequence, Is.EqualTo(7));
        }
        finally { release.Set(); await update; }
    }

    /// <summary>代表输入覆盖嵌套、矩阵、可选和数值上界，源对象与协议Value为不同真实类型。</summary>
    private static BoundPacket Packet() => new()
    {
        Sequence = ulong.MaxValue,
        Samples = new[] { 1.5, -2.5 },
        HasNote = true,
        Reading = new() { Measurement = 3.5 },
        Readings = new[] { new BoundReading { Measurement = 4.5 } },
        Grid = new double[,] { { 1, 2 }, { 3, 4 } }
    };

    /// <summary>JSON整数保留实际完整UInt64，矩阵与嵌套对象使用明确声明的字段。</summary>
    private static JsonObject Json() => new()
    {
        ["Sequence"] = ulong.MaxValue,
        ["Samples"] = new JsonArray(1.5, -2.5),
        ["Note"] = null,
        ["Reading"] = new JsonObject { ["Value"] = 3.5 },
        ["Readings"] = new JsonArray(new JsonObject { ["Value"] = 4.5 }),
        ["Grid"] = new JsonObject { ["Array"] = new JsonArray(1.0, 2.0, 3.0, 4.0), ["Dimensions"] = new JsonArray(2, 2) }
    };

    /// <summary>本地读取也核对实际UA类型和品质，不能以ToString比较掩盖String降级。</summary>
    private static UaExtensionObject Body(UaNode node)
    {
        var read = node.Read(UaAttributeIds.Value); Assert.That(read.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Value!.Value.Type, Is.EqualTo(UaBuiltInType.ExtensionObject)); return (UaExtensionObject)read.Value.Value.Value!;
    }

    /// <summary>线上单值读取必须有准确数量和Good品质，返回完整扩展编码供独立发现器解码。</summary>
    private static async Task<UaExtensionObject> ReadAsync(UaClient client, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = Variable, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        Assert.That(response.Results, Has.Length.EqualTo(1)); Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return (UaExtensionObject)response.Results[0].Value!.Value.Value!;
    }
}
