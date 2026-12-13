using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;

using TouchSocket.Http;

namespace TOpcUa.TransportBenchmarks;

/// <summary>替换真实 HTTP 连接池来中断在途请求，外层会话及认证令牌保持不变。</summary>
internal sealed class RotatingHttpsConnectionPool : UaHttpsConnectionPool
{
    /// <summary>工厂始终使用本次相同端点、信任及连接上限。</summary>
    private readonly Func<UaHttpsConnectionPool> _create;
    /// <summary>连接池句柄的交换与最终退场互斥，网络等待不占有此锁。</summary>
    private readonly object _gate = new();
    /// <summary>当前连接池由本实例唯一拥有，替换时立即关闭旧池的真实连接。</summary>
    private UaHttpsConnectionPool? _active;

    /// <summary>首个池和每次恢复池采用相同配置。</summary>
    internal RotatingHttpsConnectionPool(Uri endpoint, Func<UaHttpsConnectionPool> create) : base(endpoint)
    {
        _create = create;
        _active = create();
    }

    /// <summary>物理断开旧池，后继请求只能进入新连接，不能以取消令牌代替断线。</summary>
    internal void Interrupt()
    {
        UaHttpsConnectionPool previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_active == null, this);
            var next = _create();
            previous = _active!;
            _active = next;
        }
        previous.Dispose();
    }

    /// <summary>请求借用当时的池，断线期间该借用允许按真实传输错误失败。</summary>
    public override ValueTask<(HttpResponse Response, Stream Body)> SendAsync(Uri target, ReadOnlyMemory<byte> body,
        string contentType, string? securityPolicy = null, CancellationToken cancellationToken = default)
    {
        UaHttpsConnectionPool active;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_active == null, this);
            active = _active!;
        }
        return active.SendAsync(target, body, contentType, securityPolicy, cancellationToken);
    }

    /// <summary>只关闭当前仍归本实例所有的池，重复释放不产生新连接。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            UaHttpsConnectionPool? active;
            lock (_gate) { active = _active; _active = null; }
            active?.Dispose();
        }
        base.Dispose(disposing);
    }
}
