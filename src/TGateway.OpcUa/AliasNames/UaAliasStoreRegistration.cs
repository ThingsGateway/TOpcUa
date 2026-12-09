using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 一个宿主所有者的一代借用注册；释放旧租约不能撤销替代注册，也不会释放后端或宿主安装的分类模型。
/// </summary>
public sealed class UaAliasStoreRegistration : IDisposable
{
    /// <summary>
    /// 只有创建本代租约的目录可以撤销它的路由声明。
    /// </summary>
    private readonly UaAliasStoreRegistry _registry;

    /// <summary>
    /// 释放幂等，事件解绑和路由撤销最多执行一次。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 相同OwnerId的新注册原子替代旧代，贡献者与所有者各有独立声明空间。
    /// </summary>
    internal Guid OwnerId { get; }

    /// <summary>
    /// 后端由宿主拥有，目录只借用并发安全接口。
    /// </summary>
    internal IUaAliasStore Store { get; }

    /// <summary>
    /// 所有者的分类集合在注册前复制，后端修改输入列表不能增加或转移所有权。
    /// </summary>
    internal HashSet<UaNodeId> Categories { get; }

    /// <summary>
    /// 原分类节点用于拒绝移除后同编号重建，不把旧后端绑定到外部替代对象。
    /// </summary>
    internal Dictionary<UaNodeId, UaNode> Nodes { get; }

    /// <summary>
    /// 贡献者只加入查询，永远不接收标准增删方法。
    /// </summary>
    internal bool Contributor { get; }

    /// <summary>
    /// 保存确切事件委托，替代与最终退场均可解除本代订阅。
    /// </summary>
    internal EventHandler<UaAliasStoreChangedEventArgs> Handler { get; }

    /// <summary>
    /// 事件顺序用于拒绝晚到的同步版本读取，避免较旧版本覆盖已经接收的新事件。
    /// </summary>
    internal long ChangeSequence;

    /// <summary>
    /// 准备注册期间发生的事件也保存为版本快照，避免事件在路由发布前被丢弃。
    /// </summary>
    private readonly Dictionary<UaNodeId, uint> _versions = new();

    /// <summary>
    /// 版本元数据短锁不与地址空间或注册锁嵌套，内部提交只读取无锁事件顺序。
    /// </summary>
    private readonly object _versionGate = new();

    /// <summary>
    /// 各分类最近一次自动刷新失败，注册锁保护更新；后继成功会清除对应错误。
    /// </summary>
    internal Dictionary<UaNodeId, Exception> RefreshErrors { get; } = new();

    /// <summary>
    /// 外部事件解绑失败保留在确切租约，替代注册仍能交还给宿主且服务器会在停止时重试清理。
    /// </summary>
    internal Exception? UnsubscribeError;

    /// <summary>
    /// 注册锁保护正在执行的解绑，同代租约的替代、释放与停机共享一次外部调用。
    /// </summary>
    internal bool Unsubscribing;

    /// <summary>
    /// 等待当前已入队的首次物化或事件刷新；失败可由宿主观察，后续变更仍可重新刷新。
    /// </summary>
    public Task RefreshCompletion => _registry.CaptureRefreshCompletion(this);

    /// <summary>
    /// 最近一次外部事件解绑错误；路由撤销不依赖外部清理成功，停止会再次尝试失败的解绑。
    /// </summary>
    public Exception? ReleaseError => Volatile.Read(ref UnsubscribeError);

    /// <summary>
    /// 注册只记录已经验证的元数据，不在构造器中订阅宿主事件或执行I/O。
    /// </summary>
    internal UaAliasStoreRegistration(UaAliasStoreRegistry registry, Guid ownerId, IUaAliasStore store,
        HashSet<UaNodeId> categories, Dictionary<UaNodeId, UaNode> nodes, bool contributor)
    {
        _registry = registry; OwnerId = ownerId; Store = store; Categories = categories; Nodes = nodes; Contributor = contributor;
        Handler = (_, change) => _registry.OnStoreChanged(this, change);
    }

    /// <summary>
    /// 初始同步读取只在期间没有新事件时记录，较旧的读取结果不能覆盖已经收到的版本。
    /// </summary>
    internal void InitializeVersion(UaNodeId categoryId, uint? version, long sequence)
    {
        lock (_versionGate)
            if (version.HasValue && ChangeSequence == sequence) _versions[categoryId] = version.Value;
    }

    /// <summary>
    /// 每个结构化事件先保存版本再推进可见顺序，准备期事件在路由发布后仍能用于初始属性。
    /// </summary>
    internal long RememberChange(UaNodeId categoryId, uint version)
    {
        lock (_versionGate)
        {
            _versions[categoryId] = version;
            return Interlocked.Increment(ref ChangeSequence);
        }
    }

    /// <summary>
    /// 路由发布后的初始版本读取与事件排序原子捕获，内部模型提交仍需复核相同顺序。
    /// </summary>
    internal (uint? Version, long Sequence) CaptureVersion(UaNodeId categoryId)
    {
        lock (_versionGate) return (_versions.TryGetValue(categoryId, out var version) ? version : null, ChangeSequence);
    }

    /// <summary>
    /// 在途请求完成后仍须复核本代是否有效，撤销不对未知结果执行重试或接管后端生命周期。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _registry.Release(this);
    }
}
