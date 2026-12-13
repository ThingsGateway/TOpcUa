using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>外部历史组合源在独立响应页下保留插值、顺序、所有权及原始数据库页合同。</summary>
public sealed class AtTimeOutputPageTests
{
    /// <summary>计算源在会话中的稳定业务节点。</summary>
    private static readonly UaNodeId Node = new("external-at-time-output", 1);
    /// <summary>所有范围与请求时刻共同使用有效UTC原点。</summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>会话页和公开组合页同时生效，默认500页与显式512页各自完整交付512个插值时刻。</summary>
    [TestCase(0, false)]
    [TestCase(0, true)]
    [TestCase(512, false)]
    [TestCase(512, true)]
    public async Task SessionAndCompositeReaderShareOnlyTheOutputLimit(int atTimePageSize, bool simple)
    {
        var values = Database();
        var options = new UaHistoryOptions { PageSize = 500, AtTimePageSize = atTimePageSize, MaximumAtTimeValuesPerRequest = 512 };
        var store = new AtTimeCompositeStore(values, options);
        await using var server = new UaServer { HistoryOptions = options, HistoryStore = store };
        server.AddressSpace.AddNode(new UaNode(Node, NodeClass.Variable, new(1, "AtTimeValue"), default,
            UaNodeIds.Double, values[0], options: new UaNodeOptions { AccessLevel = AccessLevelType.HistoryRead }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = "opc.tcp://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await server.StartAsync(endpoint, timeout.Token);
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        var times = Enumerable.Range(0, 512).Select(static index => Origin.AddSeconds(index + 0.5)).ToArray();
        var details = UaMessageEncoding.EncodeExtension(new ReadAtTimeDetails { ReqTimes = times, UseSimpleBounds = simple });
        var first = (await history.ReadAsync(new HistoryReadRequest
        {
            HistoryReadDetails = details,
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = [new() { NodeId = Node }]
        }, default)).Results![0];
        var page = Decode(first);
        var firstCount = atTimePageSize == 0 ? 500 : 512;
        Assert.That(page, Has.Length.EqualTo(firstCount));
        Assert.That(store.LastSource!.Disposed, Is.True);
        Assert.That(store.RawPageCount, Is.Zero);
        AssertValues(page, times.Take(firstCount).ToArray());
        if (atTimePageSize == 0)
        {
            Assert.That(first.ContinuationPoint, Is.Not.Empty);
            var second = (await history.ReadAsync(new HistoryReadRequest
            {
                HistoryReadDetails = details,
                TimestampsToReturn = TimestampsToReturn.Both,
                NodesToRead = [new() { NodeId = Node, ContinuationPoint = first.ContinuationPoint }]
            }, default)).Results![0];
            AssertValues(Decode(second), times.Skip(firstCount).ToArray());
            Assert.That(second.ContinuationPoint, Is.Null.Or.Empty);
        }
        else Assert.That(first.ContinuationPoint, Is.Null.Or.Empty);

        using var processed = await store.OpenReaderAsync(Node, new ReadProcessedDetails
        {
            StartTime = Origin,
            EndTime = Origin.AddSeconds(1200),
            ProcessingInterval = 1200000,
            AggregateType = [UaNodeIds.AggregateFunctionCount],
            AggregateConfiguration = new() { UseServerCapabilitiesDefaults = true }
        });
        Assert.That(store.RawPageCount, Is.EqualTo(3));
        Assert.That(store.MaximumRawPageLength, Is.EqualTo(500));
        Assert.That(store.LastSource!.ReadValues, Is.EqualTo(1200));
        Assert.That(store.LastSource.ReadersDisposed, Is.EqualTo(1));
        Assert.That(store.LastSource.Disposed, Is.True);
        var counted = await processed.ReadAsync(1);
        Assert.That(counted.DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(1200));
    }

    /// <summary>直接使用公开组合器也必须遵循独立输出配置，调用方请求更小页长时仍可收紧。</summary>
    [Test]
    public async Task DirectCompositeReaderHonorsSmallCallerPagesAndIndependentLimit()
    {
        var source = new ExternalHistoryDataSource(Database(), 500);
        var times = Enumerable.Range(0, 512).Select(static index => Origin.AddSeconds(index)).ToArray();
        using var reader = await UaHistoryProcessing.OpenAtTimeAsync(source,
            new ReadAtTimeDetails { ReqTimes = times, UseSimpleBounds = true }, new UaHistoryOptions { PageSize = 1, AtTimePageSize = 512 });
        var small = await reader.ReadAsync(2);
        Assert.That(small.DataValues, Has.Length.EqualTo(2));
        Assert.That(small.HasMore, Is.True);
        var remainder = await reader.ReadAsync(int.MaxValue);
        Assert.That(remainder.DataValues, Has.Length.EqualTo(510));
        Assert.That(remainder.HasMore, Is.False);
        Assert.That(source.Disposed, Is.True);
        Assert.That(remainder.DataValues[0].Value!.Value.GetDouble(), Is.EqualTo(2));
    }

    /// <summary>规则双时标页只需一列数值，中途偏离时保留完整前缀；修改任一解码结果都不应影响其他页。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void BinaryAtTimePagePreservesBothTimestampsAndIndependentValues(bool irregularServerTime)
    {
        const int count = 1000;
        var values = Enumerable.Range(0, count).Select(i =>
        {
            var time = Origin.AddTicks(-7L * i);
            return new UaDataValue(UaVariant.FromDouble(i == 0 ? -0d : i + 0.5),
                UaStatusCodes.Uncertain, time, irregularServerTime && i == count / 2 ? time.AddTicks(1) : time, 3, 5);
        }).ToArray();
        var wire = UaMessageEncoding.EncodeExtension(new HistoryData { DataValues = values });
        var independent = (HistoryData)UaMessageEncoding.DecodeExtension(wire)!;
        var start = GC.GetAllocatedBytesForCurrentThread();
        var decoded = (HistoryData)UaMessageEncoding.DecodeExtension(wire)!;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (!irregularServerTime)
            Assert.That(allocated, Is.LessThan(16_000), "The regular two-timestamp page exceeded its allocation budget.");
        Assert.That(decoded.DataValues, Is.EqualTo(values));
        Assert.That(UaMessageEncoding.EncodeExtension(decoded).Body, Is.EqualTo(wire.Body));

        var replacement = new UaDataValue(UaVariant.FromInt32(42));
        decoded.DataValues![1] = replacement;
        Assert.That(independent.DataValues, Is.EqualTo(values));
        values[1] = replacement;
        Assert.That(decoded.DataValues, Is.EqualTo(values));
    }

    /// <summary>原始连续数据库超过两个500条页，计数能证明组合器未截断原始输入。</summary>
    private static UaDataValue[] Database() => Enumerable.Range(0, 1200).Select(static index =>
        new UaDataValue(UaVariant.FromDouble(index), SourceTimestamp: Origin.AddSeconds(index), ServerTimestamp: Origin.AddSeconds(index))).ToArray();

    /// <summary>完整解码实际扩展正文，续页与首次页使用相同断言路径。</summary>
    private static UaHistoryValues Decode(HistoryReadResult result)
    {
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var body = UaMessageEncoding.DecodeExtension(result.HistoryData);
        Assert.That(body, Is.TypeOf<HistoryData>());
        return ((HistoryData)body!).DataValues!;
    }

    /// <summary>逐点比较数值、来源时刻和好品质，避免只校验条数遗漏错序或插值错误。</summary>
    private static void AssertValues(UaHistoryValues actual, DateTime[] times)
    {
        Assert.That(actual, Has.Length.EqualTo(times.Length));
        for (var index = 0; index < times.Length; index++)
        {
            Assert.That(actual[index].Value!.Value.GetDouble(), Is.EqualTo((times[index] - Origin).TotalSeconds));
            Assert.That(actual[index].SourceTimestamp, Is.EqualTo(times[index]));
            Assert.That(actual[index].StatusCode & UaStatusCodeMasks.BadSeverity, Is.Zero);
        }
    }
}
