using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 真实 Foundation TCP 链路上的握手、会话、并发、分块与逐项状态验证。
/// </summary>
public sealed class FoundationTransportTests
{
    /// <summary>已释放客户端必须在分配通道之前拒绝普通拨号，释放结束后不能再开启物理连接。</summary>
    [Test]
    public async Task DisposedClientRejectsConnectionBeforeCreatingTransport()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var endpoint = AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.DisposeAsync();
        try
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await client.ConnectAsync(endpoint, timeout.Token));
            Assert.That(client.Channel, Is.Null);
        }
        finally
        {
            if (client.Channel is { } channel)
            {
                await channel.CloseAsync("Disposed client test cleanup.", CancellationToken.None);
                (channel as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>重复拨号或反向连接被拒绝时，原通道和已激活会话仍能执行服务请求。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DuplicateConnectPreservesTheActiveSession(bool reverse)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var endpoint = AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var channel = client.Channel;
        var authentication = client.AuthenticationToken;
        await using var listener = new UaReverseConnectListener();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (reverse) await client.ConnectReverseAsync(listener, endpoint, server.ApplicationUri, timeout.Token);
            else await client.ConnectAsync(endpoint, timeout.Token);
        });
        Assert.That(client.Channel, Is.SameAs(channel));
        Assert.That(channel!.Online, Is.True);
        Assert.That(client.AuthenticationToken, Is.EqualTo(authentication));
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.EqualTo((int)ServerState.Running));
    }

    /// <summary>
    /// 从发现、通道和 Session 到读写完整贯通，并验证部分失败不会覆盖成功项。
    /// </summary>
    [Test]
    public async Task SessionReadWritePreservesPerItemResults()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = AllocateEndpoint();
        await using var server = new UaServer();
        var variable = new UaNode(new UaNodeId(1001, 1), NodeClass.Variable, new UaQualifiedName(1, "Counter"), new UaLocalizedText("Counter"),
            UaNodeIds.Int32, new UaDataValue(new UaVariant(UaBuiltInType.Int32, 7)), true, typeDefinition: UaNodeIds.BaseDataVariableType);
        server.AddressSpace.AddNode(variable);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(endpoints.Endpoints, Has.Length.EqualTo(1));
        Assert.That(endpoints.Endpoints![0].SecurityMode, Is.EqualTo(MessageSecurityMode.None));
        await client.OpenSessionAsync(timeout.Token);
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            {
                new WriteValue
                {
                    NodeId = variable.NodeId,
                    AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(new UaVariant(UaBuiltInType.Int32, 42))
                },
                new WriteValue
                {
                    NodeId = new UaNodeId(9999, 1),
                    AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(new UaVariant(UaBuiltInType.Int32, 3))
                }
            }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new uint[] { 0, UaStatusCodes.BadNodeIdUnknown }));
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = variable.NodeId,
                    AttributeId = UaAttributeIds.Value
                },
                new ReadValueId
                {
                    NodeId = variable.NodeId,
                    AttributeId = 999
                }
            }
        }, timeout.Token);
        Assert.That(read.Results![0].Value!.Value.Value, Is.EqualTo(42));
        Assert.That(read.Results[0].SourceTimestamp, Is.Not.Null);
        Assert.That(read.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
    }

    /// <summary>
    /// 同一通道的多个在途服务分别关联到对应结果，不依赖串行等待。
    /// </summary>
    [Test]
    public async Task ConcurrentRequestsKeepIndependentWaitPoolLeases()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = AllocateEndpoint();
        await using var server = new UaServer();
        for (var index = 0; index < 32; index++)
            server.AddressSpace.AddNode(new UaNode(new UaNodeId((uint)(1000 + index), 1), NodeClass.Variable,
                new UaQualifiedName(1, "V" + index), new UaLocalizedText("V" + index), UaNodeIds.Int32, new UaDataValue(new UaVariant(UaBuiltInType.Int32, index))));
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var requests = Enumerable.Range(0, 32).Select(index => client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = new UaNodeId((uint)(1000 + index), 1),
                    AttributeId = UaAttributeIds.Value
                }
            }
        }, timeout.Token).AsTask()).ToArray();
        var results = await Task.WhenAll(requests);
        Assert.That(results.Select(response => (int)response.Results![0].Value!.Value.Value!), Is.EqualTo(Enumerable.Range(0, 32)));
    }

    /// <summary>多轮反序回复重复使用等待源，每个并发分支仍必须取得自己的完整响应。</summary>
    [TestCase(4)]
    [TestCase(16)]
    public async Task RepeatedConcurrentRepliesKeepTheirRequestIdentity(int concurrency)
    {
        const int rounds = 128;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var pending = new Task<GetEndpointsResponse>[concurrency];
        var incoming = new UaTestRequest[concurrency];
        for (var round = 0; round < rounds; round++)
        {
            for (var lane = 0; lane < concurrency; lane++)
                pending[lane] = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = $"urn:reply:{round}:{lane}" }, timeout.Token).AsTask();
            for (var lane = 0; lane < concurrency; lane++)
                incoming[lane] = await peer.ReadRequestAsync(timeout.Token);
            for (var lane = concurrency - 1; lane >= 0; lane--)
                await peer.ReplyEndpointsAsync(incoming[lane], timeout.Token);
            var responses = await Task.WhenAll(pending);
            for (var lane = 0; lane < concurrency; lane++)
            {
                Assert.That(responses[lane].ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(responses[lane].Endpoints, Has.Length.EqualTo(1));
                Assert.That(responses[lane].Endpoints![0].EndpointUrl, Is.EqualTo($"urn:reply:{round}:{lane}"));
            }
        }
    }

    /// <summary>
    /// 复用同一请求时每次调用独占线上的关联头，调用方的认证、句柄和审计配置均保持原值。
    /// </summary>
    [Test]
    public async Task SharedRequestCanBeSubmittedConcurrentlyWithoutMutatingCallerHeader()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = AllocateEndpoint();
        await using var server = new UaServer();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var header = new RequestHeader
        {
            AuthenticationToken = new UaNodeId(9000, 3),
            RequestHandle = 99,
            Timestamp = DateTime.UnixEpoch,
            TimeoutHint = 123,
            AuditEntryId = "shared-request"
        };
        var request = new ReadRequest
        {
            RequestHeader = header,
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = UaNodeIds.ServerStatusState,
                    AttributeId = UaAttributeIds.Value
                }
            }
        };
        var responses = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => client.ReadAsync(request, timeout.Token).AsTask()));
        Assert.That(responses.Select(response => response.ResponseHeader.RequestHandle).Distinct().Count(), Is.EqualTo(32));
        Assert.That(responses.All(response => response.Results![0].StatusCode == 0
            && (int)response.Results[0].Value!.Value.Value! == 0), Is.True);
        Assert.That(request.RequestHeader, Is.SameAs(header));
        Assert.That(header.AuthenticationToken, Is.EqualTo(new UaNodeId(9000, 3)));
        Assert.That(header.RequestHandle, Is.EqualTo(99));
        Assert.That(header.Timestamp, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(header.TimeoutHint, Is.EqualTo(123));
        Assert.That(header.AuditEntryId, Is.EqualTo("shared-request"));
    }

    /// <summary>
    /// 大于单块缓冲的数组必须完整重组，块头与序号不能泄漏进服务正文。
    /// </summary>
    [Test]
    public async Task MultiChunkResponseRetainsEveryArrayElement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = AllocateEndpoint();
        var values = Enumerable.Range(0, 70000).ToArray();
        await using var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(new UaNodeId(1000, 1), NodeClass.Variable, new UaQualifiedName(1, "Array"),
            new UaLocalizedText("Array"), UaNodeIds.Int32, new UaDataValue(new UaVariant(UaBuiltInType.Int32, values, true)), valueRank: UaValueRanks.OneDimension));
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = new UaNodeId(1000, 1),
                    AttributeId = UaAttributeIds.Value
                }
            }
        }, timeout.Token);
        Assert.That((int[])read.Results![0].Value!.Value.Value!, Is.EqualTo(values));
    }

    /// <summary>
    /// 未激活会话的 Read 返回 ServiceFault，随后合法激活仍可继续使用通道。
    /// </summary>
    [Test]
    public async Task ServiceFaultDoesNotCorruptChannelOrNextLease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = AllocateEndpoint();
        await using var server = new UaServer();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = UaNodeIds.ServerStatusState,
                    AttributeId = UaAttributeIds.Value
                }
            }
        }, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        await client.OpenSessionAsync(timeout.Token);
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = UaNodeIds.ServerStatusState,
                    AttributeId = UaAttributeIds.Value
                }
            }
        }, timeout.Token);
        Assert.That(response.Results![0].Value!.Value.Value, Is.EqualTo(0));
    }

    /// <summary>
    /// 续点消费后失效，释放操作不泄漏未读取的剩余页。
    /// </summary>
    [Test]
    public async Task BrowseContinuationIsSingleUseAndCanBeReleased()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = AllocateEndpoint();
        await using var server = new UaServer();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var browse = await client.BrowseAsync(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[]
            {
                new BrowseDescription
                {
                    NodeId = UaNodeIds.RootFolder,
                    BrowseDirection = BrowseDirection.Forward,
                    ResultMask = 63
                }
            }
        }, timeout.Token);
        Assert.That(browse.Results![0].References, Has.Length.EqualTo(1));
        var continuation = browse.Results[0].ContinuationPoint!;
        var next = await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation } }, timeout.Token);
        Assert.That(next.Results![0].References, Has.Length.EqualTo(1));
        var stale = await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation } }, timeout.Token);
        Assert.That(stale.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var released = await client.BrowseNextAsync(new BrowseNextRequest
        {
            ReleaseContinuationPoints = true,
            ContinuationPoints = new[] { next.Results[0].ContinuationPoint! }
        }, timeout.Token);
        Assert.That(released.Results![0].StatusCode, Is.Zero);
        Assert.That(released.Results[0].ContinuationPoint, Is.Null);
    }

    /// <summary>
    /// 测试监听由本夹具短暂申请，使用结束立即释放；不接触用户已有端口。
    /// </summary>
    private static string AllocateEndpoint()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        return $"opc.tcp://127.0.0.1:{port}/test";
    }
}
