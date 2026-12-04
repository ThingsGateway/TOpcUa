using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Models;
using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// C# 生成的 Union 经真实 Foundation TCP 读写，与客户端通过协议发现的独立模型逐项互读。
/// </summary>
public sealed class CSharpModelTransportTests
{
    /// <summary>
    /// 服务端绑定与客户端绑定分别读取自己的 URI 目录，线上切换为存在的 null 字符串分支。
    /// </summary>
    [Test]
    public async Task GeneratedUnionUsesPublishedMetadataAndCurrentNamespaceIndexes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        server.AddressSpace.RegisterNamespace(CSharpSchema.ExternalUri);
        var index = server.AddressSpace.RegisterNamespace(CSharpSchema.NamespaceUri);
        Assert.That(server.AddressSpace.TryGetNode(UaNodeIds.NamespaceArray, out var serverTable), Is.True);
        var serverModel = new CSharpModel((string[])(serverTable!.Read(UaAttributeIds.Value).Value?.Value)!);
        var definition = new StructureDefinition
        {
            DefaultEncodingId = serverModel.ChoiceBinaryEncodingId, BaseDataType = UaNodeIds.Union,
            StructureType = StructureType.Union,
            Fields = new[]
            {
                new StructureField { Name = "Text", DataType = UaNodeIds.String, ValueRank = UaValueRanks.Scalar },
                new StructureField { Name = "Numbers", DataType = UaNodeIds.Int64, ValueRank = UaValueRanks.OneDimension }
            }
        };
        server.AddressSpace.AddNode(new UaNode(serverModel.ChoiceDataTypeId, NodeClass.DataType,
            new UaQualifiedName(index, "Choice"), new UaLocalizedText("Choice"), dataTypeDefinition: definition));
        server.AddressSpace.AddReference(UaNodeIds.Union, UaNodeIds.HasSubtype, serverModel.ChoiceDataTypeId);
        server.AddressSpace.AddNode(new UaNode(serverModel.ChoiceBinaryEncodingId, NodeClass.Object,
            new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddReference(serverModel.ChoiceDataTypeId, UaNodeIds.HasEncoding, serverModel.ChoiceBinaryEncodingId);
        var variable = new UaNodeId("CSharp.Selection", index);
        var initial = new CSharpModel.ChoiceValue { Selection = CSharpModel.ChoiceSelection.Numbers, Numbers = new[] { long.MinValue, long.MaxValue } };
        server.AddressSpace.AddNode(new UaNode(variable, NodeClass.Variable, new UaQualifiedName(index, "Selection"), new UaLocalizedText("Selection"),
            serverModel.ChoiceDataTypeId, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, serverModel.EncodeChoice(initial))), writable: true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var table = await ReadAsync(client, UaNodeIds.NamespaceArray, timeout.Token);
        var model = new CSharpModel((string[])(table.Value?.Value)!);
        Assert.That(model.ChoiceDataTypeId.NamespaceIndex, Is.EqualTo(index));
        var read = await ReadAsync(client, variable, timeout.Token);
        var before = model.DecodeChoice((UaExtensionObject)(read.Value?.Value)!);
        Assert.That(before.Selection, Is.EqualTo(CSharpModel.ChoiceSelection.Numbers));
        Assert.That(before.Numbers, Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(model.ChoiceDataTypeId, timeout.Token);
        Assert.That(descriptor.Kind, Is.EqualTo(UaTypeKind.Union));
        Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Text", "Numbers" }));
        Assert.That(descriptor.Fields.Select(field => field.IsArray), Is.EqualTo(new[] { false, true }));
        Assert.That((long[])loader.Registry.Decode((UaExtensionObject)(read.Value?.Value)!)!["Numbers"]!, Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
        var selected = new CSharpModel.ChoiceValue { Selection = CSharpModel.ChoiceSelection.Text, Text = null };
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = variable, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, model.EncodeChoice(selected))) } }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var returned = await ReadAsync(client, variable, timeout.Token);
        var body = (UaExtensionObject)(returned.Value?.Value)!;
        Assert.That(model.DecodeChoice(body).ContentEquals(selected), Is.True);
        var dynamic = loader.Registry.Decode(body)!;
        Assert.That(dynamic.UnionSwitch, Is.EqualTo(1));
        Assert.That(dynamic.IsPresent(dynamic.Descriptor.GetFieldIndex("Text")), Is.True);
        Assert.That(dynamic["Text"], Is.Null);
        Assert.That(dynamic.IsPresent(dynamic.Descriptor.GetFieldIndex("Numbers")), Is.False);
        Assert.That(before.Numbers, Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
    }

    /// <summary>
    /// 单值读取必须核对真实状态，不把服务错误转换成可解码的默认值。
    /// </summary>
    private static async Task<UaDataValue> ReadAsync(UaClient client, UaNodeId id, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } },
            TimestampsToReturn = TimestampsToReturn.Neither
        }, cancellationToken);
        Assert.That(response.Results, Has.Length.EqualTo(1));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return response.Results[0];
    }
}
