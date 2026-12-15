using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>发送载体复用覆盖不同设备并行、跨块正文和故障后新连接，结果按真实线上字节核对。</summary>
public sealed class SendFrameReuseTests
{
    /// <summary>不同设备同时借出载体，跨块请求的正文不能被另一次发送覆盖。</summary>
    [Test]
    public async Task ConcurrentDevicesKeepDistinctChunkedRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(index => ExchangeAsync(index, timeout.Token)));
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>已构包的取消或故障归还载体后，新连接仍能发送不同的完整正文。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedSendDoesNotContaminateTheNextDevice(bool cancel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var operation = new CancellationTokenSource();
        using (var peer = new UaTcpTestServer())
        {
            await using var client = new UaClient();
            await peer.ConnectAsync(client, timeout.Token);
            using var resumeChunk = new ManualResetEventSlim();
            var adapter = new UaSendBarrierAdapter(1, true, operation.Token, resumeChunk, timeout.Token);
            ((TcpClientChannel)client.Channel!).SetDataHandlingAdapter(adapter);
            var pending = Task.Run(async () => await client.GetEndpointsAsync(
                new GetEndpointsRequest { EndpointUrl = "failed-frame" }, operation.Token));
            try
            {
                await adapter.Entered.Task.WaitAsync(timeout.Token);
                if (cancel) operation.Cancel();
            }
            finally
            {
                resumeChunk.Set();
            }
            var error = await Assert.CatchAsync<Exception>(async () => await pending.WaitAsync(timeout.Token));
            if (cancel)
                Assert.That(error, Is.InstanceOf<OperationCanceledException>());
            else
                Assert.That(error, Is.TypeOf<UaException>().With.Property(nameof(UaException.StatusCode))
                    .EqualTo(UaStatusCodes.BadSecureChannelClosed));
            Assert.That(client.Channel!.Online, Is.False);
            Assert.That(await peer.ReadClosureAsync(timeout.Token), Is.Zero);
        }
        await ExchangeAsync(cancel ? 10 : 11, timeout.Token);
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>每次等待前由独立对端收齐请求，回显原始内容并在下一轮验证之前保留首个结果。</summary>
    private static async Task ExchangeAsync(int device, CancellationToken cancellationToken)
    {
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, cancellationToken);
        GetEndpointsResponse? retained = null;
        string? first = null;
        for (var round = 0; round < 12; round++)
        {
            var text = device + ":" + round + ":" + new string((char)('a' + device), UaTcpTestServer.PayloadCapacity + round);
            var pending = client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = text }, cancellationToken);
            var received = await peer.ReadRequestAsync(cancellationToken);
            Assert.That(((GetEndpointsRequest)received.Request).EndpointUrl, Is.EqualTo(text));
            Assert.That(received.Chunks, Is.GreaterThan(1));
            await peer.ReplyEndpointsAsync(received, cancellationToken);
            var response = await pending;
            Assert.That(response.Endpoints![0].EndpointUrl, Is.EqualTo(text));
            retained ??= response;
            first ??= text;
        }
        Assert.That(retained!.Endpoints![0].EndpointUrl, Is.EqualTo(first));
    }
}
