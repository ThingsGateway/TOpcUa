using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 测试自己拥有的 provider 装饰器，通过真实接口观察资源释放和控制在途打开，不修改生产状态。
/// </summary>
internal sealed class HistoryProviderProbe : IUaHistoryStore, IUaEventHistoryStore
{
    /// <summary>
    /// 底层业务存储由用例拥有，本装饰器不接管其生命周期。
    /// </summary>
    private readonly IUaHistoryStore _store;

    /// <summary>
    /// 只暂停第一次打开或页面交付，后继正常读取必须真实完成。
    /// </summary>
    private readonly bool _pauseFirstOpen, _failFirstRead, _pauseFirstRead;

    /// <summary>
    /// 用例通过结构化同步点确认 provider 已取得实际游标。
    /// </summary>
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 关闭会话或切换代次后由用例放行，不匹配日志或依赖任意延迟。
    /// </summary>
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 实际打开与释放各计一次，失败准入和正常结束分别观察。
    /// </summary>
    private int _opened, _released;

    /// <summary>
    /// 已有底层游标并进入第一次暂停的时点。
    /// </summary>
    internal Task Entered => _entered.Task;

    /// <summary>
    /// 已通过生产接口打开的游标数。
    /// </summary>
    internal int Opened => Volatile.Read(ref _opened);

    /// <summary>
    /// 已完成 Dispose 的不同游标数。
    /// </summary>
    internal int Released => Volatile.Read(ref _released);

    /// <summary>
    /// 选择当前用例需要的在途打开或首读故障，不影响底层真实归档内容。
    /// </summary>
    internal HistoryProviderProbe(IUaHistoryStore store, bool pauseFirstOpen = false, bool failFirstRead = false,
        bool pauseFirstRead = false)
    {
        _store = store;
        _pauseFirstOpen = pauseFirstOpen;
        _failFirstRead = failFirstRead;
        _pauseFirstRead = pauseFirstRead;
    }

    /// <summary>
    /// 放行本用例暂停的打开，后继打开不再等待新的同步点。
    /// </summary>
    internal void Resume() => _resume.TrySetResult();

    /// <summary>
    /// 在真实底层快照取得后暂停，取消时也释放已经分配的游标。
    /// </summary>
    public async ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default)
    {
        var source = await _store.OpenReaderAsync(nodeId, details, cancellationToken);
        return await WrapAsync(source, cancellationToken);
    }

    /// <summary>事件测试仍由真实存储编译模型和过滤，暂停点与数据游标共用实际取得后的资源观察。</summary>
    public async ValueTask<IUaHistoryReader> OpenEventReaderAsync(UaNodeId nodeId, ReadEventDetails details, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default)
    {
        var source = await ((IUaEventHistoryStore)_store).OpenEventReaderAsync(nodeId, details, addressSpace, cancellationToken);
        return await WrapAsync(source, cancellationToken);
    }

    /// <summary>已经取得的数据或事件快照只包装一次，暂停取消时归还实际底层游标。</summary>
    private async ValueTask<IUaHistoryReader> WrapAsync(IUaHistoryReader source, CancellationToken cancellationToken)
    {
        var count = Interlocked.Increment(ref _opened);
        var reader = new HistoryReaderProbe(source, () => Interlocked.Increment(ref _released), _failFirstRead && count == 1,
            _pauseFirstRead && count == 1 ? PausePageAsync : null);
        try
        {
            if (_pauseFirstOpen && count == 1)
            {
                _entered.TrySetResult();
                await _resume.Task.WaitAsync(cancellationToken);
            }
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 页面正文已从生产存储取得后通知用例，取消与正常放行均保留真实等待语义。
    /// </summary>
    private ValueTask PausePageAsync(CancellationToken cancellationToken)
    {
        _entered.TrySetResult();
        return new ValueTask(_resume.Task.WaitAsync(cancellationToken));
    }

    /// <summary>
    /// 所有修改仍通过底层生产存储提交，不以测试装饰器伪造成功结果。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context,
        CancellationToken cancellationToken = default) => _store.UpdateAsync(details, context, cancellationToken);

    /// <summary>事件修改直接提交底层真实存储，测试用读回内容验证拒绝没有产生副作用。</summary>
    public ValueTask<HistoryUpdateResult> UpdateEventsAsync(UpdateEventDetails details, UaHistoryUpdateContext context, UaAddressSpace addressSpace,
        CancellationToken cancellationToken = default) => ((IUaEventHistoryStore)_store).UpdateEventsAsync(details, context, addressSpace, cancellationToken);
}
