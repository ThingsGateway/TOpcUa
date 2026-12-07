using System;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>验证端点文本复用的完整内容、逻辑配额、独占模型和有界并发生命周期。</summary>
public sealed class MetadataTextCacheTests
{
    /// <summary>跨响应只共享不可变元数据，证书、数组、子模型及后继响应仍由各次调用独占。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RepeatedEndpointsKeepIndependentModelsAndArrays(bool segmented)
    {
        using var cache = new UaMetadataTextCache();
        var expected = Endpoint();
        var wire = Encode(expected);
        var first = Decode(wire, cache, segmented);
        var second = Decode(wire, cache, segmented);
        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(second.Server, Is.Not.SameAs(first.Server));
        Assert.That(second.UserIdentityTokens, Is.Not.SameAs(first.UserIdentityTokens));
        Assert.That(second.UserIdentityTokens![0], Is.Not.SameAs(first.UserIdentityTokens![0]));
        Assert.That(second.ServerCertificate, Is.Not.SameAs(first.ServerCertificate));
        Assert.That(second.EndpointUrl, Is.SameAs(first.EndpointUrl));
        Assert.That(second.SecurityPolicyUri, Is.SameAs(first.SecurityPolicyUri));
        Assert.That(second.EndpointUrl, Is.EqualTo(expected.EndpointUrl));
        Assert.That(second.Server!.ApplicationUri, Is.EqualTo(expected.Server!.ApplicationUri));
        Assert.That(second.Server.ApplicationName, Is.EqualTo(expected.Server.ApplicationName));
        Assert.That(second.Server.ApplicationName.Text, Is.SameAs(first.Server!.ApplicationName.Text));
        Assert.That(second.Server.ApplicationName.Locale, Is.SameAs(first.Server.ApplicationName.Locale));
        Assert.That(second.Server.DiscoveryUrls, Is.EqualTo(expected.Server.DiscoveryUrls));
        Assert.That(second.UserIdentityTokens[0].PolicyId, Is.EqualTo("anonymous"));
        first.ServerCertificate![0] = byte.MaxValue;
        first.UserIdentityTokens[0].PolicyId = "changed";
        first.Server.DiscoveryUrls![0] = "changed";
        first.Server.ApplicationName = new UaLocalizedText("changed", "en-US");
        Array.Clear(wire);
        Assert.That(second.ServerCertificate, Is.EqualTo(expected.ServerCertificate));
        Assert.That(second.UserIdentityTokens[0].PolicyId, Is.EqualTo("anonymous"));
        Assert.That(second.Server.DiscoveryUrls, Is.EqualTo(expected.Server.DiscoveryUrls));
        Assert.That(second.Server.ApplicationName, Is.EqualTo(expected.Server.ApplicationName));
        Assert.That(second.EndpointUrl, Is.EqualTo(expected.EndpointUrl));
    }

    /// <summary>真实TCP的并发发现响应共享短元数据，但各次返回的证书、策略和模型保持独立。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConcurrentEndpointResponsesPreserveOwnership(bool segmented)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var endpoints = Enumerable.Range(0, segmented ? 40 : 1).Select(static _ => Endpoint()).ToArray();
        var requests = Enumerable.Range(0, 8).Select(_ => client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token).AsTask()).ToArray();
        for (var index = 0; index < requests.Length; index++)
        {
            var request = await peer.ReadRequestAsync(timeout.Token);
            await peer.SendResponseAsync(UaTcpMessageType.Message, request.RequestId, new GetEndpointsResponse
            {
                ResponseHeader = new ResponseHeader { RequestHandle = request.Request.RequestHeader.RequestHandle },
                Endpoints = endpoints
            }, timeout.Token);
        }
        var responses = await Task.WhenAll(requests);
        Assert.That(responses[0].Endpoints, Has.Length.EqualTo(endpoints.Length));
        var retained = responses[0].Endpoints![0];
        for (var index = 1; index < responses.Length; index++)
        {
            var current = responses[index].Endpoints![0];
            Assert.That(current, Is.Not.SameAs(retained));
            Assert.That(current.ServerCertificate, Is.Not.SameAs(retained.ServerCertificate));
            Assert.That(current.EndpointUrl, Is.EqualTo(retained.EndpointUrl));
            Assert.That(current.Server!.ApplicationName, Is.EqualTo(retained.Server!.ApplicationName));
        }
        retained.EndpointUrl = "changed";
        retained.ServerCertificate![0] = byte.MaxValue;
        Assert.That(responses[^1].Endpoints![0].EndpointUrl, Is.EqualTo(endpoints[0].EndpointUrl));
        Assert.That(responses[^1].Endpoints![0].ServerCertificate, Is.EqualTo(endpoints[0].ServerCertificate));
        Assert.That(client.Channel!.Online, Is.True);
    }

    /// <summary>生成的应用名称保留各存在位组合、Unicode和空值，普通业务文本仍由各次读取独立解码。</summary>
    [TestCase(null, null)]
    [TestCase("", "")]
    [TestCase("服务😀名称", null)]
    [TestCase(null, "zh-CN")]
    [TestCase("服务😀名称", "zh-CN")]
    public void LocalizedMetadataPreservesPresenceAndOrdinaryValueOwnership(string? text, string? locale)
    {
        using var cache = new UaMetadataTextCache();
        var expected = Endpoint();
        expected.Server!.ApplicationName = new UaLocalizedText(text, locale);
        var wire = Encode(expected);
        Assert.That(Decode(wire, cache, false).Server!.ApplicationName, Is.EqualTo(expected.Server.ApplicationName));
        Assert.That(Decode(wire, cache, true).Server!.ApplicationName, Is.EqualTo(expected.Server.ApplicationName));
        var ordinary = EncodeLocalizedText(new UaLocalizedText("ordinary-value", "en-US"));
        var first = ReadLocalizedText(ordinary, cache, false, false);
        var second = ReadLocalizedText(ordinary, cache, false, false);
        Assert.That(second, Is.EqualTo(first));
        Assert.That(second.Text, Is.Not.SameAs(first.Text));
        Assert.That(second.Locale, Is.Not.SameAs(first.Locale));
    }

    /// <summary>本地化元数据缓存命中仍拒绝保留存在位、非法UTF、截断和长度越界，失败不污染后续读取。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LocalizedMetadataPreservesMalformedInputRejection(bool segmented)
    {
        using var cache = new UaMetadataTextCache();
        var expected = new UaLocalizedText("metadata-value", "zh-CN");
        var valid = EncodeLocalizedText(expected);
        Assert.That(ReadLocalizedText(valid, cache, segmented), Is.EqualTo(expected));
        var invalidMask = valid.ToArray();
        const byte reservedPresenceBit = 1 << 2;
        invalidMask[0] |= reservedPresenceBit;
        Assert.That(() => ReadLocalizedText(invalidMask, cache, segmented), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        var invalidText = valid.ToArray();
        invalidText[^1] = byte.MaxValue;
        Assert.That(() => ReadLocalizedText(invalidText, cache, segmented), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        var invalidLocale = EncodeLocalizedText(new UaLocalizedText(null, "zh-CN"));
        invalidLocale[^1] = byte.MaxValue;
        Assert.That(() => ReadLocalizedText(invalidLocale, cache, segmented), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(() => ReadLocalizedText(valid[..^1], cache, segmented), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(() => ReadLocalizedText(valid, cache, segmented, limits: new UaEncodingLimits(valid.Length, 3)),
            Throws.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(ReadLocalizedText(valid, cache, segmented), Is.EqualTo(expected));
    }

    /// <summary>跨响应复用语言与正文不会减免每条消息的逻辑预算，重复字段仍在超额时拒绝。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void LocalizedMetadataCannotBypassAllocationQuota(bool segmented)
    {
        using var cache = new UaMetadataTextCache();
        var expected = new UaLocalizedText("metadata-value", "zh-CN");
        _ = ReadLocalizedText(EncodeLocalizedText(expected), cache, segmented);
        var wire = EncodeLocalizedText(expected, expected);
        var reader = CreateReader(wire, cache, segmented, new UaEncodingLimits(wire.Length, wire.Length));
        Assert.That(reader.ReadMetadataLocalizedText(), Is.EqualTo(expected));
        uint? status = null;
        try { _ = reader.ReadMetadataLocalizedText(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>热态本地化元数据跨读取器复用两个字符串，不为每个响应重复申请文本对象。</summary>
    [Test]
    [NonParallelizable]
    public void WarmLocalizedMetadataDoesNotAllocatePerResponse()
    {
        using var cache = new UaMetadataTextCache();
        var expected = new UaLocalizedText("metadata-value", "zh-CN");
        var wire = EncodeLocalizedText(expected);
        for (var index = 0; index < 1000; index++) _ = ReadLocalizedText(wire, cache, false);
        var before = GC.GetAllocatedBytesForCurrentThread();
        UaLocalizedText result = default;
        for (var index = 0; index < 1000; index++) result = ReadLocalizedText(wire, cache, false);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result, Is.EqualTo(expected));
        Assert.That(allocated, Is.Zero);
    }

    /// <summary>认证身份和普通字符串即使关联同一元数据缓存，仍按原有读取语义独立解码。</summary>
    [Test]
    public void IdentityAndOrdinaryValuesNeverEnterTheMetadataCache()
    {
        using var cache = new UaMetadataTextCache();
        var value = new UserNameIdentityToken { PolicyId = "user-policy", UserName = "private-user", Password = [1, 2, 3] };
        var wire = UaMessageEncoding.EncodeExtension(value).Body!;
        var reader = new UaBinaryReader(wire.AsMemory(), null, false, cache);
        var first = UaProtocolCodec.ReadUserNameIdentityToken(ref reader);
        reader.EnsureEnd();
        reader = new UaBinaryReader(wire.AsMemory(), null, false, cache);
        var second = UaProtocolCodec.ReadUserNameIdentityToken(ref reader);
        reader.EnsureEnd();
        Assert.That(second.UserName, Is.EqualTo(value.UserName).And.Not.SameAs(first.UserName));
        Assert.That(second.Password, Is.EqualTo(value.Password).And.Not.SameAs(first.Password));
        var text = EncodeText("ordinary-value");
        Assert.That(ReadText(text, cache, false), Is.EqualTo("ordinary-value").And.Not.SameAs(ReadText(text, cache, false)));
    }

    /// <summary>短ASCII、Unicode、零字节、空值和长度边界均保持精确值，命中缓存也不借用可变输入。</summary>
    [TestCase("opc.tcp://localhost:4840/ua")]
    [TestCase("端点😀.名称")]
    [TestCase("text\0suffix")]
    [TestCase("")]
    [TestCase(null)]
    public void TextPreservesItsValueAfterInputIsOverwritten(string? text)
    {
        using var cache = new UaMetadataTextCache();
        var wire = EncodeText(text);
        var first = ReadText(wire, cache);
        var second = ReadText(wire, cache);
        Array.Fill(wire, byte.MaxValue);
        Assert.That(first, Is.EqualTo(text));
        Assert.That(second, Is.EqualTo(text));
    }

    /// <summary>热缓存不放过非法UTF、截断或字段长度上限，失败后合法消息仍可正常读取。</summary>
    [Test]
    public void WarmCachePreservesMalformedInputAndLengthRejection()
    {
        using var cache = new UaMetadataTextCache();
        var valid = EncodeText("metadata");
        Assert.That(ReadText(valid, cache), Is.EqualTo("metadata"));
        var invalid = valid.ToArray();
        invalid[^1] = byte.MaxValue;
        Assert.That(() => ReadText(invalid, cache), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(() => ReadText(valid[..^1], cache), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(() => ReadText(valid, cache, limits: new UaEncodingLimits(64, 3)), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(ReadText(valid, cache), Is.EqualTo("metadata"));
    }

    /// <summary>跨消息复用只省实际分配，每条消息内的重复元数据仍消耗完整逻辑预算。</summary>
    [Test]
    public void CachedTextCannotBypassPerMessageAllocationQuota()
    {
        using var cache = new UaMetadataTextCache();
        const string text = "metadata-value";
        _ = ReadText(EncodeText(text), cache);
        var wire = EncodeText(text, text, text);
        var reader = new UaBinaryReader(wire.AsMemory(), new UaEncodingLimits(wire.Length, text.Length), false, cache);
        Assert.That(reader.ReadMetadataString(), Is.EqualTo(text));
        uint? status = null;
        try
        {
            _ = reader.ReadMetadataString();
            _ = reader.ReadMetadataString();
        }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>热态同一元数据跨读取器复用，不为比较输入或保存UTF-8副本产生额外分配。</summary>
    [Test]
    [NonParallelizable]
    public void WarmTextDoesNotAllocatePerResponse()
    {
        using var cache = new UaMetadataTextCache();
        var wire = EncodeText("metadata://stable.endpoint");
        for (var index = 0; index < 1000; index++) _ = ReadText(wire, cache);
        var before = GC.GetAllocatedBytesForCurrentThread();
        string? result = null;
        for (var index = 0; index < 1000; index++) result = ReadText(wire, cache);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result, Is.EqualTo("metadata://stable.endpoint"));
        Assert.That(allocated, Is.Zero);
    }

    /// <summary>远端不断改变短文本时最多保留固定数量，释放后缓存不会被迟到读取重新启用。</summary>
    [Test]
    [NonParallelizable]
    public void RetainedTextIsBoundedAndDisposalIsPermanent()
    {
        var (cache, references) = Populate();
        Collect();
        Assert.That(references.Count(static reference => reference.IsAlive), Is.InRange(1, 64));
        cache.Dispose();
        _ = ReadText(EncodeText("after-dispose"), cache);
        Collect();
        Assert.That(references.Count(static reference => reference.IsAlive), Is.Zero);
        GC.KeepAlive(cache);
    }

    /// <summary>并行读取与释放交错时，散列槽替换不能串值或让已释放表重新成为共享状态。</summary>
    [Test]
    public async Task ConcurrentReadersAndDisposalPreserveExactValues()
    {
        using var cache = new UaMetadataTextCache();
        using var started = new CountdownEvent(4);
        using var resume = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            var expected = "并发😀." + worker;
            var wire = EncodeText(expected);
            Assert.That(ReadText(wire, cache), Is.EqualTo(expected));
            started.Signal();
            Assert.That(resume.Wait(TimeSpan.FromSeconds(15)), Is.True);
            for (var index = 0; index < 300; index++)
                Assert.That(ReadText(wire, cache), Is.EqualTo(expected));
        })).ToArray();
        try
        {
            Assert.That(started.Wait(TimeSpan.FromSeconds(15)), Is.True);
            cache.Dispose();
        }
        finally { resume.Set(); }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>测试端点覆盖生成器标记的三种元数据结构，并保留可变子数组。</summary>
    private static EndpointDescription Endpoint() => new()
    {
        EndpointUrl = "opc.tcp://localhost:4840/元数据😀",
        Server = new ApplicationDescription
        {
            ApplicationUri = "urn:metadata:server", ProductUri = "urn:metadata:product",
            ApplicationName = new UaLocalizedText("测试服务", "zh-CN"),
            ApplicationType = ApplicationType.Server, DiscoveryUrls = ["opc.tcp://localhost:4840/discovery"]
        },
        ServerCertificate = [1, 2, 3], SecurityMode = MessageSecurityMode.None,
        SecurityPolicyUri = UaSecurityPolicies.None,
        UserIdentityTokens = [new UserTokenPolicy { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous }],
        TransportProfileUri = "http://opcfoundation.org/UA-Profile/Transport/uatcp-uasc-uabinary"
    };

    /// <summary>使用正式生成器准备端点正文，后续读取覆盖实际生成的元数据调用入口。</summary>
    private static byte[] Encode(EndpointDescription value) => UaMessageEncoding.EncodeExtension(value).Body!;

    /// <summary>按单字节切段覆盖UTF跨段边界，连续和分段读取复用同一生成的端点解码器。</summary>
    private static EndpointDescription Decode(byte[] wire, UaMetadataTextCache cache, bool segmented)
    {
        var reader = CreateReader(wire, cache, segmented);
        var result = UaProtocolCodec.ReadEndpointDescription(ref reader);
        reader.EnsureEnd();
        return result;
    }

    /// <summary>单字节分段令长度、存在位和多字节UTF均经过真实跨段读取路径。</summary>
    private static UaBinaryReader CreateReader(byte[] wire, UaMetadataTextCache cache, bool segmented, UaEncodingLimits? limits = null)
    {
        if (!segmented) return new UaBinaryReader(wire.AsMemory(), limits, false, cache);
        var head = new UaMessageSegment(wire.AsMemory(0, 1), 0);
        var tail = head;
        for (var index = 1; index < wire.Length; index++) tail = tail.Append(wire.AsMemory(index, 1));
        return new UaBinaryReader(new ReadOnlySequence<byte>(head, 0, tail, 1), limits, metadataTextCache: cache);
    }

    /// <summary>正式写入器保留本地化字段的存在位和UTF编码，多个值共用同一测试消息。</summary>
    private static byte[] EncodeLocalizedText(params UaLocalizedText[] values)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        foreach (var value in values) writer.WriteLocalizedText(value);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>普通与元数据入口解码同一正文，并核对读取结束位置与模型值。</summary>
    private static UaLocalizedText ReadLocalizedText(byte[] wire, UaMetadataTextCache cache, bool segmented, bool metadata = true,
        UaEncodingLimits? limits = null)
    {
        var reader = CreateReader(wire, cache, segmented, limits);
        var result = metadata ? reader.ReadMetadataLocalizedText() : reader.ReadLocalizedText();
        reader.EnsureEnd();
        return result;
    }

    /// <summary>多字段正文允许同一测试验证空值和逐字段预算，输入在测量之前建立。</summary>
    private static byte[] EncodeText(params string?[] values)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        foreach (var value in values) writer.WriteString(value);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>每次新建读取器模拟不同响应，普通读取路径显式保留独立解码语义。</summary>
    private static string? ReadText(byte[] wire, UaMetadataTextCache cache, bool metadata = true, UaEncodingLimits? limits = null)
    {
        var reader = new UaBinaryReader(wire.AsMemory(), limits, false, cache);
        var result = metadata ? reader.ReadMetadataString() : reader.ReadString();
        reader.EnsureEnd();
        return result;
    }

    /// <summary>离开独立栈帧后观测弱引用，避免最后一次解码局部变量影响保留量判断。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UaMetadataTextCache Cache, WeakReference[] References) Populate()
    {
        var cache = new UaMetadataTextCache();
        var references = new WeakReference[1200];
        for (var index = 0; index < references.Length; index++)
            references[index] = new WeakReference(ReadText(EncodeText("metadata-" + index), cache)!);
        return (cache, references);
    }

    /// <summary>等待终结器并完成第二次回收，弱引用只反映缓存实际保留的文本。</summary>
    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
