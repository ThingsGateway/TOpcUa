using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TCP响应经过租约复用后仍保留独立值，失败响应不会污染同一连接上的后继读取。</summary>
public sealed class PooledReadTransportTests
{
    /// <summary>并发分支读不同身份与顺序，后续复用和更新不能改写已经交付的完整结果。</summary>
    [Test]
    public async Task ConcurrentBatchesKeepTheirValuesAfterLaterPoolReuse()
    {
        const int count = 33, concurrency = 16, rounds = 8;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new UaServer();
        var nodes = Enumerable.Range(0, count).Select(static index => new UaNode(new UaNodeId("Read.Lease." + index, 1),
            NodeClass.Variable, new(1, "Value" + index), default, UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(index)))).ToArray();
        foreach (var node in nodes) server.AddressSpace.AddNode(node);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        ReadResponse? retained = null;
        for (var round = 0; round < rounds; round++)
        {
            for (var index = 0; index < count; index++) nodes[index].UpdateValue(new(UaVariant.FromInt32(round * count + index)));
            var tasks = Enumerable.Range(0, concurrency).Select(lane => client.ReadAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = Enumerable.Range(0, count).Select(index => new ReadValueId
                {
                    NodeId = nodes[(index + lane) % count].NodeId,
                    AttributeId = UaAttributeIds.Value
                }).ToArray()
            }, timeout.Token).AsTask()).ToArray();
            var responses = await Task.WhenAll(tasks);
            for (var lane = 0; lane < concurrency; lane++)
            {
                Assert.That(responses[lane].Results, Has.Length.EqualTo(count));
                for (var index = 0; index < count; index++)
                {
                    var value = responses[lane].Results![index];
                    Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
                    Assert.That(value.Value!.Value.GetInt32(), Is.EqualTo(round * count + (index + lane) % count));
                    Assert.That(value.SourceTimestamp, Is.Null);
                    Assert.That(value.ServerTimestamp, Is.Null);
                }
            }
            retained ??= responses[0];
        }
        Assert.That(retained!.Results!.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(Enumerable.Range(0, count)));
    }

    /// <summary>编码超出Session上限后返回故障，清理旧租约并继续交付不同长度的成功结果。</summary>
    [Test]
    public async Task RejectedLargeReadLeavesTheSameSessionUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        var largeId = new UaNodeId("Read.Lease.Large", 1);
        var valueId = new UaNodeId("Read.Lease.Value", 1);
        server.AddressSpace.AddNode(new(largeId, NodeClass.Variable, new(1, "Large"), default, UaNodeIds.ByteString,
            new(new UaVariant(UaBuiltInType.ByteString, new byte[4096]))));
        server.AddressSpace.AddNode(new(valueId, NodeClass.Variable, new(1, "Value"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(42))));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token, maximumResponse: 2048);
        for (var round = 0; round < 3; round++)
        {
            var rejectedId = await peer.SendAsync(new ReadRequest
            {
                NodesToRead = new[] { new ReadValueId { NodeId = largeId, AttributeId = UaAttributeIds.Value } }
            }, (uint)(round * 2 + 10), timeout.Token);
            var rejected = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(rejected.RequestId, Is.EqualTo(rejectedId));
            Assert.That(rejected.Response, Is.TypeOf<ServiceFault>());
            Assert.That(rejected.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
            var acceptedId = await peer.SendAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = Enumerable.Range(0, round + 1).Select(_ => new ReadValueId
                {
                    NodeId = valueId,
                    AttributeId = UaAttributeIds.Value
                }).ToArray()
            }, (uint)(round * 2 + 11), timeout.Token);
            var accepted = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(accepted.RequestId, Is.EqualTo(acceptedId));
            var response = (ReadResponse)accepted.Response;
            Assert.That(response.Results, Has.Length.EqualTo(round + 1));
            Assert.That(response.Results!.Select(static value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
            Assert.That(response.Results!.Select(static value => value.Value!.Value.GetInt32()), Is.All.EqualTo(42));
        }
    }
}
