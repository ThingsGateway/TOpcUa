using System;
using System.Buffers;
using System.Buffers.Binary;

using NUnit.Framework;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 使用既有 None 通道入口验证失败原子性，可在相同测试程序集上替换改前产品库复现。
/// </summary>
public sealed class SecureConversationNoneTests
{
    /// <summary>
    /// 夹具编号只用于关联独立构造的线上帧，不借用产品生成的期望序号。
    /// </summary>
    private const uint Channel = 5001, Token = 6001, Request = 77;

    /// <summary>覆盖最小租赁数组的边界，帧头需要在已编码正文之前留出完整空间。</summary>
    private const int InitialBodyCapacity = 1024;

    /// <summary>None服务帧包含对称安全头以及序号、请求号。</summary>
    private const int MessageHeaderLength = UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength;

    /// <summary>
    /// 请求号被截断时不能提交已经读出的序号，否则重发的完整首块会被误判为重放。
    /// </summary>
    [Test]
    public void NoneTruncatedSequenceHeaderDoesNotConsumeSequence()
    {
        var receiver = Create();
        var truncated = Wire((byte)'F', 1, Array.Empty<byte>());
        Array.Resize(ref truncated, truncated.Length - sizeof(uint));
        new UaTcpHeader(UaTcpMessageType.Message, (byte)'F', truncated.Length).Write(truncated);
        var frame = new UaTcpMessage(new UaTcpHeader(UaTcpMessageType.Message, (byte)'F', truncated.Length), truncated);
        Assert.That(() => receiver.DecodeChunk(frame), Throws.TypeOf<UaException>());
        var result = receiver.DecodeChunk(Frame(Wire((byte)'F', 1, new byte[] { 42 })));
        Assert.That(result.Body!.Value.ToArray(), Is.EqualTo(new byte[] { 42 }));
        receiver.Clear();
    }

    /// <summary>
    /// 缺少原因字符串的 Abort 不能删除前缀，也不能消耗最终块需要使用的序号。
    /// </summary>
    [Test]
    public void NoneMalformedAbortPreservesPendingMessageAndSequence()
    {
        var receiver = Create();
        Assert.That(receiver.DecodeChunk(Frame(Wire((byte)'C', 1, new byte[] { 11 }))).Body, Is.Null);
        var abort = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(abort, UaStatusCodes.BadRequestCancelledByClient);
        Assert.That(() => receiver.DecodeChunk(Frame(Wire((byte)'A', 2, abort))), Throws.TypeOf<UaException>());
        var result = receiver.DecodeChunk(Frame(Wire((byte)'F', 2, new byte[] { 22 })));
        Assert.That(result.Body!.Value.ToArray(), Is.EqualTo(new byte[] { 11, 22 }));
        receiver.Clear();
    }

    /// <summary>
    /// 元数据不能覆盖真实帧头；拒绝后同一个合法序号仍然可接收。
    /// </summary>
    [Test]
    public void NoneWireMetadataMismatchDoesNotConsumeSequence()
    {
        var receiver = Create();
        var wire = Wire((byte)'F', 1, new byte[] { 9 });
        var wrong = new UaTcpMessage(new UaTcpHeader(UaTcpMessageType.Close, (byte)'F', wire.Length), wire);
        Assert.That(() => receiver.DecodeChunk(wrong), Throws.TypeOf<UaException>());
        Assert.That(receiver.DecodeChunk(Frame(wire)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 9 }));
        receiver.Clear();
    }

    /// <summary>
    /// 负缓冲必须在减法前拒绝，最小整数不能溢出为一个看似很大的正文预算。
    /// </summary>
    [TestCase(int.MinValue, TestName = "NoneCapacity_MinimumInteger")]
    [TestCase(-1, TestName = "NoneCapacity_NegativeOne")]
    [TestCase(0, TestName = "NoneCapacity_ZeroBuffer")]
    [TestCase(23, TestName = "NoneCapacity_HeaderShortByOne")]
    public void NoneInvalidChunkBufferIsRejected(int length)
    {
        var sender = Create();
        sender.SendChunkLength = length;
        var error = Assert.Throws<UaException>(() => sender.PayloadCapacity(UaTcpMessageType.Message));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
        sender.Clear();
    }

    /// <summary>
    /// 正文为空的最小帧仍合法，最大整数只计算预算，不分配对应容量。
    /// </summary>
    [Test]
    public void NoneCapacitySupportsEmptyAndMaximumIntegerWithoutAllocation()
    {
        var sender = Create();
        sender.SendChunkLength = 24;
        Assert.That(sender.PayloadCapacity(UaTcpMessageType.Message), Is.Zero);
        var empty = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', Request, Array.Empty<byte>());
        Assert.That(empty, Has.Length.EqualTo(24));
        sender.SendChunkLength = int.MaxValue;
        Assert.That(sender.PayloadCapacity(UaTcpMessageType.Message), Is.EqualTo(int.MaxValue - 24));
        sender.Clear();
    }

    /// <summary>
    /// 非法 OPN 分块和过长正文都不能消耗下一条合法服务消息的发送序号。
    /// </summary>
    [Test]
    public void NoneRejectedSendPreservesNextSequence()
    {
        var sender = Create();
        sender.SendChunkLength = 25;
        Assert.That(() => sender.EncodeChunk(UaTcpMessageType.Open, (byte)'C', Request, Array.Empty<byte>()), Throws.TypeOf<UaException>());
        Assert.That(() => sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', Request, new byte[2]), Throws.TypeOf<UaException>());
        var receiver = Create();
        var result = receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', Request, new byte[] { 3 })));
        Assert.That(result.Body!.Value.ToArray(), Is.EqualTo(new byte[] { 3 }));
        sender.Clear();
        receiver.Clear();
    }

    /// <summary>
    /// 合法 Abort 只释放目标请求，下一条消息及交错请求保持正常。
    /// </summary>
    [Test]
    public void NoneValidAbortDiscardsOnlyItsRequest()
    {
        var receiver = Create();
        receiver.DecodeChunk(Frame(Wire((byte)'C', 1, new byte[] { 1 })));
        receiver.DecodeChunk(Frame(Wire((byte)'C', 2, new byte[] { 2 }, Request + 1)));
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteUInt32(UaStatusCodes.BadRequestCancelledByClient);
        writer.WriteString("Cancelled by test peer.");
        var aborted = receiver.DecodeChunk(Frame(Wire((byte)'A', 3, buffer.WrittenSpan.ToArray())));
        Assert.That(aborted.Abort!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
        Assert.That(aborted.Body, Is.Null);
        Assert.That(receiver.DecodeChunk(Frame(Wire((byte)'F', 4, new byte[] { 4 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 4 }));
        Assert.That(receiver.DecodeChunk(Frame(Wire((byte)'F', 5, new byte[] { 5 }, Request + 1))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 2, 5 }));
        receiver.Clear();
    }

    /// <summary>
    /// 对端首序号不必从一开始；回绕窗口中的连续递增及规范允许的低序号均可接收。
    /// </summary>
    [TestCase(99u, 100u, TestName = "NoneSequence_ArbitraryStart")]
    [TestCase(uint.MaxValue - 1023, uint.MaxValue - 1022, TestName = "NoneSequence_ContinueInsideRolloverWindow")]
    [TestCase(uint.MaxValue, 1u, TestName = "NoneSequence_FullRollover")]
    [TestCase(uint.MaxValue - 1024, 1023u, TestName = "NoneSequence_WindowRollover")]
    public void NoneAcceptsPeerSequenceStartAndRollover(uint initial, uint next)
    {
        var receiver = Create();
        Assert.That(receiver.DecodeChunk(Frame(Wire((byte)'F', initial, new byte[] { 1 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 1 }));
        Assert.That(receiver.DecodeChunk(Frame(Wire((byte)'F', next, new byte[] { 2 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 2 }));
        Assert.That(() => receiver.DecodeChunk(Frame(Wire((byte)'F', next, new byte[] { 3 }))), Throws.TypeOf<UaException>());
        receiver.Clear();
    }

    /// <summary>
    /// 零、跳号及窗口之前的回绕不能提交状态；随后精确的下一块仍成功。
    /// </summary>
    [TestCase(1u, 0u, TestName = "NoneSequence_ZeroRejected")]
    [TestCase(1u, 3u, TestName = "NoneSequence_GapRejected")]
    [TestCase(uint.MaxValue - 1025, 1u, TestName = "NoneSequence_EarlyRolloverRejected")]
    [TestCase(uint.MaxValue - 1024, 1024u, TestName = "NoneSequence_RolloverUpperBoundRejected")]
    public void NoneRejectedSequencePreservesTheNextExpectedValue(uint initial, uint invalid)
    {
        var receiver = Create();
        receiver.DecodeChunk(Frame(Wire((byte)'F', initial, new byte[] { 1 })));
        var error = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(Wire((byte)'F', invalid, new byte[] { 2 }))));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSequenceNumberInvalid));
        Assert.That(receiver.DecodeChunk(Frame(Wire((byte)'F', initial + 1, new byte[] { 3 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 3 }));
        receiver.Clear();
    }

    /// <summary>
    /// 首块也不能使用保留的零序号，拒绝后合法首序号仍可完整交付。
    /// </summary>
    [Test]
    public void NoneRejectsInitialZeroSequenceWithoutChangingState()
    {
        var receiver = Create();
        var error = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(Wire((byte)'F', 0, new byte[] { 1 }))));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSequenceNumberInvalid));
        Assert.That(receiver.DecodeChunk(Frame(Wire((byte)'F', 1, new byte[] { 2 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 2 }));
        receiver.Clear();
    }

    /// <summary>
    /// 较大续块之后复用为短终块时只发送有效范围，扩容和缩小均保持完整正文与连续序号。
    /// </summary>
    [Test]
    public void NoneBufferedFramesGrowAndShrinkWithoutTrailingBytes()
    {
        var sender = Create();
        var receiver = Create();
        using var buffer = UaMessageEncoding.CreateBuffer();
        try
        {
            var prefix = new byte[2048];
            prefix.AsSpan().Fill(42);
            var first = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', Request, prefix, buffer);
            Assert.That(first.ToArray(), Is.EqualTo(Wire((byte)'C', 1, prefix)));
            Assert.That(receiver.DecodeChunk(new UaTcpMessage(UaTcpHeader.Read(first.Span, int.MaxValue), first)).Body, Is.Null);

            var suffix = new byte[] { 11, 22 };
            var final = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', Request, suffix, buffer);
            Assert.That(final.ToArray(), Is.EqualTo(Wire((byte)'F', 2, suffix)));
            Assert.That(buffer.Length, Is.EqualTo(final.Length));
            var received = receiver.DecodeChunk(new UaTcpMessage(UaTcpHeader.Read(final.Span, int.MaxValue), final));
            var expected = new byte[prefix.Length + suffix.Length];
            prefix.CopyTo(expected, 0);
            suffix.CopyTo(expected, prefix.Length);
            Assert.That(received.Body!.Value.ToArray(), Is.EqualTo(expected));
            Assert.That(received.RequestId, Is.EqualTo(Request));
        }
        finally
        {
            sender.Clear();
            receiver.Clear();
        }
    }

    /// <summary>
    /// 自有数组入口不借用后续发送的缓冲，缓冲覆盖及归还之后旧帧仍保持独立字节。
    /// </summary>
    [Test]
    public void NoneOwnedFrameSurvivesScratchBufferReuse()
    {
        var sender = Create();
        try
        {
            var body = new byte[] { 1, 2, 3 };
            var owned = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', Request, body);
            using (var buffer = UaMessageEncoding.CreateBuffer())
            {
                var next = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', Request + 1, new byte[] { 4, 5 }, buffer);
                Assert.That(next.ToArray(), Is.EqualTo(Wire((byte)'F', 2, new byte[] { 4, 5 }, Request + 1)));
                buffer.TotalMemory.Span.Fill(99);
            }
            body.AsSpan().Clear();
            Assert.That(owned, Is.EqualTo(Wire((byte)'F', 1, new byte[] { 1, 2, 3 })));
        }
        finally
        {
            sender.Clear();
        }
    }

    /// <summary>原地封装先移动正文再写头，跨容量边界时必须取得扩容后的视图并保持全部字节。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(InitialBodyCapacity - MessageHeaderLength)]
    [TestCase(InitialBodyCapacity - MessageHeaderLength + 1)]
    [TestCase(InitialBodyCapacity)]
    [TestCase(2 * InitialBodyCapacity + 1)]
    public void NoneSingleChunkRetainsBodyAcrossGrowth(int length)
    {
        var sender = Create();
        using var buffer = UaMessageEncoding.CreateBuffer();
        try
        {
            var body = new byte[length];
            const byte marker = 71;
            body.AsSpan().Fill(marker);
            buffer.Write(body);
            var frame = sender.EncodeSingleChunk(UaTcpMessageType.Message, Request, buffer);
            Assert.That(frame.ToArray(), Is.EqualTo(Wire((byte)'F', 1, body)));
            Assert.That(buffer.Length, Is.EqualTo(length + MessageHeaderLength));
            Assert.That(buffer.Position, Is.EqualTo(buffer.Length));
            Assert.That(frame.Span.Overlaps(buffer.TotalMemory.Span, out var offset), Is.True);
            Assert.That(offset, Is.Zero);
        }
        finally
        {
            sender.Clear();
        }
    }

    /// <summary>打开通道使用更长的非对称安全头，原地移动后仍须保留策略、空证书和完整正文。</summary>
    [TestCase(1)]
    [TestCase(InitialBodyCapacity)]
    public void NoneSingleOpenChunkPreservesSecurityHeaderAndBody(int length)
    {
        var sender = Create();
        using var buffer = UaMessageEncoding.CreateBuffer();
        try
        {
            var body = new byte[length];
            const byte marker = 73;
            body.AsSpan().Fill(marker);
            buffer.Write(body);
            var frame = sender.EncodeSingleChunk(UaTcpMessageType.Open, Request, buffer);
            var header = UaTcpHeader.Read(frame.Span, int.MaxValue);
            Assert.That(header.Type, Is.EqualTo(UaTcpMessageType.Open));
            Assert.That(header.Chunk, Is.EqualTo((byte)'F'));
            Assert.That(header.Length, Is.EqualTo(frame.Length));
            var reader = new UaBinaryReader(frame.Span[UaSecureConversation.TcpHeaderLength..]);
            Assert.That(reader.ReadUInt32(), Is.EqualTo(Channel));
            Assert.That(reader.ReadString(), Is.EqualTo(UaSecurityPolicies.None));
            Assert.That(reader.ReadByteString(), Is.Null);
            Assert.That(reader.ReadByteString(), Is.Null);
            Assert.That(reader.ReadUInt32(), Is.EqualTo(1));
            Assert.That(reader.ReadUInt32(), Is.EqualTo(Request));
            Assert.That(frame.Span[^length..].SequenceEqual(body), Is.True);
        }
        finally
        {
            sender.Clear();
        }
    }

    /// <summary>无法容纳帧头或超出协商容量时保留原正文和发送序号，随后合法帧仍使用首序号。</summary>
    [Test]
    public void NoneSingleChunkFailurePreservesBodyAndSequence()
    {
        var sender = Create();
        var body = new byte[] { 11, 22 };
        using var fixedBuffer = new ByteBlock(body);
        using var buffer = UaMessageEncoding.CreateBuffer();
        try
        {
            Assert.That(() => sender.EncodeSingleChunk(UaTcpMessageType.Message, Request, fixedBuffer),
                Throws.TypeOf<NotSupportedException>());
            Assert.That(fixedBuffer.Memory.ToArray(), Is.EqualTo(body));
            sender.SendChunkLength = MessageHeaderLength + 1;
            buffer.Write(body);
            Assert.That(() => sender.EncodeSingleChunk(UaTcpMessageType.Message, Request, buffer),
                Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
            Assert.That(buffer.Memory.ToArray(), Is.EqualTo(body));
            sender.SendChunkLength = UaTcpDevice.DefaultMaximumChunkLength;
            var frame = sender.EncodeSingleChunk(UaTcpMessageType.Message, Request, buffer);
            Assert.That(frame.ToArray(), Is.EqualTo(Wire((byte)'F', 1, body)));
        }
        finally
        {
            sender.Clear();
        }
    }

    /// <summary>
    /// 协议拒绝及目标缓冲无法扩容均不消耗序号；下一次正常发送仍使用首序号。
    /// </summary>
    [Test]
    public void NoneBufferedFailurePreservesNextSequence()
    {
        var sender = Create();
        using var buffer = UaMessageEncoding.CreateBuffer();
        using var fixedBuffer = new ByteBlock(new byte[1]);
        try
        {
            var invalid = Assert.Throws<UaException>(() => sender.EncodeChunk(UaTcpMessageType.Open, (byte)'C', Request, Array.Empty<byte>(), buffer));
            Assert.That(invalid!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
            Assert.That(() => sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', Request, new byte[] { 3 }, fixedBuffer),
                Throws.TypeOf<NotSupportedException>());
            var result = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', Request, new byte[] { 4 }, buffer);
            Assert.That(result.ToArray(), Is.EqualTo(Wire((byte)'F', 1, new byte[] { 4 })));
        }
        finally
        {
            sender.Clear();
        }
    }

    /// <summary>
    /// 仅配置真实已有内部契约，不通过新保护类型使改前对照发生类型加载失败。
    /// </summary>
    private static UaSecureConversation Create()
    {
        return new UaSecureConversation(8192) { ChannelId = Channel, TokenId = Token };
    }

    /// <summary>
    /// 独立写入 None 消息的固定布局，不使用被测发送路径制造失败输入。
    /// </summary>
    private static byte[] Wire(byte chunk, uint sequence, byte[] body, uint request = Request)
    {
        var wire = new byte[24 + body.Length];
        new UaTcpHeader(UaTcpMessageType.Message, chunk, wire.Length).Write(wire);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(8), Channel);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(12), Token);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(16), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(20), request);
        body.CopyTo(wire, 24);
        return wire;
    }

    /// <summary>
    /// 正常输入的元数据严格取自原始线头；元数据篡改用例显式绕过此辅助方法。
    /// </summary>
    private static UaTcpMessage Frame(byte[] wire)
    {
        return new UaTcpMessage(UaTcpHeader.Read(wire, int.MaxValue), wire);
    }
}
