using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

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

    /// <summary>规则历史页只持有数值列和事务线字节，各次解码可分别修改，公开数组接管后的写入对后续读取可见。</summary>
    [Test]
    public void RegularHistoryBodyKeepsOwnedColumnsAndIndependentDecodes()
    {
        const int count = 1000;
        var start = DateTime.UnixEpoch;
        var values = Enumerable.Range(0, count).Select(i => new UaDataValue(
            UaVariant.FromDouble(i == 0 ? -0.0 : BitConverter.Int64BitsToDouble(0x7ff8000000000000L + i)),
            SourceTimestamp: start.AddTicks(-7L * i), ServerTimestamp: start)).ToArray();
        var info = new ModificationInfo { UserName = "历史", UpdateType = HistoryUpdateType.Delete, ModificationTime = start };
        var wire = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        { DataValues = values, ModificationInfos = Enumerable.Repeat(info, count).ToArray() });
        var cache = new UaResponseBodyCache();
        var saved = Capture(cache, wire.EncodingId, wire.Body!);
        cache.Retire();
        var retained = UaValueOperations.RetainedBytes(new UaVariant(UaBuiltInType.ExtensionObject, saved));
        var first = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(saved)!;
        first.DataValues![0] = default;
        first.ModificationInfos![count - 1] = default;
        var second = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(saved)!;
        Assert.That(BitConverter.DoubleToInt64Bits(second.DataValues![0].Value!.Value.GetDouble()), Is.EqualTo(long.MinValue));
        Assert.That(BitConverter.DoubleToInt64Bits(second.DataValues[count - 1].Value!.Value.GetDouble()),
            Is.EqualTo(0x7ff8000000000000L + count - 1));
        Assert.That(second.DataValues[count - 1].SourceTimestamp, Is.EqualTo(start.AddTicks(-7L * (count - 1))));
        Assert.That(second.ModificationInfos![count - 1].UserName, Is.EqualTo(info.UserName));
        Assert.That(saved.Body, Is.EqualTo(wire.Body));
        Assert.That(saved.Body, Is.SameAs(saved.Body));
        saved.Body![5] = 255;
        Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(saved))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(retained, Is.LessThan(12_000), "The regular history snapshot retains the expanded wire body.");
    }

    /// <summary>等差数值、带符号零及带负载 NaN 都必须逐位还原，并以固定空间保存规则数值列。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void AffineHistorySnapshotRetainsExactNumbersInConstantSpace(int shape)
    {
        const int count = 1000;
        var time = DateTime.UnixEpoch;
        var values = Enumerable.Range(0, count).Select(i => new UaDataValue(UaVariant.FromDouble(shape switch
        {
            0 => 1024.5 - i * 0.25,
            1 => -0.0,
            _ => BitConverter.Int64BitsToDouble(0x7ff8000000000472)
        }), SourceTimestamp: time.AddTicks(i), ServerTimestamp: time)).ToArray();
        var wire = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        {
            DataValues = values,
            ModificationInfos = Enumerable.Repeat(new ModificationInfo { UserName = "reader" }, count).ToArray()
        });
        var saved = Capture(new UaResponseBodyCache(), wire.EncodingId, wire.Body!);
        var retained = UaValueOperations.RetainedBytes(new UaVariant(UaBuiltInType.ExtensionObject, saved));
        var page = ((HistoryModifiedData)UaMessageEncoding.DecodeExtension(saved)!).DataValues!;
        for (var i = 0; i < count; i++)
        {
            Assert.That(BitConverter.DoubleToInt64Bits(page[i].Value!.Value.GetDouble()),
                Is.EqualTo(BitConverter.DoubleToInt64Bits(values[i].Value!.Value.GetDouble())));
            Assert.That(page[i].SourceTimestamp, Is.EqualTo(values[i].SourceTimestamp));
        }
        Assert.Throws<IndexOutOfRangeException>(() => _ = page[-1]);
        Assert.Throws<IndexOutOfRangeException>(() => _ = page[count]);
        page[count / 2] = default;
        var next = ((HistoryModifiedData)UaMessageEncoding.DecodeExtension(saved)!).DataValues!;
        Assert.That(next[count / 2], Is.EqualTo(values[count / 2]));
        Assert.That(saved.Body, Is.EqualTo(wire.Body));
        Assert.That(retained, Is.LessThan(1024), "An affine history snapshot retains a full numeric column.");
    }

    /// <summary>等差列末行的最低位偏差和首两行的溢出步长都保留实际数值，并发首次写入只展开当前页。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task IrregularHistoryNumbersKeepEveryBitAndIndependentWrites(bool overflow)
    {
        const int count = 192;
        var time = DateTime.UnixEpoch;
        var values = Enumerable.Range(0, count).Select(i => new UaDataValue(UaVariant.FromDouble(overflow
            ? (i == 0 ? -double.MaxValue : double.MaxValue)
            : (i == count - 1 ? double.BitIncrement(i * 0.5) : i * 0.5)),
            SourceTimestamp: time.AddTicks(i), ServerTimestamp: time)).ToArray();
        var wire = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        {
            DataValues = values,
            ModificationInfos = Enumerable.Repeat(new ModificationInfo { UserName = "reader" }, count).ToArray()
        });
        var saved = Capture(new UaResponseBodyCache(), wire.EncodingId, wire.Body!);
        var writable = ((HistoryModifiedData)UaMessageEncoding.DecodeExtension(saved)!).DataValues!;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => writable[i] = default)));
        var independent = ((HistoryModifiedData)UaMessageEncoding.DecodeExtension(saved)!).DataValues!;
        for (var i = 0; i < count; i++)
        {
            Assert.That(BitConverter.DoubleToInt64Bits(independent[i].Value!.Value.GetDouble()),
                Is.EqualTo(BitConverter.DoubleToInt64Bits(values[i].Value!.Value.GetDouble())));
            Assert.That(writable[i], Is.EqualTo(i < 8 ? default(UaDataValue) : values[i]));
        }
        Assert.That(saved.Body, Is.EqualTo(wire.Body));
    }

    /// <summary>新配额在每次公开解码时生效，压缩接收页与相同原始字节报告相同的数组、文本、消息和深度错误。</summary>
    [Test]
    public void CapturedHistoryHonorsCallerQuotas()
    {
        const int count = 160;
        var time = DateTime.UnixEpoch;
        var data = new UaDataValue(UaVariant.FromDouble(7.5), SourceTimestamp: time, ServerTimestamp: time);
        var info = new ModificationInfo { UserName = "operator", ModificationTime = time };
        var wire = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        { DataValues = Enumerable.Repeat(data, count).ToArray(), ModificationInfos = Enumerable.Repeat(info, count).ToArray() });
        var length = wire.Body!.Length;
        foreach (var limits in new[] { new UaEncodingLimits(maxArrayLength: count - 1),
            new UaEncodingLimits(maxDepth: 1), new UaEncodingLimits(maxByteStringLength: 1),
            new UaEncodingLimits(maxMessageLength: length - 1, maxByteStringLength: length - 1) })
        {
            var saved = Capture(new UaResponseBodyCache(), wire.EncodingId, wire.Body);
            Assert.That(saved.DeferredBody!.History, Is.Not.Null);
            var expected = Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(wire, limits))!;
            Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(saved, limits))!.StatusCode,
                Is.EqualTo(expected.StatusCode));
            Assert.That(((HistoryModifiedData)UaMessageEncoding.DecodeExtension(saved)!).DataValues![count - 1], Is.EqualTo(data));
        }
    }

    /// <summary>重复事务的无效 UTF-8 在消费时报告，异构末行和末条事务原样回读，多余尾字节仍拒绝。</summary>
    [Test]
    public void CapturedHistoryChecksOriginalTextAndHeterogeneousTail()
    {
        const int count = 160;
        var time = DateTime.UnixEpoch;
        var values = Enumerable.Repeat(new UaDataValue(UaVariant.FromDouble(2), SourceTimestamp: time, ServerTimestamp: time), count).ToArray();
        var infos = Enumerable.Repeat(new ModificationInfo { UserName = "x", ModificationTime = time }, count).ToArray();
        var model = new HistoryModifiedData { DataValues = values, ModificationInfos = infos };
        var wire = UaMessageEncoding.EncodeExtension(model);
        var bytes = wire.Body!;
        for (var i = 0; i < count; i++) bytes[bytes.Length - 1 - i * 17] = 0xff;
        var captured = Capture(new UaResponseBodyCache(), wire.EncodingId, bytes);
        Assert.That(captured.DeferredBody!.History, Is.Not.Null);
        Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(captured))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(captured.Body, Is.EqualTo(bytes));

        values[^1] = new UaDataValue(new UaVariant(UaBuiltInType.String, "tail"));
        infos[^1] = new ModificationInfo { UserName = "second", ModificationTime = time.AddDays(1) };
        wire = UaMessageEncoding.EncodeExtension(model);
        captured = Capture(new UaResponseBodyCache(), wire.EncodingId, wire.Body!);
        var decoded = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(captured)!;
        Assert.That(decoded.DataValues![count - 1], Is.EqualTo(values[^1]));
        Assert.That(decoded.ModificationInfos![count - 1], Is.EqualTo(infos[^1]));
        Assert.That(captured.Body, Is.EqualTo(wire.Body));
        var trailing = Capture(new UaResponseBodyCache(), wire.EncodingId, [.. wire.Body!, 0]);
        Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(trailing))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>逐一改变正文首尾及向量边界，输入覆写、基准替换和退役后仍交付原始字节；损坏正文由消费方解码时报错。</summary>
    [TestCase(UaBinaryEncodingIds.HistoryModifiedData, 4096)]
    [TestCase(UaBinaryEncodingIds.EventNotificationList, 4097)]
    [TestCase(UaBinaryEncodingIds.HistoryModifiedData, 131072)]
    [TestCase(UaBinaryEncodingIds.HistoryEvent, 4096)]
    [TestCase(UaBinaryEncodingIds.HistoryEvent, 4097)]
    [TestCase(UaBinaryEncodingIds.HistoryEvent, 131072)]
    public void SparseAndDenseResponsesPreserveExactBytesAndDeferredErrors(uint encodingId, int length)
    {
        var id = new UaNodeId(encodingId);
        var cache = new UaResponseBodyCache();
        var baseline = new byte[length];
        new Random(41).NextBytes(baseline);
        var first = Capture(cache, id, baseline);
        var expected = baseline.AsSpan().ToArray();
        foreach (var index in new[] { 0, 31, 32, 63, 64, length - 2, length - 1 }) expected[index] ^= 255;
        expected.AsSpan(0, 4).Fill(255);
        var sparse = Capture(cache, id, expected);
        var dense = baseline.Select(static value => (byte)~value).ToArray();
        var replacement = Capture(cache, id, dense);
        var afterReplacement = Capture(cache, id, dense);
        Assert.That(sparse.DeferredBody!.Sparse, Is.Not.Null);
        Assert.That(replacement.DeferredBody!.Sparse, Is.Null);
        Assert.That(afterReplacement.EncodedBody!.Value.Equals(replacement.EncodedBody!.Value), Is.True);
        cache.Retire();
        Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(sparse,
            new UaEncodingLimits(maxMessageLength: length - 1, maxByteStringLength: length - 1)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(sparse))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(first.Body, Is.EqualTo(baseline));
        Assert.That(sparse.Body, Is.EqualTo(expected));
        Assert.That(replacement.Body, Is.EqualTo(dense));
        replacement.Body![0] ^= 255;
        Assert.That(afterReplacement.Body, Is.EqualTo(dense));
        Assert.That(Capture(cache, id, dense).Body, Is.EqualTo(dense));
    }

    /// <summary>差异正文解码出的模型独占可变叶子；并行公开只发布一个数组，修改后再解码使用已发布字节。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SparseEventsKeepModelAndPublicBodyOwnershipAcrossReads(bool historical)
    {
        var cache = new UaResponseBodyCache();
        var payload = new byte[8197];
        new Random(72).NextBytes(payload);
        var fields = new[] { new UaVariant(UaBuiltInType.ByteString, payload) };
        IUaEncodable model = historical
            ? new HistoryEvent { Events = new[] { new HistoryEventFieldList { EventFields = fields } } }
            : new EventNotificationList { Events = new[] { new EventFieldList { ClientHandle = 7, EventFields = fields } } };
        var original = UaMessageEncoding.EncodeExtension(model);
        var first = Capture(cache, original.EncodingId, original.Body!);
        payload[0] ^= 255;
        payload[^1] ^= 255;
        var changed = UaMessageEncoding.EncodeExtension(model);
        var second = Capture(cache, changed.EncodingId, changed.Body!);
        cache.Retire();
        Assert.That(second.DeferredBody!.Sparse, Is.Not.Null);
        var decoded = ReadEventPayload(second);
        Assert.That(decoded, Is.EqualTo(payload));
        Array.Clear(decoded);
        Assert.That(ReadEventPayload(second), Is.EqualTo(payload));
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => second.Body!)));
        Assert.That(reads.All(bytes => ReferenceEquals(bytes, reads[0])), Is.True);
        Assert.That(reads[0], Is.EqualTo(changed.Body));
        Assert.That(reads[0], Is.Not.SameAs(first.Body));
        original.Body!.CopyTo(reads[0], 0);
        Assert.That(ReadEventPayload(second), Is.EqualTo(ReadEventPayload(first)));
    }

    /// <summary>稳定变化位置只计入本次替换值，旧响应和公开数组各自保留准确字节。</summary>
    [Test]
    public void RepeatedSparseLayoutAllocatesOnlyValuesAndKeepsEarlierResponse()
    {
        const int length = 64 * 1024;
        var cache = new UaResponseBodyCache();
        var id = new UaNodeId(UaBinaryEncodingIds.HistoryModifiedData);
        var input = new byte[length];
        cache.Capture(id, input, null);
        for (var i = 0; i < input.Length; i += 32) input[i] = 1;
        var first = cache.Capture(id, input, null);
        for (var i = 0; i < input.Length; i += 32) input[i] = 2;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var second = cache.Capture(id, input, null);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(length / 16), "A repeated sparse layout should allocate only its response values and carriers.");
        Assert.That(second.Body, Is.EqualTo(input));
        Array.Clear(input);
        for (var i = 0; i < input.Length; i += 32) input[i] = 1;
        Assert.That(first.Body, Is.EqualTo(input));
        second.Body![0] = 3;
        Assert.That(first.Body![0], Is.EqualTo(1));
    }

    /// <summary>位图扩展、回到基准和独占基准替换后，各响应都保留自己的边界与替换值。</summary>
    [TestCase(UaBinaryEncodingIds.EventNotificationList)]
    [TestCase(UaBinaryEncodingIds.HistoryEvent)]
    public async Task ConcurrentSparseLayoutsPreserveEachResponseAcrossReplacement(uint encodingId)
    {
        const int length = 8193;
        var cache = new UaResponseBodyCache();
        var id = new UaNodeId(encodingId);
        var first = cache.Capture(id, new byte[length], null);
        var expected = new byte[8][];
        var responses = new UaExtensionObject[expected.Length];
        for (var round = 0; round < expected.Length; round++)
        {
            var bytes = expected[round] = new byte[length];
            for (var i = round; i < bytes.Length; i += 64) bytes[i] = (byte)(round + 1);
            bytes[^1] = (byte)round;
        }
        await Task.WhenAll(Enumerable.Range(0, expected.Length).Select(i => Task.Run(() =>
        {
            responses[i] = Capture(cache, id, expected[i]);
        })));
        var restored = cache.Capture(id, new byte[length], null);
        var dense = new byte[length];
        Array.Fill(dense, (byte)251);
        var replaced = Capture(cache, id, dense);
        cache.Retire();
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.That(responses[i].DeferredBody!.Sparse, Is.Not.Null);
            Assert.That(responses[i].Body, Is.EqualTo(expected[i]));
        }
        Assert.That(restored.Body, Is.EqualTo(new byte[length]));
        Assert.That(replaced.Body, Is.EqualTo(dense));
        GC.KeepAlive(first);
    }

    /// <summary>重复历史事件接收只分配响应载体，其他消息不替换其基准；响应释放后活动或退役会话均不延长基准存活。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RepeatedHistoryEventsAvoidRawBodyCopiesAndReleaseBasis(bool retire)
    {
        var payload = new byte[8197];
        new Random(83).NextBytes(payload);
        var model = new HistoryEvent
        {
            Events = new[] { new HistoryEventFieldList
        {
            EventFields = new[] { new UaVariant(UaBuiltInType.ByteString, payload) }
        } }
        };
        var original = UaMessageEncoding.EncodeExtension(model);
        var cache = new UaResponseBodyCache();
        var basis = ReadRepeatedHistoryEvents(cache, original, payload);
        if (retire) cache.Retire();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(basis.IsAlive, Is.False, "The session retained a consumed history event basis.");
        GC.KeepAlive(cache);
    }

    /// <summary>将接收响应限制在独立栈帧，量取完整读取成本并在返回后只留下会话基准的弱引用。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ReadRepeatedHistoryEvents(UaResponseBodyCache cache, UaExtensionObject original, byte[] payload)
    {
        var wire = Encode(original);
        var firstReader = new UaBinaryReader(wire, null, false, responseBodies: cache);
        var first = firstReader.ReadExtensionObject();
        firstReader.EnsureEnd();
        Assert.That(MemoryMarshal.TryGetArray(first.EncodedBody!.Value, out var bytes), Is.True);
        var basis = new WeakReference(bytes.Array!);
        Capture(cache, new UaNodeId(UaBinaryEncodingIds.EventNotificationList), new byte[original.Body!.Length]);
        Capture(cache, new UaNodeId(UaBinaryEncodingIds.HistoryModifiedData), new byte[original.Body.Length]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var reader = new UaBinaryReader(wire, null, false, responseBodies: cache);
        var received = reader.ReadExtensionObject();
        reader.EnsureEnd();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(original.Body.Length / 8), "Repeated history events copied the raw body.");
        Assert.That(ReadEventPayload(received), Is.EqualTo(payload));
        GC.KeepAlive(first);
        return basis;
    }

    /// <summary>最大正文的差异响应跨完整回收仍有效；公开数组发布后活动会话不再持有原基准和位图，后继接收重新取得独占快照。</summary>
    [Test]
    public void ActiveHistoryEventSessionReleasesBasisAndMasksAfterBodyPublication()
    {
        var cache = new UaResponseBodyCache();
        var (response, basis, masks, expected) = CaptureRetainedHistoryEvent(cache);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(basis.IsAlive, Is.True, "The live response lost its immutable basis.");
        Assert.That(masks.IsAlive, Is.True, "The live response lost its sparse positions.");
        Assert.That(response.Body, Is.EqualTo(expected));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(basis.IsAlive, Is.False, "Publishing the public body retained the old basis through the active session.");
        Assert.That(masks.IsAlive, Is.False, "Publishing the public body retained the old sparse positions through the active session.");
        var next = cache.Capture(new UaNodeId(UaBinaryEncodingIds.HistoryEvent), expected, null);
        Array.Clear(expected);
        Assert.That(next.Body, Is.EqualTo(response.Body));
        Assert.That(next.Body, Is.Not.SameAs(response.Body));
        GC.KeepAlive(cache);
    }

    /// <summary>独立栈帧只返回差异响应及用于验证释放的弱引用，避免测试局部变量额外持有旧基准或位图。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaExtensionObject Response, WeakReference Basis, WeakReference Masks, byte[] Expected)
        CaptureRetainedHistoryEvent(UaResponseBodyCache cache)
    {
        var bytes = new byte[UaResponseBodyCache.MaximumLength];
        new Random(91).NextBytes(bytes);
        var id = new UaNodeId(UaBinaryEncodingIds.HistoryEvent);
        var first = cache.Capture(id, bytes, null);
        Assert.That(MemoryMarshal.TryGetArray(first.EncodedBody!.Value, out var memory), Is.True);
        var basis = new WeakReference(memory.Array!);
        bytes[0] ^= 255;
        bytes[^1] ^= 255;
        var response = cache.Capture(id, bytes, null);
        var masks = new WeakReference(response.DeferredBody!.Sparse!.Masks);
        GC.KeepAlive(first);
        return (response, basis, masks, bytes);
    }

    /// <summary>事件历史正文短于下限或超过上限时每个响应独占数组，避免会话保留无界正文。</summary>
    [TestCase(4095)]
    [TestCase(131073)]
    public void HistoryEventBodiesOutsideCacheBoundsRemainOwned(int length)
    {
        var cache = new UaResponseBodyCache();
        var id = new UaNodeId(UaBinaryEncodingIds.HistoryEvent);
        var expected = new byte[length];
        new Random(39).NextBytes(expected);
        var first = Capture(cache, id, expected);
        var second = Capture(cache, id, expected);
        cache.Retire();
        Assert.That(first.Body, Is.EqualTo(expected));
        Assert.That(second.Body, Is.EqualTo(expected));
        Assert.That(second.Body, Is.Not.SameAs(first.Body));
        first.Body![0] ^= 255;
        Assert.That(second.Body, Is.EqualTo(expected));
    }

    /// <summary>普通混合历史可共享私有正文，公开数组和每个可写页独立；引用行回退后仍保持每行的字节身份。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void MixedHistoryReadsOwnValuesAcrossBodyPublication(bool mutableLeaf)
    {
        const int count = 1000;
        var values = new UaDataValue[count];
        for (var i = 0; i < count; i++)
        {
            var timestamp = DateTime.UnixEpoch.AddSeconds(count - i / 2);
            values[i] = i % 3 == 0 ? new UaDataValue(null, UaStatusCodes.BadNoData, timestamp)
                : new UaDataValue(UaVariant.FromDouble(i == 1 ? -0d : i + 0.5), UaStatusCodes.Uncertain, timestamp,
                    timestamp.AddTicks(i % 7), 3, 5);
        }
        if (mutableLeaf) values[^2] = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2, 3 }));
        var source = UaMessageEncoding.EncodeExtension(new HistoryData { DataValues = values });
        var cache = new UaResponseBodyCache();
        var received = Capture(cache, source.EncodingId, source.Body!);
        cache.Retire();
        var first = (HistoryData)UaMessageEncoding.DecodeExtension(received)!;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var second = (HistoryData)UaMessageEncoding.DecodeExtension(received)!;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (!mutableLeaf)
            Assert.That(allocated, Is.LessThan(10_000), "The mixed history page exceeded its allocation budget.");
        Assert.That(UaMessageEncoding.EncodeExtension(first).Body, Is.EqualTo(source.Body));
        Assert.That(UaMessageEncoding.EncodeExtension(second).Body, Is.EqualTo(source.Body));
        Assert.Throws<UaException>(() => UaMessageEncoding.DecodeExtension(received, new UaEncodingLimits(maxArrayLength: 999)));

        values[1] = values[1] with { Value = UaVariant.FromDouble(77) };
        UaMessageEncoding.EncodeExtension(new HistoryData { DataValues = values }).Body!.CopyTo(received.Body!, 0);
        Assert.That(((HistoryData)UaMessageEncoding.DecodeExtension(received)!).DataValues![1], Is.EqualTo(values[1]));
        Assert.That(UaMessageEncoding.EncodeExtension(second).Body, Is.EqualTo(source.Body));
        Parallel.Invoke(() => first.DataValues![0] = default, () => first.DataValues![1] = default);
        Assert.That(first.DataValues![0], Is.EqualTo(default(UaDataValue)));
        Assert.That(first.DataValues[1], Is.EqualTo(default(UaDataValue)));
        Assert.That(first.DataValues[2], Is.EqualTo(values[2]));
        if (mutableLeaf)
        {
            var bytes = (byte[])first.DataValues[^2].Value!.Value.Value!;
            bytes[0] = 99;
            Assert.That(first.DataValues[^2].Value!.Value.Value, Is.SameAs(bytes));
            Assert.That((byte[])second.DataValues![^2].Value!.Value.Value!, Is.EqualTo(new byte[] { 1, 2, 3 }));
        }
        Assert.That(UaMessageEncoding.EncodeExtension(second).Body, Is.EqualTo(source.Body));
    }

    /// <summary>通过标准扩展读取取得响应后立即覆写整个接收输入，暴露任何越过回调的借用。</summary>
    private static UaExtensionObject Capture(UaResponseBodyCache cache, UaNodeId id, byte[] payload)
    {
        var wire = Encode(new UaExtensionObject(id, (byte)UaExtensionObjectEncodings.Binary, payload));
        var reader = new UaBinaryReader(wire, null, false, responseBodies: cache);
        var result = reader.ReadExtensionObject();
        reader.EnsureEnd();
        Array.Clear(wire);
        return result;
    }

    /// <summary>读取通知或历史事件的公开解码字节串，以便验证跨返回边界的可变所有权。</summary>
    private static byte[] ReadEventPayload(UaExtensionObject value) =>
        (byte[])(UaMessageEncoding.DecodeExtension(value) switch
        {
            EventNotificationList notification => notification.Events![0].EventFields![0].Value!,
            HistoryEvent history => history.Events![0].EventFields![0].Value!,
            _ => throw new AssertionException("Expected an event extension.")
        });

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
