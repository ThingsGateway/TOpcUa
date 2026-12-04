using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过真实 Foundation TCP 服务检查数据范围与逐项错误，不用替身替代协议分派。
/// </summary>
public sealed class DataServiceTransportTests
{
    /// <summary>
    /// 范围读写、时标和协议错误共同贯通，失败写入不得污染先前成功修改或后续合法服务。
    /// </summary>
    [Test]
    public async Task IndexRangeServicesPreserveShapeTimestampsAndPartialResults()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/ranges";
        listener.Stop();
        var original = Enumerable.Range(0, 12).ToArray();
        var sourceTime = DateTime.UnixEpoch.AddTicks(1234567);
        await using var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(new UaNodeId(1000, 1), NodeClass.Variable,
            new UaQualifiedName(1, "Matrix"), new UaLocalizedText("Matrix"), UaNodeIds.Int32,
            new UaDataValue(new UaVariant(UaBuiltInType.Int32, original, true, new[] { 3, 4 }), SourceTimestamp: sourceTime,
                SourcePicoseconds: 7), true, 2));
        server.AddressSpace.AddNode(new UaNode(new UaNodeId(1001, 1), NodeClass.Variable,
            new UaQualifiedName(1, "Text"), new UaLocalizedText("Text"), UaNodeIds.String,
            new UaDataValue(new UaVariant(UaBuiltInType.String, "abcd")), true));
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[]
            {
                RangeRead(1000, "1:9,1:2"),
                RangeRead(1000, "0:"),
                RangeRead(1000, "3,0"),
                RangeRead(1001, "1:2"),
                new ReadValueId
                {
                    NodeId = new UaNodeId(1000, 1),
                    AttributeId = UaAttributeIds.DataType,
                    DataEncoding = new UaQualifiedName(0, "Default Binary")
                }
            }
        }, timeout.Token);
        Assert.That(read.Results!.Select(value => value.StatusCode), Is.EqualTo(new uint[] { 0, UaStatusCodes.BadIndexRangeInvalid, UaStatusCodes.BadIndexRangeNoData, 0, UaStatusCodes.BadDataEncodingInvalid }));
        Assert.That(read.Results![0].Value!.Value.Value, Is.EqualTo(new[] { 5, 6, 9, 10 }));
        Assert.That(read.Results[0].Value!.Value.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        Assert.That(read.Results[0].SourceTimestamp, Is.EqualTo(sourceTime));
        Assert.That(read.Results[0].SourcePicoseconds, Is.EqualTo(7));
        Assert.That(read.Results[0].ServerTimestamp, Is.Not.Null);
        Assert.That(read.Results[3].Value!.Value.Value, Is.EqualTo("bc"));
        var slice = new UaVariant(UaBuiltInType.Int32, new[] { 20, 21, 22, 23 }, true, new[] { 2, 2 });
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            {
                RangeWrite(1000, "1:2,1:2", slice),
                RangeWrite(1000, "1:3,1:2", slice),
                RangeWrite(1000, "1:3,1:2", slice with
                {
                    Value = new[] { 90, 91, 92, 93, 94, 95 },
                    Dimensions = new[] { 3, 2 }
                }),
                RangeWrite(1001, "1:2", new UaVariant(UaBuiltInType.String, "UV"))
            }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new uint[] { 0, UaStatusCodes.BadIndexRangeDataMismatch, UaStatusCodes.BadIndexRangeNoData, 0 }));
        var verified = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { RangeRead(1000, null), RangeRead(1001, null) }
        }, timeout.Token);
        Assert.That(verified.Results![0].Value!.Value.Value, Is.EqualTo(new[] { 0, 1, 2, 3, 4, 20, 21, 7, 8, 22, 23, 11 }));
        Assert.That(verified.Results[0].Value!.Value.Dimensions, Is.EqualTo(new[] { 3, 4 }));
        Assert.That(verified.Results[1].Value!.Value.Value, Is.EqualTo("aUVd"));
        Assert.That(verified.Results[0].SourceTimestamp, Is.Null);
        Assert.That(verified.Results[0].ServerTimestamp, Is.Null);
        Assert.That(verified.Results[0].SourcePicoseconds, Is.Zero);
        Assert.That(original, Is.EqualTo(Enumerable.Range(0, 12)));
    }

    /// <summary>
    /// 仅设置测试需要的值属性与范围，避免隐式改变时标或编码要求。
    /// </summary>
    private static ReadValueId RangeRead(uint id, string? range)
    {
        return new ReadValueId
        {
            NodeId = new UaNodeId(id, 1),
            AttributeId = UaAttributeIds.Value,
            IndexRange = range
        };
    }

    /// <summary>
    /// 独立构造一项范围写，服务自身负责逐项成功或失败的隔离。
    /// </summary>
    private static WriteValue RangeWrite(uint id, string range, UaVariant value)
    {
        return new WriteValue
        {
            NodeId = new UaNodeId(id, 1),
            AttributeId = UaAttributeIds.Value,
            IndexRange = range,
            Value = new UaDataValue(value)
        };
    }
}
