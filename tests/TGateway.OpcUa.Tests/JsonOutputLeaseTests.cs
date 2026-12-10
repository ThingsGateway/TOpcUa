using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>验证中等 JSON 正文从词法器退出、跨上下文交接和高周转时的容量、数据与所有权。</summary>
[NonParallelizable]
public sealed class JsonOutputLeaseTests
{
    /// <summary>归还的大正文不留下可读数据或写游标，其他写入与释放不会改变已交付的独占数组。</summary>
    [Test]
    public void ReusedLeaseIsClearedAndCompletedOutputRemainsOwned()
    {
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri });
        _ = EncodeDigits(context);
        var body = EncodeDigits(context);
        var recovered = context.RentJsonBuffer();
        try
        {
            Assert.That(recovered.Length, Is.Zero);
            Assert.That(recovered.Capacity, Is.GreaterThanOrEqualTo(body.Length));
            Assert.That(recovered.TotalMemory.Span.IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
            var subsequent = Encode(context, new string('z', 16000));
            using var second = JsonDocument.Parse(subsequent);
            Assert.That(second.RootElement.GetString(), Is.EqualTo(new string('z', 16000)));
            using var first = JsonDocument.Parse(body);
            Assert.That(first.RootElement.GetArrayLength(), Is.EqualTo(8000));
            var index = 0;
            foreach (var item in first.RootElement.EnumerateArray())
                Assert.That(item.GetInt32(), Is.EqualTo(index++ % 10));
        }
        finally { context.ReturnJsonBuffer(recovered); }
    }

    /// <summary>更换上下文会退役上一空闲对象。低利用率和超过一 MiB 的正文都不占用下一次的小消息租约。</summary>
    [Test]
    public void ContextChangeAndSizeChangeRetireIdleLeases()
    {
        var first = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri });
        var second = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri });
        _ = EncodeDigits(first);
        using (var singleUse = first.RentJsonBuffer())
            Assert.That(singleUse.Capacity, Is.EqualTo(1024));
        _ = EncodeDigits(first);
        _ = EncodeDigits(second);
        using (var prior = first.RentJsonBuffer())
            Assert.That(prior.Capacity, Is.EqualTo(1024));
        _ = EncodeDigits(second);
        _ = Encode(second, "short");
        using (var reduced = second.RentJsonBuffer())
            Assert.That(reduced.Capacity, Is.EqualTo(1024));
        _ = EncodeDigits(second);
        var oversize = Encode(second, new string('L', 1024 * 1024));
        Assert.That(oversize.Length, Is.EqualTo(1024 * 1024 + 2));
        using var final = second.RentJsonBuffer();
        Assert.That(final.Capacity, Is.EqualTo(1024));
    }

    /// <summary>并发写入器先各自取得租约再同时写入，两个独占结果和之后的重用均保持完整。</summary>
    [Test]
    public async Task OverlappingWritersKeepBothMessages()
    {
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri });
        _ = EncodeDigits(context);
        _ = EncodeDigits(context);
        using var barrier = new Barrier(2);
        var left = new string('a', 11000);
        var right = new string('b', 13000);
        var results = await Task.WhenAll(Task.Run(() => Encode(context, left, barrier)), Task.Run(() => Encode(context, right, barrier)));
        _ = Encode(context, new string('c', 14000));
        using var first = JsonDocument.Parse(results[0]);
        using var second = JsonDocument.Parse(results[1]);
        Assert.That(first.RootElement.GetString(), Is.EqualTo(left));
        Assert.That(second.RootElement.GetString(), Is.EqualTo(right));
    }

    /// <summary>最后一次大正文使用的业务上下文退出后，无需再编码一次即可收回上下文和空闲缓冲对象。</summary>
    [Test]
    public void IdleOwnerAndBufferCanBeCollectedTogether()
    {
        var (context, buffer) = ReleaseContext();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        Assert.That(context.TryGetTarget(out _), Is.False);
        Assert.That(buffer.TryGetTarget(out _), Is.False);
    }

    /// <summary>将最后两个强引用限制在独立栈帧内，让测试只观察真实的弱引用退场。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<UaTextEncodingContext>, WeakReference<ByteBlock>) ReleaseContext()
    {
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri });
        _ = EncodeDigits(context);
        _ = EncodeDigits(context);
        var buffer = context.RentJsonBuffer();
        buffer.GetSpan(18000)[..18000].Fill(73);
        buffer.Advance(18000);
        context.ReturnJsonBuffer(buffer);
        return (new(context), new(buffer));
    }

    /// <summary>逐个写入十进制数字使实际正文超过小缓冲且达到空闲租约的容量利用率。</summary>
    private static byte[] EncodeDigits(UaTextEncodingContext context)
    {
        using var writer = new UaJsonWriter(context);
        writer.StartArray(8000);
        for (var index = 0; index < 8000; index++) writer.WriteInt32(index % 10);
        writer.EndArray();
        return writer.GetEncodedBytes();
    }

    /// <summary>先获取独占租约，并发场景在写入前等待另一编码器获取租约，结束后交付完整数组。</summary>
    private static byte[] Encode(UaTextEncodingContext context, string value, Barrier? barrier = null)
    {
        using var writer = new UaJsonWriter(context);
        if (barrier != null && !barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("Writers did not meet at the barrier.");
        writer.WriteString(value);
        return writer.GetEncodedBytes();
    }
}
