using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>模型正文直接编码须保持线格式、显式快照、嵌套配额与真实历史更新合同。</summary>
public sealed class ModelExtensionEncodingTests
{
    /// <summary>正文超过初始缓冲，验证扩容后长度回填仍指向最终数组。</summary>
    private const int PayloadLength = 24 * 1024;

    /// <summary>直接缓冲和普通外部缓冲产生相同正文，嵌套模型共享当前消息的编码深度。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ModelEncodingMatchesSnapshotThroughNestedAndGrowingBuffers(bool externalBuffer)
    {
        var inner = new Argument
        {
            Name = new string('a', PayloadLength),
            DataType = UaNodeIds.Int32,
            ValueRank = UaValueRanks.OneDimension,
            ArrayDimensions = new uint[] { 3 },
            Description = new UaLocalizedText("参数", "zh")
        };
        var outer = new ReadRequest { RequestHeader = new RequestHeader { AdditionalHeader = UaExtensionObject.FromModel(inner) } };
        var model = UaExtensionObject.FromModel(outer);
        var expected = Encode(UaMessageEncoding.EncodeExtension(outer), false);
        var actual = Encode(model, externalBuffer);
        Assert.That(actual, Is.EqualTo(expected));
        var reader = new UaBinaryReader(actual);
        var decoded = (ReadRequest)UaMessageEncoding.DecodeExtension(reader.ReadExtensionObject())!;
        reader.EnsureEnd();
        var nested = (Argument)UaMessageEncoding.DecodeExtension(decoded.RequestHeader.AdditionalHeader)!;
        Assert.That(nested.Name, Is.EqualTo(inner.Name));
        Assert.That(nested.ArrayDimensions, Is.EqualTo(new uint[] { 3 }));
        Assert.That(nested.Description, Is.EqualTo(inner.Description));
    }

    /// <summary>未读取Body时每次发送读取稳定模型，首次公开快照后只观察数组修改而不再读取旧模型。</summary>
    [Test]
    public void PublicBodyFreezesModelAndPreservesSharedMutableArrayIdentity()
    {
        var model = new Argument { Name = "before" };
        var extension = UaExtensionObject.FromModel(model);
        _ = Encode(extension, false);
        model.Name = "latest";
        Assert.That(ReadArgument(Encode(extension, false)).Name, Is.EqualTo("latest"));
        var copy = extension;
        var bytes = extension.Body!;
        model.Name = "changed-after-snapshot";
        Assert.That(copy.Body, Is.SameAs(bytes));
        Assert.That(ReadArgument(Encode(copy, false)).Name, Is.EqualTo("latest"));
        var replacement = UaMessageEncoding.EncodeExtension(new Argument { Name = "public" }).Body!;
        Assert.That(replacement.Length, Is.EqualTo(bytes.Length));
        replacement.CopyTo(bytes, 0);
        Assert.That(ReadArgument(Encode(extension, false)).Name, Is.EqualTo("public"));
        var owned = UaMessageEncoding.EncodeExtension(model);
        model.Name = "last";
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(owned)!).Name, Is.EqualTo("changed-after-snapshot"));
    }

    /// <summary>并发编码不共享写入状态，首次公开正文仍只发布一个数组身份。</summary>
    [Test]
    public async Task ConcurrentEncodingAndBodyReadersKeepOnePublishedIdentity()
    {
        var model = new Argument { Name = new string('b', PayloadLength), DataType = UaNodeIds.String };
        var extension = UaExtensionObject.FromModel(model);
        var expected = Encode(UaMessageEncoding.EncodeExtension(model), false);
        using var gate = new ManualResetEventSlim();
        var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            var wire = Encode(extension, false);
            return (Wire: wire, Body: extension.Body);
        })).ToArray();
        gate.Set();
        var results = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var result in results)
        {
            Assert.That(result.Wire, Is.EqualTo(expected));
            Assert.That(result.Body, Is.SameAs(results[0].Body));
        }
    }

    /// <summary>长度前缀自身、正文总长、数组数量与嵌套结构都必须受本次编码器预算约束。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DirectModelEncodingHonorsOuterBodyArrayAndDepthLimits(bool externalBuffer)
    {
        var model = new Argument { Name = new string('c', PayloadLength), ArrayDimensions = new uint[] { 1, 2, 3 } };
        var extension = UaExtensionObject.FromModel(model);
        var length = Encode(extension, false).Length;
        var exact = new UaEncodingLimits(length, length, 3);
        Assert.That(Encode(extension, externalBuffer, exact), Has.Length.EqualTo(length));
        RequireLimit(extension, externalBuffer, new UaEncodingLimits(length - 1, length - 1));
        RequireLimit(extension, externalBuffer, new UaEncodingLimits(length, PayloadLength));
        RequireLimit(extension, externalBuffer, new UaEncodingLimits(length, length, 2));
        var nested = UaExtensionObject.FromModel(new ReadRequest
        {
            RequestHeader = new RequestHeader
            { AdditionalHeader = extension }
        });
        RequireLimit(nested, externalBuffer, new UaEncodingLimits(maxDepth: 2));
        Assert.That(ReadArgument(Encode(extension, externalBuffer)).Name, Is.EqualTo(model.Name));
    }

    /// <summary>预分配发送目标复用生成编码器，不为大模型创建临时的独占字节正文。</summary>
    [Test]
    public void DirectSendEncodingAvoidsIntermediateOwnedBody()
    {
        var extension = UaExtensionObject.FromModel(new Argument { Name = new string('d', PayloadLength) });
        using var output = UaMessageEncoding.CreateBuffer();
        var warm = new UaBinaryWriter(output);
        warm.WriteExtensionObject(extension);
        output.Reset();
        var writer = new UaBinaryWriter(output);
        var before = GC.GetAllocatedBytesForCurrentThread();
        writer.WriteExtensionObject(extension);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(PayloadLength / 4));
        Assert.That(ReadArgument(output.Span.ToArray()).Name, Has.Length.EqualTo(PayloadLength));
    }

    /// <summary>已有前缀与多个扩展共用发送目标，扩容后的长度回填不能覆盖相邻消息。</summary>
    [Test]
    public void LengthBackfillPreservesExistingPrefixAndFollowingExtension()
    {
        var first = UaExtensionObject.FromModel(new Argument { Name = new string('p', PayloadLength) });
        var second = UaExtensionObject.FromModel(new Argument { Name = "following" });
        var expectedFirst = Encode(first, false);
        var expectedSecond = Encode(second, false);
        using var output = UaMessageEncoding.CreateBuffer();
        var prefix = new byte[] { 1, 3, 5, 7 };
        output.Write(prefix);
        var writer = new UaBinaryWriter(output);
        writer.WriteExtensionObject(first);
        writer.WriteExtensionObject(second);
        Assert.That(output.Span[..prefix.Length].ToArray(), Is.EqualTo(prefix));
        Assert.That(output.Span.Slice(prefix.Length, expectedFirst.Length).ToArray(), Is.EqualTo(expectedFirst));
        Assert.That(output.Span[(prefix.Length + expectedFirst.Length)..].ToArray(), Is.EqualTo(expectedSecond));
        Assert.That(writer.WrittenCount, Is.EqualTo(expectedFirst.Length + expectedSecond.Length));
    }

    /// <summary>源模型形成循环时按递归配额拒绝，异常离开正文后仍恢复外层写入预算。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void CyclicModelFailsWithinDepthBudgetAndRestoresOuterLimit(bool externalBuffer)
    {
        var model = new ReadRequest();
        var extension = UaExtensionObject.FromModel(model);
        model.RequestHeader = new RequestHeader { AdditionalHeader = extension };
        RequireLimit(extension, externalBuffer, new UaEncodingLimits(maxDepth: 4));
        Assert.Throws<UaException>(() => _ = extension.Body);
        using var output = UaMessageEncoding.CreateBuffer();
        var writer = new UaBinaryWriter(output, new UaEncodingLimits(1024, 32));
        try
        {
            writer.WriteExtensionObject(UaExtensionObject.FromModel(new Argument { Name = new string('x', 64) }));
            Assert.Fail("The model body must exceed its byte-string quota.");
        }
        catch (UaException error)
        {
            Assert.That(error.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        }
        var start = writer.WrittenCount;
        writer.WriteRaw(new byte[128]);
        Assert.That(writer.WrittenCount, Is.EqualTo(start + 128));
    }

    /// <summary>JSON和XML继续输出标准结构字段，首次正文快照后的模型修改不影响文本结果。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void TextEncodingPreservesModelSnapshot(bool xml)
    {
        var model = new Argument { Name = "文本", DataType = UaNodeIds.String };
        var extension = UaExtensionObject.FromModel(model);
        var value = new UaVariant(UaBuiltInType.ExtensionObject, extension);
        var expected = new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(model));
        var actualBytes = xml ? UaXmlEncoding.EncodeVariant(value) : UaJsonEncoding.EncodeVariant(value);
        var expectedBytes = xml ? UaXmlEncoding.EncodeVariant(expected) : UaJsonEncoding.EncodeVariant(expected);
        Assert.That(actualBytes, Is.EqualTo(expectedBytes));
        model.Name = "changed";
        var again = xml ? UaXmlEncoding.EncodeVariant(value) : UaJsonEncoding.EncodeVariant(value);
        Assert.That(again, Is.EqualTo(expectedBytes));
    }

    /// <summary>存活配额统计固定模型快照，克隆取得自己的数组并继续遵守调用方字节预算。</summary>
    [Test]
    public void RetainedQuotaAndCloneOwnTheMaterializedSnapshot()
    {
        var model = new Argument { Name = new string('s', PayloadLength) };
        var extension = UaExtensionObject.FromModel(model);
        var value = new UaVariant(UaBuiltInType.ExtensionObject, extension);
        var retained = UaValueOperations.RetainedBytes(value);
        Assert.That(retained, Is.GreaterThan(PayloadLength));
        var clone = (UaExtensionObject)UaValueOperations.Clone(value).Value!;
        Assert.That(clone.Body, Is.Not.SameAs(extension.Body));
        Assert.That(clone.Body, Is.EqualTo(extension.Body));
        model.Name = "changed";
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(extension)!).Name, Has.Length.EqualTo(PayloadLength));
        extension.Body![0] ^= 1;
        Assert.That(clone.Body, Is.Not.EqualTo(extension.Body));
        Assert.Throws<UaException>(() => UaValueOperations.Clone(value, new UaEncodingLimits(1024, 512)));
    }

    /// <summary>历史事件经真实TCP提交与读取，发送结束后修改原模型不应改变已提交的服务器快照。</summary>
    [Test]
    public async Task DirectModelsReachHistoryServicesAndSurviveLaterMutation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var store = new UaMemoryHistoryStore();
        await using var server = HistoryEventTests.Server(store);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var row = HistoryEventTests.Row(1, 1, 500, new string('e', PayloadLength));
        var update = new UpdateEventDetails
        {
            NodeId = HistoryEventTests.NotifierId,
            PerformInsertReplace = PerformUpdateType.Insert,
            Filter = HistoryEventTests.Filter(),
            EventData = new[] { row }
        };
        var inserted = await client.HistoryUpdateAsync(new HistoryUpdateRequest
        { HistoryUpdateDetails = new[] { UaExtensionObject.FromModel(update) } }, timeout.Token);
        Assert.That(inserted.Results![0].OperationResults, Is.EqualTo(new[] { UaStatusCodes.GoodEntryInserted }));
        update.EventData = Array.Empty<HistoryEventFieldList>();
        var response = await client.HistoryReadAsync(new HistoryReadRequest
        {
            HistoryReadDetails = UaExtensionObject.FromModel(HistoryEventTests.Details()),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryEventTests.NotifierId } }
        }, timeout.Token);
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var events = ((HistoryEvent)UaMessageEncoding.DecodeExtension(response.Results[0].HistoryData)!).Events!;
        Assert.That(events, Has.Length.EqualTo(1));
        Assert.That(HistoryEventTests.Message(events[0]), Is.EqualTo(new string('e', PayloadLength)));
    }

    /// <summary>相同入口覆盖可回填发送缓冲和任意IBufferWriter，所有结果都取得独占字节副本。</summary>
    private static byte[] Encode(UaExtensionObject value, bool externalBuffer, UaEncodingLimits? limits = null)
    {
        if (externalBuffer)
        {
            var output = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(output, limits);
            writer.WriteExtensionObject(value);
            return output.WrittenSpan.ToArray();
        }
        using var buffer = UaMessageEncoding.CreateBuffer();
        var binary = new UaBinaryWriter(buffer, limits);
        binary.WriteExtensionObject(value);
        return buffer.Span.ToArray();
    }

    /// <summary>完整读取扩展并校验尾部，测试不会仅依据长度相同判断协议正确。</summary>
    private static Argument ReadArgument(byte[] bytes)
    {
        var reader = new UaBinaryReader(bytes);
        var value = (Argument)UaMessageEncoding.DecodeExtension(reader.ReadExtensionObject())!;
        reader.EnsureEnd();
        return value;
    }

    /// <summary>预算失败保持协议错误码，不接受输出截断或外部缓冲异常代替配额拒绝。</summary>
    private static void RequireLimit(UaExtensionObject value, bool externalBuffer, UaEncodingLimits limits)
    {
        var exception = Assert.Throws<UaException>(() => Encode(value, externalBuffer, limits));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }
}
