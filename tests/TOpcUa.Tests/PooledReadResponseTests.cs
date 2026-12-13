using System;
using System.Linq;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 验证内部读取租约的实际编码范围、完整字段和退出后可继续处理下一响应。
/// </summary>
public sealed class PooledReadResponseTests
{
    /// <summary>同档租约已在途时只分配实际结果数量，避免并发批量读取重复承担向上取整的容量。</summary>
    [TestCase(1)]
    [TestCase(17)]
    [TestCase(1000)]
    [TestCase(UaServerConnection.MaximumServiceOperations)]
    [NonParallelizable]
    public void BusyBucketUsesExactSizedIndependentStorage(int count)
    {
        using var first = new UaPooledReadResponse(count);
        using var second = new UaPooledReadResponse(count);
        first.Buffer[0] = new UaDataValue(UaVariant.FromInt32(41));
        second.Buffer[^1] = new UaDataValue(UaVariant.FromInt32(42));
        Assert.That(second.Buffer, Has.Length.EqualTo(count));
        Assert.That(second.Buffer, Is.Not.SameAs(first.Buffer));
        Assert.That(first.Buffer[0].Value!.Value.GetInt32(), Is.EqualTo(41));
        Assert.That(second.Buffer[^1].Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>归还时清空整个租赁容量，下一请求不能看到有效区或尾部遗留的值引用。</summary>
    [Test]
    public void ReleasedLeaseClearsTheWholeRentedCapacity()
    {
        var first = new UaPooledReadResponse(17);
        var buffer = first.Buffer;
        for (var index = 0; index < buffer.Length; index++)
            buffer[index] = new UaDataValue(new UaVariant(UaBuiltInType.String, "引用 " + index));
        using var concurrent = new UaPooledReadResponse(17);
        concurrent.Buffer[0] = new UaDataValue(UaVariant.FromInt32(42));
        first.Dispose();
        Assert.That(buffer, Is.All.EqualTo(default(UaDataValue)));
        Assert.That(concurrent.Buffer[0].Value!.Value.GetInt32(), Is.EqualTo(42));
        first.Dispose();
        Assert.That(concurrent.Buffer[0].Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 池容量尾部不能成为协议结果，头、诊断和数据值必须与普通响应逐字节一致。
    /// </summary>
    [TestCase(1)]
    [TestCase(17)]
    [TestCase(1000)]
    [TestCase(UaServerConnection.MaximumServiceOperations)]
    public void RentedCapacityEncodesOnlyTheRequestedResults(int count)
    {
        var values = Enumerable.Range(0, count).Select(static index => new UaDataValue(UaVariant.FromInt32(index),
            SourceTimestamp: DateTime.UnixEpoch.AddTicks(index), SourcePicoseconds: 7)).ToArray();
        var header = new ResponseHeader { RequestHandle = 19, Timestamp = DateTime.UnixEpoch, StringTable = new[] { "诊断" } };
        var diagnostics = new[] { new UaDiagnosticInfo { AdditionalInfo = "保持完整诊断" } };
        var expected = UaMessageEncoding.EncodeMessage(new ReadResponse
        {
            ResponseHeader = header,
            Results = values,
            DiagnosticInfos = diagnostics
        });
        byte[] encoded;
        using (var response = new UaPooledReadResponse(count) { ResponseHeader = header, DiagnosticInfos = diagnostics })
        {
            values.CopyTo(response.Buffer, 0);
            encoded = UaMessageEncoding.EncodeMessage(response);
        }
        Assert.That(encoded, Is.EqualTo(expected));
        var reader = new UaBinaryReader(encoded);
        Assert.That(reader.ReadNodeId(), Is.EqualTo(new UaNodeId(UaBinaryEncodingIds.ReadResponse)));
        var decoded = UaProtocolCodec.ReadReadResponse(ref reader);
        reader.EnsureEnd();
        Assert.That(decoded.Results, Is.EqualTo(values));
        Assert.That(decoded.ResponseHeader.RequestHandle, Is.EqualTo(header.RequestHandle));
        Assert.That(decoded.DiagnosticInfos![0]!.AdditionalInfo, Is.EqualTo(diagnostics[0].AdditionalInfo));
    }

    /// <summary>
    /// 编码配额失败后释放租约，后续同容量响应仍能完整编码，重复释放也不会破坏新租约。
    /// </summary>
    [Test]
    public void EncodingFailureAndRepeatedReleaseLeaveTheNextResponseUsable()
    {
        const int count = 17;
        var rejected = new UaPooledReadResponse(count) { ResponseHeader = new ResponseHeader() };
        try
        {
            var error = Assert.Throws<UaException>(() => UaMessageEncoding.EncodeMessage(rejected,
                new UaEncodingLimits(maxArrayLength: 1)));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        }
        finally
        {
            rejected.Dispose();
        }
        using var next = new UaPooledReadResponse(count) { ResponseHeader = new ResponseHeader() };
        for (var index = 0; index < count; index++) next.Buffer[index] = new UaDataValue(UaVariant.FromInt32(index));
        rejected.Dispose();
        var encoded = UaMessageEncoding.EncodeMessage(next);
        var reader = new UaBinaryReader(encoded);
        reader.ReadNodeId();
        var decoded = UaProtocolCodec.ReadReadResponse(ref reader);
        reader.EnsureEnd();
        Assert.That(decoded.Results!.Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(Enumerable.Range(0, count)));
        Assert.Throws<ObjectDisposedException>(() => UaMessageEncoding.EncodeMessage(rejected));
    }
}
