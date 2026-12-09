using System;
using System.Buffers.Binary;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>安全头解析不把默认业务正文限额误用为分块上限，中止诊断仍遵循实例字段预算。</summary>
public sealed class SecureReceiveQuotaTests
{
    /// <summary>独立帧中的安全通道标识。</summary>
    private const uint ChannelId = 17;

    /// <summary>独立帧中的当前 Token 标识。</summary>
    private const uint TokenId = 19;

    /// <summary>显式大分块超过默认 64 MiB 时，仅读安全头不会提前按默认业务正文上限拒绝。</summary>
    [Test]
    public void ExplicitLargeChunkIsNotRejectedByHeaderReaderDefault()
    {
        var length = UaEncodingLimits.Default.MaxMessageLength + 1;
        var limits = new UaEncodingLimits(length, 1024);
        var receiver = new UaSecureConversation(limits) { ChannelId = ChannelId, TokenId = TokenId };
        var wire = Frame(length, (byte)'F', 1);
        wire[^1] = 93;
        using var decoded = receiver.DecodeBorrowedChunk(new UaTcpMessage(UaTcpHeader.Read(wire, wire.Length), wire));
        Assert.That(decoded.Body!.Value.Length, Is.EqualTo(length));
        Assert.That(decoded.Body.Value.Span[^1], Is.EqualTo(93));
        Assert.That(decoded.RentedBody, Is.Null);
        var next = Frame(1, (byte)'F', 2);
        using var successor = receiver.DecodeBorrowedChunk(new UaTcpMessage(UaTcpHeader.Read(next, next.Length), next));
        Assert.That(successor.Body!.Value.Length, Is.EqualTo(1));
    }

    /// <summary>中止理由不是无限制诊断字段，超限中止不提交序号，合法后继仍可继续。</summary>
    [TestCase(0)]
    [TestCase(1)]
    public void AbortReasonUsesLocalFieldLimit(int excess)
    {
        const int reasonLimit = 16;
        var receiver = new UaSecureConversation(new UaEncodingLimits(1024, reasonLimit))
        { ChannelId = ChannelId, TokenId = TokenId };
        var wire = Frame(2 * sizeof(uint) + reasonLimit + excess, (byte)'A', 1);
        var body = wire.AsSpan(UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(body, UaStatusCodes.BadUnexpectedError);
        BinaryPrimitives.WriteInt32LittleEndian(body[sizeof(uint)..], reasonLimit + excess);
        body[(2 * sizeof(uint))..].Fill((byte)'x');
        if (excess == 0)
        {
            using var decoded = receiver.DecodeBorrowedChunk(new UaTcpMessage(UaTcpHeader.Read(wire, wire.Length), wire));
            Assert.That(decoded.Abort!.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
            Assert.That(decoded.Abort.Message, Is.EqualTo(new string('x', reasonLimit)));
        }
        else
        {
            var error = Assert.Throws<UaException>(() => receiver.DecodeBorrowedChunk(new UaTcpMessage(UaTcpHeader.Read(wire, wire.Length), wire)));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        }
        var next = Frame(1, (byte)'F', excess == 0 ? 2u : 1u);
        using var successor = receiver.DecodeBorrowedChunk(new UaTcpMessage(UaTcpHeader.Read(next, next.Length), next));
        Assert.That(successor.Body!.Value.Length, Is.EqualTo(1));
    }

    /// <summary>直接构造 None 固定头和序列号，仅读者和重组器属于被测实现。</summary>
    private static byte[] Frame(int bodyLength, byte kind, uint sequence)
    {
        var wire = new byte[UaSecureConversation.SymmetricHeaderLength + UaSecureConversation.SequenceHeaderLength + bodyLength];
        new UaTcpHeader(UaTcpMessageType.Message, kind, wire.Length).Write(wire);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.TcpHeaderLength), ChannelId);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.BaseHeaderLength), TokenId);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.SymmetricHeaderLength), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(UaSecureConversation.SymmetricHeaderLength + sizeof(uint)), 1);
        return wire;
    }
}
