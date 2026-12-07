using System;
using System.Text;
using System.Xml.Linq;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证租赁输出的实际字节预算、独占快照及导出后资源归还。</summary>
public sealed class XmlOutputStorageTests
{
    /// <summary>分块编码只在末块填充，独立 XML 词法解析和标准 Base64 结果检查全部字节。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(767)]
    [TestCase(768)]
    [TestCase(769)]
    [TestCase(1537)]
    [TestCase(16384)]
    public void XmlByteStringsPreserveChunkBoundaries(int length)
    {
        var expected = Bytes(length);
        var encoded = Encode(expected);
        var document = XDocument.Parse(Encoding.UTF8.GetString(encoded));
        var element = document.Root!.Element(XName.Get("Value", UaXmlNames.TypesNamespace))!
            .Element(XName.Get("ByteString", UaXmlNames.TypesNamespace))!;
        Assert.That(element.Value, Is.EqualTo(Convert.ToBase64String(expected)));
        var result = UaXmlEncoding.DecodeVariant(encoded);
        encoded.AsSpan().Clear();
        Assert.That(result.Value, Is.EqualTo(expected));
    }

    /// <summary>混合写入跨越扩容边界后仍精确保留顺序，已交付快照不受追加和再次导出影响。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(1024)]
    [TestCase(16384)]
    [TestCase(262144)]
    public void MixedWritesPreserveIndependentSnapshots(int length)
    {
        var expected = Bytes(length);
        byte[] snapshot;
        using (var output = new UaModelExportStream(length + 1))
        {
            var split = length / 3;
            output.Write(expected, 0, split);
            output.Write(expected.AsSpan(split));
            snapshot = output.ToArray();
            output.WriteByte(byte.MaxValue);
            var appended = output.ToArray();
            Assert.That(output.Length, Is.EqualTo(length + 1));
            Assert.That(appended.AsSpan(0, length).SequenceEqual(expected), Is.True);
            Assert.That(appended[^1], Is.EqualTo(byte.MaxValue));
            if (length != 0) appended[0] ^= byte.MaxValue;
        }
        using (var next = new UaModelExportStream(length)) next.Write(new byte[length]);
        Assert.That(snapshot, Is.EqualTo(expected));
    }

    /// <summary>超限数组、Span 与单字节写入均在提交前拒绝，失败后的合法输出不丢失。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(1024)]
    [TestCase(16384)]
    public void FailedWriteDoesNotChangeCompletedBytes(int length)
    {
        var expected = Bytes(length);
        using var output = new UaModelExportStream(length);
        output.Write(expected);
        var first = Assert.Throws<UaException>(() => output.WriteByte(1));
        var second = Assert.Throws<UaException>(() => output.Write(new byte[] { 2 }, 0, 1));
        Assert.That(first!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(second!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(output.Length, Is.EqualTo(length));
        Assert.That(output.ToArray(), Is.EqualTo(expected));
    }

    /// <summary>已经释放的写入器不能写入由后继导出取得的池化缓冲。</summary>
    [Test]
    public void DisposedOutputCannotWriteIntoNextExport()
    {
        var previous = new UaModelExportStream(1024);
        previous.WriteByte(1);
        var snapshot = previous.ToArray();
        previous.Dispose();
        previous.Dispose();
        using var next = new UaModelExportStream(1024);
        next.WriteByte(2);
        Assert.Throws<ObjectDisposedException>(() => previous.WriteByte(3));
        Assert.That(snapshot, Is.EqualTo(new byte[] { 1 }));
        Assert.That(next.ToArray(), Is.EqualTo(new byte[] { 2 }));
    }

    /// <summary>关闭未完成的 XML 时即使最终刷新超限，也必须归还仍由编码器持有的小缓冲。</summary>
    [Test]
    [NonParallelizable]
    public void FailedXmlDisposeReturnsItsEncodingLease()
    {
        var lease = UaMessageEncoding.RentEncodingBuffer();
        UaMessageEncoding.ReturnEncodingBuffer(lease);
        using var writer = new UaXmlWriter(limits: new UaEncodingLimits(UaEncodingLimits.MinimumMessageLength, 0, 0, 1));
        writer.StartElement("Root");
        var error = Assert.Throws<UaException>(writer.Dispose);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        var returned = UaMessageEncoding.RentEncodingBuffer();
        try
        {
            Assert.That(returned, Is.SameAs(lease));
            Assert.That(returned.Length, Is.Zero);
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(returned);
        }
        var bytes = Bytes(16);
        Assert.That(UaXmlEncoding.DecodeVariant(Encode(bytes)).Value, Is.EqualTo(bytes));
    }

    /// <summary>大 XML 正文只保留最终独占结果的分配量级，防止重新引入完整输出扩容副本。</summary>
    [Test]
    public void LargeXmlEncodingAvoidsIntermediateOwnedBuffers()
    {
        const int length = 262144;
        var value = Bytes(length);
        _ = Encode(value);
        _ = Encode(value);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var encoded = Encode(value);
        var allocation = GC.GetAllocatedBytesForCurrentThread() - before;
        var expected = UaXmlEncoding.DecodeVariant(encoded);
        Assert.That(expected.Value, Is.EqualTo(value));
        Assert.That(allocation, Is.LessThan(450000));
    }

    /// <summary>通过生产编码器完整结束根元素并交付独占正文。</summary>
    private static byte[] Encode(byte[] bytes) => UaXmlEncoding.EncodeVariant(new UaVariant(UaBuiltInType.ByteString, bytes));

    /// <summary>非零递增字节覆盖零填充、偏移和大小端意外变化。</summary>
    private static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        for (var index = 0; index < length; index++) bytes[index] = unchecked((byte)(index * 31 + 7));
        return bytes;
    }
}
