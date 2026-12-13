using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 独立TCP展示节点改名、变量声明、访问位及运行时类型定义的线上修改和错误原子性。
/// </summary>
internal static class SampleNodeAttributes
{
    /// <summary>
    /// 应用身份使用字符串，标准属性和数据类型使用源生成的具名常量。
    /// </summary>
    private static readonly UaNodeId Signal = new("AttributeSignal", 1), Packet = new("AttributePacket", 1), Binary = new("AttributePacket.Binary", 1);

    /// <summary>
    /// 只开放本例实际修改的变量属性，数值写能力仍由AccessLevel单独控制。
    /// </summary>
    private const AttributeWriteMask VariableAttributes = AttributeWriteMask.BrowseName | AttributeWriteMask.DisplayName | AttributeWriteMask.DataType
        | AttributeWriteMask.ValueRank | AttributeWriteMask.AccessLevel | AttributeWriteMask.MinimumSamplingInterval;

    /// <summary>
    /// 示例持有全部连接和服务器资源，标准服务成功后继续核对逐项结果、实际路径和独立期望字节。
    /// </summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(Signal, NodeClass.Variable, new UaQualifiedName(1, "Before"), new UaLocalizedText("原名称"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true, valueRank: UaValueRanks.Any,
            options: new UaNodeOptions { WriteMask = (uint)VariableAttributes, UserWriteMask = (uint)VariableAttributes }));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Signal);
        server.AddressSpace.AddNode(new UaNode(Packet, NodeClass.DataType, new UaQualifiedName(1, "Packet"), default,
            dataTypeDefinition: Definition(UaNodeIds.Int32), options: new UaNodeOptions
            { WriteMask = (uint)AttributeWriteMask.DataTypeDefinition, UserWriteMask = (uint)AttributeWriteMask.DataTypeDefinition }));
        server.AddressSpace.AddNode(new UaNode(Binary, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), default));
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, Packet);
        server.AddressSpace.AddReference(Packet, UaNodeIds.HasEncoding, Binary);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);

        await Write(client, Signal, UaAttributeIds.BrowseName, new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Measurement")), cancellationToken);
        await Write(client, Signal, UaAttributeIds.DisplayName, new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("测量值", "zh-CN")), cancellationToken);
        await Write(client, Signal, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Number), cancellationToken);
        await Write(client, Signal, UaAttributeIds.Value, UaVariant.FromDouble(12.5), cancellationToken);
        await Write(client, Signal, UaAttributeIds.DataType, new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Double), cancellationToken);
        await Write(client, Signal, UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.Scalar), cancellationToken);
        await Write(client, Signal, UaAttributeIds.MinimumSamplingInterval, UaVariant.FromDouble(25), cancellationToken);
        await Write(client, Signal, UaAttributeIds.Value, UaVariant.FromInt32(7), cancellationToken, UaStatusCodes.BadTypeMismatch);
        await Write(client, Signal, UaAttributeIds.AccessLevel, UaVariant.FromByte((byte)AccessLevelType.CurrentRead), cancellationToken);
        await Write(client, Signal, UaAttributeIds.Value, UaVariant.FromDouble(99), cancellationToken, UaStatusCodes.BadNotWritable);
        var actual = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            { new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.Value },
                new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.DisplayName } }
        }, cancellationToken);
        if (actual.Results is not { Length: 2 } || actual.Results.Any(value => value.StatusCode != UaStatusCodes.Good)
            || actual.Results[0].Value!.Value.GetDouble() != 12.5
            || actual.Results[1].Value!.Value.Value is not UaLocalizedText { Text: "测量值", Locale: "zh-CN" })
            throw new InvalidOperationException("Attribute writes did not preserve the value and localized display name.");
        var paths = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[]
            { Path("Before"), Path("Measurement") }
        }, cancellationToken);
        if (paths.Results is not { Length: 2 } || paths.Results[0].StatusCode != UaStatusCodes.BadNoMatch
            || paths.Results[1].StatusCode != UaStatusCodes.Good || paths.Results[1].Targets!.Single().TargetId.NodeId != Signal)
            throw new InvalidOperationException("Browse name changes did not update the actual relative paths.");
        await Write(client, Signal, UaAttributeIds.AccessLevel, UaVariant.FromByte((byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite)), cancellationToken);
        await Write(client, Signal, UaAttributeIds.Value, UaVariant.FromDouble(13.5), cancellationToken);

        using (var initial = new UaComplexTypeLoader(client))
            if ((await initial.LoadAsync(Packet, cancellationToken)).Fields.Single().DataTypeId != UaNodeIds.Int32)
                throw new InvalidOperationException("The initial runtime definition was not discovered.");
        await Write(client, Packet, UaAttributeIds.DataTypeDefinition,
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Definition(UaNodeIds.Double))), cancellationToken);
        using var current = new UaComplexTypeLoader(client);
        var descriptor = await current.LoadAsync(Packet, cancellationToken);
        var encoded = current.Registry.Encode(new UaStructureValue(descriptor) { ["Value"] = 2.5 });
        if (descriptor.Fields.Single().DataTypeId != UaNodeIds.Double || encoded.EncodingId != Binary
            || encoded.Body == null || !encoded.Body.AsSpan().SequenceEqual(new byte[] { 0, 0, 0, 0, 0, 0, 4, 64 }))
            throw new InvalidOperationException("The updated runtime definition did not produce the expected Double body.");
        Console.WriteLine("PASS: online rename and paths; localized display; type/rank; read-only rejection and recovery; runtime definition and exact Binary body.");
    }

    /// <summary>
    /// 类型与编码身份分别声明，字段布局和继承使用与线上定义相同的源生成结构。
    /// </summary>
    private static StructureDefinition Definition(UaNodeId fieldType) => new()
    {
        BaseDataType = UaNodeIds.Structure,
        DefaultEncodingId = Binary,
        Fields = new[] { new StructureField { Name = "Value", DataType = fieldType, ValueRank = UaValueRanks.Scalar } }
    };

    /// <summary>
    /// 路径从标准Objects目录出发，改名前后保持同一节点身份及引用。
    /// </summary>
    private static BrowsePath Path(string name) => new()
    {
        StartingNode = UaNodeIds.ObjectsFolder,
        RelativePath = new RelativePath
        { Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.Organizes, TargetName = new UaQualifiedName(1, name) } } }
    };

    /// <summary>
    /// 每次写入核对准确的逐项状态，拒绝路径也是示例行为的一部分，不能只检查服务响应成功。
    /// </summary>
    private static async Task Write(UaClient client, UaNodeId node, uint attribute, UaVariant value, CancellationToken cancellationToken,
        uint expected = UaStatusCodes.Good)
    {
        var response = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
            { NodeId = node, AttributeId = attribute, Value = new UaDataValue(value) } }
        }, cancellationToken);
        if (response.Results is not { Length: 1 } || response.Results[0] != expected)
            throw new InvalidOperationException("An attribute write did not return the expected per-item status.");
    }
}
