using System;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>
/// 单次后端调用的取消和在途计数所有者，不把调用方取消传播到其他查询或整个服务器。
/// </summary>
internal sealed class UaAliasStoreOperation : IDisposable
{
    /// <summary>
    /// 最终归还一次在途计数，异常路径同样由using保证释放。
    /// </summary>
    private UaAliasStoreRegistry? _registry;

    /// <summary>
    /// 只有调用方可以取消时才创建链接令牌源，普通调用直接借用实例生命周期令牌。
    /// </summary>
    private readonly CancellationTokenSource? _linked;

    /// <summary>
    /// 后端观察调用方和服务器两种取消来源，链接源不跨请求复用。
    /// </summary>
    internal CancellationToken Token { get; }

    /// <summary>
    /// 创建成功后由注册层增加计数，构造失败不留下未归还操作。
    /// </summary>
    internal UaAliasStoreOperation(UaAliasStoreRegistry registry, CancellationToken lifetime, CancellationToken caller)
    {
        _registry = registry;
        if (caller.CanBeCanceled) _linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, caller);
        Token = _linked?.Token ?? lifetime;
    }

    /// <summary>
    /// 先释放本次链接源再归还计数，重复释放不让停机过早完成。
    /// </summary>
    public void Dispose()
    {
        var registry = Interlocked.Exchange(ref _registry, null);
        if (registry == null) return;
        _linked?.Dispose(); registry.Complete();
    }
}
