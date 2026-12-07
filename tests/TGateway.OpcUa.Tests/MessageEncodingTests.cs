using System;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>消息、请求和扩展正文的所有权、失败恢复及共享请求头保护。</summary>
[NonParallelizable]
public sealed class MessageEncodingTests
{
    /// <summary>超过初始编码容量的正文用于覆盖实际扩容，最终数组必须保持独占。</summary>
    private const int PayloadLength = 4097;

    /// <summary>小正文保留在最小缓冲容量内，用于覆盖缓存租约及部分编码失败。</summary>
    private const int SmallPayloadLength = 160;

    /// <summary>后续编码和输入修改不能覆盖已交给调用方的正文，完整解码也须保留最初的字节。</summary>
    [TestCase("Message", PayloadLength, TestName = "MessageBodyRetainsIndependentBytes")]
    [TestCase("Request", PayloadLength, TestName = "RequestBodyRetainsIndependentBytes")]
    [TestCase("Extension", PayloadLength, TestName = "ExtensionBodyRetainsIndependentBytes")]
    [TestCase("Message", SmallPayloadLength, TestName = "CachedMessageBodyRetainsIndependentBytes")]
    [TestCase("Request", SmallPayloadLength, TestName = "CachedRequestBodyRetainsIndependentBytes")]
    [TestCase("Extension", SmallPayloadLength, TestName = "CachedExtensionBodyRetainsIndependentBytes")]
    public void OwnedEncodingResultSurvivesSubsequentEncoding(string mode, int length)
    {
        var payload = new byte[length];
        Array.Fill(payload, (byte)71);
        var request = CreateRequest(payload);
        var encoded = Encode(mode, request);
        var expected = encoded.AsSpan().ToArray();
        Array.Fill(payload, (byte)93);
        var following = Encode(mode, request);
        Assert.That(following, Is.Not.EqualTo(expected));
        Assert.That(encoded, Is.EqualTo(expected));
        Assert.That(Payload(Decode(mode, encoded)),
            Has.Length.EqualTo(length).And.All.EqualTo((byte)71));
        Assert.That(Payload(Decode(mode, following)),
            Has.Length.EqualTo(length).And.All.EqualTo((byte)93));
        Array.Clear(encoded);
        Assert.That(Payload(Decode(mode, following)),
            Has.Length.EqualTo(length).And.All.EqualTo((byte)93));
    }

    /// <summary>部分头部写入后的配额拒绝不影响下一次完整编码，错误状态与后继正文分别精确核对。</summary>
    [TestCase("Message", PayloadLength, TestName = "MessageQuotaFailurePreservesFollowingEncoding")]
    [TestCase("Request", PayloadLength, TestName = "RequestQuotaFailurePreservesFollowingEncoding")]
    [TestCase("Extension", PayloadLength, TestName = "ExtensionQuotaFailurePreservesFollowingEncoding")]
    [TestCase("Message", SmallPayloadLength, TestName = "CachedMessageQuotaFailurePreservesFollowingEncoding")]
    [TestCase("Request", SmallPayloadLength, TestName = "CachedRequestQuotaFailurePreservesFollowingEncoding")]
    [TestCase("Extension", SmallPayloadLength, TestName = "CachedExtensionQuotaFailurePreservesFollowingEncoding")]
    public void EncodingQuotaFailureAllowsExactFollowingResult(string mode, int length)
    {
        var payload = new byte[length];
        Array.Fill(payload, (byte)83);
        var request = CreateRequest(payload);
        var expected = Encode(mode, request);
        var error = Assert.Throws<UaException>(() => Encode(mode, request, new UaEncodingLimits(256, 128)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var following = Encode(mode, request);
        Assert.That(following, Is.EqualTo(expected));
        var decoded = Decode(mode, following);
        Assert.That(decoded.NodesToWrite, Has.Length.EqualTo(1));
        Assert.That(decoded.NodesToWrite![0].NodeId, Is.EqualTo(new UaNodeId("Payload", 1)));
        Assert.That(decoded.NodesToWrite[0].AttributeId, Is.EqualTo(UaAttributeIds.Value));
        Assert.That(Payload(decoded), Is.EqualTo(payload));
    }

    /// <summary>归还时清空整个容量而非仅有效正文，复租后头尾位置从零开始且编码字节完整。</summary>
    [Test]
    public void SmallEncodingLeaseClearsFullCapacityBeforeReuse()
    {
        var request = CreateRequest(new byte[] { 3, 7, 11 });
        var buffer = UaMessageEncoding.EncodeMessageBuffer(request);
        var expected = buffer.Span.ToArray();
        var memory = buffer.TotalMemory;
        memory.Span.Fill(93);
        UaMessageEncoding.ReturnEncodingBuffer(buffer);
        Assert.That(memory.ToArray(), Is.All.Zero);
        Assert.That(buffer.Length, Is.Zero);
        Assert.That(buffer.Position, Is.Zero);
        var following = UaMessageEncoding.EncodeMessageBuffer(request);
        try
        {
            Assert.That(following, Is.SameAs(buffer));
            Assert.That(following.Span.ToArray(), Is.EqualTo(expected));
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(following);
        }
    }

    /// <summary>在途正文独占存储；另一租约归还并复租时，不得覆盖先前尚未发送完的正文。</summary>
    [Test]
    public void OutstandingEncodingLeasesRetainIndependentBodies()
    {
        var first = UaMessageEncoding.EncodeMessageBuffer(CreateRequest(new byte[] { 3, 7, 11 }));
        var expected = first.Span.ToArray();
        try
        {
            var second = UaMessageEncoding.EncodeMessageBuffer(CreateRequest(new byte[] { 13, 17, 19 }));
            try
            {
                Assert.That(second, Is.Not.SameAs(first));
                Assert.That(second.Span.ToArray(), Is.Not.EqualTo(expected));
            }
            finally
            {
                UaMessageEncoding.ReturnEncodingBuffer(second);
            }
            var third = UaMessageEncoding.EncodeRequestBuffer(CreateRequest(new byte[] { 23, 29 }), new RequestHeader());
            try
            {
                Assert.That(third, Is.SameAs(second));
                Assert.That(first.Span.ToArray(), Is.EqualTo(expected));
                Assert.That(Payload(Decode("Request", third.Span.ToArray())), Is.EqualTo(new byte[] { 23, 29 }));
            }
            finally
            {
                UaMessageEncoding.ReturnEncodingBuffer(third);
            }
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(first);
        }
    }

    /// <summary>大正文扩容后的底层数组清空并释放，不能被单个闲置缓存长期保留。</summary>
    [Test]
    public void GrownEncodingLeaseIsClearedAndReleased()
    {
        var payload = new byte[PayloadLength];
        Array.Fill(payload, (byte)83);
        var buffer = UaMessageEncoding.EncodeMessageBuffer(CreateRequest(payload));
        var memory = buffer.TotalMemory;
        Assert.That(memory.Length, Is.GreaterThan(PayloadLength));
        UaMessageEncoding.ReturnEncodingBuffer(buffer);
        Assert.That(memory.ToArray(), Is.All.Zero);
        Assert.That(buffer.Using, Is.False);
        Assert.That(buffer.Capacity, Is.Zero);
    }

    /// <summary>同一请求可使用不同调用头编码，调用方原头和两份已返回消息均不得被后续调用改变。</summary>
    [Test]
    public void RequestHeaderOverrideDoesNotMutateSharedRequest()
    {
        var request = CreateRequest(new byte[] { 3, 7, 11 });
        var original = request.RequestHeader;
        var firstHeader = new RequestHeader { RequestHandle = 17, AuditEntryId = "first", AuthenticationToken = new UaNodeId("first-token", 1) };
        var secondHeader = new RequestHeader { RequestHandle = 29, AuditEntryId = "second", AuthenticationToken = new UaNodeId("second-token", 1) };
        var first = UaMessageEncoding.EncodeRequest(request, firstHeader);
        var second = UaMessageEncoding.EncodeRequest(request, secondHeader);
        Assert.That(request.RequestHeader, Is.SameAs(original));
        Assert.That(request.RequestHeader.RequestHandle, Is.Zero);
        var firstDecoded = Decode("Request", first);
        var secondDecoded = Decode("Request", second);
        Assert.That(firstDecoded.RequestHeader.RequestHandle, Is.EqualTo(firstHeader.RequestHandle));
        Assert.That(firstDecoded.RequestHeader.AuditEntryId, Is.EqualTo("first"));
        Assert.That(firstDecoded.RequestHeader.AuthenticationToken, Is.EqualTo(firstHeader.AuthenticationToken));
        Assert.That(secondDecoded.RequestHeader.RequestHandle, Is.EqualTo(secondHeader.RequestHandle));
        Assert.That(secondDecoded.RequestHeader.AuditEntryId, Is.EqualTo("second"));
        Assert.That(secondDecoded.RequestHeader.AuthenticationToken, Is.EqualTo(secondHeader.AuthenticationToken));
    }

    /// <summary>调用内快照须保持全部头字段、扩展正文和原请求身份，默认头也与公开编码一致。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RequestHeaderSnapshotMatchesOwnedHeader(bool empty)
    {
        var request = CreateRequest(new byte[] { 3, 7, 11 });
        var supplied = request.RequestHeader;
        var header = empty ? new RequestHeader() : new RequestHeader
        {
            AuthenticationToken = new UaNodeId("session-凭据", 2),
            Timestamp = new DateTime(2026, 12, 6, 1, 2, 3, DateTimeKind.Utc).AddTicks(7),
            RequestHandle = uint.MaxValue,
            ReturnDiagnostics = uint.MaxValue,
            AuditEntryId = "审计🙂",
            TimeoutHint = 12345,
            AdditionalHeader = UaMessageEncoding.EncodeExtension(new TGateway.OpcUa.Protocol.Range { Low = -7.5, High = 9.25 })
        };
        var expected = UaMessageEncoding.EncodeRequest(request, header);
        var snapshot = new UaRequestHeaderSnapshot(header);
        var buffer = UaMessageEncoding.EncodeRequestBuffer(request, in snapshot);
        byte[] actual;
        try
        {
            actual = buffer.Span.ToArray();
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
        }
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(request.RequestHeader, Is.SameAs(supplied));
        var decoded = Decode("Request", actual);
        Assert.That(decoded.RequestHeader.AuthenticationToken, Is.EqualTo(header.AuthenticationToken));
        Assert.That(decoded.RequestHeader.Timestamp, Is.EqualTo(header.Timestamp));
        Assert.That(decoded.RequestHeader.RequestHandle, Is.EqualTo(header.RequestHandle));
        Assert.That(decoded.RequestHeader.ReturnDiagnostics, Is.EqualTo(header.ReturnDiagnostics));
        Assert.That(decoded.RequestHeader.AuditEntryId, Is.EqualTo(header.AuditEntryId));
        Assert.That(decoded.RequestHeader.TimeoutHint, Is.EqualTo(header.TimeoutHint));
        Assert.That(decoded.RequestHeader.AdditionalHeader.Body, Is.EqualTo(header.AdditionalHeader.Body));
    }

    /// <summary>头快照写入同一深度和消息预算，失败归还缓冲后可继续得到完整正文。</summary>
    [Test]
    public void RequestHeaderSnapshotQuotaFailurePreservesFollowingEncoding()
    {
        var request = CreateRequest(new byte[SmallPayloadLength]);
        var snapshot = new UaRequestHeaderSnapshot(new RequestHeader { AuditEntryId = new string('a', SmallPayloadLength) });
        var error = Assert.Throws<UaException>(() => UaMessageEncoding.EncodeRequestBuffer(request, in snapshot,
            new UaEncodingLimits(256, 128)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var buffer = UaMessageEncoding.EncodeRequestBuffer(request, in snapshot);
        try
        {
            Assert.That(buffer.Span.ToArray(), Is.EqualTo(UaMessageEncoding.EncodeRequest(request, snapshot.ToModel())));
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
        }
    }

    /// <summary>真实标准Write结构携带可变字节串，避免仅验证一个固定空消息的表面往返。</summary>
    private static WriteRequest CreateRequest(byte[] payload) => new()
    {
        RequestHeader = new RequestHeader { AuditEntryId = "original" },
        NodesToWrite = new[] { new WriteValue { NodeId = new UaNodeId("Payload", 1), AttributeId = UaAttributeIds.Value,
            Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload)) } }
    };

    /// <summary>三个公共入口保持各自根身份和请求头语义，返回正文都由调用方独占。</summary>
    private static byte[] Encode(string mode, WriteRequest request, UaEncodingLimits? limits = null) => mode switch
    {
        "Message" => UaMessageEncoding.EncodeMessage(request, limits),
        "Request" => UaMessageEncoding.EncodeRequest(request, new RequestHeader { RequestHandle = 41 }, limits),
        "Extension" => UaMessageEncoding.EncodeExtension(request, limits).Body!,
        _ => throw new ArgumentException("Unknown message encoding case.", nameof(mode))
    };

    /// <summary>独立检查根身份、完整结构和尾部耗尽，不以再次编码相同错误代替正文正确性。</summary>
    private static WriteRequest Decode(string mode, byte[] encoded)
    {
        var reader = new UaBinaryReader(encoded);
        if (mode != "Extension")
            Assert.That(reader.ReadNodeId(), Is.EqualTo(new UaNodeId(new WriteRequest().BinaryEncodingId)));
        var result = UaProtocolCodec.ReadWriteRequest(ref reader);
        reader.EnsureEnd();
        return result;
    }

    /// <summary>完整检查ByteString类型及存在状态，不能由空集合断言通过掩盖正文缺失。</summary>
    private static byte[] Payload(WriteRequest request)
    {
        var value = request.NodesToWrite![0].Value.Value;
        Assert.That(value.HasValue, Is.True);
        var variant = value.GetValueOrDefault();
        Assert.That(variant.Type, Is.EqualTo(UaBuiltInType.ByteString));
        Assert.That(variant.IsArray, Is.False);
        Assert.That(variant.Value, Is.TypeOf<byte[]>());
        return (byte[])variant.Value!;
    }
}
