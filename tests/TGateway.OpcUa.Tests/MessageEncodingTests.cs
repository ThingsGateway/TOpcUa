using System;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>消息、请求和扩展正文的所有权、失败恢复及共享请求头保护。</summary>
public sealed class MessageEncodingTests
{
    /// <summary>超过初始编码容量的正文用于覆盖实际扩容，最终数组必须保持独占。</summary>
    private const int PayloadLength = 4097;

    /// <summary>后续编码和输入修改不能覆盖已交给调用方的正文，完整解码也须保留最初的字节。</summary>
    [TestCase("Message", TestName = "MessageBodyRetainsIndependentBytes")]
    [TestCase("Request", TestName = "RequestBodyRetainsIndependentBytes")]
    [TestCase("Extension", TestName = "ExtensionBodyRetainsIndependentBytes")]
    public void OwnedEncodingResultSurvivesSubsequentEncoding(string mode)
    {
        var payload = new byte[PayloadLength];
        Array.Fill(payload, (byte)71);
        var request = CreateRequest(payload);
        var encoded = Encode(mode, request);
        var expected = encoded.AsSpan().ToArray();
        Array.Fill(payload, (byte)93);
        var following = Encode(mode, request);
        Assert.That(following, Is.Not.EqualTo(expected));
        Assert.That(encoded, Is.EqualTo(expected));
        Assert.That(Payload(Decode(mode, encoded)),
            Has.Length.EqualTo(PayloadLength).And.All.EqualTo((byte)71));
        Assert.That(Payload(Decode(mode, following)),
            Has.Length.EqualTo(PayloadLength).And.All.EqualTo((byte)93));
        Array.Clear(encoded);
        Assert.That(Payload(Decode(mode, following)),
            Has.Length.EqualTo(PayloadLength).And.All.EqualTo((byte)93));
    }

    /// <summary>部分头部写入后的配额拒绝不影响下一次完整编码，错误状态与后继正文分别精确核对。</summary>
    [TestCase("Message", TestName = "MessageQuotaFailurePreservesFollowingEncoding")]
    [TestCase("Request", TestName = "RequestQuotaFailurePreservesFollowingEncoding")]
    [TestCase("Extension", TestName = "ExtensionQuotaFailurePreservesFollowingEncoding")]
    public void EncodingQuotaFailureAllowsExactFollowingResult(string mode)
    {
        var payload = new byte[PayloadLength];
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
