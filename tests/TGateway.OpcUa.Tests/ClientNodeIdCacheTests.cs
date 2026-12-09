using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>客户端并发身份复用保持严格字节、命名空间、配额和独占结果，释放后不再保留文本。</summary>
public sealed class ClientNodeIdCacheTests
{
    /// <summary>不同响应共用身份文本，紧邻的浏览名称继续复用同一已验证值；数组和可变引用描述独占。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void BrowseResponsesShareOnlyImmutableNames(bool segmented)
    {
        using var cache = new UaDecodedTextCache(concurrent: true);
        var expected = Enumerable.Range(0, 1000).Select(static index => "变量😀." + index).ToArray();
        var wire = Encode(expected);
        var first = Decode(wire, cache, segmented);
        var second = Decode(wire, cache, segmented);
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.That(second[index], Is.Not.SameAs(first[index]));
            Assert.That(second[index].NodeId.NodeId.StringIdentifier, Is.SameAs(first[index].NodeId.NodeId.StringIdentifier));
            Assert.That(second[index].NodeId.NodeId.StringIdentifier, Is.EqualTo(expected[index]));
            Assert.That(second[index].BrowseName.Name, Is.SameAs(second[index].NodeId.NodeId.StringIdentifier));
            Assert.That(second[index].DisplayName.Text, Is.SameAs(second[index].NodeId.NodeId.StringIdentifier));
            Assert.That(second[index].DisplayName.Locale, Is.Null);
        }
        first[0].NodeId = new UaExpandedNodeId(new UaNodeId("changed", 1));
        Assert.That(second[0].NodeId.NodeId.StringIdentifier, Is.EqualTo(expected[0]));
        Array.Clear(wire);
        Assert.That(second[^1].NodeId.NodeId.StringIdentifier, Is.EqualTo(expected[^1]));
    }

    /// <summary>热态千项浏览只分配独占结果模型和数组，同一节点的显示文本不再重复解码。</summary>
    [TestCase("Value.")]
    [TestCase("变量😀.")]
    [NonParallelizable]
    public void WarmBrowseResponsesKeepDisplayNamesWithinAllocationBudget(string prefix)
    {
        const int count = 1000;
        const long maximumResponseAllocation = 132 * 1024;
        using var cache = new UaDecodedTextCache(concurrent: true);
        var expected = Enumerable.Range(0, count).Select(index => prefix + index).ToArray();
        var wire = Encode(expected);
        for (var index = 0; index < 8; index++) _ = Decode(wire, cache, false);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Decode(wire, cache, false);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(actual, Has.Length.EqualTo(count));
        Assert.That(actual[^1].DisplayName.Text, Is.EqualTo(expected[^1]));
        Assert.That(allocated, Is.LessThanOrEqualTo(maximumResponseAllocation));
        GC.KeepAlive(actual);
    }

    /// <summary>真实客户端的并发响应由各请求解码，分段和连续输入复用同一缓存且不会串值。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ClientConcurrentBrowseResponsesKeepIndependentModels(bool segmented)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var expected = Enumerable.Range(0, segmented ? 240 : 3).Select(static index => "Client.节点." + index).ToArray();
        var tasks = Enumerable.Range(0, 8).Select(_ => client.BrowseAsync(new BrowseRequest(), timeout.Token).AsTask()).ToArray();
        for (var index = 0; index < tasks.Length; index++)
        {
            var request = await peer.ReadRequestAsync(timeout.Token);
            await peer.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, Response(expected,
                request.Request.RequestHeader.RequestHandle), timeout.Token);
        }
        var replies = await Task.WhenAll(tasks);
        for (var index = 0; index < expected.Length; index++)
        {
            var first = replies[0].Results![0].References![index];
            foreach (var reply in replies.Skip(1))
            {
                var actual = reply.Results![0].References![index];
                Assert.That(actual, Is.Not.SameAs(first));
                Assert.That(actual.NodeId, Is.EqualTo(first.NodeId));
                Assert.That(actual.BrowseName.Name, Is.EqualTo(expected[index]));
            }
        }
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>缓存命中和跨段路径仍逐字段检查非法UTF、截断和逻辑配额，失败后原身份继续可读。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void WarmCacheKeepsInputValidation(bool segmented)
    {
        using var cache = new UaDecodedTextCache(concurrent: true);
        var wire = Encode(["cached-identity"]);
        _ = Decode(wire, cache, segmented);
        var malformed = wire.ToArray();
        malformed[Array.IndexOf(malformed, (byte)'c')] = byte.MaxValue;
        Assert.That(() => Decode(malformed, cache, segmented), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(() => Decode(wire[..^1], cache, segmented), Throws.TypeOf<UaException>());
        Assert.That(() => Decode(wire, cache, segmented, new UaEncodingLimits(wire.Length, 2)), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(Decode(wire, cache, segmented)[0].NodeId.NodeId.StringIdentifier, Is.EqualTo("cached-identity"));
    }

    /// <summary>并行解码与释放交错不会混淆文本，释放后的读取不能重新使旧缓存文本保持存活。</summary>
    [Test]
    [NonParallelizable]
    public async Task ConcurrentDisposalStopsRetentionWithoutChangingValues()
    {
        var (cache, references) = Populate();
        using (cache)
        using (var started = new CountdownEvent(4))
        using (var resume = new ManualResetEventSlim())
        {
            var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
            {
                var name = "after-dispose-" + worker;
                var wire = Encode([name]);
                started.Signal();
                Assert.That(resume.Wait(TimeSpan.FromSeconds(15)), Is.True);
                for (var index = 0; index < 100; index++)
                    Assert.That(Decode(wire, cache, worker % 2 == 0)[0].NodeId.NodeId.StringIdentifier, Is.EqualTo(name));
            })).ToArray();
            try
            {
                Assert.That(started.Wait(TimeSpan.FromSeconds(15)), Is.True);
                cache.Dispose();
            }
            finally { resume.Set(); }
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(references.Count(static value => value.IsAlive), Is.Zero);
            GC.KeepAlive(cache);
        }
    }

    /// <summary>准备独立栈帧中的弱引用，回收验证不受最后一个解码模型的局部变量影响。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaDecodedTextCache Cache, WeakReference[] References) Populate()
    {
        var cache = new UaDecodedTextCache(concurrent: true);
        var wire = Encode(Enumerable.Range(0, 100).Select(static index => "released-identity-" + index).ToArray());
        var decoded = Decode(wire, cache, false);
        return (cache, decoded.Select(static value => new WeakReference(value.NodeId.NodeId.StringIdentifier!)).ToArray());
    }

    /// <summary>响应模型具有完整节点身份、浏览名称、节点类和类型定义，生成器承担实际编码。</summary>
    private static BrowseResponse Response(string[] names, uint handle = 0) => new()
    {
        ResponseHeader = new ResponseHeader { RequestHandle = handle },
        Results = [new BrowseResult { References = names.Select(static name => new ReferenceDescription
        {
            ReferenceTypeId = UaNodeIds.HasComponent, IsForward = true,
            NodeId = new UaExpandedNodeId(new UaNodeId(name, 1)), BrowseName = new UaQualifiedName(1, name),
            DisplayName = new UaLocalizedText(name), NodeClass = NodeClass.Variable,
            TypeDefinition = new UaExpandedNodeId(UaNodeIds.BaseDataVariableType)
        }).ToArray() }]
    };

    /// <summary>仅编码响应正文，独立于各次解码器的输入寿命。</summary>
    private static byte[] Encode(string[] names) => UaMessageEncoding.EncodeExtension(Response(names)).Body!;

    /// <summary>连续或单字节段使用正式响应解码器，完整验证输入结束位置。</summary>
    private static ReferenceDescription[] Decode(byte[] wire, UaDecodedTextCache cache, bool segmented, UaEncodingLimits? limits = null)
    {
        UaBinaryReader reader;
        if (segmented)
        {
            var first = new UaMessageSegment(wire.AsMemory(0, 1), 0);
            var last = first;
            for (var index = 1; index < wire.Length; index++) last = last.Append(wire.AsMemory(index, 1));
            reader = new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, 1), limits, cache);
        }
        else reader = new UaBinaryReader(wire.AsMemory(), limits, false, nodeIdTextCache: cache);
        var response = UaProtocolCodec.ReadBrowseResponse(ref reader);
        reader.EnsureEnd();
        return response.Results![0].References!;
    }
}
