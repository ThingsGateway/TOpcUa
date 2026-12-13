using System;
using System.Buffers;

using NUnit.Framework;

using TOpcUa.Protocol;

using TouchSocket.Core;

namespace TOpcUa.Tests;

/// <summary>扩展对象数组预留保留编码身份、正文所有权、延后求值和逐项失败前缀。</summary>
public sealed class BinaryExtensionObjectReservationTests
{
    /// <summary>每组六种身份包含空、二字节、字符串、GUID、不透明和完整数值节点。</summary>
    private const int IdentityGroupSize = 6;

    /// <summary>独立黄金字节与每组身份逐项对应，不由被测编码器生成预期内容。</summary>
    private const string IdentityGroupHex = "000000"
        + "000601FFFFFFFF"
        + "030200010000007802030000003C783E"
        + "04030033221100554477668899AABBCCDDEEFF0100000000"
        + "050400030000000102FF00"
        + "02FFFFFFFFFFFF0102000000AA55";

    /// <summary>构造相互独立的原始正文，覆盖 None、Binary、XML 及各节点身份宽度。</summary>
    private static UaExtensionObject[] CreateValues(int count)
    {
        var values = new UaExtensionObject[count];
        for (var index = 0; index < values.Length; index++)
            values[index] = (index % IdentityGroupSize) switch
            {
                0 => default,
                1 => new(UaNodeIds.Int32, (byte)UaExtensionObjectEncodings.Binary),
                2 => new(new UaNodeId("x", 2), (byte)UaExtensionObjectEncodings.Xml, "<x>"u8.ToArray()),
                3 => new(new UaNodeId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 3),
                    (byte)UaExtensionObjectEncodings.Binary, Array.Empty<byte>()),
                4 => new(new UaNodeId(new byte[] { 1, 2, byte.MaxValue }, 4)),
                _ => new(new UaNodeId(uint.MaxValue, ushort.MaxValue), (byte)UaExtensionObjectEncodings.Binary,
                    new byte[] { 170, 85 })
            };
        return values;
    }

    /// <summary>超过预留阈值的完整数组逐字节符合独立声明的协议向量。</summary>
    [Test]
    public void RawBodiesAndAllNodeIdFormsMatchGoldenBytes()
    {
        var values = CreateValues(IdentityGroupSize * IdentityGroupSize);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteExtensionObjectArray(values);
        var group = Convert.FromHexString(IdentityGroupHex);
        var expected = new byte[sizeof(int) + IdentityGroupSize * group.Length];
        expected[0] = (byte)values.Length;
        for (var index = 0; index < IdentityGroupSize; index++)
            group.CopyTo(expected, sizeof(int) + index * group.Length);
        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(expected));
    }

    /// <summary>数组、矩阵和阈值两侧保持所有身份、空正文和独占输出，不借用输入数组。</summary>
    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(31, false)]
    [TestCase(32, false)]
    [TestCase(64, false)]
    [TestCase(1024, false)]
    [TestCase(1024, true)]
    [TestCase(16384, true)]
    public void ShapesAndOwnedOutputPreserveEveryIdentity(int count, bool matrix)
    {
        var values = count < 0 ? null : CreateValues(count);
        var expected = count < 0 ? null : CreateValues(count);
        var dimensions = matrix ? new[] { count / 32, 32 } : null;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.ExtensionObject, values, true, dimensions));
        if (values != null)
            foreach (var value in values)
                if (value.Body is { } body) Array.Fill(body, byte.MaxValue);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var decoded = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(decoded.Type, Is.EqualTo(UaBuiltInType.ExtensionObject));
        Assert.That(decoded.IsArray, Is.True);
        Assert.That(decoded.Dimensions, Is.EqualTo(dimensions));
        if (expected == null) Assert.That(decoded.Value, Is.Null);
        else RequireValues((UaExtensionObject[])decoded.Value!, expected);
    }

    /// <summary>通知消息使用真实标准生成器消费扩展数组，后续标记证明正文边界没有漂移。</summary>
    [Test]
    public void GeneratedNotificationPreservesArrayAndFollowingData()
    {
        var model = new NotificationMessage
        {
            SequenceNumber = 17,
            PublishTime = DateTime.MinValue,
            NotificationData = CreateValues(64)
        };
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        model.Encode(ref writer);
        writer.WriteByte(byte.MaxValue);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var decoded = UaProtocolCodec.ReadNotificationMessage(ref reader);
        Assert.That(decoded.SequenceNumber, Is.EqualTo(model.SequenceNumber));
        Assert.That(decoded.PublishTime, Is.EqualTo(model.PublishTime));
        RequireValues(decoded.NotificationData!, model.NotificationData);
        Assert.That(reader.ReadByte(), Is.EqualTo(byte.MaxValue));
        reader.EnsureEnd();
    }

    /// <summary>非法编码、None 正文、节点字段、正文及消息配额均在原逐项位置失败。</summary>
    [TestCase("encoding")]
    [TestCase("noneBody")]
    [TestCase("identifier")]
    [TestCase("field")]
    [TestCase("message")]
    [TestCase("array")]
    public void FailuresPreserveSequentialPrefix(string scenario)
    {
        var values = CreateValues(64);
        values[40] = scenario switch
        {
            "encoding" => new(UaNodeIds.Int32, byte.MaxValue),
            "noneBody" => new(UaNodeIds.Int32, (byte)UaExtensionObjectEncodings.None, new byte[1]),
            "identifier" => new(new UaNodeId(new string('x', 33)), (byte)UaExtensionObjectEncodings.Binary),
            "field" => new(UaNodeIds.Int32, (byte)UaExtensionObjectEncodings.Binary, new byte[33]),
            _ => values[40]
        };
        var limits = new UaEncodingLimits(scenario == "message" ? 129 : 8192, 32,
            scenario == "array" ? 32 : UaEncodingLimits.Default.MaxArrayLength);
        var output = new ArrayBufferWriter<byte>();
        var reference = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output, limits);
        var sequential = new UaBinaryWriter(reference, limits);
        UaException? actual = null;
        UaException? expected = null;
        try { writer.WriteExtensionObjectArray(values); }
        catch (UaException error) { actual = error; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteExtensionObject(value);
        }
        catch (UaException error) { expected = error; }
        Assert.That(expected, Is.Not.Null);
        Assert.That(actual, Is.Not.Null);
        Assert.That(actual!.StatusCode, Is.EqualTo(expected!.StatusCode));
        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(reference.WrittenSpan.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
    }

    /// <summary>固定容量输出仍按原字段申请，不因数组预留改变可提交前缀或错误类型。</summary>
    [Test]
    public void FixedOutputKeepsFailurePosition()
    {
        var values = CreateValues(64);
        using var output = new ByteBlock(new byte[129]);
        using var reference = new ByteBlock(new byte[129]);
        output.Reset();
        reference.Reset();
        var writer = new UaBinaryWriter(output);
        var sequential = new UaBinaryWriter(reference);
        Exception? actual = null;
        Exception? expected = null;
        try { writer.WriteExtensionObjectArray(values); }
        catch (Exception error) { actual = error; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteExtensionObject(value);
        }
        catch (Exception error) { expected = error; }
        Assert.That(actual, Is.TypeOf<NotSupportedException>());
        Assert.That(expected, Is.TypeOf<NotSupportedException>());
        Assert.That(output.Span.ToArray(), Is.EqualTo(reference.Span.ToArray()));
    }

    /// <summary>分段目标的每次借用保持原周期，正文不会引用已经失效的输出片段。</summary>
    [Test]
    public void SegmentedOutputKeepsCompleteBytes()
    {
        var values = CreateValues(64);
        using var output = new SegmentedByteWriter();
        var reference = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var sequential = new UaBinaryWriter(reference);
        writer.WriteExtensionObjectArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteExtensionObject(value);
        Assert.That(output.ToArray(), Is.EqualTo(reference.WrittenSpan.ToArray()));
    }

    /// <summary>每次发送恰好执行一次模型编码，容量预检不得提前执行模型或冻结正文快照。</summary>
    [Test]
    public void DeferredModelsRemainLiveAndEncodeOncePerElement()
    {
        var probe = new ExtensionArrayModelProbe();
        var values = new UaExtensionObject[64];
        Array.Fill(values, UaExtensionObject.FromModel(probe));
        for (var round = 1; round <= 2; round++)
        {
            probe.Model.Name = "round-" + round;
            var output = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(output);
            writer.WriteExtensionObjectArray(values);
            Assert.That(probe.Calls, Is.EqualTo(values.Length * round));
            var reader = new UaBinaryReader(output.WrittenSpan);
            Assert.That(reader.ReadArrayLength(), Is.EqualTo(values.Length));
            foreach (var value in values)
            {
                var decoded = (Argument)UaMessageEncoding.DecodeExtension(reader.ReadExtensionObject())!;
                Assert.That(decoded.Name, Is.EqualTo(probe.Model.Name));
            }
            reader.EnsureEnd();
        }
    }

    /// <summary>前面元素失败时不触碰后续模型，修正后仍能按最新业务状态正常编码。</summary>
    [Test]
    public void FailureBeforeDeferredModelDoesNotExecuteIt()
    {
        var probe = new ExtensionArrayModelProbe();
        var values = CreateValues(64);
        values[1] = new(UaNodeIds.Int32, byte.MaxValue);
        values[^1] = UaExtensionObject.FromModel(probe);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        UaException? failure = null;
        try { writer.WriteExtensionObjectArray(values); }
        catch (UaException error) { failure = error; }
        Assert.That(failure?.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingError));
        Assert.That(probe.Calls, Is.Zero);
        values[1] = default;
        probe.Model.Name = "after-error";
        var nextOutput = new ArrayBufferWriter<byte>();
        var nextWriter = new UaBinaryWriter(nextOutput);
        nextWriter.WriteExtensionObjectArray(values);
        Assert.That(probe.Calls, Is.EqualTo(1));
    }

    /// <summary>延后分段正文仍借用稳定段链；编码后修改源段会被下一次发送观察到。</summary>
    [Test]
    public void DeferredSegmentsAreNotMaterializedDuringReservation()
    {
        var headBytes = new byte[] { 1, 2 };
        var tailBytes = new byte[] { 3, 4 };
        var head = new UaMessageSegment(headBytes, 0);
        var tail = head.Append(tailBytes);
        var extension = UaExtensionObject.FromOwnedBody(UaNodeIds.Int32, (byte)UaExtensionObjectEncodings.Binary,
            new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length));
        var values = new UaExtensionObject[64];
        Array.Fill(values, extension);
        for (var round = 1; round <= 2; round++)
        {
            headBytes[0] = (byte)round;
            var output = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(output);
            writer.WriteExtensionObjectArray(values);
            var reader = new UaBinaryReader(output.WrittenSpan);
            Assert.That(reader.ReadArrayLength(), Is.EqualTo(values.Length));
            foreach (var value in values)
                Assert.That(reader.ReadExtensionObject().Body, Is.EqualTo(new byte[] { (byte)round, 2, 3, 4 }));
            reader.EnsureEnd();
        }
    }

    /// <summary>内容比较保留每个节点身份、编码字节与 null/空正文差异，不依赖数组引用相等。</summary>
    private static void RequireValues(UaExtensionObject[] actual, UaExtensionObject[] expected)
    {
        Assert.That(actual, Has.Length.EqualTo(expected.Length));
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.That(actual[index].EncodingId, Is.EqualTo(expected[index].EncodingId));
            Assert.That(actual[index].Encoding, Is.EqualTo(expected[index].Encoding));
            Assert.That(actual[index].Body, Is.EqualTo(expected[index].Body));
        }
    }
}
