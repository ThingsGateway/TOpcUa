using System;
using System.Buffers;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>分段响应必须保留字段、配额、公开数组和原始帧的所有权语义。</summary>
public sealed class SegmentedResponseTests
{
    /// <summary>不同边界覆盖标量、长度前缀和多字节UTF文本，结果应与连续解码完全一致。</summary>
    [TestCase(1)]
    [TestCase(3)]
    [TestCase(17)]
    [TestCase(255)]
    public void SegmentedFieldsPreserveValuesAndOwnedArrays(int chunkSize)
    {
        const string text = "名称🙂-opcua";
        var bytes = Enumerable.Range(0, 160).Select(static value => (byte)value).ToArray();
        var values = new[] { int.MinValue, -1, 0, int.MaxValue };
        var guid = new Guid("be3f1221-f091-4b24-9552-8be26377d405");
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteInt32(int.MinValue);
        writer.WriteUInt64(ulong.MaxValue);
        writer.WriteDouble(double.NegativeInfinity);
        writer.WriteGuid(guid);
        writer.WriteString(text);
        writer.WriteString(null);
        writer.WriteString(string.Empty);
        writer.WriteByteString(bytes);
        writer.WriteUnmanagedArray(values);
        var source = buffer.WrittenSpan.ToArray();
        var sequence = Segments(source, chunkSize);
        var reader = new UaBinaryReader(sequence);
        Assert.That(reader.ReadInt32(), Is.EqualTo(int.MinValue));
        Assert.That(reader.ReadUInt64(), Is.EqualTo(ulong.MaxValue));
        Assert.That(reader.ReadDouble(), Is.EqualTo(double.NegativeInfinity));
        Assert.That(reader.ReadGuid(), Is.EqualTo(guid));
        Assert.That(reader.ReadString(), Is.EqualTo(text));
        Assert.That(reader.ReadString(), Is.Null);
        Assert.That(reader.ReadString(), Is.Empty);
        var decodedBytes = reader.ReadByteString();
        var decodedValues = reader.ReadUnmanagedArray<int>();
        reader.EnsureEnd();
        Assert.That(reader.Position, Is.EqualTo(source.Length));
        foreach (var memory in sequence)
            if (MemoryMarshal.TryGetArray(memory, out var segment)) Array.Clear(segment.Array!);
        Assert.That(decodedBytes, Is.EqualTo(bytes));
        Assert.That(decodedValues, Is.EqualTo(values));
    }

    /// <summary>跨段的UTF错误、截断长度、数组上限和逻辑分配超限必须仍返回协议错误。</summary>
    [Test]
    public void SegmentedMalformedInputPreservesProtocolLimits()
    {
        AssertStatus(new byte[] { 2, 0, 0, 0, 0xc3, 0x28 }, null, UaStatusCodes.BadDecodingError, false);
        AssertStatus(new byte[] { 3, 0, 0, 0, 0x61, 0x62 }, null, UaStatusCodes.BadDecodingError, false);
        AssertStatus(new byte[] { 0xfe, 0xff, 0xff, 0xff }, null, UaStatusCodes.BadDecodingError, false);
        AssertStatus(new byte[] { 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, new UaEncodingLimits(64, 8), UaStatusCodes.BadDecodingError, false);
        AssertStatus(new byte[] { 5, 0, 0, 0, 97, 98, 99, 100, 101 }, new UaEncodingLimits(9, 5), UaStatusCodes.BadEncodingLimitsExceeded, false);
        AssertStatus(new byte[] { 2, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0 }, new UaEncodingLimits(64, 64, 1), UaStatusCodes.BadDecodingError, true);
    }

    /// <summary>延后正文可以同步解码，公开数组只物化一次且后续解码观察调用方修改。</summary>
    [Test]
    public async Task SegmentedExtensionKeepsPublicArrayIdentityAndMutation()
    {
        var model = new Argument { Name = new string('a', 24000) };
        var encoded = UaMessageEncoding.EncodeExtension(model);
        var writer = new ArrayBufferWriter<byte>();
        var encoder = new UaBinaryWriter(writer);
        encoder.WriteExtensionObject(encoded);
        var reader = new UaBinaryReader(Segments(writer.WrittenSpan.ToArray(), 8192));
        var value = reader.ReadExtensionObject();
        reader.EnsureEnd();
        Assert.That(value.DeferredBody, Is.Not.Null);
        Assert.That(value.DeferredBody!.TryGetSequence(out _), Is.True);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(value)!).Name, Is.EqualTo(model.Name));
        var copies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => value.Body)));
        foreach (var copy in copies) Assert.That(copy, Is.SameAs(copies[0]));
        Assert.That(copies[0], Is.EqualTo(encoded.Body));
        Assert.That(value.DeferredBody.TryGetSequence(out _), Is.False);
        var replacement = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('b', 24000) });
        replacement.Body!.CopyTo(copies[0]!, 0);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(value)!).Name, Is.EqualTo(new string('b', 24000)));
    }

    /// <summary>切片的结束段仍连接后继帧，保留量和延后门槛必须包含整个可达链。</summary>
    [Test]
    public void SegmentedRetentionIncludesReachableTailAndParentCapacity()
    {
        var first = new UaMessageSegment(new byte[128], 0);
        var second = first.Append(new byte[256]);
        var tail = second.Append(new byte[64000]);
        var slice = new ReadOnlySequence<byte>(first, 64, second, 64);
        var body = new UaExtensionBody(slice);
        Assert.That(body.RetainedBytes, Is.GreaterThanOrEqualTo(128 + 256 + tail.Memory.Length));
        _ = body.GetArray();
        Assert.That(body.RetainedBytes, Is.LessThan(1024));

        var writer = new ArrayBufferWriter<byte>();
        var encoder = new UaBinaryWriter(writer);
        encoder.WriteExtensionObject(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('x', 512) }));
        var head = new UaMessageSegment(writer.WrittenMemory, 0);
        head.Append(new byte[64000]);
        var reader = new UaBinaryReader(new ReadOnlySequence<byte>(head, 0, head, head.Memory.Length));
        var value = reader.ReadExtensionObject();
        Assert.That(value.DeferredBody, Is.Null);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(value)!).Name, Has.Length.EqualTo(512));
    }

    /// <summary>交错请求的完成和中止分别归还原预算，已交付段链不会被Clear或后继请求修改。</summary>
    [Test]
    public void SegmentedReassemblyPreservesRequestBudgetAndCompletedBody()
    {
        var assembler = new UaChunkReassembler(12);
        assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 1, 2, 3 }, true, out _);
        assembler.Append(UaTcpMessageType.Message, (byte)'C', 2, new byte[] { 7, 8, 9, 10 }, true, out _);
        Assert.That(() => assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, new byte[6], true, out _), Throws.TypeOf<UaException>());
        Assert.That(() => assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, new byte[1], false, out _), Throws.TypeOf<UaException>());
        Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 4, 5 }, true, out var completed), Is.Null);
        Assert.That(completed.HasValue, Is.True);
        Assert.That(completed!.Value.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
        assembler.Discard(2);
        assembler.Append(UaTcpMessageType.Message, (byte)'C', 1, new byte[12], true, out _);
        assembler.Clear();
        Assert.That(completed.Value.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
        Assert.That(assembler.Append(UaTcpMessageType.Message, (byte)'F', 3, new byte[12], true, out var single)!.Value.Length, Is.EqualTo(12));
        Assert.That(single, Is.Null);
    }

    /// <summary>各段复制为独占数组模拟稳定帧，链在创建后不再追加。</summary>
    private static ReadOnlySequence<byte> Segments(byte[] source, int chunkSize)
    {
        var first = new UaMessageSegment(source.AsSpan(0, Math.Min(source.Length, chunkSize)).ToArray(), 0);
        var last = first;
        for (var offset = last.Memory.Length; offset < source.Length; offset += chunkSize)
            last = last.Append(source.AsSpan(offset, Math.Min(chunkSize, source.Length - offset)).ToArray());
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    /// <summary>捕获协议异常状态码，不通过异常文字或反射判断失败路径。</summary>
    private static void AssertStatus(byte[] wire, UaEncodingLimits? limits, uint status, bool array)
    {
        try
        {
            var reader = new UaBinaryReader(Segments(wire, 1), limits);
            if (array) _ = reader.ReadUnmanagedArray<int>();
            else _ = reader.ReadString();
            Assert.Fail("Expected a UA protocol failure.");
        }
        catch (UaException exception)
        {
            Assert.That(exception.StatusCode, Is.EqualTo(status));
        }
    }
}
