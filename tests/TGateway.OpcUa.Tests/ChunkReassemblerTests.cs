using System;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 直接验证重组集合的准入、预算恢复及正文所有权，不从外层异常猜测集合状态。
/// </summary>
public sealed class ChunkReassemblerTests
{
    /// <summary>
    /// 被共享预算拒绝的新请求不得留下类型占位，预算释放后可正常以另一个消息种类开始。
    /// </summary>
    [Test]
    public void RejectedNewRequestDoesNotLeavePendingState()
    {
        var assembler = new UaChunkReassembler(1);
        Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 1 }), Is.Null);
        var error = Assert.Throws<UaException>(() => assembler.Append(UaTcpMessageType.Message, (byte)'C', 2, new byte[] { 2 }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
        assembler.Discard(1);
        var completed = assembler.Append(UaTcpMessageType.Close, (byte)'F', 2, new byte[] { 3 });
        Assert.That(completed!.Value.ToArray(), Is.EqualTo(new byte[] { 3 }));
        assembler.Clear();
    }

    /// <summary>
    /// 类型或大小拒绝均保留前缀及字节预算，恰好达到预算的最终块仍可成功。
    /// </summary>
    [Test]
    public void RejectedContinuationPreservesPrefixAndExactBudget()
    {
        var assembler = new UaChunkReassembler(3);
        assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 1, 2 });
        Assert.That(() => assembler.Append(UaTcpMessageType.Close, (byte)'F', 1, new byte[] { 3 }), Throws.TypeOf<UaException>());
        Assert.That(() => assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 3, 4 }), Throws.TypeOf<UaException>());
        Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 3 })!.Value.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 4, 5, 6 })!.Value.ToArray(), Is.EqualTo(new byte[] { 4, 5, 6 }));
    }

    /// <summary>
    /// 空块也受请求数配额约束；拒绝不能占用额外槽位，释放后立即可再次接收。
    /// </summary>
    [Test]
    public void IncompleteRequestLimitRecoversAfterDiscardAndClear()
    {
        var assembler = new UaChunkReassembler(0);
        for (uint request = 1; request <= 128; request++)
        {
            Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'C', request, ReadOnlyMemory<byte>.Empty), Is.Null);
        }
        var error = Assert.Throws<UaException>(() => assembler.Append(UaTcpMessageType.Message, (byte)'C', 129, ReadOnlyMemory<byte>.Empty));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfMemory));
        assembler.Discard(1);
        Assert.That(assembler.Append(UaTcpMessageType.Close, (byte)'C', 129, ReadOnlyMemory<byte>.Empty), Is.Null);
        assembler.Clear();
        Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'F', 129, ReadOnlyMemory<byte>.Empty)!.Value.IsEmpty, Is.True);
    }

    /// <summary>
    /// 一个请求的第 1024 块允许完成，第 1025 块被拒绝且可通过中止归还预算。
    /// </summary>
    [Test]
    public void ChunkCountBoundaryIncludesTheFinalChunk()
    {
        var assembler = new UaChunkReassembler(1);
        assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 7 });
        for (var chunk = 1; chunk < 1023; chunk++)
        {
            assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, ReadOnlyMemory<byte>.Empty);
        }
        var completed = assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, ReadOnlyMemory<byte>.Empty);
        Assert.That(completed!.Value.ToArray(), Is.EqualTo(new byte[] { 7 }));
        for (var chunk = 0; chunk < 1024; chunk++)
        {
            assembler.Append(UaTcpMessageType.Message, (byte)'C', 2, ReadOnlyMemory<byte>.Empty);
        }
        Assert.That(() => assembler.Append(UaTcpMessageType.Message, (byte)'F', 2, ReadOnlyMemory<byte>.Empty), Throws.TypeOf<UaException>());
        assembler.Discard(2);
        Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 8 })!.Value.ToArray(), Is.EqualTo(new byte[] { 8 }));
    }

    /// <summary>
    /// 完成后的独立快照不引用待清理的增长缓冲，也不受输入数组或后继重组覆盖。
    /// </summary>
    [Test]
    public void CompletedMultiChunkBodySurvivesClearAndInputChanges()
    {
        var assembler = new UaChunkReassembler(4);
        var prefix = new byte[] { 1, 2 };
        assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, prefix);
        prefix[0] = 99;
        var completed = assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 3, 4 })!.Value;
        assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 5, 6 });
        assembler.Clear();
        Assert.That(completed.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
    }

    /// <summary>
    /// 连续前缀跨越容量边界后仍按原顺序交付，大末块和后继租赁不能覆盖已完成正文。
    /// </summary>
    [TestCase(17, 131072)]
    [TestCase(4097, 37)]
    public void MultiChunkBodyPreservesOrderAcrossBufferGrowth(int prefixLength, int finalLength)
    {
        var expected = new byte[prefixLength * 3 + finalLength];
        for (var index = 0; index < expected.Length; index++) expected[index] = (byte)(index * 31);
        var prefix = expected.AsSpan(0, prefixLength).ToArray();
        var middle = expected.AsSpan(prefixLength, prefixLength * 2).ToArray();
        var suffix = expected.AsSpan(prefixLength * 3).ToArray();
        var assembler = new UaChunkReassembler(expected.Length);
        try
        {
            Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, prefix), Is.Null);
            Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, middle), Is.Null);
            Array.Fill(prefix, byte.MaxValue);
            Array.Fill(middle, byte.MaxValue);
            var completed = assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, suffix)!.Value;
            Array.Fill(suffix, byte.MaxValue);
            Assert.That(completed.ToArray(), Is.EqualTo(expected));
            Assert.That(assembler.Append(UaTcpMessageType.Close, (byte)'C', 1, expected), Is.Null);
            assembler.Clear();
            Assert.That(completed.ToArray(), Is.EqualTo(expected));
        }
        finally { assembler.Clear(); }
    }

    /// <summary>
    /// 空前缀也构成多块消息，最终正文必须独占且不能把输入数组直接交给后续异步消费者。
    /// </summary>
    [TestCase(0)]
    [TestCase(131072)]
    public void EmptyPrefixesStillProduceAnOwnedFinalBody(int length)
    {
        var assembler = new UaChunkReassembler(length);
        try
        {
            assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, ReadOnlyMemory<byte>.Empty);
            assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, ReadOnlyMemory<byte>.Empty);
            var payload = new byte[length];
            Array.Fill(payload, (byte)7);
            var completed = assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, payload)!.Value;
            Array.Fill(payload, (byte)9);
            Assert.That(completed.Length, Is.EqualTo(length));
            Assert.That(completed.ToArray(), Is.All.EqualTo((byte)7));
            Assert.That(assembler.Append(UaTcpMessageType.Close, (byte)'F', 1, payload)!.Value.ToArray(), Is.EqualTo(payload));
        }
        finally { assembler.Clear(); }
    }

    /// <summary>
    /// 完成只归还本请求的已保留字节；末块同样受共享预算约束，其它请求前缀不得被重用覆盖。
    /// </summary>
    [Test]
    public void InterleavedCompletionsPreserveTheSharedByteBudget()
    {
        var assembler = new UaChunkReassembler(10);
        try
        {
            assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 1, 2, 3 });
            assembler.Append(UaTcpMessageType.Message, (byte)'C', 2, new byte[] { 7, 8, 9, 10 });
            var rejected = Assert.Throws<UaException>(() => assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, new byte[4]));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
            var first = assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 4, 5, 6 })!.Value;
            Assert.That(first.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6 }));
            rejected = Assert.Throws<UaException>(() => assembler.Append(UaTcpMessageType.Close, (byte)'C', 3, new byte[7]));
            Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
            assembler.Append(UaTcpMessageType.Close, (byte)'C', 3, new byte[6]);
            assembler.Discard(3);
            var second = assembler.Append(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 11, 12, 13, 14, 15, 16 })!.Value;
            Assert.That(second.ToArray(), Is.EqualTo(new byte[] { 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }));
            Assert.That(first.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6 }));
            assembler.Append(UaTcpMessageType.Close, (byte)'C', 1, new byte[10]);
        }
        finally { assembler.Clear(); }
    }

    /// <summary>
    /// 清理多个非空未完成请求归还完整预算，重复清理后相同请求号可使用另一种消息类型。
    /// </summary>
    [Test]
    public void ClearReleasesNonemptyBodiesBeforeRequestReuse()
    {
        const int length = 8193;
        var assembler = new UaChunkReassembler(length * 2);
        try
        {
            assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, new byte[length]);
            assembler.Append(UaTcpMessageType.Message, (byte)'C', 2, new byte[length]);
            assembler.Clear();
            assembler.Clear();
            var payload = new byte[length * 2];
            Array.Fill(payload, (byte)23);
            assembler.Append(UaTcpMessageType.Close, (byte)'C', 1, payload);
            var completed = assembler.Append(UaTcpMessageType.Close, (byte)'F', 1, ReadOnlyMemory<byte>.Empty)!.Value;
            Assert.That(completed.ToArray(), Is.EqualTo(payload));
            assembler.Discard(1);
            assembler.Clear();
            Assert.That(completed.ToArray(), Is.EqualTo(payload));
        }
        finally { assembler.Clear(); }
    }
}
