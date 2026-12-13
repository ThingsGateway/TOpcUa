using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>原应用的字段与数组规模通过实际 TCP 请求和响应，不以小尺寸参数化代替网络边界。</summary>
public sealed class TcpConfiguredQuotaBoundaryTests
{
    /// <summary>原产品显式消息预算，默认值保持不变。</summary>
    private const int ProductMessageLength = 400 * 1024 * 1024;

    /// <summary>字符串按 UTF-8 字节数计量，字节串按正文长度计量。</summary>
    private const int ProductFieldLength = 4 * 1024 * 1024;

    /// <summary>原应用单个数组的元素个数上限。</summary>
    private const int ProductArrayLength = 65535;

    /// <summary>同一业务节点读写，后继读取证明被拒绝的请求没有修改值。</summary>
    private static readonly UaNodeId ValueId = new("configured-quota", 1);

    /// <summary>超过旧默认消息长度和 1024 块的同一真实请求/响应，仍逐项遵守原产品 4 MiB 字段限制。</summary>
    [Test]
    public async Task ProductConfigurationTransfersMessageBeyondOldDefaultInBothDirections()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var limits = Limits();
        await using var server = new UaServer { Limits = limits, MaximumMessageChunks = 8192 };
        var items = new byte[17][];
        for (var index = 0; index < items.Length; index++)
        {
            items[index] = new byte[ProductFieldLength];
            items[index].AsSpan().Fill((byte)(index + 1));
        }
        var expected = new UaVariant(UaBuiltInType.ByteString, items, true);
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), default,
            UaNodeIds.ByteString, new UaDataValue(expected), true, UaValueRanks.OneDimension));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { Limits = limits, MaximumMessageChunks = 8192 };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(expected)
        } }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var actual = (byte[][])(await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value!;
        Assert.That(actual, Has.Length.EqualTo(items.Length));
        for (var index = 0; index < items.Length; index++)
            Assert.That(actual[index].AsSpan().SequenceEqual(items[index]), Is.True, $"Byte string {index} changed in transit.");
        Assert.That((long)actual.Length * ProductFieldLength, Is.GreaterThan(UaEncodingLimits.Default.MaxMessageLength));
        Assert.That((await client.GetEndpointsAsync(new(), timeout.Token)).Endpoints, Is.Not.Empty);
    }

    /// <summary>原规模边界值在线写入成功，超一个单位在客户端编码拒绝且同一会话仍能继续读取。</summary>
    [TestCase("text", 0)]
    [TestCase("text", 1)]
    [TestCase("bytes", 0)]
    [TestCase("bytes", 1)]
    [TestCase("array", 0)]
    [TestCase("array", 1)]
    public async Task ProductRequestFieldBoundaryIsEnforcedBeforeSend(string kind, int excess)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var limits = Limits();
        await using var server = new UaServer { Limits = limits };
        var initial = SmallValue(kind);
        server.AddressSpace.AddNode(Node(kind, initial));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { Limits = limits };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var input = Value(kind, excess);
        var request = new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(input)
        } }
        };
        if (excess == 0)
        {
            Assert.That((await client.WriteAsync(request, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(input.Value));
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.WriteAsync(request, timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
            Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(initial.Value));
        }
    }

    /// <summary>较宽松的真实服务器发出原规模边界响应，本地解码独立执行配额并保留后继请求关联。</summary>
    [TestCase("text", 0)]
    [TestCase("text", 1)]
    [TestCase("bytes", 0)]
    [TestCase("bytes", 1)]
    [TestCase("array", 0)]
    [TestCase("array", 1)]
    public async Task ProductResponseFieldBoundaryIsEnforcedByClient(string kind, int excess)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var server = new UaServer { Limits = Limits(1) };
        var expected = Value(kind, excess);
        var node = Node(kind, expected);
        server.AddressSpace.AddNode(node);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { Limits = Limits() };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        if (excess == 0)
            Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(expected.Value));
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(Read(), timeout.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        }
        var next = SmallValue(kind);
        node.UpdateValue(new UaDataValue(next));
        Assert.That((await client.ReadAsync(Read(), timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(next.Value));
    }

    /// <summary>只调整字段边界供响应越界测试使用，不修改产品预算或产品默认值。</summary>
    private static UaEncodingLimits Limits(int excess = 0) => new(ProductMessageLength,
        ProductFieldLength + excess, ProductArrayLength + excess);

    /// <summary>文本实际包含多字节 UTF-8，数组通过不同数值检查完整顺序与最后一个元素。</summary>
    private static UaVariant Value(string kind, int excess) => kind switch
    {
        "text" => new(UaBuiltInType.String, new string('界', ProductFieldLength / 3) + new string('a', ProductFieldLength % 3 + excess)),
        "bytes" => new(UaBuiltInType.ByteString, Enumerable.Range(0, ProductFieldLength + excess).Select(static value => (byte)value).ToArray()),
        _ => new(UaBuiltInType.Int32, Enumerable.Range(0, ProductArrayLength + excess).ToArray(), true)
    };

    /// <summary>后继值保持同一数据类型，只缩短正文以验证原连接继续可用。</summary>
    private static UaVariant SmallValue(string kind) => kind switch
    {
        "text" => new(UaBuiltInType.String, "后继"),
        "bytes" => new(UaBuiltInType.ByteString, new byte[] { 3, 1, 4 }),
        _ => new(UaBuiltInType.Int32, new[] { 3, 1, 4 }, true)
    };

    /// <summary>节点数据类型和维度匹配本次值，避免类型检查提前掩盖配额结果。</summary>
    private static UaNode Node(string kind, UaVariant value) => new(ValueId, NodeClass.Variable,
        new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"), kind switch
        {
            "text" => UaNodeIds.String,
            "bytes" => UaNodeIds.ByteString,
            _ => UaNodeIds.Int32
        }, new UaDataValue(value), true, kind == "array" ? UaValueRanks.OneDimension : UaValueRanks.Scalar);

    /// <summary>固定业务节点并省略时标，成功结果直接比较完整类型值。</summary>
    private static ReadRequest Read() => new()
    {
        TimestampsToReturn = TimestampsToReturn.Neither,
        NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
    };
}
