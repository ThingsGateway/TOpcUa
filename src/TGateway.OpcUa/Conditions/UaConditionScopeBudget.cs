namespace TGateway.OpcUa;

/// <summary>同一订阅管理器的过滤范围共享数量预算，调用者在订阅锁内替换，恢复使用独立暂存预算。</summary>
internal sealed class UaConditionScopeBudget(int maximum)
{
    /// <summary>当前仍由事件项持有的范围总数，刷新候选在提交前只验证而不提前占用。</summary>
    private int _used;

    /// <summary>新范围或全部刷新替换都核对同一全局余额，不允许逐项上限绕过服务器预算。</summary>
    internal bool CanReplace(int previous, int next) => next <= maximum - _used + previous;

    /// <summary>提交完成后一次替换总用量，允许先释放旧目录再安装同一批目标的新目录。</summary>
    internal bool TryReplace(int previous, int next)
    {
        if (!CanReplace(previous, next)) return false;
        _used += next - previous;
        return true;
    }
}
