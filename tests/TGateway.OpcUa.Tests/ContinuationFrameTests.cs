using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>覆盖适配器、重组和真实接收观察器中的帧内容所有权。</summary>
[NonParallelizable]
public sealed class ContinuationFrameTests
{
    /// <summary>单块及多块的最终帧都必须脱离输入，后续通道覆写不能改变待消费的结果。</summary>
    [TestCase((byte)'C')]
    [TestCase((byte)'F')]
    public void FramesKeepIndependentStorage(byte chunk)
    {
        var wire = Frame(chunk, 8192);
        using var adapter = new UaTcpDataHandleAdapter(wire.Length);
        var message = Parse(adapter, wire);
        var original = message.Content.ToArray();
        wire.AsSpan().Fill(byte.MaxValue);
        Assert.That(message.Content.ToArray(), Is.EqualTo(original));
    }

    /// <summary>默认适配器交付的中间帧与调用方输入数组独立。</summary>
    [Test]
    public void DefaultAdapterKeepsIntermediateStorageIndependent()
    {
        var wire = Frame((byte)'C', 8192);
        using var adapter = new UaTcpDataHandleAdapter(wire.Length);
        var message = Parse(adapter, wire);
        var original = message.Content.ToArray();
        wire.AsSpan().Fill(byte.MaxValue);
        Assert.That(message.Content.ToArray(), Is.EqualTo(original));
    }

    /// <summary>重组正文与原始帧分别拥有稳定存储，输入覆写和重组器清理均不污染已完成结果。</summary>
    [Test]
    public async Task ReassemblyAndObservedFramesOwnTheirStorage()
    {
        const uint channelId = 7, tokenId = 9, requestId = 11;
        await using var client = new UaClient();
        using var adapter = (UaTcpDataHandleAdapter)client.GetDataAdapter();
        var sender = new UaSecureConversation(131072) { ChannelId = channelId, TokenId = tokenId };
        var receiver = new UaSecureConversation(131072) { ChannelId = channelId, TokenId = tokenId };
        var prefix = new byte[32000];
        prefix.AsSpan().Fill((byte)37);
        var suffix = new byte[] { 5, 8, 13 };
        try
        {
            var wire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', requestId, prefix);
            var message = Parse(adapter, wire);
            Assert.That(MemoryMarshal.TryGetArray(message.Content, out var segment), Is.True);
            Assert.That(segment.Array, Is.Not.SameAs(wire));
            Assert.That(receiver.DecodeChunk(message).Body, Is.Null);
            wire.AsSpan().Fill(byte.MaxValue);
            var lastWire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', requestId, suffix);
            var completed = receiver.DecodeChunk(Parse(adapter, lastWire)).Body!.Value;
            lastWire.AsSpan().Clear();
            Assert.That(completed.Length, Is.EqualTo(prefix.Length + suffix.Length));
            Assert.That(completed.Span[..prefix.Length].SequenceEqual(prefix), Is.True);
            Assert.That(completed.Span[prefix.Length..].SequenceEqual(suffix), Is.True);
            receiver.Clear();
            Assert.That(completed.Span[..prefix.Length].SequenceEqual(prefix), Is.True);
        }
        finally
        {
            sender.Clear();
            receiver.Clear();
        }
    }

    /// <summary>完整头但正文不足时不交付帧，补齐后的粘连帧各自准确消费并保持稳定。</summary>
    [Test]
    public async Task PartialAndCoalescedFramesKeepTheirBoundaries()
    {
        await using var client = new UaClient();
        using var adapter = (UaTcpDataHandleAdapter)client.GetDataAdapter();
        var first = Frame((byte)'C', 8192);
        var last = Frame((byte)'F', 64);
        var partial = new BytesReader(first.AsMemory(0, first.Length - 1));
        Assert.That(adapter.TryParseRequest(ref partial, out _), Is.False);
        Assert.That(partial.BytesRead, Is.Zero);
        partial.Dispose();
        var combined = new byte[first.Length + last.Length];
        first.CopyTo(combined, 0);
        last.CopyTo(combined, first.Length);
        var reader = new BytesReader(combined.AsMemory());
        try
        {
            Assert.That(adapter.TryParseRequest(ref reader, out var prefix), Is.True);
            Assert.That(prefix.Content.Span.SequenceEqual(first), Is.True);
            Assert.That(reader.BytesRead, Is.EqualTo(first.Length));
            Assert.That(adapter.TryParseRequest(ref reader, out var final), Is.True);
            Assert.That(final.Content.Span.SequenceEqual(last), Is.True);
            Assert.That(reader.BytesRemaining, Is.Zero);
            combined.AsSpan().Clear();
            Assert.That(prefix.Content.Span.SequenceEqual(first), Is.True);
            Assert.That(final.Content.Span.SequenceEqual(last), Is.True);
        }
        finally { reader.Dispose(); }
    }

    /// <summary>头部或正文跨段时，重组结果在读取器和输入分段释放后仍保持完整。</summary>
    [TestCase(4)]
    [TestCase(28)]
    public async Task SegmentedFramesAreReassembledBeforeReaderCacheReuse(int split)
    {
        const uint channelId = 7, tokenId = 9, requestId = 11;
        await using var client = new UaClient();
        using var adapter = (UaTcpDataHandleAdapter)client.GetDataAdapter();
        var sender = new UaSecureConversation(131072) { ChannelId = channelId, TokenId = tokenId };
        var receiver = new UaSecureConversation(131072) { ChannelId = channelId, TokenId = tokenId };
        var first = new byte[8192];
        var second = new byte[8192];
        first.AsSpan().Fill(37);
        second.AsSpan().Fill(73);
        var suffix = new byte[] { 5, 8, 13 };
        using var segments = new SegmentedBytesWriter();
        try
        {
            var firstWire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', requestId, first);
            var secondWire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', requestId, second);
            var lastWire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', requestId, suffix);
            segments.Write(firstWire.AsSpan(0, split));
            firstWire.AsSpan(split).CopyTo(segments.GetSpan(65536));
            segments.Advance(firstWire.Length - split);
            segments.Write(secondWire.AsSpan(0, split));
            secondWire.AsSpan(split).CopyTo(segments.GetSpan(131072));
            segments.Advance(secondWire.Length - split);
            segments.Write(lastWire);
            Assert.That(segments.Sequence.IsSingleSegment, Is.False);
            var reader = new BytesReader(segments.Sequence);
            ReadOnlyMemory<byte> completed;
            try
            {
                Assert.That(adapter.TryParseRequest(ref reader, out var firstFrame), Is.True);
                Assert.That(firstFrame.Content.Span.SequenceEqual(firstWire), Is.True);
                Assert.That(receiver.DecodeChunk(firstFrame).Body, Is.Null);
                Assert.That(adapter.TryParseRequest(ref reader, out var secondFrame), Is.True);
                Assert.That(secondFrame.Content.Span.SequenceEqual(secondWire), Is.True);
                Assert.That(receiver.DecodeChunk(secondFrame).Body, Is.Null);
                Assert.That(adapter.TryParseRequest(ref reader, out var finalFrame), Is.True);
                completed = receiver.DecodeChunk(finalFrame).Body!.Value;
                Assert.That(reader.BytesRemaining, Is.Zero);
            }
            finally { reader.Dispose(); }
            segments.Clear();
            receiver.Clear();
            Assert.That(completed.Length, Is.EqualTo(first.Length + second.Length + suffix.Length));
            Assert.That(completed.Span[..first.Length].SequenceEqual(first), Is.True);
            Assert.That(completed.Span.Slice(first.Length, second.Length).SequenceEqual(second), Is.True);
            Assert.That(completed.Span[(first.Length + second.Length)..].SequenceEqual(suffix), Is.True);
        }
        finally
        {
            sender.Clear();
            receiver.Clear();
        }
    }

    /// <summary>公开内建适配器的中间帧必须独立于输入，连续解析不同内容不能覆盖已交付的帧。</summary>
    [TestCase(8192)]
    [TestCase(65536)]
    public async Task BuiltInAdapterPreservesIntermediateFrames(int length)
    {
        await using var client = new UaClient();
        using var adapter = (UaTcpDataHandleAdapter)client.GetDataAdapter();
        var wire = Frame((byte)'C', length);
        var retained = Parse(adapter, wire);
        var expected = wire.AsSpan().ToArray();
        wire.AsSpan(8).Fill(byte.MaxValue);
        var next = Parse(adapter, wire);
        wire.AsSpan().Clear();
        Assert.That(retained.Content.Span.SequenceEqual(expected), Is.True);
        Assert.That(next.Content.Span[8], Is.EqualTo(byte.MaxValue));
    }

    /// <summary>观察器保留两端完整帧，分块与续期后原文仍有效，解码和释放不再保留额外正文。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task ReceiveObserversCanRetainRawFramesAcrossLaterTraffic(MessageSecurityMode mode)
    {
        const int payloadLength = 160000;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var security = mode == MessageSecurityMode.None ? null : new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, security?.Clock)
        {
            Security = security?.ServerOptions(mode)
        };
        var nodeId = new UaNodeId("Observed.Payload", 1);
        var initial = new byte[payloadLength];
        initial.AsSpan().Fill(37);
        server.AddressSpace.AddNode(new(nodeId, NodeClass.Variable, new(1, "Payload"), default,
            UaNodeIds.ByteString, new(new UaVariant(UaBuiltInType.ByteString, initial)), true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var receivedByServer = new ConcurrentQueue<(UaTcpMessage Message, ReadOnlyMemory<byte> Bytes, byte[] Expected, UaTcpHeader Header)>();
        using var serverObserver = server.Channel!.ChannelReceived.Subscribe((_, args, _) =>
        {
            if (args.RequestInfo is UaTcpMessage { Header.Type: UaTcpMessageType.Message } message)
                receivedByServer.Enqueue((message, message.Content, message.Content.ToArray(), message.Header));
            return ValueTask.CompletedTask;
        }, prepend: true);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = security?.Clock ?? TimeProvider.System,
            Security = security?.ClientOptions(mode)
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        var receivedByClient = new ConcurrentQueue<(UaTcpMessage Message, ReadOnlyMemory<byte> Bytes, byte[] Expected, UaTcpHeader Header)>();
        using var clientObserver = client.Channel!.ChannelReceived.Subscribe((_, args, _) =>
        {
            if (args.RequestInfo is UaTcpMessage { Header.Type: UaTcpMessageType.Message or UaTcpMessageType.Open } message)
                receivedByClient.Enqueue((message, message.Content, message.Content.ToArray(), message.Header));
            return ValueTask.CompletedTask;
        }, prepend: true);
        await client.OpenSessionAsync(timeout.Token);
        await client.RenewSecureChannelAsync(timeout.Token);
        for (var round = 0; round < 4; round++)
        {
            var bytes = new byte[payloadLength];
            bytes.AsSpan().Fill((byte)(round + 1));
            var written = await client.WriteAsync(new WriteRequest { NodesToWrite = new[]
                { new WriteValue { NodeId = nodeId, AttributeId = UaAttributeIds.Value,
                    Value = new(new UaVariant(UaBuiltInType.ByteString, bytes)) } } }, timeout.Token);
            Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            var read = await client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
            Assert.That(read.Results![0].Value!.Value.Value, Is.EqualTo(bytes));
        }
        Assert.That(receivedByClient.Any(static frame => frame.Header.Type == UaTcpMessageType.Open), Is.True);
        clientObserver.Dispose();
        serverObserver.Dispose();
        await client.DisposeAsync();
        await server.DisposeAsync();
        foreach (var frames in new[] { receivedByServer, receivedByClient })
        {
            Assert.That(frames.Any(static frame => frame.Header.Chunk == (byte)'C'), Is.True);
            Assert.That(frames.Any(static frame => frame.Header.Chunk == (byte)'F'), Is.True);
            foreach (var frame in frames)
            {
                Assert.That(frame.Bytes.Span.SequenceEqual(frame.Expected), Is.True);
                Assert.That(frame.Message.Content.Equals(frame.Bytes), Is.True);
                Assert.That(frame.Message.Content.Span.SequenceEqual(frame.Expected), Is.True);
                Assert.That(frame.Message.Header, Is.EqualTo(frame.Header));
                Assert.That(UaTcpHeader.Read(frame.Message.Content.Span, int.MaxValue), Is.EqualTo(frame.Header));
                Assert.That(frame.Message.ResponseBody.IsEmpty, Is.True);
            }
        }
    }

    /// <summary>中止响应仍保留完整原帧，错误只结束对应等待者，下一请求成功后旧帧继续有效。</summary>
    [Test]
    public async Task AbortedResponseKeepsRawFrameAndDoesNotPoisonNextRequest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        UaTcpMessage? aborted = null;
        byte[]? original = null;
        using var observer = client.Channel!.ChannelReceived.Subscribe((_, args, _) =>
        {
            if (args.RequestInfo is UaTcpMessage { Header.Chunk: (byte)'A' } message)
            {
                aborted = message;
                original = message.Content.ToArray();
            }
            return ValueTask.CompletedTask;
        }, prepend: true);
        var pending = client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token).AsTask();
        var first = await peer.ReadRequestAsync(timeout.Token);
        await peer.AbortResponseAsync(first.RequestId, UaStatusCodes.BadRequestCancelledByClient,
            "The test peer aborted the response.", timeout.Token);
        var exception = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
        Assert.That(aborted, Is.Not.Null);
        Assert.That(aborted!.Exception, Is.SameAs(exception));
        Assert.That(aborted.ResponseBody.IsEmpty, Is.True);
        var next = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = peer.Endpoint }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo(peer.Endpoint));
        await client.DisposeAsync();
        Assert.That(aborted.Content.Span.SequenceEqual(original), Is.True);
        Assert.That(UaTcpHeader.Read(aborted.Content.Span, int.MaxValue), Is.EqualTo(aborted.Header));
    }

    /// <summary>等待租约放弃已完成响应时释放临时正文，但外部保留的独占原帧仍可读取。</summary>
    [Test]
    public void AbandonedWaitLeaseReleasesBodyAndPreservesObservedFrame()
    {
        const int frameLength = 128;
        using var pool = new WaitHandlePool<DeviceMessage>();
        using var adapter = new UaTcpDataHandleAdapter(frameLength);
        var wire = Frame((byte)'F', frameLength);
        var message = Parse(adapter, wire);
        var lease = pool.GetWaitDataAsync(out var sign);
        message.Sign = sign;
        message.ResponseBody = new byte[frameLength];
        Assert.That(pool.Set(message), Is.True);
        lease.Dispose();
        Assert.That(message.ResponseBody.IsEmpty, Is.True);
        Assert.That(message.Content.Span.SequenceEqual(wire), Is.True);
        Assert.That(message.Header, Is.EqualTo(UaTcpHeader.Read(wire, frameLength)));
    }

    /// <summary>等待者取消、拒绝投递和成功取走都释放各自缓冲，重复释放不改变外部保留的原始帧。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public void WaitLeaseOwnsOnlyItsBorrowedResponseBuffer(bool delivered)
    {
        const int frameLength = 128;
        using var pool = new WaitHandlePool<DeviceMessage>();
        var wire = Frame((byte)'F', frameLength);
        var lease = pool.GetWaitDataAsync(out var sign);
        using var buffer = UaMessageEncoding.CreateBuffer();
        buffer.Write(wire);
        var borrowed = buffer.Memory;
        using var message = new UaTcpMessage(UaTcpHeader.Read(wire, frameLength), wire) { Sign = sign };
        message.SetBorrowedResponse(borrowed, buffer);
        if (!delivered) lease.Dispose();
        Assert.That(pool.Set(message), Is.EqualTo(delivered));
        if (delivered) lease.Dispose();
        else message.Dispose();
        message.Dispose();
        Assert.That(buffer.Using, Is.False);
        Assert.That(borrowed.Span.IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
        Assert.That(message.ResponseBody.IsEmpty, Is.True);
        Assert.That(message.Content.Span.SequenceEqual(wire), Is.True);
    }

    /// <summary>构造合法长度的对称帧，固定正文便于识别输入改写和边界错位。</summary>
    private static byte[] Frame(byte chunk, int length)
    {
        var bytes = new byte[length];
        bytes.AsSpan().Fill((byte)37);
        new UaTcpHeader(UaTcpMessageType.Message, chunk, length).Write(bytes);
        return bytes;
    }

    /// <summary>走实际适配器过滤入口；预算窗口内只校验交付与消费完整性，不创建断言对象。</summary>
    private static UaTcpMessage Parse(UaTcpDataHandleAdapter adapter, ReadOnlyMemory<byte> bytes)
    {
        var reader = new BytesReader(bytes);
        try
        {
            if (!adapter.TryParseRequest(ref reader, out var message) || reader.BytesRemaining != 0)
                throw new InvalidOperationException("The complete UA frame was not consumed.");
            return message;
        }
        finally { reader.Dispose(); }
    }
}
