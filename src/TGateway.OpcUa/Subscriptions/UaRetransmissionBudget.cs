namespace TGateway.OpcUa;

/// <summary>管理器内各订阅共享的重传字节额度，由订阅锁串行更新；恢复候选先使用自己的账本。</summary>
internal sealed class UaRetransmissionBudget(long maximum)
{
    /// <summary>已登记消息的逻辑字节合计，删除或确认时按入账值扣减。</summary>
    private long _used;

    /// <summary>当前订阅可回收自身旧消息，不能驱逐另一个订阅的已交付消息。</summary>
    internal bool CanReplace(long released, long added) => added <= maximum - (_used - released);

    /// <summary>调用方只在登记、确认、淘汰或清空真实消息时更新账本。</summary>
    internal void Adjust(long delta) => _used += delta;
}
