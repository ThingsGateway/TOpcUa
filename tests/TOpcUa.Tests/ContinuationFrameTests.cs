using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

using TouchSocket.Core;

namespace TOpcUa.Tests;

/// <summary>覆盖适配器、重组和真实接收观察器中的帧内容所有权。</summary>
[NonParallelizable]
public sealed class ContinuationFrameTests
{
    /// <summary>连续帧借用输入，只有显式副本可以在输入覆写后继续读取。</summary>
    [TestCase((byte)'C')]
    [TestCase((byte)'F')]
    public void FramesBorrowInputAndCopiesOwnStorage(byte chunk)
    {
        var wire = Frame(chunk, 8192);
        using var adapter = new UaTcpDataHandleAdapter(wire.Length);
        var message = Parse(adapter, wire);
        var original = message.CopyContent();
        Assert.That(MemoryMarshal.TryGetArray(message.Content, out var segment), Is.True);
        Assert.That(segment.Array, Is.SameAs(wire));
        wire.AsSpan().Fill(byte.MaxValue);
        Assert.That(original[3], Is.EqualTo(chunk));
        Assert.That(message.Content.Span.IndexOfAnyExcept(byte.MaxValue), Is.EqualTo(-1));
    }

    /// <summary>接收回调结束时解除借用引用，显式副本继续保存完整帧。</summary>
    [Test]
    public void ReleasedFrameKeepsOnlyExplicitCopy()
    {
        var wire = Frame((byte)'C', 8192);
        using var adapter = new UaTcpDataHandleAdapter(wire.Length);
        var message = Parse(adapter, wire);
        var original = message.CopyContent();
        message.ReleaseContent();
        wire.AsSpan().Fill(byte.MaxValue);
        Assert.That(message.Content.IsEmpty, Is.True);
        Assert.That(UaTcpHeader.Read(original, original.Length), Is.EqualTo(message.Header));
    }

    /// <summary>跨段帧复用连接工作区，扩容后的后继帧只暴露有效长度，显式副本保持不变。</summary>
    [Test]
    public void SegmentedFramesReuseBoundedStorageAndKeepExplicitCopies()
    {
        const int maximumLength = 65536;
        using var adapter = new UaTcpDataHandleAdapter(maximumLength);
        var firstWire = Frame((byte)'C', 8192);
        var first = Parse(adapter, Split(firstWire));
        var copy = first.CopyContent();
        firstWire.AsSpan().Clear();
        Assert.That(first.Content.Span.SequenceEqual(copy), Is.True);
        var largerWire = Frame((byte)'F', 32768);
        var larger = Parse(adapter, Split(largerWire));
        Assert.That(larger.Content.Span.SequenceEqual(largerWire), Is.True);
        Assert.That(MemoryMarshal.TryGetArray(larger.Content, out var workspace), Is.True);
        Assert.That(workspace.Array!.Length, Is.LessThanOrEqualTo(maximumLength));
        var nextWire = Frame((byte)'F', 1024);
        nextWire.AsSpan(8).Fill(73);
        var next = Parse(adapter, Split(nextWire));
        Assert.That(MemoryMarshal.TryGetArray(next.Content, out var reused), Is.True);
        Assert.That(reused.Array, Is.SameAs(workspace.Array));
        Assert.That(next.Content.Length, Is.EqualTo(nextWire.Length));
        Assert.That(next.Content.Span.SequenceEqual(nextWire), Is.True);
        Assert.That(copy[8], Is.EqualTo((byte)37));
    }

    /// <summary>固定大帧预热后每次只交付消息对象，禁止重新为跨段原始帧分配整块数组。</summary>
    [Test]
    public void WarmSegmentedFramesStayWithinAllocationBudget()
    {
        const int frameLength = 51112, iterations = 64;
        using var adapter = new UaTcpDataHandleAdapter(frameLength);
        var sequence = Split(Frame((byte)'F', frameLength));
        for (var index = 0; index < iterations; index++) Parse(adapter, sequence).ReleaseContent();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++) Parse(adapter, sequence).ReleaseContent();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThanOrEqualTo(iterations * 256));
    }

    /// <summary>异步观察器挂起或关闭适配器时当前帧仍有效，回调完成后解除引用且才解析后继帧。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AsyncObserverKeepsBorrowedFrameUntilCallbackCompletes(bool disposeDuringCallback)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var adapter = new UaTcpDataHandleAdapter(8192);
        var firstWire = Frame((byte)'C', 8192);
        var nextWire = Frame((byte)'F', 4096);
        nextWire.AsSpan(8).Fill(73);
        var first = new UaMessageSegment(firstWire.AsMemory(0, 4), 0);
        var middle = first.Append(firstWire.AsMemory(4));
        var nextHead = middle.Append(nextWire.AsMemory(0, 4));
        var last = nextHead.Append(nextWire.AsMemory(4));
        using var reader = new PooledBytesReader();
        reader.Reset(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UaTcpMessage? observed = null;
        var count = 0;
        adapter.ReceivedAsyncCallBack = async (_, request) =>
        {
            var message = (UaTcpMessage)request;
            if (++count == 1)
            {
                observed = message;
                entered.SetResult();
                await release.Task.WaitAsync(timeout.Token);
                Assert.That(message.Content.Span.SequenceEqual(firstWire), Is.True);
            }
            else
            {
                Assert.That(observed!.Content.IsEmpty, Is.True);
                Assert.That(message.Content.Span.SequenceEqual(nextWire), Is.True);
            }
        };
        var receiving = adapter.ReceivedInputAsync(reader);
        await entered.Task.WaitAsync(timeout.Token);
        try
        {
            Assert.That(count, Is.EqualTo(1));
            Assert.That(observed!.Content.Span.SequenceEqual(firstWire), Is.True);
            if (disposeDuringCallback) adapter.Dispose();
            Assert.That(observed.Content.Span.SequenceEqual(firstWire), Is.True);
        }
        finally
        {
            release.TrySetResult();
            await receiving.AsTask().WaitAsync(timeout.Token);
        }
        Assert.That(observed!.Content.IsEmpty, Is.True);
        Assert.That(count, Is.EqualTo(disposeDuringCallback ? 1 : 2));
    }

    /// <summary>回调失败或取消同样解除原始帧引用，后继独立解析仍取得完整内容。</summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task FailedObserverReleasesBorrowedFrame(bool asynchronous, bool canceled)
    {
        using var adapter = new UaTcpDataHandleAdapter(8192);
        var wire = Frame((byte)'F', 8192);
        using var reader = new PooledBytesReader();
        reader.Reset(Split(wire));
        UaTcpMessage? observed = null;
        adapter.ReceivedAsyncCallBack = async (_, request) =>
        {
            observed = (UaTcpMessage)request;
            if (asynchronous) await Task.Yield();
            if (canceled) throw new TaskCanceledException();
            throw new InvalidOperationException("The observer failed.");
        };
        if (canceled) await Assert.ThrowsAsync<TaskCanceledException>(async () => await adapter.ReceivedInputAsync(reader));
        else await Assert.ThrowsAsync<InvalidOperationException>(async () => await adapter.ReceivedInputAsync(reader));
        Assert.That(observed!.Content.IsEmpty, Is.True);
        var next = Parse(adapter, Split(wire));
        Assert.That(next.Content.Span.SequenceEqual(wire), Is.True);
    }

    /// <summary>真实通道的异步观察器挂起时保留帧，等待取消或连接关闭不会提前回收原始输入。</summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task ChannelObserverRetainsFrameThroughRequestCancellationAndDisconnect(bool cancelRequest, bool closeConnection)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        UaTcpMessage? observed = null;
        byte[]? copy = null;
        using var observer = client.Channel!.ChannelReceived.Subscribe(async (_, args, _) =>
        {
            if (observed != null || args.RequestInfo is not UaTcpMessage { Header.Type: UaTcpMessageType.Message } message) return;
            observed = message;
            copy = message.CopyContent();
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(timeout.Token);
                completed.TrySetResult(message.Content.Span.SequenceEqual(copy));
            }
            catch (Exception exception) { completed.TrySetException(exception); }
        }, prepend: true);
        var pending = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = peer.Endpoint }, requestCancellation.Token).AsTask();
        try
        {
            await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
            await entered.Task.WaitAsync(timeout.Token);
            Assert.That(pending.IsCompleted, Is.False);
            Assert.That(observed!.Content.Span.SequenceEqual(copy), Is.True);
            if (cancelRequest)
            {
                requestCancellation.Cancel();
                Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
            }
            if (closeConnection)
                await ((IClientChannel)client.Channel!).CloseTransportAsync("The observer lifetime test closed its channel.");
            Assert.That(observed.Content.Span.SequenceEqual(copy), Is.True);
        }
        finally { release.TrySetResult(); }
        Assert.That(await completed.Task.WaitAsync(timeout.Token), Is.True);
        if (closeConnection)
            Assert.That(async () => await pending, Throws.InstanceOf<Exception>());
        else if (!cancelRequest)
            Assert.That((await pending).Endpoints![0].EndpointUrl, Is.EqualTo(peer.Endpoint));
        if (!closeConnection)
        {
            var following = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = peer.Endpoint }, timeout.Token).AsTask();
            await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
            Assert.That((await following).Endpoints![0].EndpointUrl, Is.EqualTo(peer.Endpoint));
        }
        while (!observed!.Content.IsEmpty) await Task.Delay(10, timeout.Token);
        Assert.That(UaTcpHeader.Read(copy!, copy!.Length), Is.EqualTo(observed.Header));
        Assert.That(observed.Response, Is.Null);
    }

    /// <summary>多块租赁正文在输入覆写和连接清理后保持有效，消费结束时清空整块归还数组。</summary>
    [TestCase(17, 32769)]
    [TestCase(4097, 37)]
    public void BorrowedSecureBodySurvivesConnectionCleanupUntilDisposed(int prefixLength, int finalLength)
    {
        const uint channelId = 7, tokenId = 9, requestId = 11;
        var sender = new UaSecureConversation(131072) { ChannelId = channelId, TokenId = tokenId };
        var receiver = new UaSecureConversation(131072) { ChannelId = channelId, TokenId = tokenId };
        var prefix = new byte[prefixLength];
        prefix.AsSpan().Fill(37);
        var suffix = new byte[finalLength];
        suffix.AsSpan().Fill(73);
        try
        {
            var wire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', requestId, prefix);
            using var first = receiver.DecodeBorrowedChunk(new(UaTcpHeader.Read(wire, wire.Length), wire));
            Assert.That(first.Body, Is.Null);
            wire.AsSpan().Clear();
            wire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', requestId, suffix);
            var result = receiver.DecodeBorrowedChunk(new(UaTcpHeader.Read(wire, wire.Length), wire));
            try
            {
                Assert.That(result.RentedBody, Is.Not.Null);
                wire.AsSpan().Clear();
                receiver.Clear();
                Assert.That(result.Body!.Value.Span[..prefixLength].SequenceEqual(prefix), Is.True);
                Assert.That(result.Body.Value.Span[prefixLength..].SequenceEqual(suffix), Is.True);
            }
            finally { result.Dispose(); }
            Assert.That(result.RentedBody!.AsSpan().IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
        }
        finally
        {
            sender.Clear();
            receiver.Clear();
        }
    }

    /// <summary>借用的中间帧在回调内复制入重组存储，输入覆写和清理不污染完整正文。</summary>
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
            Assert.That(segment.Array, Is.SameAs(wire));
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

    /// <summary>半帧不交付，粘连帧准确消费对应切片，显式副本在输入覆写后保持稳定。</summary>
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
            var prefixCopy = prefix.CopyContent();
            var finalCopy = final.CopyContent();
            combined.AsSpan().Clear();
            Assert.That(prefixCopy, Is.EqualTo(first));
            Assert.That(finalCopy, Is.EqualTo(last));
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

    /// <summary>公开适配器借用连续输入，观察者选择保留的副本不受后继输入覆盖。</summary>
    [TestCase(8192)]
    [TestCase(65536)]
    public async Task BuiltInAdapterPreservesExplicitFrameCopies(int length)
    {
        await using var client = new UaClient();
        using var adapter = (UaTcpDataHandleAdapter)client.GetDataAdapter();
        var wire = Frame((byte)'C', length);
        var retained = Parse(adapter, wire);
        var expected = retained.CopyContent();
        wire.AsSpan(8).Fill(byte.MaxValue);
        var next = Parse(adapter, wire);
        var nextCopy = next.CopyContent();
        wire.AsSpan().Clear();
        Assert.That(UaTcpHeader.Read(expected, length), Is.EqualTo(retained.Header));
        Assert.That(expected[8], Is.EqualTo((byte)37));
        Assert.That(nextCopy[8], Is.EqualTo(byte.MaxValue));
    }

    /// <summary>观察器显式复制两端完整帧，分块和续期后副本有效，原消息解除借用引用。</summary>
    [TestCase(MessageSecurityMode.None)]
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task ReceiveObserversCanRetainFrameCopiesAcrossLaterTraffic(MessageSecurityMode mode)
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
        var receivedByServer = new ConcurrentQueue<(UaTcpMessage Message, byte[] Bytes, UaTcpHeader Header)>();
        using var serverObserver = server.Channel!.ChannelReceived.Subscribe((_, args, _) =>
        {
            if (args.RequestInfo is UaTcpMessage { Header.Type: UaTcpMessageType.Message } message)
                receivedByServer.Enqueue((message, message.CopyContent(), message.Header));
            return ValueTask.CompletedTask;
        }, prepend: true);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = security?.Clock ?? TimeProvider.System,
            Security = security?.ClientOptions(mode)
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        var receivedByClient = new ConcurrentQueue<(UaTcpMessage Message, byte[] Bytes, UaTcpHeader Header)>();
        using var clientObserver = client.Channel!.ChannelReceived.Subscribe((_, args, _) =>
        {
            if (args.RequestInfo is UaTcpMessage { Header.Type: UaTcpMessageType.Message or UaTcpMessageType.Open } message)
                receivedByClient.Enqueue((message, message.CopyContent(), message.Header));
            return ValueTask.CompletedTask;
        }, prepend: true);
        await client.OpenSessionAsync(timeout.Token);
        await client.RenewSecureChannelAsync(timeout.Token);
        for (var round = 0; round < 4; round++)
        {
            var bytes = new byte[payloadLength];
            bytes.AsSpan().Fill((byte)(round + 1));
            var written = await client.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[]
                { new WriteValue { NodeId = nodeId, AttributeId = UaAttributeIds.Value,
                    Value = new(new UaVariant(UaBuiltInType.ByteString, bytes)) } }
            }, timeout.Token);
            Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            var read = await client.ReadAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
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
                Assert.That(frame.Message.Content.IsEmpty, Is.True);
                Assert.That(frame.Message.Header, Is.EqualTo(frame.Header));
                Assert.That(UaTcpHeader.Read(frame.Bytes, int.MaxValue), Is.EqualTo(frame.Header));
                Assert.That(frame.Message.Response, Is.Null);
            }
        }
    }

    /// <summary>异步方法持有解码输入时继续接收后续帧，明文与加密的单块、多块参数均保持独占内容。</summary>
    [TestCase(MessageSecurityMode.None, 4096)]
    [TestCase(MessageSecurityMode.None, 96000)]
    [TestCase(MessageSecurityMode.Sign, 4096)]
    [TestCase(MessageSecurityMode.Sign, 96000)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, 4096)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, 96000)]
    public async Task SuspendedServerMethodKeepsOwnedArgumentsThroughLaterFrames(MessageSecurityMode mode, int length)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var security = mode == MessageSecurityMode.None ? null : new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, security?.Clock)
        {
            Security = security?.ServerOptions(mode)
        };
        var entered = new TaskCompletionSource<UaMethodContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var methodId = new UaNodeId("Observed.Await", 1);
        var valueId = new UaNodeId("Observed.Traffic", 1);
        var inputId = new UaNodeId("Observed.Await.InputArguments", 1);
        var outputId = new UaNodeId("Observed.Await.OutputArguments", 1);
        server.AddressSpace.AddNode(new(valueId, NodeClass.Variable, new(1, "Traffic"), default,
            UaNodeIds.ByteString, new(new UaVariant(UaBuiltInType.ByteString, new byte[length])), true));
        server.AddressSpace.AddMethod(UaNodeIds.ObjectsFolder, new(methodId, NodeClass.Method, new(1, "Await"), default,
            method: new(new[]
            {
                new Argument { Name = "Bytes", DataType = UaNodeIds.ByteString, ValueRank = UaValueRanks.Scalar },
                new Argument { Name = "Extension", DataType = UaNodeIds.BaseDataType, ValueRank = UaValueRanks.Scalar }
            }, Array.Empty<Argument>(), async (context, cancellationToken) =>
            {
                entered.TrySetResult(context);
                await release.Task.WaitAsync(cancellationToken);
                return new CallMethodResult();
            })), inputId, outputId);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = security?.Clock ?? TimeProvider.System,
            Security = security?.ClientOptions(mode)
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var bytes = new byte[length];
        bytes.AsSpan().Fill(37);
        var expectedName = new string('x', length);
        var extension = UaMessageEncoding.EncodeExtension(new Argument { Name = expectedName });
        var pending = client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = UaNodeIds.ObjectsFolder, MethodId = methodId, InputArguments = new[]
            {
                new UaVariant(UaBuiltInType.ByteString, bytes), new UaVariant(UaBuiltInType.ExtensionObject, extension)
            }
        } }
        }, timeout.Token).AsTask();
        UaMethodContext saved;
        try
        {
            saved = await entered.Task.WaitAsync(timeout.Token);
            bytes.AsSpan().Fill(73);
            extension.Body!.AsSpan().Clear();
            for (var round = 0; round < 4; round++)
            {
                var traffic = new byte[length];
                traffic.AsSpan().Fill((byte)(round + 1));
                var written = await client.WriteAsync(new WriteRequest
                {
                    NodesToWrite = new[] { new WriteValue
                {
                    NodeId = valueId, AttributeId = UaAttributeIds.Value,
                    Value = new(new UaVariant(UaBuiltInType.ByteString, traffic))
                } }
                }, timeout.Token);
                Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
                var read = await client.ReadAsync(new ReadRequest
                {
                    TimestampsToReturn = TimestampsToReturn.Neither,
                    NodesToRead = new[] { new ReadValueId { NodeId = valueId, AttributeId = UaAttributeIds.Value } }
                }, timeout.Token);
                Assert.That(read.Results![0].Value!.Value.Value, Is.EqualTo(traffic));
            }
            Assert.That(pending.IsCompleted, Is.False);
            Assert.That(((byte[])saved.InputArguments.Span[0].Value!).AsSpan().IndexOfAnyExcept((byte)37), Is.EqualTo(-1));
            var captured = (UaExtensionObject)saved.InputArguments.Span[1].Value!;
            Assert.That(((Argument)UaMessageEncoding.DecodeExtension(captured)!).Name, Is.EqualTo(expectedName));
        }
        finally { release.TrySetResult(); }
        Assert.That((await pending).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        await client.DisposeAsync();
        await server.DisposeAsync();
        Assert.That(((byte[])saved.InputArguments.Span[0].Value!).AsSpan().IndexOfAnyExcept((byte)37), Is.EqualTo(-1));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension((UaExtensionObject)saved.InputArguments.Span[1].Value!)!).Name,
            Is.EqualTo(expectedName));
    }

    /// <summary>中止响应只结束对应等待者，下一请求成功后观察器显式副本继续有效。</summary>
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
                original = message.CopyContent();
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
        Assert.That(aborted.Response, Is.Null);
        var next = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = peer.Endpoint }, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo(peer.Endpoint));
        await client.DisposeAsync();
        Assert.That(aborted.Content.IsEmpty, Is.True);
        Assert.That(UaTcpHeader.Read(original!, int.MaxValue), Is.EqualTo(aborted.Header));
    }

    /// <summary>等待租约放弃已完成响应时释放模型，观察器显式副本仍可读取。</summary>
    [Test]
    public void AbandonedWaitLeaseReleasesBodyAndPreservesObservedFrame()
    {
        const int frameLength = 128;
        using var pool = new TUtility.AsyncWaitPool<UaTcpMessage>();
        using var adapter = new UaTcpDataHandleAdapter(frameLength);
        var wire = Frame((byte)'F', frameLength);
        var message = Parse(adapter, wire);
        var lease = pool.GetWaitDataAsync(out var sign);
        message.Sign = sign;
        message.Response = new ReadResponse();
        var copy = message.CopyContent();
        Assert.That(pool.Set(message), Is.True);
        lease.Dispose();
        message.ReleaseContent();
        Assert.That(message.Response, Is.Null);
        Assert.That(copy, Is.EqualTo(wire));
        Assert.That(message.Header, Is.EqualTo(UaTcpHeader.Read(wire, frameLength)));
    }

    /// <summary>旧等待租约在复用后拒绝迟到结果，清理旧帧不能释放下一请求模型。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public void WaitLeaseOwnsOnlyItsDecodedResponse(bool delivered)
    {
        const int frameLength = 128;
        using var pool = new TUtility.AsyncWaitPool<UaTcpMessage>();
        var wire = Frame((byte)'F', frameLength);
        var lease = pool.GetWaitDataAsync(out var sign);
        using var message = new UaTcpMessage(UaTcpHeader.Read(wire, frameLength), wire) { Sign = sign };
        message.Response = new ReadResponse();
        if (!delivered) lease.Dispose();
        Assert.That(pool.Set(message), Is.EqualTo(delivered));
        if (delivered) lease.Dispose();
        else message.Dispose();
        message.Dispose();
        Assert.That(message.Response, Is.Null);
        Assert.That(message.Content.Span.SequenceEqual(wire), Is.True);
        using var following = pool.GetWaitDataAsync(out var nextSign);
        using var next = new UaTcpMessage { Sign = nextSign, Response = new ReadResponse() };
        Assert.That(lease.Set(message), Is.False);
        Assert.That(following.Set(next), Is.True);
        message.Dispose();
        Assert.That(following.TakeCompletedData(), Is.SameAs(next));
        Assert.That(next.Response, Is.Not.Null);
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
        => Parse(adapter, new ReadOnlySequence<byte>(bytes));

    /// <summary>从分段输入调用同一生产过滤入口，返回前不复制结果或改变读取器存储。</summary>
    private static UaTcpMessage Parse(UaTcpDataHandleAdapter adapter, ReadOnlySequence<byte> bytes)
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

    /// <summary>把固定头拆开，保证每次测试都会经过跨段拼接路径。</summary>
    private static ReadOnlySequence<byte> Split(byte[] wire)
    {
        var first = new UaMessageSegment(wire.AsMemory(0, 4), 0);
        var last = first.Append(wire.AsMemory(4));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }
}
