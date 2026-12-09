using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>会话响应只共享不可变短文本，扩展正文与退役会话保持独立生命周期。</summary>
public sealed class ResponseTextCacheTests
{
    /// <summary>连续和分段响应复用相同文本，长文本与不同编码值仍独立解码。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SharedStringsPreserveExactValuesAndIndependentArrays(bool segmented)
    {
        using var cache = new UaDecodedTextCache(concurrent: true);
        string[] expected = ["response.value", "温度😀", "café", "cafe\u0301", new('x', 129)];
        var wire = Strings(expected);
        var first = ReadStrings(wire, cache, segmented);
        var second = ReadStrings(wire, cache, segmented);
        Assert.That(second, Is.EqualTo(expected).And.Not.SameAs(first));
        for (var index = 0; index < expected.Length - 1; index++)
            Assert.That(second[index], Is.SameAs(first[index]));
        Assert.That(second[^1], Is.Not.SameAs(first[^1]));
        Array.Clear(wire);
        Assert.That(first, Is.EqualTo(expected));
    }

    /// <summary>热缓存不能跳过非法字节、截断和逐字段的逻辑配额。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void WarmCacheRetainsValidation(bool segmented)
    {
        using var cache = new UaDecodedTextCache(concurrent: true);
        var wire = Strings(["response.value"]);
        _ = ReadStrings(wire, cache, segmented);
        var invalid = wire.ToArray();
        invalid[sizeof(int) * 2 + 1] = byte.MaxValue;
        Assert.That(() => ReadStrings(invalid, cache, segmented), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(() => ReadStrings(wire[..^1], cache, segmented), Throws.TypeOf<UaException>());
        var repeated = Strings(Enumerable.Repeat("response.value", 8).ToArray());
        Assert.That(() => ReadStrings(repeated, cache, segmented, new UaEncodingLimits(repeated.Length, repeated.Length)),
            Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(ReadStrings(wire, cache, segmented), Is.EqualTo(new[] { "response.value" }));
    }

    /// <summary>不同输入所有权均保留正文数组身份和可变正文语义，已释放缓存仍允许解码。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ExtensionBodiesShareTextsWithoutSharingMutableStorage(bool segmented, bool defer)
    {
        using var cache = new UaDecodedTextCache(concurrent: true);
        var text = new string('a', 96);
        var model = new Argument { Name = text };
        var writer = new ArrayBufferWriter<byte>();
        var encoder = new UaBinaryWriter(writer);
        encoder.WriteExtensionObject(UaMessageEncoding.EncodeExtension(model));
        var first = ReadExtension(writer.WrittenMemory, cache, segmented, defer);
        var second = ReadExtension(writer.WrittenMemory, cache, segmented, defer);
        var firstModel = (Argument)UaMessageEncoding.DecodeExtension(first)!;
        var secondModel = (Argument)UaMessageEncoding.DecodeExtension(second)!;
        Assert.That(secondModel.Name, Is.SameAs(firstModel.Name));
        var firstBytes = first.Body!;
        Assert.That(first.Body, Is.SameAs(firstBytes));
        Assert.That(second.Body, Is.Not.SameAs(firstBytes));
        var replacement = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('b', 96) });
        replacement.Body!.CopyTo(firstBytes, 0);
        cache.Dispose();
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(first)!).Name, Is.EqualTo(new string('b', 96)));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(second)!).Name, Is.EqualTo(text));
    }

    /// <summary>延后正文不强引用会话缓存，缓存被回收后仍能还原完整业务模型。</summary>
    [Test]
    [NonParallelizable]
    public void RetainedBodyDoesNotKeepSessionCacheAlive()
    {
        var (extension, reference) = DetachedBody();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(reference.IsAlive, Is.False);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(extension)!).Name, Is.EqualTo(new string('s', 96)));
        GC.KeepAlive(extension);
    }

    /// <summary>真实会话响应共享短值；重新开会话后旧缓存不参与解码，已交付值仍完整。</summary>
    [Test]
    public async Task SessionRetirementStartsNewTextScope()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new UaServer();
        var nodeId = new UaNodeId("Response.Text", 1);
        var expected = "session-specific-温度";
        server.AddressSpace.AddNode(new(nodeId, NodeClass.Variable, new(1, "Text"), default,
            UaNodeIds.String, new(new UaVariant(UaBuiltInType.String, expected)), true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = [new ReadValueId { NodeId = nodeId, AttributeId = UaAttributeIds.Value }]
        };
        var first = await client.ReadAsync(request, timeout.Token);
        var second = await client.ReadAsync(request, timeout.Token);
        var firstText = first.Results![0].Value!.Value.Value;
        Assert.That(second.Results![0].Value!.Value.Value, Is.SameAs(firstText));
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var third = await client.ReadAsync(request, timeout.Token);
        Assert.That(third.Results![0].Value!.Value.Value, Is.EqualTo(expected).And.Not.SameAs(firstText));
        Assert.That(firstText, Is.EqualTo(expected));
    }

    /// <summary>以独立调用栈构造仅弱关联缓存的正文，避免局部变量延长缓存寿命。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaExtensionObject Body, WeakReference Cache) DetachedBody()
    {
        var cache = new UaDecodedTextCache(concurrent: true);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteExtensionObject(UaMessageEncoding.EncodeExtension(new Argument { Name = new string('s', 96) }));
        var body = ReadExtension(output.WrittenMemory, cache, true, true);
        _ = UaMessageEncoding.DecodeExtension(body);
        return (body, new WeakReference(cache));
    }

    /// <summary>通过真实扩展读取边界选择稳定切片或立即复制，再结束输入消费。</summary>
    private static UaExtensionObject ReadExtension(ReadOnlyMemory<byte> wire, UaDecodedTextCache cache, bool segmented, bool defer)
    {
        var reader = segmented
            ? new UaBinaryReader(Sequence(wire), deferExtensionBodies: defer, responseTextCache: cache)
            : new UaBinaryReader(wire, null, defer, responseTextCache: cache);
        var result = reader.ReadExtensionObject();
        reader.EnsureEnd();
        return result;
    }

    /// <summary>编码完整数组，使每个读取器拥有独立的最终数组。</summary>
    private static byte[] Strings(string[] values)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteStringArray(values);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>从同一会话缓存读取数组，读取器仍负责完整的格式与配额校验。</summary>
    private static string[] ReadStrings(byte[] wire, UaDecodedTextCache cache, bool segmented, UaEncodingLimits? limits = null)
    {
        var reader = segmented ? new UaBinaryReader(Sequence(wire), limits, responseTextCache: cache)
            : new UaBinaryReader(wire.AsMemory(), limits, false, responseTextCache: cache);
        var result = new string[reader.ReadArrayLength()];
        for (var index = 0; index < result.Length; index++) result[index] = reader.ReadString()!;
        reader.EnsureEnd();
        return result;
    }

    /// <summary>单字节分段覆盖字符串长度、UTF字符与扩展体跨段路径。</summary>
    private static ReadOnlySequence<byte> Sequence(ReadOnlyMemory<byte> bytes)
    {
        var first = new UaMessageSegment(bytes[..1], 0);
        var last = first;
        for (var index = 1; index < bytes.Length; index++) last = last.Append(bytes.Slice(index, 1));
        return new ReadOnlySequence<byte>(first, 0, last, 1);
    }
}
