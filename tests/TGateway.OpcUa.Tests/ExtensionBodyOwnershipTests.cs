using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>扩展正文的延后物化必须保持公共数组身份、修改可见性、配额和真实接收所有权。</summary>
[NonParallelizable]
public sealed class ExtensionBodyOwnershipTests
{
    /// <summary>大正文足以进入延后路径，同时保持并发和分块用例成本有界。</summary>
    private const int PayloadLength = 24 * 1024;

    /// <summary>公开读取器仍必须取得独立数组，后继输入修改不能污染已经返回的扩展。</summary>
    [Test]
    public void PublicReaderKeepsImmediateOwnedBody()
    {
        var original = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('x', PayloadLength) });
        var wire = Encode(original);
        var reader = new UaBinaryReader(wire);
        var decoded = reader.ReadExtensionObject();
        reader.EnsureEnd();
        Array.Clear(wire);
        Assert.That(decoded.Body, Is.EqualTo(original.Body));
        Assert.That(decoded.Body, Is.Not.SameAs(original.Body));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(decoded)!).Name, Has.Length.EqualTo(PayloadLength));
    }

    /// <summary>未知、Binary和XML正文在公开物化后保留原始引用合同，with替换只影响其目标副本。</summary>
    [TestCase((byte)UaExtensionObjectEncodings.Binary)]
    [TestCase((byte)UaExtensionObjectEncodings.Xml)]
    public void DeferredCopiesKeepPublicReferenceAndRecordSemantics(byte encoding)
    {
        var source = new byte[PayloadLength];
        source[0] = 1;
        var decoded = ReadOwned(Encode(new UaExtensionObject(new UaNodeId("vendor-body", 1), encoding, source)));
        var copy = decoded;
        var changedId = decoded with { EncodingId = new UaNodeId("other", 1) };
        var bytes = decoded.Body!;
        var sameBody = new UaExtensionObject(decoded.EncodingId, encoding, bytes);
        Assert.That(copy.Body, Is.SameAs(bytes));
        Assert.That(changedId.Body, Is.SameAs(bytes));
        Assert.That(decoded.Equals(copy), Is.True);
        Assert.That(decoded.Equals(sameBody), Is.True);
        Assert.That(decoded.GetHashCode(), Is.EqualTo(sameBody.GetHashCode()));
        Assert.That(decoded.Equals(new UaExtensionObject(decoded.EncodingId, encoding, bytes.AsSpan().ToArray())), Is.False);
        decoded.Deconstruct(out var id, out var kind, out var deconstructed);
        Assert.That(id, Is.EqualTo(decoded.EncodingId));
        Assert.That(kind, Is.EqualTo(encoding));
        Assert.That(deconstructed, Is.SameAs(bytes));
        bytes[0] = 7;
        Assert.That(copy.Body![0], Is.EqualTo(7));
        var replacement = decoded with { Body = new byte[] { 3 } };
        Assert.That(replacement.Body, Is.EqualTo(new byte[] { 3 }));
        Assert.That(decoded.Body![0], Is.EqualTo(7));
        Assert.That((decoded with { Body = null }).Body, Is.Null);
    }

    /// <summary>并发首次访问只发布一个公共数组，浅副本不能各自取得会分叉的可变正文。</summary>
    [Test]
    public async Task ConcurrentBodyReadersShareOnePublishedArray()
    {
        var value = ReadOwned(Encode(new UaExtensionObject(new UaNodeId("concurrent", 1),
            (byte)UaExtensionObjectEncodings.Binary, new byte[PayloadLength])));
        using var gate = new ManualResetEventSlim();
        var reads = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            return value.Body;
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(reads);
        foreach (var bytes in results) Assert.That(bytes, Is.SameAs(results[0]));
        results[0]![0] = 9;
        Assert.That(value.Body![0], Is.EqualTo(9));
    }

    /// <summary>不调用Body即可解码已知大扩展；公开数组修改后再次解码必须观察最新正文。</summary>
    [Test]
    public void DirectDecodeAvoidsRawCopyAndObservesLaterPublicMutation()
    {
        var model = new Argument { Name = new string('a', PayloadLength) };
        var encoded = UaMessageEncoding.EncodeExtension(model);
        var decoded = ReadOwned(Encode(encoded));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(decoded)!).Name, Is.EqualTo(model.Name));
        var changed = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('b', PayloadLength) });
        Assert.That(changed.Body, Has.Length.EqualTo(encoded.Body!.Length));
        changed.Body!.CopyTo(decoded.Body!, 0);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(decoded)!).Name, Does.StartWith("b"));
    }

    /// <summary>XML正文也从稳定切片解码，公开数组物化后的修改仍由后续解码观察。</summary>
    [Test]
    public void DeferredReadXmlBodyObservesPublicMutation()
    {
        var encoded = UaXmlEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) });
        var decoded = ReadOwned(Encode(encoded));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(decoded)!).Name, Has.Length.EqualTo(PayloadLength));
        var changed = UaXmlEncoding.EncodeExtension(new Argument { Name = new string('b', PayloadLength) });
        Assert.That(changed.Body, Has.Length.EqualTo(encoded.Body!.Length));
        changed.Body!.CopyTo(decoded.Body!, 0);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(decoded)!).Name, Does.StartWith("b"));
    }

    /// <summary>统计保留量不能物化正文，必须包含切片背后的完整数组和延后载体。</summary>
    [Test]
    public void DeferredReadBudgetCountsWholeFrameWithoutMaterialization()
    {
        var wire = Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }));
        var frame = new byte[wire.Length + 1536];
        wire.CopyTo(frame, 1024);
        var reader = new UaBinaryReader(frame.AsMemory(1024, wire.Length), null, true);
        var extension = reader.ReadExtensionObject();
        reader.EnsureEnd();
        var variant = new UaVariant(UaBuiltInType.ExtensionObject, extension);
        _ = UaValueOperations.RetainedBytes(variant);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var retained = UaValueOperations.RetainedBytes(variant);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
        Assert.That(retained, Is.GreaterThanOrEqualTo(frame.Length));
        Assert.That(extension.Body, Is.EqualTo(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }).Body));
        var materialized = UaValueOperations.RetainedBytes(variant);
        Assert.That(materialized, Is.LessThan(retained));
        Assert.That(materialized, Is.GreaterThan(extension.Body!.Length));
    }

    /// <summary>很小的响应切片不能让扩展长期持有巨大的父数组，门槛使用真实底层容量。</summary>
    [Test]
    public void DeferredReadSmallSliceDoesNotRetainLargeParentArray()
    {
        var wire = Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }));
        var frame = new byte[wire.Length * 4];
        wire.CopyTo(frame, 1024);
        var reader = new UaBinaryReader(frame.AsMemory(1024, wire.Length), null, true);
        var extension = reader.ReadExtensionObject();
        reader.EnsureEnd();
        var stored = new UaVariant(UaBuiltInType.ExtensionObject, extension);
        var retained = UaValueOperations.RetainedBytes(stored);
        Assert.That(retained, Is.LessThan(wire.Length * 2));
        Array.Clear(frame);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(extension)!).Name, Has.Length.EqualTo(PayloadLength));
    }

    /// <summary>扩展快照取得独立正文，后续修改副本不影响原始接收值及其内容比较。</summary>
    [Test]
    public void DeferredReadCloneSeparatesMutableBodyAndKeepsValueChecks()
    {
        var original = ReadOwned(Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) })));
        var context = new UaValueOperationContext();
        var clone = UaValueOperations.Clone(ref context, original);
        Assert.That(clone.Body, Is.Not.SameAs(original.Body));
        Assert.That(UaValueOperations.ContentEquals(ref context, original, clone), Is.True);
        var changed = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('c', PayloadLength) });
        changed.Body!.CopyTo(clone.Body!, 0);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(original)!).Name, Does.StartWith("a"));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(clone)!).Name, Does.StartWith("c"));
        Assert.That(UaValueOperations.ContentEquals(ref context, original, clone), Is.False);
    }

    /// <summary>深复制只分配独立结果，原始延后正文不应为了复制再分配第二份数组。</summary>
    [Test]
    public void DeferredReadCloneCopiesOnlyDestinationBody()
    {
        var wire = Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }));
        var context = new UaValueOperationContext();
        _ = UaValueOperations.Clone(ref context, ReadOwned(wire));
        var original = ReadOwned(wire);
        context = new UaValueOperationContext();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var clone = UaValueOperations.Clone(ref context, original);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(PayloadLength + 512));
        Assert.That(clone.Body, Is.EqualTo(original.Body));
        Assert.That(clone.Body, Is.Not.SameAs(original.Body));
    }

    /// <summary>比较完整稳定切片即可确定内容，不能物化任意一侧的公共正文数组。</summary>
    [Test]
    public void DeferredReadComparisonAvoidsBothBodyCopies()
    {
        var wire = Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }));
        var warm = ReadOwned(wire);
        var context = new UaValueOperationContext();
        _ = UaValueOperations.ContentEquals(ref context, warm, warm);
        var left = ReadOwned(wire);
        var right = ReadOwned(wire);
        context = new UaValueOperationContext();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var equal = UaValueOperations.ContentEquals(ref context, left, right);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(equal, Is.True);
        Assert.That(allocated, Is.LessThan(PayloadLength / 4));
        Assert.That(left.Body, Is.Not.SameAs(right.Body));
    }

    /// <summary>原文转发直接写入预分配目标，保存扩展对象不要求先产生公开正文副本。</summary>
    [Test]
    public void DeferredReadEncodingAvoidsIntermediateBodyCopy()
    {
        var wire = Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }));
        _ = Encode(ReadOwned(wire));
        var value = ReadOwned(wire);
        var output = new ArrayBufferWriter<byte>(wire.Length);
        var writer = new UaBinaryWriter(output);
        var before = GC.GetAllocatedBytesForCurrentThread();
        writer.WriteExtensionObject(value);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(PayloadLength / 4));
        Assert.That(output.WrittenSpan.SequenceEqual(wire), Is.True);
    }

    /// <summary>比较与转发的快路径不能缓存旧内容，公开正文修改必须影响后续复制和编码。</summary>
    [Test]
    public void DeferredReadOperationsObserveMaterializedMutation()
    {
        var wire = Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }));
        var left = ReadOwned(wire);
        var right = ReadOwned(wire);
        var context = new UaValueOperationContext();
        Assert.That(UaValueOperations.ContentEquals(ref context, left, right), Is.True);
        var changed = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('b', PayloadLength) });
        changed.Body!.CopyTo(right.Body!, 0);
        context = new UaValueOperationContext();
        Assert.That(UaValueOperations.ContentEquals(ref context, left, right), Is.False);
        var clone = UaValueOperations.Clone(ref context, right);
        Assert.That(clone.Body, Is.EqualTo(changed.Body));
        Assert.That(Encode(right), Is.EqualTo(Encode(changed)));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(left)!).Name, Does.StartWith("a"));
    }

    /// <summary>快路径仍在复制、比较及编码前拒绝超长正文，不能因为未物化数组而绕过配额。</summary>
    [TestCase("Clone")]
    [TestCase("Compare")]
    [TestCase("Encode")]
    public void DeferredReadOperationsKeepByteStringQuota(string operation)
    {
        var extension = ReadOwned(Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) })));
        var limits = new UaEncodingLimits(maxByteStringLength: PayloadLength / 2);
        var context = new UaValueOperationContext(limits);
        var exception = Assert.Throws<UaException>(() =>
        {
            if (operation == "Clone") _ = UaValueOperations.Clone(ref context, extension);
            else if (operation == "Compare") _ = UaValueOperations.ContentEquals(ref context, extension, extension);
            else _ = Encode(extension, limits);
        });
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>两份正文的累计扫描预算分别计量，相等或共享底层数组不能取消第二份配额。</summary>
    [Test]
    public void DeferredReadComparisonKeepsSharedByteBudget()
    {
        var extension = ReadOwned(Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) })));
        var limits = new UaEncodingLimits(maxMessageLength: PayloadLength * 3 / 2, maxByteStringLength: PayloadLength * 3 / 2);
        var context = new UaValueOperationContext(limits);
        Assert.That(Assert.Throws<UaException>(() => UaValueOperations.ContentEquals(ref context, extension, extension))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>空引用与零长度正文在内部视图仍有不同存在位，不能把null数组转换为空Memory。</summary>
    [Test]
    public void DeferredReadOperationsDistinguishNullEmptyAndAbsent()
    {
        var absent = default(UaExtensionObject);
        var missing = new UaExtensionObject(new UaNodeId("empty", 1), (byte)UaExtensionObjectEncodings.Binary);
        var empty = missing with { Body = Array.Empty<byte>() };
        Assert.That(absent.EncodedBody.HasValue, Is.False);
        Assert.That(missing.EncodedBody.HasValue, Is.False);
        Assert.That(empty.EncodedBody.HasValue, Is.True);
        var context = new UaValueOperationContext();
        Assert.That(UaValueOperations.ContentEquals(ref context, missing, empty), Is.False);
        Assert.That(UaValueOperations.Clone(ref context, missing).Body, Is.Null);
        Assert.That(Encode(absent), Is.Not.Empty);
        Assert.That(ReadOwned(Encode(missing)).Body, Is.Null);
        Assert.That(ReadOwned(Encode(empty)).Body, Is.Empty);
    }

    /// <summary>公开数组发布后释放对旧整帧的引用，长期保留扩展不能连带保留原响应。</summary>
    [Test]
    public void DeferredReadMaterializationReleasesOriginalFrame()
    {
        var (extension, frame) = CreateRetainedFrame();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(frame.IsAlive, Is.True);
        Assert.That(extension.Body, Has.Length.GreaterThanOrEqualTo(PayloadLength));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(frame.IsAlive, Is.False);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(extension)!).Name, Has.Length.EqualTo(PayloadLength));
    }

    /// <summary>隔离创建栈帧，GC验证期间只有延后载体能够强引用原始响应数组。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaExtensionObject Extension, WeakReference Frame) CreateRetainedFrame()
    {
        var wire = Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }));
        return (ReadOwned(wire), new WeakReference(wire));
    }

    /// <summary>大正文延后路径避免再分配原始数组，功能验证仍完整读取其已知模型。</summary>
    [Test]
    public void DeferredReadKeepsLargeBodyAllocationBelowQuarterPayload()
    {
        var wire = Encode(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('a', PayloadLength) }));
        _ = ReadOwned(wire);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var value = ReadOwned(wire);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(PayloadLength / 4));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(value)!).Name, Has.Length.EqualTo(PayloadLength));
    }

    /// <summary>相同消息配额在公开与内部读取器均先拒绝过长字段，异常不改变后续独立读取。</summary>
    [Test]
    public void DeferredReadPreservesByteLimitAndTrailingValidation()
    {
        var wire = Encode(new UaExtensionObject(new UaNodeId("bounded", 1), (byte)UaExtensionObjectEncodings.Binary, new byte[256]));
        var limits = new UaEncodingLimits(maxMessageLength: wire.Length, maxByteStringLength: 128);
        Assert.That(Assert.Throws<UaException>(() => ReadOwned(wire, limits))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(ReadOwned(wire).Body, Has.Length.EqualTo(256));
        Assert.That(Assert.Throws<UaException>(() => ReadOwned(wire[..^1]))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        var appended = new byte[wire.Length + 1];
        wire.CopyTo(appended, 0);
        Assert.That(Assert.Throws<UaException>(() => ReadOwned(appended))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>空正文和空引用在内部与公开入口都保留独立的协议含义。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DeferredReadPreservesNullAndEmpty(bool empty)
    {
        var value = ReadOwned(Encode(new UaExtensionObject(new UaNodeId("empty", 1), (byte)UaExtensionObjectEncodings.Binary,
            empty ? Array.Empty<byte>() : null)));
        if (empty) Assert.That(value.Body, Is.Empty);
        else Assert.That(value.Body, Is.Null);
    }

    /// <summary>真实多块响应跨后继接收及客户端关闭后仍可解码，公开修改只影响当前响应。</summary>
    [Test]
    public async Task ClientKeepsDeferredBodyThroughLaterFramesAndClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var encoded = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('x', PayloadLength) });
        var pending = client.PublishAsync(new PublishRequest(), timeout.Token).AsTask();
        var request = await peer.ReadRequestAsync(timeout.Token);
        await peer.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, new PublishResponse
        {
            ResponseHeader = new ResponseHeader { RequestHandle = request.Request.RequestHeader.RequestHandle },
            SubscriptionId = 1,
            NotificationMessage = new NotificationMessage { SequenceNumber = 1, NotificationData = new[] { encoded } }
        }, timeout.Token);
        var response = await pending;
        var saved = response.NotificationMessage.NotificationData![0];
        for (var index = 0; index < 4; index++)
        {
            var next = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = "urn:later:" + index }, timeout.Token).AsTask();
            var incoming = await peer.ReadRequestAsync(timeout.Token);
            await peer.ReplyEndpointsAsync(incoming, timeout.Token);
            Assert.That((await next).Endpoints![0].EndpointUrl, Is.EqualTo("urn:later:" + index));
        }
        peer.CloseConnection();
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(saved)!).Name, Has.Length.EqualTo(PayloadLength));
        var changed = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('y', PayloadLength) });
        changed.Body!.CopyTo(saved.Body!, 0);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(saved)!).Name, Does.StartWith("y"));
        Assert.That(encoded.Body, Is.Not.EqualTo(saved.Body));
    }

    /// <summary>通过已有内部接收语义进入候选路径，所有测试仍要求完整消费输入。</summary>
    private static UaExtensionObject ReadOwned(byte[] wire, UaEncodingLimits? limits = null)
    {
        var reader = new UaBinaryReader(wire, limits, true);
        var value = reader.ReadExtensionObject();
        reader.EnsureEnd();
        return value;
    }

    /// <summary>公共编码器提供完整扩展字段，省略服务外层但保留类型和长度前缀。</summary>
    private static byte[] Encode(UaExtensionObject value, UaEncodingLimits? limits = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, limits);
        writer.WriteExtensionObject(value);
        return buffer.WrittenSpan.ToArray();
    }
}
