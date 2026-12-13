using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实 TCP 覆盖每实例的编码、解码、HEL 和分块配额，失败后继续使用原通道。</summary>
public sealed class TcpEncodingQuotaTests
{
    /// <summary>为握手留足小包空间，同时用容易跨越的字段边界验证局部配额。</summary>
    private const int FieldLimit = 512;

    /// <summary>长正文跨越原始测试对端的最小块，覆盖同一配额在重组后仍被采用。</summary>
    private const int MessageLimit = 20000;

    /// <summary>使用非默认命名空间中的稳定字符串身份，避免将业务样本数字混同标准 NodeId。</summary>
    private static readonly UaNodeId ValueId = new("quota-value", 1);

    /// <summary>HEL 的独立字段来自实例配置，CreateSession 广告同一消息限额；克隆重连沿用这些选择。</summary>
    [Test]
    public async Task HelloAndSessionAdvertiseInstanceLimits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        var limits = new UaEncodingLimits(200000, 40000, 65535);
        await using var client = new UaClient { Limits = limits, MaximumChunkLength = 32768, MaximumMessageChunks = 37 };
        await peer.ConnectAsync(client, timeout.Token);
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(peer.Hello.AsSpan(12)), Is.EqualTo(32768));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(peer.Hello.AsSpan(16)), Is.EqualTo(32768));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(peer.Hello.AsSpan(20)), Is.EqualTo(200000));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(peer.Hello.AsSpan(24)), Is.EqualTo(37));
        var opening = client.OpenSessionAsync(timeout.Token).AsTask();
        var create = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(((CreateSessionRequest)create.Request).MaxResponseMessageSize, Is.EqualTo(200000));
        await peer.SendResponseAsync(UaTcpMessageType.Message, create.RequestId, new CreateSessionResponse
        {
            ResponseHeader = new() { RequestHandle = create.Request.RequestHeader.RequestHandle },
            SessionId = new UaNodeId("quota-session", 1),
            AuthenticationToken = new UaNodeId("quota-token", 1),
            RevisedSessionTimeout = 60000,
            MaxRequestMessageSize = 4000,
            ServerEndpoints = new[] { new EndpointDescription { EndpointUrl = peer.Endpoint,
                SecurityMode = MessageSecurityMode.None, SecurityPolicyUri = UaSecurityPolicies.None,
                UserIdentityTokens = new[] { new UserTokenPolicy { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous } } } }
        }, timeout.Token);
        var activate = await peer.ReadRequestAsync(timeout.Token);
        await peer.SendResponseAsync(UaTcpMessageType.Message, activate.RequestId,
            new ActivateSessionResponse { ResponseHeader = new() { RequestHandle = activate.Request.RequestHeader.RequestHandle } }, timeout.Token);
        await opening;
        using var recovery = client.CaptureSessionRecovery();
        Assert.That(recovery.Metadata.MaxRequestMessageSize, Is.EqualTo(4000));
        await AssertLimitAsync(async () => await client.GetEndpointsAsync(RequestWithBodyLength(4001), timeout.Token), UaStatusCodes.BadRequestTooLarge);
        await VerifyDiscoveryAsync(client, peer, timeout.Token);
        await client.DisposeAsync();
        await using var successor = new UaClient { Limits = limits };
        await peer.ConnectAsync(successor, timeout.Token);
        var restoring = successor.RecoverSessionAsync(recovery, timeout.Token).AsTask();
        var reactivation = await peer.ReadRequestAsync(timeout.Token);
        Assert.That(reactivation.Request, Is.TypeOf<ActivateSessionRequest>());
        await peer.SendResponseAsync(UaTcpMessageType.Message, reactivation.RequestId,
            new ActivateSessionResponse { ResponseHeader = new() { RequestHandle = reactivation.Request.RequestHeader.RequestHandle } }, timeout.Token);
        await restoring;
        await AssertLimitAsync(async () => await successor.GetEndpointsAsync(RequestWithBodyLength(4001), timeout.Token), UaStatusCodes.BadRequestTooLarge);
        await VerifyDiscoveryAsync(successor, peer, timeout.Token);
    }

    /// <summary>字符串按 UTF-8 字节数、字节串按实际长度、数组按元素数拒绝，编码失败没有任何请求前缀。</summary>
    [TestCase("text", false)]
    [TestCase("bytes", false)]
    [TestCase("array", false)]
    [TestCase("text", true)]
    [TestCase("bytes", true)]
    [TestCase("array", true)]
    public async Task RequestFieldQuotaRejectsBeforeSending(string kind, bool overflow)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { Limits = new UaEncodingLimits(MessageLimit, FieldLimit, 8) };
        await peer.ConnectAsync(client, timeout.Token);
        var request = Write(Value(kind, overflow ? 1 : 0));
        if (overflow)
            await AssertLimitAsync(async () => await client.WriteAsync(request, timeout.Token), UaStatusCodes.BadEncodingLimitsExceeded);
        else
        {
            var pending = client.WriteAsync(request, timeout.Token).AsTask();
            var received = await peer.ReadRequestAsync(timeout.Token);
            Assert.That(received.Request, Is.TypeOf<WriteRequest>());
            Assert.That(((WriteRequest)received.Request).NodesToWrite![0].Value.Value!.Value.Value, Is.EqualTo(request.NodesToWrite![0].Value.Value!.Value.Value));
            await peer.SendResponseAsync(UaTcpMessageType.Message, received.RequestId,
                new WriteResponse { ResponseHeader = new() { RequestHandle = received.Request.RequestHeader.RequestHandle }, Results = new[] { UaStatusCodes.Good } }, timeout.Token);
            Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        }
        await VerifyDiscoveryAsync(client, peer, timeout.Token);
    }

    /// <summary>超限响应在客户端真实解码处失败，收到后续合法响应仍能准确关联原连接和请求。</summary>
    [TestCase("text", false)]
    [TestCase("bytes", false)]
    [TestCase("array", false)]
    [TestCase("text", true)]
    [TestCase("bytes", true)]
    [TestCase("array", true)]
    public async Task ResponseFieldQuotaPreservesConnection(string kind, bool overflow)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { Limits = new UaEncodingLimits(MessageLimit, FieldLimit, 8) };
        await peer.ConnectAsync(client, timeout.Token);
        var pending = client.ReadAsync(Read(), timeout.Token).AsTask();
        var received = await peer.ReadRequestAsync(timeout.Token);
        await peer.SendResponseAsync(UaTcpMessageType.Message, received.RequestId,
            new ReadResponse
            {
                ResponseHeader = new() { RequestHandle = received.Request.RequestHeader.RequestHandle },
                Results = new[] { new UaDataValue(Value(kind, overflow ? 1 : 0)) }
            }, timeout.Token);
        if (overflow) await AssertLimitAsync(async () => await pending, UaStatusCodes.BadDecodingError);
        else Assert.That((await pending).Results![0].Value!.Value.Value, Is.EqualTo(Value(kind, 0).Value));
        await VerifyDiscoveryAsync(client, peer, timeout.Token);
    }

    /// <summary>请求恰好达到本地字节预算可分块提交，超一字节在提交前被拒绝且等待槽正确释放。</summary>
    [TestCase(0)]
    [TestCase(1)]
    public async Task RequestMessageBoundaryIncludesWholeService(int excess)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient { Limits = new UaEncodingLimits(MessageLimit, MessageLimit) };
        await peer.ConnectAsync(client, timeout.Token);
        var request = RequestWithBodyLength(MessageLimit + excess);
        if (excess != 0) await AssertLimitAsync(async () => await client.GetEndpointsAsync(request, timeout.Token), UaStatusCodes.BadEncodingLimitsExceeded);
        else
        {
            var pending = client.GetEndpointsAsync(request, timeout.Token).AsTask();
            var received = await peer.ReadRequestAsync(timeout.Token);
            Assert.That(received.BodyLength, Is.EqualTo(MessageLimit));
            Assert.That(received.Chunks, Is.GreaterThan(1));
            await peer.SendResponseAsync(UaTcpMessageType.Message, received.RequestId,
                new GetEndpointsResponse { ResponseHeader = new() { RequestHandle = received.Request.RequestHeader.RequestHandle } }, timeout.Token);
            await pending;
        }
        await VerifyDiscoveryAsync(client, peer, timeout.Token);
    }

    /// <summary>服务器字段限制同时约束读取响应和真正的入站请求，非法请求关闭自身连接后新连接正常工作。</summary>
    [TestCase("text", false)]
    [TestCase("bytes", false)]
    [TestCase("array", false)]
    [TestCase("text", true)]
    [TestCase("bytes", true)]
    [TestCase("array", true)]
    public async Task ServerRequestDecoderAndResponseEncoderShareInstanceLimits(string kind, bool inbound)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer { Limits = new UaEncodingLimits(MessageLimit, FieldLimit, 16) };
        var node = new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            DataType(kind), new UaDataValue(ServerValue(kind, true)), true, kind == "array" ? UaValueRanks.OneDimension : UaValueRanks.Scalar);
        server.AddressSpace.AddNode(node);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        if (inbound)
        {
            await AssertLimitAsync(async () => await client.WriteAsync(Write(ServerValue(kind, true)), timeout.Token), UaStatusCodes.BadSecureChannelClosed);
            await using var next = new UaClient();
            await next.ConnectAsync(endpoint, timeout.Token);
            await next.OpenSessionAsync(timeout.Token);
            var write = await next.WriteAsync(Write(ServerValue(kind, false)), timeout.Token);
            Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That((await next.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(ServerValue(kind, false).Value));
        }
        else
        {
            await AssertLimitAsync(async () => await client.ReadAsync(Read(), timeout.Token), UaStatusCodes.BadResponseTooLarge);
            node.UpdateValue(new UaDataValue(ServerValue(kind, false)));
            Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(ServerValue(kind, false).Value));
        }
    }

    /// <summary>UTF-8 含多字节字符，恰好字节界限与字符数量不相同；数组额外参数用元素数表示。</summary>
    private static UaVariant Value(string kind, int excess) => kind switch
    {
        "text" => new UaVariant(UaBuiltInType.String, new string('界', 170) + (excess == 0 ? "ab" : "abc")),
        "bytes" => new UaVariant(UaBuiltInType.ByteString, new byte[FieldLimit + excess]),
        _ => new UaVariant(UaBuiltInType.Int32, Enumerable.Range(0, 8 + excess).ToArray(), true)
    };

    /// <summary>服务端数组上限为十六，同时留出发现端点与会话响应必需的小集合空间。</summary>
    private static UaVariant ServerValue(string kind, bool overflow) => kind == "array"
        ? new UaVariant(UaBuiltInType.Int32, Enumerable.Range(0, overflow ? 17 : 16).ToArray(), true)
        : Value(kind, overflow ? 1 : 0);

    /// <summary>变量声明由实际测试值选择，避免类型不匹配掩盖待验证的传输配额。</summary>
    private static UaNodeId DataType(string kind) => kind switch
    {
        "text" => UaNodeIds.String,
        "bytes" => UaNodeIds.ByteString,
        _ => UaNodeIds.Int32
    };

    /// <summary>一项真实值写入，客户端和服务端均执行正常服务编解码。</summary>
    private static WriteRequest Write(UaVariant value) => new()
    {
        NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(value) } }
    };

    /// <summary>读取固定变量只返回值，响应字节预算不混入动态时标。</summary>
    private static ReadRequest Read() => new()
    {
        TimestampsToReturn = TimestampsToReturn.Neither,
        NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
    };

    /// <summary>按实际服务包络补足 ASCII 字节，确保字节界限包含类型和请求头。</summary>
    private static GetEndpointsRequest RequestWithBodyLength(int length)
    {
        var request = new GetEndpointsRequest { EndpointUrl = "" };
        var fixedLength = UaMessageEncoding.EncodeMessage(request).Length;
        request.EndpointUrl = new string('x', length - fixedLength);
        Assert.That(UaMessageEncoding.EncodeMessage(request), Has.Length.EqualTo(length));
        return request;
    }

    /// <summary>后继唯一标记必须成为下一条线上请求，排除拒绝后发送残留或请求关联错乱。</summary>
    private static async Task VerifyDiscoveryAsync(UaClient client, UaTcpTestServer peer, CancellationToken token)
    {
        const string marker = "after-quota";
        var pending = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = marker }, token).AsTask();
        var received = await peer.ReadRequestAsync(token);
        Assert.That(received.Request, Is.TypeOf<GetEndpointsRequest>());
        Assert.That(((GetEndpointsRequest)received.Request).EndpointUrl, Is.EqualTo(marker));
        await peer.ReplyEndpointsAsync(received, token);
        Assert.That((await pending).Endpoints![0].EndpointUrl, Is.EqualTo(marker));
    }

    /// <summary>核对原始状态码，避免以任何异常替代预期的配额拒绝。</summary>
    private static async Task AssertLimitAsync(Func<Task> operation, uint status)
    {
        var error = await Assert.ThrowsAsync<UaException>(async () => await operation());
        Assert.That(error!.StatusCode, Is.EqualTo(status));
    }
}
