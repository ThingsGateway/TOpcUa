using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>用原始TLS报文验证原生解析前的头部预算及重复字段，首包与保活流水线均不能覆盖敏感字段。</summary>
public sealed class HttpsTouchSocketHeaderTests
{
    /// <summary>首包及保活后继均只接受准确HTTP/1.1请求行，HTTP/2前言或控制字节不能进入框架旁路。</summary>
    [TestCase("http2", false)]
    [TestCase("http2", true)]
    [TestCase("old-version", false)]
    [TestCase("old-version", true)]
    [TestCase("invalid-version", false)]
    [TestCase("invalid-version", true)]
    [TestCase("method-control", false)]
    [TestCase("method-control", true)]
    [TestCase("target-control", false)]
    [TestCase("target-control", true)]
    [TestCase("trailing-version", false)]
    [TestCase("trailing-version", true)]
    public async Task UnsupportedOrMalformedRequestLinesCannotBypassHeaderValidation(string invalid, bool pipelined)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Binary, budget.Token);
        var body = UaMessageEncoding.EncodeMessage(new GetEndpointsRequest { RequestHeader = new() { RequestHandle = 89 } });
        var firstLine = invalid switch
        {
            "http2" => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n",
            "old-version" => "POST /ua HTTP/1.0\r\n\r\n",
            "invalid-version" => "POST /ua HTTP/9.9\r\n\r\n",
            "method-control" => "PO\tST /ua HTTP/1.1\r\n\r\n",
            "target-control" => "POST /ua\t HTTP/1.1\r\n\r\n",
            _ => "POST /ua HTTP/1.1 extra\r\n\r\n"
        };
        await using (var wire = new HttpsWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.Certificate, budget.Token);
            if (pipelined)
            {
                var prefix = Encoding.ASCII.GetBytes(Header(fixture.Endpoint, body.Length));
                var suffix = Encoding.ASCII.GetBytes(firstLine);
                var bytes = new byte[prefix.Length + body.Length + suffix.Length];
                prefix.CopyTo(bytes, 0); body.CopyTo(bytes, prefix.Length); suffix.CopyTo(bytes, prefix.Length + body.Length);
                await wire.Stream.WriteAsync(bytes, budget.Token);
                var first = await wire.ReadResponseAsync(budget.Token);
                Assert.That(first.Header, Does.StartWith("HTTP/1.1 200"));
                Assert.That(HttpsServerFixture.Decode(first.Body).ResponseHeader.RequestHandle, Is.EqualTo(89));
            }
            else await wire.SendAsync(firstLine, budget.Token);
            var denied = await wire.ReadResponseAsync(budget.Token);
            Assert.That(denied.Header, Does.StartWith("HTTP/1.1 400"));
            Assert.That(denied.Body, Is.Empty);
            Assert.That(await wire.Stream.ReadAsync(new byte[1], budget.Token), Is.Zero);
        }
        Assert.That(fixture.Posts, Is.EqualTo(pipelined ? 1 : 0));
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsTransport(fixture.Endpoint, http);
        Assert.That((await client.GetEndpointsAsync(new(), budget.Token)).Endpoints, Has.Length.EqualTo(1));
        Assert.That(fixture.Posts, Is.EqualTo(pipelined ? 2 : 1));
    }

    /// <summary>两份原始关键字段或冲突分帧在插件收到请求前拒绝，关闭后正常连接仍可完成实际发现。</summary>
    [TestCase("length", false)]
    [TestCase("length", true)]
    [TestCase("encoding", false)]
    [TestCase("encoding", true)]
    [TestCase("media", false)]
    [TestCase("media", true)]
    [TestCase("host", false)]
    [TestCase("host", true)]
    [TestCase("policy", false)]
    [TestCase("policy", true)]
    [TestCase("framing", false)]
    [TestCase("framing", true)]
    [TestCase("folding", false)]
    [TestCase("folding", true)]
    public async Task OriginalDuplicateHeadersNeverEnterThePluginOrConsumeTheNextBody(string invalid, bool pipelined)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Binary, budget.Token);
        var request = UaMessageEncoding.EncodeMessage(new GetEndpointsRequest { RequestHeader = new() { RequestHandle = 79 } });
        var conflict = invalid switch
        {
            "length" => "Content-Length: 4\r\ncOnTeNt-LeNgTh: 5\r\n",
            "encoding" => "Transfer-Encoding: chunked\r\ntransfer-encoding: chunked\r\n",
            "media" => "Content-Type: text/plain\r\ncontent-type: application/octet-stream\r\n",
            "host" => "Host: first\r\nhost: second\r\n",
            "policy" => "OPCUA-SecurityPolicy: one\r\nopcua-securitypolicy: two\r\n",
            "framing" => "Content-Length: 4\r\nTransfer-Encoding: chunked\r\n",
            _ => "Content-Length : 4\r\n"
        };
        await using (var wire = new HttpsWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.Certificate, budget.Token);
            if (pipelined)
            {
                var valid = Encoding.ASCII.GetBytes(Header(fixture.Endpoint, request.Length));
                var suffix = Encoding.ASCII.GetBytes("POST " + fixture.Endpoint.PathAndQuery + " HTTP/1.1\r\n" + conflict + "\r\n");
                var all = new byte[valid.Length + request.Length + suffix.Length];
                valid.CopyTo(all, 0); request.CopyTo(all, valid.Length); suffix.CopyTo(all, valid.Length + request.Length);
                await wire.Stream.WriteAsync(all, budget.Token);
                var first = await wire.ReadResponseAsync(budget.Token);
                Assert.That(first.Header, Does.StartWith("HTTP/1.1 200"));
                Assert.That(HttpsServerFixture.Decode(first.Body).ResponseHeader.RequestHandle, Is.EqualTo(79));
            }
            else await wire.SendAsync("POST " + fixture.Endpoint.PathAndQuery + " HTTP/1.1\r\n" + conflict + "\r\n", budget.Token);
            var denied = await wire.ReadResponseAsync(budget.Token);
            Assert.That(denied.Header, Does.StartWith("HTTP/1.1 400"));
            Assert.That(denied.Body, Is.Empty);
            Assert.That(await wire.Stream.ReadAsync(new byte[1], budget.Token), Is.Zero);
        }
        Assert.That(fixture.Posts, Is.EqualTo(pipelined ? 1 : 0));
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsTransport(fixture.Endpoint, http);
        Assert.That((await client.GetEndpointsAsync(new(), budget.Token)).Endpoints, Has.Length.EqualTo(1));
        Assert.That(fixture.Posts, Is.EqualTo(pipelined ? 2 : 1));
    }

    /// <summary>完整头部精确16KiB可用，紧邻超限及缺结束符的超限头均以431结束，字段数精确边界独立检查。</summary>
    [TestCase("exact-bytes")]
    [TestCase("over-bytes")]
    [TestCase("unfinished-over-bytes")]
    [TestCase("exact-fields")]
    [TestCase("over-fields")]
    public async Task RawHeaderByteAndFieldBudgetsHaveExactBoundaries(string boundary)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Binary, budget.Token);
        var body = UaMessageEncoding.EncodeMessage(new GetEndpointsRequest { RequestHeader = new() { RequestHandle = 83 } });
        var header = Header(fixture.Endpoint, body.Length);
        var accepted = boundary is "exact-bytes" or "exact-fields";
        if (boundary.EndsWith("fields", StringComparison.Ordinal))
        {
            var count = boundary == "exact-fields" ? 97 : 98;
            header = header[..^2] + string.Concat(System.Linq.Enumerable.Repeat("X-Field: x\r\n", count)) + "\r\n";
        }
        else
        {
            const int headerBudget = 16 * 1024;
            header = header[..^2] + "X-Padding: \r\n\r\n";
            var extra = boundary == "exact-bytes" ? 0 : 1;
            header = header[..^4] + new string('a', headerBudget + extra - Encoding.ASCII.GetByteCount(header)) + "\r\n\r\n";
            if (boundary == "unfinished-over-bytes") header = new string('a', headerBudget + 1);
        }
        await using var wire = new HttpsWireConnection();
        await wire.ConnectAsync(fixture.Endpoint, fixture.Certificate, budget.Token);
        await wire.SendAsync(header, budget.Token);
        if (accepted) await wire.Stream.WriteAsync(body, budget.Token);
        var result = await wire.ReadResponseAsync(budget.Token);
        Assert.That(result.Header, Does.StartWith(accepted ? "HTTP/1.1 200" : boundary == "over-fields" ? "HTTP/1.1 400" : "HTTP/1.1 431"));
        if (accepted) Assert.That(HttpsServerFixture.Decode(result.Body).ResponseHeader.RequestHandle, Is.EqualTo(83));
        else Assert.That(await wire.Stream.ReadAsync(new byte[1], budget.Token), Is.Zero);
        Assert.That(fixture.Posts, Is.EqualTo(accepted ? 1 : 0));
    }

    /// <summary>已上传完整Write仍须等待正确HTTP结束；坏分帧不能提交写入，原会话后继可正确读取并实际更新。</summary>
    [TestCase("delimiter")]
    [TestCase("final-delimiter")]
    [TestCase("trailer")]
    [TestCase("overflow")]
    [TestCase("line-limit")]
    public async Task MalformedChunkUploadsCannotCommitCompleteUaWrites(string invalid)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Binary, budget.Token);
        using var http = fixture.CreateClient();
        await using var client = new UaHttpsClient(fixture.Endpoint, http);
        await client.OpenSessionAsync(budget.Token);
        var write = new WriteRequest
        {
            RequestHeader = new() { RequestHandle = 89, AuthenticationToken = client.AuthenticationToken },
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsTouchSocketClientFixture.ValueId,
                AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(999)) } }
        };
        var body = UaMessageEncoding.EncodeMessage(write);
        await using (var wire = new HttpsWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.Certificate, budget.Token);
            await wire.SendAsync("POST " + fixture.Endpoint.PathAndQuery + " HTTP/1.1\r\nHost: " + fixture.Endpoint.Authority
                + "\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\n\r\n", budget.Token);
            if (invalid is "overflow" or "line-limit")
                await wire.SendAsync(invalid == "overflow" ? "8000000000000000\r\n" : new string('a', 1024), budget.Token);
            else
            {
                await wire.SendAsync(body.Length.ToString("X", System.Globalization.CultureInfo.InvariantCulture) + "\r\n", budget.Token);
                await wire.Stream.WriteAsync(body, budget.Token);
                await wire.SendAsync(invalid switch
                {
                    "delimiter" => "XX0\r\n\r\n",
                    "final-delimiter" => "\r\n0\r\nXX\r\n",
                    _ => "\r\n0\r\nOPCUA-SecurityPolicy: forged\r\n\r\n"
                }, budget.Token);
            }
            Assert.That(await wire.Stream.ReadAsync(new byte[1], budget.Token), Is.Zero);
        }
        var read = new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value } }
        };
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(19));
        var result = await client.WriteAsync(write, budget.Token);
        Assert.That(result.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(999));
        await client.CloseSessionAsync(budget.Token);
    }

    /// <summary>实际目标、媒体及声明长度直接组成完整线上头，原始报文不借用TouchSocket构包器。</summary>
    private static string Header(Uri endpoint, int length) => "POST " + endpoint.PathAndQuery
        + " HTTP/1.1\r\nHost: " + endpoint.Authority + "\r\nContent-Type: application/octet-stream\r\nContent-Length: " + length + "\r\n\r\n";
}
