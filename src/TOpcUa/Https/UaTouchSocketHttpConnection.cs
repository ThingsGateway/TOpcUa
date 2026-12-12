using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http;
using TouchSocket.Sockets;

namespace TOpcUa.Https;

/// <summary>单次租约独占的原生HTTP连接，禁用框架自动重定向，失败由上层观察且不重发请求。</summary>
internal sealed class UaTouchSocketHttpConnection : HttpClient
{
    /// <summary>响应租约释放前保留TLS读管线，远端FIN不能触发框架提前销毁尚未解密的已到达字节。</summary>
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>配置只在本连接首次租用时安装；重连仍使用同一端点与TLS策略。</summary>
    internal bool Initialized { get; set; }

    /// <summary>只记录当前原始响应头是否声明长度或分块，不采信解析器为完整空正文补出的长度。</summary>
    internal bool ResponseHasFraming { get; private set; }

    /// <summary>原生接收循环等待关闭后会回收TLS；本连接由有界池显式释放，先让当前响应读到完整分帧或真实EOF。</summary>
    protected override async Task OnTcpConnected(ConnectedEventArgs e)
    {
        await base.OnTcpConnected(e).ConfigureAwait(false);
        await _released.Task.ConfigureAwait(false);
    }

    /// <summary>释放租约时解除生命周期等待；未完成握手的传输先关闭，避免关闭操作等待正在握手的连接锁。</summary>
    protected override void SafetyDispose(bool disposing)
    {
        if (disposing)
        {
            _released.TrySetResult();
            if (!Online && Transport is { } transport) _ = transport.CloseAsync("The HTTPS connection was disposed during connection setup.");
        }
        base.SafetyDispose(disposing);
    }

    /// <summary>只发送一次当前请求，响应头到达后仍由外部租约保持连接，直到正文释放。</summary>
    internal ValueTask<HttpResponseResult> SendOnceAsync(HttpRequest request, CancellationToken token)
        => ProtectedRequestAsync(request, allowRedirect: false, token);

    /// <summary>发送管线完成后、框架解析前检查原始响应头；期限使用原请求令牌，挂起Publish不受服务器上传期限限制。</summary>
    internal async ValueTask ValidateResponseHeaderAsync(CancellationToken token)
    {
        var result = await UaHttpHeaders.InspectAsync(Transport.Reader, token, response: true).ConfigureAwait(false);
        if (!result.Accepted) throw new IOException("The HTTPS response header is incomplete, ambiguous or exceeds its byte budget.");
        ResponseHasFraming = result.HasFraming;
    }

    /// <summary>分块响应使用同一真实读管线校验完整分帧，普通定长响应仍由原生解析器提供。</summary>
    internal UaHttpChunkReader CreateChunkReader() => new(Transport.Reader);

    /// <summary>没有长度或分块头的响应以真实连接EOF结束，直接读取原管线且不能再归还为可复用连接。</summary>
    internal async ValueTask<int> ReadCloseDelimitedAsync(Memory<byte> destination, CancellationToken token)
    {
        while (true)
        {
            var result = await Transport.Reader.ReadAsync(token).ConfigureAwait(false);
            var buffer = result.Buffer;
            if (result.IsCanceled)
            {
                Transport.Reader.AdvanceTo(buffer.Start, buffer.Start);
                throw new OperationCanceledException(token);
            }
            if (!buffer.IsEmpty)
            {
                var count = (int)Math.Min(buffer.Length, destination.Length);
                buffer.Slice(0, count).CopyTo(destination.Span);
                Transport.Reader.AdvanceTo(buffer.GetPosition(count));
                return count;
            }
            Transport.Reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted) return 0;
        }
    }
}
