using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

using TUtility;

namespace TGateway.OpcUa;

/// <summary>
/// 可插拔别名后端的实时路由；所有者唯一、贡献者只读，未知结果不重放，停止取消并排空全部借用调用。
/// </summary>
public sealed class UaAliasStoreRegistry
{
    /// <summary>
    /// 同时限制注册及贡献者数量；满额替代最多借用一个名额，旧租约释放前不再接收其他注册。
    /// </summary>
    private const int MaximumRegistrations = 1024;

    /// <summary>
    /// 空闲时低频检查待处理资格，生产者即时唤醒；每个服务器最多持有一个非重入消费者。
    /// </summary>
    private const int RefreshInterval = 1000;

    /// <summary>
    /// 只借用目录的模型、名称验证及有界搜索，不持有独立服务器。
    /// </summary>
    private readonly UaAliasManager _manager;

    /// <summary>
    /// 短临界区仅维护注册和操作计数，不在锁内执行宿主回调或地址空间操作。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 注册在短锁内整体发布，查询捕获不可变数组，不枚举可变容器。
    /// </summary>
    private UaAliasStoreRegistration[] _registrations = Array.Empty<UaAliasStoreRegistration>();

    /// <summary>
    /// 服务器退场时取消所有尚未完成的外部调用，不把调用方的单次取消升级成实例停机。
    /// </summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>
    /// 停止后操作数归零才完成排空，不丢弃忽略取消的后端在途任务。
    /// </summary>
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 注册取消和排空共享同一个任务，重复停机不会重复释放令牌源。
    /// </summary>
    private Task? _stopTask;

    /// <summary>
    /// 活跃操作数量与停止准入由同一短锁维护。
    /// </summary>
    private int _operations;

    /// <summary>
    /// 先关闭准入，再取消外部调用，最后释放令牌源。
    /// </summary>
    private bool _stopping;

    /// <summary>
    /// 每个注册分类最多占用一个资格，读期间重复事件只标记脏位，不积累无界事件队列。
    /// </summary>
    private readonly Dictionary<(UaAliasStoreRegistration Registration, UaNodeId CategoryId), UaAliasRefreshRequest> _refreshes = new();

    /// <summary>
    /// 订阅前预留确切租约，准备、已发布及解绑失败共享计费；只有成功解绑才能移除。
    /// </summary>
    private readonly HashSet<UaAliasStoreRegistration> _leases = new();

    /// <summary>
    /// 只在首个外部所有者需要物化时创建，不影响纯内存目录或只读贡献者路径。
    /// </summary>
    private TimerX? _refreshTimer;

    /// <summary>
    /// 随服务器目录创建，不执行外部注册或启动后台刷新。
    /// </summary>
    internal UaAliasStoreRegistry(UaAliasManager manager) => _manager = manager;

    /// <summary>
    /// 为现有分类注册唯一后端；相同宿主所有者替代旧代，同一后端可被不同所有者独立持有。
    /// 分类模型由宿主显式安装及移除，租约不接管后端或模型资源。
    /// </summary>
    public UaAliasStoreRegistration Register(IUaAliasStore store, Guid ownerId, bool contributor = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        using var operation = Begin(default);
        if (ownerId == Guid.Empty) throw new ArgumentException("An alias store owner identity is required.", nameof(ownerId));
        var declarations = store.Categories ?? throw new ArgumentException("The alias store category list is missing.", nameof(store));
        if (declarations.Count > _manager.Options.MaximumCategories) throw new UaException(UaStatusCodes.BadOutOfRange, "The alias store category budget is exhausted.");
        var categories = new HashSet<UaNodeId>();
        foreach (var id in declarations)
            if (id.IsNull || !categories.Add(id)) throw new ArgumentException("The alias store category list contains an invalid or duplicate identity.", nameof(store));
        var nodes = _manager.CaptureCategories(categories);
        var registration = new UaAliasStoreRegistration(this, ownerId, store, categories, nodes, contributor);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            var replacement = CheckRegistration(registration);
            if (_leases.Count >= MaximumRegistrations + (replacement == null ? 0 : 1))
                throw new UaException(UaStatusCodes.BadOutOfRange, "The alias store registration budget is exhausted.");
            _leases.Add(registration);
        }
        UaAliasStoreRegistration? replaced = null;
        try
        {
            store.Changed += registration.Handler;
            if (!contributor)
                foreach (var categoryId in categories)
                {
                    var sequence = Volatile.Read(ref registration.ChangeSequence);
                    registration.InitializeVersion(categoryId, store.GetLastChange(categoryId), sequence);
                }
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                var current = _registrations;
                replaced = CheckRegistration(registration);
                if (replaced == null && current.Length >= MaximumRegistrations)
                    throw new UaException(UaStatusCodes.BadOutOfRange, "The alias store registration budget is exhausted.");
                var next = new UaAliasStoreRegistration[current.Length + (replaced == null ? 1 : 0)];
                var index = 0;
                foreach (var existing in current) if (!ReferenceEquals(existing, replaced)) next[index++] = existing;
                next[index] = registration; Volatile.Write(ref _registrations, next);
            }
        }
        catch { Unsubscribe(registration); throw; }
        if (replaced != null) { RetireRefreshes(replaced); Unsubscribe(replaced); }
        if (!contributor)
            foreach (var categoryId in categories)
            {
                var captured = registration.CaptureVersion(categoryId);
                if (captured.Version.HasValue) _manager.PublishStoreVersion(categoryId, captured.Version.Value, nodes[categoryId],
                    () => IsCurrent(registration) && captured.Sequence == Volatile.Read(ref registration.ChangeSequence));
                QueueRefresh(registration, categoryId);
            }
        return registration;
    }

    /// <summary>在注册锁内复核当前所有者，外部订阅和版本回调期间发生的目录变更也必须重新验证。</summary>
    private UaAliasStoreRegistration? CheckRegistration(UaAliasStoreRegistration registration)
    {
        UaAliasStoreRegistration? replaced = null;
        foreach (var existing in _registrations)
        {
            if (existing.OwnerId == registration.OwnerId && existing.Contributor == registration.Contributor)
            {
                replaced = existing;
                continue;
            }
            if (!registration.Contributor && !existing.Contributor && !ReferenceEquals(existing.Store, registration.Store)
                && existing.Categories.Overlaps(registration.Categories))
                throw new UaException(UaStatusCodes.BadNodeIdExists, "Another alias store owns a requested category.");
        }
        return replaced;
    }

    /// <summary>
    /// 本地和外部分类统一递归搜索，贡献者实时参与但永远不取得变更路由。
    /// </summary>
    public async ValueTask<AliasNameDataType[]> FindAliasAsync(UaNodeId categoryId, string? pattern, UaNodeId referenceType = default,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopping), this);
        if (Volatile.Read(ref _registrations).Length == 0) return _manager.FindAlias(categoryId, pattern, referenceType, cancellationToken);
        var sources = await ReadSourcesAsync(categoryId, cancellationToken).ConfigureAwait(false);
        return _manager.FindCombined(categoryId, pattern, referenceType, sources, false, cancellationToken).Simple;
    }

    /// <summary>
    /// 详细搜索沿同一快照返回实际分类和服务器，不能通过外部后端绕过分类可选能力。
    /// </summary>
    public async ValueTask<AliasNameVerboseDataType[]> FindAliasVerboseAsync(UaNodeId categoryId, string? pattern, UaNodeId referenceType = default,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopping), this);
        if (Volatile.Read(ref _registrations).Length == 0) return _manager.FindAliasVerbose(categoryId, pattern, referenceType, cancellationToken);
        _manager.RequireCapability(categoryId, UaNodeIds.AliasNameCategoryTypeFindAliasVerbose);
        var sources = await ReadSourcesAsync(categoryId, cancellationToken).ConfigureAwait(false);
        return _manager.FindCombined(categoryId, pattern, referenceType, sources, true, cancellationToken).Verbose;
    }

    /// <summary>
    /// 增删由调用时的唯一所有者处理，贡献者不会接收变更；返回后复核注册代次，不重放已经可能提交的请求。
    /// </summary>
    public ValueTask<uint[]> AddAliasesAsync(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets, string[]? servers,
        UaNodeId referenceType, CancellationToken cancellationToken = default)
        => MutateAsync(categoryId, names, targets, servers, referenceType, false, cancellationToken);

    /// <summary>
    /// 删除仅命名分类，所有者不存在时使用同一目录的内存实现。
    /// </summary>
    public ValueTask<uint[]> DeleteAliasesAsync(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets,
        CancellationToken cancellationToken = default)
        => MutateAsync(categoryId, names, targets, null, default, true, cancellationToken);

    /// <summary>
    /// 显式物化后端的直接别名及引用，在外部I/O完成后以一次有所有权保护的模型事务发布。
    /// </summary>
    public async ValueTask RefreshNodesAsync(UaNodeId categoryId, CancellationToken cancellationToken = default)
    {
        using var operation = Begin(cancellationToken);
        var current = Volatile.Read(ref _registrations); var owner = Owner(current, categoryId);
        if (owner == null) { _manager.RefreshNodes(categoryId, operation.Token); return; }
        await RefreshStoreNodesAsync(owner, categoryId, operation.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// 读取开始前捕获事件顺序，旧正文和旧版本只能一起拒绝，不能覆盖读取期间已收到的新变更。
    /// </summary>
    private async ValueTask RefreshStoreNodesAsync(UaAliasStoreRegistration owner, UaNodeId categoryId, CancellationToken token)
    {
        CheckCurrent(owner, categoryId);
        var sequence = Volatile.Read(ref owner.ChangeSequence);
        var entries = _manager.ValidateStoreSnapshot(categoryId, await owner.Store.ReadAliasesAsync(categoryId, token).ConfigureAwait(false), token);
        var version = owner.Store.GetLastChange(categoryId);
        token.ThrowIfCancellationRequested(); CheckCurrent(owner, categoryId);
        _manager.PublishStoreNodes(categoryId, entries, version, owner.Nodes[categoryId], () => IsCurrent(owner),
            () => sequence == Volatile.Read(ref owner.ChangeSequence), token);
    }

    /// <summary>
    /// 在地址空间锁之外读取后端，复制并验证每个直接分类快照，再交给目录执行统一模式和引用筛选。
    /// </summary>
    private async ValueTask<UaAliasSearchSources> ReadSourcesAsync(UaNodeId categoryId, CancellationToken cancellationToken)
    {
        using var operation = Begin(cancellationToken);
        var registrations = Volatile.Read(ref _registrations);
        var remaining = _manager.Options.MaximumMappings;
        var externalCategories = new HashSet<UaNodeId>();
        foreach (var registration in registrations) if (!registration.Contributor) externalCategories.UnionWith(registration.Categories);
        var categories = _manager.CaptureDescendants(categoryId, externalCategories); remaining -= categories.NativeMappings;
        var sources = new UaAliasSearchSources(categories.Catalog, new(), new());
        var work = _manager.Options.MaximumSearchSteps;
        foreach (var id in categories.Ids)
        {
            operation.Token.ThrowIfCancellationRequested();
            if (--work < 0) throw new UaException(UaStatusCodes.BadQueryTooComplex, "The alias backend dispatch budget is exhausted.");
            var owner = Owner(registrations, id);
            if (owner != null)
            {
                CheckCurrent(owner, id);
                var entries = _manager.ValidateStoreSnapshot(id, await owner.Store.ReadAliasesAsync(id, operation.Token).ConfigureAwait(false), operation.Token, remaining);
                foreach (var entry in entries) remaining -= entry.Targets.Length;
                sources.Owners.Add(id, entries);
                operation.Token.ThrowIfCancellationRequested(); CheckCurrent(owner, id);
            }
            foreach (var contributor in registrations)
            {
                if (--work < 0) throw new UaException(UaStatusCodes.BadQueryTooComplex, "The alias backend dispatch budget is exhausted.");
                if (!contributor.Contributor || !contributor.Store.OwnsCategory(id)) continue;
                if (!IsCurrent(contributor)) throw Retired();
                var entries = _manager.ValidateStoreSnapshot(id, await contributor.Store.ReadAliasesAsync(id, operation.Token).ConfigureAwait(false), operation.Token, remaining);
                foreach (var entry in entries) remaining -= entry.Targets.Length;
                operation.Token.ThrowIfCancellationRequested(); if (!IsCurrent(contributor)) throw Retired();
                if (!sources.Contributors.TryGetValue(id, out var values)) sources.Contributors.Add(id, values = new());
                values.AddRange(entries);
            }
        }
        if (!ReferenceEquals(registrations, Volatile.Read(ref _registrations))) throw Retired();
        return sources;
    }

    /// <summary>
    /// 后端接口得到独占输入副本；方法级长度和预算先验，逐项状态数量与版本在响应后复核。
    /// </summary>
    private async ValueTask<uint[]> MutateAsync(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets, string[]? servers,
        UaNodeId referenceType, bool deleting, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names); ArgumentNullException.ThrowIfNull(targets);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopping), this);
        var owner = Owner(Volatile.Read(ref _registrations), categoryId);
        if (owner == null) return deleting ? _manager.DeleteAliases(categoryId, names, targets, cancellationToken)
            : _manager.AddAliases(categoryId, names, targets, servers, referenceType, cancellationToken);
        using var operation = Begin(cancellationToken);
        _manager.RequireCapability(categoryId, deleting ? UaNodeIds.AliasNameCategoryTypeDeleteAliasesFromCategory : UaNodeIds.AliasNameCategoryTypeAddAliasesToCategory);
        if (names.Length != targets.Length || servers is { Length: > 0 } && servers.Length != names.Length)
            throw new UaException(UaStatusCodes.BadInvalidArgument, "Alias input array lengths do not match.");
        if (names.Length > _manager.Options.MaximumBatchSize) throw new UaException(UaStatusCodes.BadTooManyOperations, "The alias mutation batch exceeds its budget.");
        CheckCurrent(owner, categoryId);
        names = names.AsSpan().ToArray(); targets = targets.AsSpan().ToArray(); servers = servers?.AsSpan().ToArray();
        var statuses = deleting ? await owner.Store.DeleteAliasesAsync(categoryId, names, targets, operation.Token).ConfigureAwait(false)
            : await owner.Store.AddAliasesAsync(categoryId, names, targets, servers, referenceType, operation.Token).ConfigureAwait(false);
        operation.Token.ThrowIfCancellationRequested(); CheckCurrent(owner, categoryId);
        if (statuses == null || statuses.Length != names.Length || statuses.GetType() != typeof(uint[]))
            throw new UaException(UaStatusCodes.BadDecodingError, "The alias backend returned an invalid status array.");
        var sequence = Volatile.Read(ref owner.ChangeSequence); var version = owner.Store.GetLastChange(categoryId);
        if (version.HasValue) _manager.PublishStoreVersion(categoryId, version.Value, owner.Nodes[categoryId],
            () => IsCurrent(owner) && sequence == Volatile.Read(ref owner.ChangeSequence));
        QueueRefresh(owner, categoryId);
        return statuses.AsSpan().ToArray();
    }

    /// <summary>
    /// 多个宿主可共享同一个后端，第一次匹配只决定路由，不改变独立租约的释放责任。
    /// </summary>
    private static UaAliasStoreRegistration? Owner(UaAliasStoreRegistration[] registrations, UaNodeId categoryId)
    {
        foreach (var registration in registrations) if (!registration.Contributor && registration.Categories.Contains(categoryId)) return registration;
        return null;
    }

    /// <summary>
    /// 后端在途期间分类和注册代次都必须仍有效，同编号新分类不能接收旧结果。
    /// </summary>
    private void CheckCurrent(UaAliasStoreRegistration registration, UaNodeId categoryId)
    {
        if (!IsCurrent(registration)) throw Retired();
        _manager.CheckCategory(categoryId, registration.Nodes[categoryId]);
    }

    /// <summary>
    /// 不获取地址空间或宿主锁，内部提交复核可以安全使用同一不可变注册数组。
    /// </summary>
    private bool IsCurrent(UaAliasStoreRegistration registration)
    {
        foreach (var current in Volatile.Read(ref _registrations)) if (ReferenceEquals(current, registration)) return true;
        return false;
    }

    /// <summary>
    /// 只撤销确切租约，随后在短锁外解除外部事件，旧代释放不能影响相同OwnerId的新代。
    /// </summary>
    internal void Release(UaAliasStoreRegistration registration)
    {
        lock (_gate)
        {
            var current = _registrations;
            var index = Array.IndexOf(current, registration);
            if (index >= 0)
            {
                var next = current.Length == 1 ? Array.Empty<UaAliasStoreRegistration>() : new UaAliasStoreRegistration[current.Length - 1];
                Array.Copy(current, next, index);
                Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                Volatile.Write(ref _registrations, next);
            }
        }
        RetireRefreshes(registration);
        Unsubscribe(registration);
    }

    /// <summary>
    /// 撤销旧代尚未开始的刷新资格，避免连续替代注册保留无界旧队列；已开始的读取仍按在途合同排空。
    /// </summary>
    private void RetireRefreshes(UaAliasStoreRegistration registration)
    {
        lock (_gate)
        {
            var removed = new List<(UaAliasStoreRegistration, UaNodeId)>();
            foreach (var item in _refreshes)
                if (ReferenceEquals(item.Key.Registration, registration) && !item.Value.Running)
                {
                    item.Value.Completion.TrySetCanceled(); item.Value.Operation.Dispose(); removed.Add(item.Key);
                }
            foreach (var key in removed) _refreshes.Remove(key);
        }
    }

    /// <summary>
    /// 外部事件只发布已提交版本，贡献者没有分类版本所有权，旧代事件静默忽略。
    /// </summary>
    internal void OnStoreChanged(UaAliasStoreRegistration registration, UaAliasStoreChangedEventArgs change)
    {
        if (change == null || registration.Contributor || !registration.Nodes.TryGetValue(change.CategoryId, out var node)) return;
        var sequence = registration.RememberChange(change.CategoryId, change.Version);
        if (!IsCurrent(registration)) return;
        _manager.PublishStoreVersion(change.CategoryId, change.Version, node,
            () => IsCurrent(registration) && sequence == Volatile.Read(ref registration.ChangeSequence));
        QueueRefresh(registration, change.CategoryId);
    }

    /// <summary>
    /// 变更事件只合并刷新资格，不在后端回调中执行异步I/O；旧分类和退场事件不再入队。
    /// </summary>
    private void QueueRefresh(UaAliasStoreRegistration registration, UaNodeId categoryId)
    {
        if (!IsCurrent(registration)) return;
        try { if (!_manager.ShouldRefreshStoreNodes(categoryId, registration.Nodes[categoryId])) return; }
        catch (ObjectDisposedException) { return; }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadNodeIdUnknown) { return; }
        lock (_gate)
        {
            if (_stopping || !IsCurrent(registration)) return;
            if (_refreshes.TryGetValue((registration, categoryId), out var current)) { current.Dirty = true; return; }
            var request = new UaAliasRefreshRequest(registration, categoryId, Begin(default));
            _refreshes.Add((registration, categoryId), request);
            _refreshTimer ??= new TimerX(RefreshPendingAsync, null, 0, RefreshInterval);
            _refreshTimer.SetNext(0);
        }
    }

    /// <summary>
    /// 每轮仅消费捕获的一批，持续生产交给下轮；逐分类故障互相隔离，停机等待资格与外部调用全部归还。
    /// </summary>
    private async Task RefreshPendingAsync(object? state)
    {
        UaAliasRefreshRequest[] batch;
        lock (_gate)
        {
            if (_stopping) return;
            var pending = new List<UaAliasRefreshRequest>(_refreshes.Count);
            foreach (var request in _refreshes.Values)
                if (!request.Running) { request.Running = true; request.Dirty = false; pending.Add(request); }
            batch = pending.ToArray();
        }
        foreach (var request in batch)
        {
            Exception? failure = null;
            try { await RefreshStoreNodesAsync(request.Registration, request.CategoryId, request.Operation.Token).ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            lock (_gate)
            {
                if (request.Dirty && !_stopping && IsCurrent(request.Registration))
                {
                    request.Running = false; _refreshTimer?.SetNext(0); continue;
                }
                _refreshes.Remove((request.Registration, request.CategoryId));
                if (failure == null)
                {
                    request.Registration.RefreshErrors.Remove(request.CategoryId); request.Completion.TrySetResult();
                }
                else
                {
                    request.Registration.RefreshErrors[request.CategoryId] = failure;
                    if (failure is OperationCanceledException cancelled) request.Completion.TrySetCanceled(cancelled.CancellationToken);
                    else { request.Completion.TrySetException(failure); _ = request.Completion.Task.Exception; }
                }
                request.Operation.Dispose();
            }
        }
    }

    /// <summary>
    /// 捕获当前各分类的合并资格并保留最近失败；等待者取消不会中止其他会话共享的刷新。
    /// </summary>
    internal Task CaptureRefreshCompletion(UaAliasStoreRegistration registration)
    {
        lock (_gate)
        {
            var tasks = new List<Task>(); var pending = new HashSet<UaNodeId>();
            foreach (var request in _refreshes.Values)
                if (ReferenceEquals(request.Registration, registration)) { tasks.Add(request.Completion.Task); pending.Add(request.CategoryId); }
            foreach (var error in registration.RefreshErrors)
                if (!pending.Contains(error.Key)) tasks.Add(Task.FromException(error.Value));
            return tasks.Count == 0 ? Task.CompletedTask : Task.WhenAll(tasks);
        }
    }

    /// <summary>
    /// 外部解绑失败继续占用容量；并发清理只借出一次调用，停机排空后由最终清理接管。
    /// </summary>
    private Exception? Unsubscribe(UaAliasStoreRegistration registration, bool draining = false)
    {
        lock (_gate)
        {
            if (!_leases.Contains(registration) || registration.Unsubscribing
                || _stopping && !draining && _stopTask?.IsCompleted != true) return null;
            registration.Unsubscribing = true;
            _operations++;
        }
        Exception? failure = null;
        try { registration.Store.Changed -= registration.Handler; }
        catch (Exception error) { failure = error; }
        lock (_gate)
        {
            Volatile.Write(ref registration.UnsubscribeError, failure);
            registration.Unsubscribing = false;
            if (failure == null) _leases.Remove(registration);
            _operations--;
            if (_stopping && _operations == 0) _drained.TrySetResult();
        }
        return failure;
    }

    /// <summary>
    /// 增加操作计数后才借出实例生命周期令牌，停止与新请求准入之间没有未计数窗口。
    /// </summary>
    private UaAliasStoreOperation Begin(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            var operation = new UaAliasStoreOperation(this, _lifetime.Token, token); _operations++; return operation;
        }
    }

    /// <summary>
    /// 任一失败、取消或成功都归还一次在途计数，停止等待不会早于后端退出。
    /// </summary>
    internal void Complete()
    {
        lock (_gate) { _operations--; if (_stopping && _operations == 0) _drained.TrySetResult(); }
    }

    /// <summary>
    /// 先撤销全部路由并停止准入，再于锁外取消宿主调用，最后排空并释放内部令牌源。
    /// </summary>
    internal Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopTask != null) return _stopTask;
            _stopping = true;
            Volatile.Write(ref _registrations, Array.Empty<UaAliasStoreRegistration>());
            _refreshTimer?.Dispose(); _refreshTimer = null;
            var cancelled = new List<(UaAliasStoreRegistration, UaNodeId)>();
            foreach (var item in _refreshes)
                if (!item.Value.Running)
                {
                    item.Value.Completion.TrySetCanceled(); item.Value.Operation.Dispose(); cancelled.Add(item.Key);
                }
            foreach (var key in cancelled) _refreshes.Remove(key);
            if (_operations == 0) _drained.TrySetResult();
            _stopTask = StopCoreAsync(); return _stopTask;
        }
    }

    /// <summary>
    /// 让出短锁后才运行外部取消和事件解绑，即使取消回调失败仍等待所有后端并释放内部资源。
    /// </summary>
    private async Task StopCoreAsync()
    {
        await Task.Yield();
        var errors = new List<Exception>();
        try { await _lifetime.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }
        await _drained.Task.ConfigureAwait(false);
        UaAliasStoreRegistration[] registrations;
        lock (_gate)
        {
            registrations = new UaAliasStoreRegistration[_leases.Count];
            _leases.CopyTo(registrations);
        }
        foreach (var registration in registrations)
            if (Unsubscribe(registration, draining: true) is { } error) errors.Add(error);
        _lifetime.Dispose();
        if (errors.Count != 0) throw new AggregateException("Alias store shutdown failed.", errors);
    }

    /// <summary>
    /// 过期注册结果使用明确协议错误，不把失效后端的响应伪装为空成功或自动重试。
    /// </summary>
    private static UaException Retired() => new(UaStatusCodes.BadNodeIdUnknown, "The alias store registration was replaced or removed.");
}

/// <summary>
/// 一次查询拥有的后端快照，所有者替代本地直接成员，贡献者只追加已验证条目。
/// </summary>
internal sealed record UaAliasSearchSources(UaAliasCatalog Catalog, Dictionary<UaNodeId, UaAliasEntry[]> Owners,
    Dictionary<UaNodeId, List<UaAliasEntry>> Contributors);
