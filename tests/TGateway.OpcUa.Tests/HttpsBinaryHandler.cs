using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>在真实HttpClient入口控制HTTP结果和挂起点，不绕过被测传输的请求编码与响应读取。</summary>
internal sealed class HttpsBinaryHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    /// <summary>累计真正进入HTTP发送的次数，用于证明拒绝路径没有提交或重放业务。</summary>
    private int _calls;

    /// <summary>并发发送完成后仍可读取实际提交次数。</summary>
    internal int Calls => Volatile.Read(ref _calls);

    /// <summary>宿主客户端的释放状态用于检查传输是否错误接管借用资源。</summary>
    internal bool Disposed { get; private set; }

    /// <summary>将完整消息和实际取消令牌交给每例自有的协议对端。</summary>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return respond(request, cancellationToken);
    }

    /// <summary>只记录正常HttpClient所有者的释放，不创建测试专用生产入口。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) Disposed = true;
        base.Dispose(disposing);
    }
}
