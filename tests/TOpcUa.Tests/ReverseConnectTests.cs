using System;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实Foundation反向通道及独立原始TCP对端验证方向、身份配对、错误和生命周期。
/// </summary>
public sealed class ReverseConnectTests
{
    /// <summary>
    /// 业务变量采用字符串身份，精确UInt64正文用于排除错误类型或有损数值转换。
    /// </summary>
    private static readonly UaNodeId ValueId = new("ReverseValue", 1);

    /// <summary>
    /// 反向TCP发起者仍执行Server角色，接受方仍执行Client会话、读写及恢复。
    /// </summary>
    [Test]
    public async Task ReverseTransportReadsWritesAndRecoversTheOriginalSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "ReverseValue"),
            new UaLocalizedText("Reverse value"), UaNodeIds.UInt64, new UaDataValue(new UaVariant(UaBuiltInType.UInt64, ulong.MaxValue)), true));
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var first = new UaClient();
        var accepting = first.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var outgoing = await server.ConnectReverseAsync(listener.Endpoint!.AbsoluteUri, cancellationToken: timeout.Token);
        await accepting;
        Assert.That(first.Channel, Is.TypeOf<TcpSessionClientChannel>());
        Assert.That(outgoing.Channel, Is.TypeOf<TcpClientChannel>());
        Assert.That(outgoing.IsConnected, Is.True);
        await first.OpenSessionAsync(timeout.Token);
        await RequireValueAsync(first, ulong.MaxValue, timeout.Token);
        var written = await first.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.UInt64, ulong.MaxValue - 1))
        } }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        using var recovery = first.CaptureSessionRecovery();
        var token = first.AuthenticationToken;
        await first.DisposeAsync();
        await using var second = new UaClient();
        var nextAccepting = second.ConnectReverseAsync(listener, server.Endpoint.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        await using var nextOutgoing = await server.ConnectReverseAsync(listener.Endpoint.AbsoluteUri, cancellationToken: timeout.Token);
        await nextAccepting;
        await second.RecoverSessionAsync(recovery, timeout.Token);
        Assert.That(second.AuthenticationToken, Is.EqualTo(token));
        await RequireValueAsync(second, ulong.MaxValue - 1, timeout.Token);
        await second.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
    }

    /// <summary>
    /// 不匹配的RHE不能消耗其它服务器等待者，拒绝后正确服务器仍能完成会话与数据读取。
    /// </summary>
    [TestCase("uri", TestName = "ReversePairing_WrongServerUri")]
    [TestCase("endpoint", TestName = "ReversePairing_WrongEndpoint")]
    public async Task UnmatchedHelloDoesNotConsumeTheWaitingClient(string mismatch)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new UaServer();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var client = new UaClient();
        var accepting = client.ConnectReverseAsync(listener, server.Endpoint!.AbsoluteUri, server.ApplicationUri, timeout.Token).AsTask();
        using var raw = await ConnectRawAsync(listener, timeout.Token);
        await raw.GetStream().WriteAsync(Hello(mismatch == "uri" ? "urn:wrong:server" : server.ApplicationUri,
            mismatch == "endpoint" ? server.Endpoint.AbsoluteUri + "/wrong" : server.Endpoint.AbsoluteUri), timeout.Token);
        Assert.That(await ReadErrorAsync(raw, timeout.Token), Is.EqualTo(UaStatusCodes.BadTcpEndpointUrlInvalid));
        Assert.That(accepting.IsCompleted, Is.False);
        await using var connection = await server.ConnectReverseAsync(listener.Endpoint!.AbsoluteUri, cancellationToken: timeout.Token);
        await accepting;
        await client.OpenSessionAsync(timeout.Token);
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
        Assert.That(endpoints.Endpoints![0].Server.ApplicationUri, Is.EqualTo(server.ApplicationUri));
    }

    /// <summary>
    /// 空、相对地址、超长UTF-8、截断及多余正文应在任何会话创建之前按标准TCP错误拒绝。
    /// </summary>
    [TestCase("emptyUri", UaStatusCodes.BadTcpEndpointUrlInvalid, TestName = "ReverseHello_EmptyUri")]
    [TestCase("relativeEndpoint", UaStatusCodes.BadTcpEndpointUrlInvalid, TestName = "ReverseHello_RelativeEndpoint")]
    [TestCase("longUri", UaStatusCodes.BadTcpEndpointUrlInvalid, TestName = "ReverseHello_LongUri")]
    [TestCase("multibyteUri", UaStatusCodes.BadTcpEndpointUrlInvalid, TestName = "ReverseHello_MultibyteLimit")]
    [TestCase("longEndpoint", UaStatusCodes.BadTcpEndpointUrlInvalid, TestName = "ReverseHello_LongEndpoint")]
    [TestCase("trailing", UaStatusCodes.BadDecodingError, TestName = "ReverseHello_TrailingBody")]
    [TestCase("truncated", UaStatusCodes.BadDecodingError, TestName = "ReverseHello_TruncatedString")]
    [TestCase("utf8", UaStatusCodes.BadDecodingError, TestName = "ReverseHello_InvalidUtf8")]
    [TestCase("hello", UaStatusCodes.BadTcpMessageTypeInvalid, TestName = "ReverseHello_UnexpectedHello")]
    public async Task InvalidHelloReturnsAnExactTcpError(string input, uint status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        using var raw = await ConnectRawAsync(listener, timeout.Token);
        var uri = input == "emptyUri" ? "" : input == "longUri" ? "urn:" + new string('a', UaReverseHelloMessage.MaximumFieldBytes)
            : input == "multibyteUri" ? "urn:" + new string('界', 1364) : "urn:test:server";
        var endpoint = input == "relativeEndpoint" ? "/relative" : input == "longEndpoint" ? "opc.tcp://localhost:4840/" + new string('x', UaReverseHelloMessage.MaximumFieldBytes)
            : "opc.tcp://localhost:4840/test";
        var frame = Hello(uri, endpoint);
        if (input == "trailing") { Array.Resize(ref frame, frame.Length + 1); BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), (uint)frame.Length); }
        if (input == "truncated") BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), frame.Length);
        if (input == "utf8") frame[12] = byte.MaxValue;
        if (input == "hello") "HELF"u8.CopyTo(frame);
        await raw.GetStream().WriteAsync(frame, timeout.Token);
        Assert.That(await ReadErrorAsync(raw, timeout.Token), Is.EqualTo(status));
        Assert.That(await raw.GetStream().ReadAsync(new byte[1], timeout.Token), Is.Zero);
    }

    /// <summary>
    /// 不发送RHE的连接由真实维护任务回收，返回期限错误并关闭，而不是一直占用接纳容量。
    /// </summary>
    [Test]
    public async Task SilentConnectionExpiresWithAnObservableError()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var listener = new UaReverseConnectListener { HandshakeTimeout = 80, MaximumConnections = 1 };
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        using var raw = await ConnectRawAsync(listener, timeout.Token);
        Assert.That(await ReadErrorAsync(raw, timeout.Token), Is.EqualTo(UaStatusCodes.BadTimeout));
        Assert.That(await raw.GetStream().ReadAsync(new byte[1], timeout.Token), Is.Zero);
    }

    /// <summary>
    /// 取消等待和释放监听器均须唤醒真实调用，取消后的槽位可被新客户端正常使用。
    /// </summary>
    [Test]
    public async Task CancelledWaiterReleasesAdmissionAndListenerStopWakesTheNextWaiter()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var listener = new UaReverseConnectListener { MaximumConnections = 1 };
        await listener.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        await using var first = new UaClient();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var waiting = first.ConnectReverseAsync(listener, "opc.tcp://localhost:4840/test", "urn:test:server", cancelled.Token).AsTask();
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await waiting);
        await using var second = new UaClient();
        var next = second.ConnectReverseAsync(listener, "opc.tcp://localhost:4840/test", "urn:test:server", timeout.Token).AsTask();
        Assert.That(next.IsCompleted, Is.False);
        await listener.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await next);
    }

    /// <summary>
    /// 精确字段的独立线格式构造器，避免用被测生成codec来生成畸形输入或期望字节。
    /// </summary>
    private static byte[] Hello(string serverUri, string endpointUrl)
    {
        var server = Encoding.UTF8.GetBytes(serverUri);
        var endpoint = Encoding.UTF8.GetBytes(endpointUrl);
        var frame = new byte[16 + server.Length + endpoint.Length];
        "RHEF"u8.CopyTo(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), (uint)frame.Length);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), server.Length);
        server.CopyTo(frame, 12);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12 + server.Length), endpoint.Length);
        endpoint.CopyTo(frame, 16 + server.Length);
        return frame;
    }

    /// <summary>
    /// 原始对端只连接反向监听，不经过新客户端或源生成器的请求路径。
    /// </summary>
    private static async Task<TcpClient> ConnectRawAsync(UaReverseConnectListener listener, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(listener.Endpoint!.Host, listener.Endpoint.Port, cancellationToken);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    /// <summary>
    /// 独立读取ERR固定头和状态码，并完整消费诊断正文，防止把普通断线误认为标准拒绝。
    /// </summary>
    private static async Task<uint> ReadErrorAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        await client.GetStream().ReadExactlyAsync(header, cancellationToken);
        Assert.That(header.AsSpan(0, 4).SequenceEqual("ERRF"u8), Is.True);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        Assert.That(length, Is.InRange(16u, 8192u));
        var body = new byte[length - 8];
        await client.GetStream().ReadExactlyAsync(body, cancellationToken);
        Assert.That(BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4)), Is.EqualTo(body.Length - 8));
        return BinaryPrimitives.ReadUInt32LittleEndian(body);
    }

    /// <summary>
    /// 成功链路检查状态、精确内置类型和完整整数，空响应或近似浮点结果不能通过。
    /// </summary>
    private static async Task RequireValueAsync(UaClient client, ulong expected, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Assert.That(response.Results, Has.Length.EqualTo(1));
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results[0].Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(response.Results[0].Value!.Value.Value, Is.EqualTo(expected));
    }
}
