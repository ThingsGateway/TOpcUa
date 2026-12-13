using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Models;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实 Foundation TCP 发现两种位集合定义，验证分页编码选择和业务读改写。
/// </summary>
public sealed class OptionSetTransportTests
{
    /// <summary>
    /// 业务生成输入的稳定 URI，与服务器发布的 namespace 一致。
    /// </summary>
    private const string ModelUri = "urn:test:generated:options";

    /// <summary>
    /// 当前测试自有的变量，写入结果必须由另一次网络读取证明。
    /// </summary>
    private static readonly UaNodeId ValueId = new("Options.Value", 1);

    /// <summary>
    /// 现代 EnumDefinition 与旧版 OptionSetValues 都应还原四种整数存储及结构，并保留真实未知位。
    /// </summary>
    [TestCase(true, TestName = "OptionSetTransport_EnumDefinitionReadModifyWrite")]
    [TestCase(false, TestName = "OptionSetTransport_OptionSetValuesReadModifyWrite")]
    public async Task DiscoveredOptionSetsSupportPagedReadModifyWrite(bool modern)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(ModelUri);
        var model = new OptionSetsModel(new[] { UaBinarySchema.UaNamespaceUri, ModelUri });
        Install(server, model, modern);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var pages = 0;
        var reads = 0;
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            switch (request)
            {
                case ReadRequest read:
                    reads++;
                    return await client.ReadAsync(read, token);
                case BrowseRequest browse:
                    browse.RequestedMaxReferencesPerNode = 1;
                    return await client.BrowseAsync(browse, token);
                case BrowseNextRequest next:
                    pages++;
                    return await client.BrowseNextAsync(next, token);
                default:
                    throw new InvalidOperationException("Unexpected OptionSet discovery request.");
            }
        });
        using var loader = new UaComplexTypeLoader(transport);
        var root = await loader.LoadAsync(model.PacketDataTypeId, timeout.Token);
        Assert.That(root.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Byte", "Short", "Word", "Long", "Longs", "Extended", "Sets" }));
        Assert.That(pages, Is.GreaterThan(0));
        foreach (var expected in model.Descriptors)
        {
            Assert.That(loader.Registry.TryGet(expected.DataTypeId, out var actual), Is.True);
            Assert.That(actual!.Kind, Is.EqualTo(expected.Kind));
            Assert.That(actual.EnumStorage, Is.EqualTo(expected.EnumStorage));
            Assert.That(actual.EnumMembers.Select(member => member.Value), Is.EqualTo(expected.EnumMembers.Select(member => member.Value)));
        }
        var beforeCache = reads;
        Assert.That(await loader.LoadAsync(root.DataTypeId, timeout.Token), Is.SameAs(root));
        Assert.That(reads, Is.EqualTo(beforeCache));
        var original = await ReadAsync(client, timeout.Token);
        var value = loader.Registry.Decode(original)!;
        Assert.That(value["Long"], Is.EqualTo((1UL << 63) | 2));
        Assert.That(((UaStructureValue)value["Extended"]!)["Value"], Is.EqualTo(new byte[] { 128 }));
        value["Long"] = ulong.MaxValue;
        ((UaStructureValue)value["Extended"]!)["ValidBits"] = new byte[] { 1, 0 };
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, loader.Registry.Encode(value))) } }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var stored = model.DecodePacket(await ReadAsync(client, timeout.Token));
        Assert.That((ulong)stored.Long, Is.EqualTo(ulong.MaxValue));
        Assert.That(stored.Extended!.Value, Is.EqualTo(new byte[] { 128 }));
        Assert.That(stored.Extended.ValidBits, Is.EqualTo(new byte[] { 1, 0 }));
        var export = loader.ExportNodeSet(cancellationToken: timeout.Token);
        loader.Invalidate();
        await loader.LoadAsync(root.DataTypeId, timeout.Token);
        Assert.That(loader.ExportNodeSet(cancellationToken: timeout.Token), Is.EqualTo(export));
        Assert.That(Assert.Throws<UaException>(() => loader.Registry.Encode(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(loader.Registry.Decode(await ReadAsync(client, timeout.Token))!["Long"], Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 原始 OptionSetValues 的超宽位不能发布为计划，修正属性后同一装载器应能够恢复。
    /// </summary>
    [Test]
    public async Task InvalidPropertyBitWidthCanRecoverWithoutPartialRegistration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(ModelUri);
        var model = new OptionSetsModel(new[] { UaBinarySchema.UaNamespaceUri, ModelUri });
        Install(server, model, false);
        var propertyId = new UaNodeId("ByteFlags.OptionSetValues", 1);
        Assert.That(server.AddressSpace.TryGetNode(propertyId, out var property), Is.True);
        var invalid = new UaLocalizedText[9];
        invalid[8] = new UaLocalizedText("Overflow");
        Assert.That(property!.Write(new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, invalid, true)), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.Good));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var error = await Assert.ThrowsAsync<UaException>(async () => await loader.LoadAsync(model.PacketDataTypeId, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        var repaired = new UaLocalizedText[8];
        repaired[0] = new UaLocalizedText("Low");
        repaired[7] = new UaLocalizedText("High");
        Assert.That(property.Write(new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, repaired, true)), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.Good));
        await loader.LoadAsync(model.PacketDataTypeId, timeout.Token);
        Assert.That(loader.Registry.Decode(await ReadAsync(client, timeout.Token))!["Long"], Is.EqualTo((1UL << 63) | 2));
    }

    /// <summary>
    /// 安装可实际浏览的父链、定义和编码，XML 编码先于 Binary 引用以迫使发现器处理续点。
    /// </summary>
    private static void Install(UaServer server, OptionSetsModel model, bool modern)
    {
        foreach (var descriptor in model.Descriptors)
        {
            var options = descriptor.Kind is UaTypeKind.OptionSet or UaTypeKind.IntegerOptionSet;
            IUaEncodable? definition = options ? modern ? new EnumDefinition
            {
                Fields = descriptor.EnumMembers.Select(member => new EnumField { Name = member.Name, Value = member.Value, DisplayName = member.DisplayName }).ToArray()
            } : null : new StructureDefinition
            {
                BaseDataType = UaNodeIds.Structure,
                DefaultEncodingId = descriptor.BinaryEncodingId,
                Fields = descriptor.Fields.Select(field => new StructureField
                {
                    Name = field.Name,
                    DataType = field.DataTypeId,
                    ValueRank = field.IsArray ? field.ArrayRank : UaValueRanks.Scalar
                }).ToArray()
            };
            server.AddressSpace.AddNode(new UaNode(descriptor.DataTypeId, NodeClass.DataType, new UaQualifiedName(1, descriptor.Name),
                new UaLocalizedText(descriptor.Name), dataTypeDefinition: definition));
            var parent = descriptor.Kind == UaTypeKind.OptionSet ? UaNodeIds.OptionSet
                : descriptor.Kind == UaTypeKind.IntegerOptionSet ? new UaNodeId((uint)descriptor.EnumStorage) : UaNodeIds.Structure;
            server.AddressSpace.AddReference(parent, UaNodeIds.HasSubtype, descriptor.DataTypeId);
            if (!descriptor.BinaryEncodingId.IsNull)
            {
                var xml = new UaNodeId(descriptor.Name + ".Xml", 1);
                server.AddressSpace.AddNode(new UaNode(xml, NodeClass.Object, new UaQualifiedName(0, "Default XML"), new UaLocalizedText("Default XML")));
                server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasEncoding, xml);
                server.AddressSpace.AddNode(new UaNode(descriptor.BinaryEncodingId, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
                server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasEncoding, descriptor.BinaryEncodingId);
            }
            if (options && !modern)
            {
                var propertyId = new UaNodeId(descriptor.Name + ".OptionSetValues", 1);
                var labels = new UaLocalizedText[(int)descriptor.EnumMembers.Max(member => member.Value) + 1];
                foreach (var member in descriptor.EnumMembers)
                {
                    labels[(int)member.Value] = new UaLocalizedText(member.Name);
                }
                server.AddressSpace.AddNode(new UaNode(propertyId, NodeClass.Variable, new UaQualifiedName(0, "OptionSetValues"), new UaLocalizedText("OptionSetValues"),
                    UaNodeIds.LocalizedText, new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, labels, true)), writable: true, valueRank: UaValueRanks.OneDimension));
                server.AddressSpace.AddReference(descriptor.DataTypeId, UaNodeIds.HasProperty, propertyId);
            }
        }
        var encoded = model.EncodePacket(new OptionSetsModel.PacketValue
        {
            Long = OptionSetsModel.LongFlagsValue.High | (OptionSetsModel.LongFlagsValue)2,
            Extended = new OptionSetsModel.ExtendedFlagsValue { Value = new byte[] { 128 } }
        });
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            model.PacketDataTypeId, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, encoded)), writable: true));
    }

    /// <summary>
    /// 从网络读取完整变量并核对逐项状态，不能以服务器本地对象代替协议读回。
    /// </summary>
    private static async Task<UaExtensionObject> ReadAsync(UaClient client, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Assert.That(read.Results, Has.Length.EqualTo(1));
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return (UaExtensionObject)read.Results[0].Value!.Value.Value!;
    }
}
