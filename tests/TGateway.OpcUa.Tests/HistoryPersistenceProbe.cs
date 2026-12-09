using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过受保护的持久化扩展点观察提交顺序和快照，保留公开历史更新入口的完整验证流程。
/// </summary>
internal sealed class HistoryPersistenceProbe : UaMemoryHistoryStore
{
    /// <summary>回调可在提交前检查历史状态或注入持久化失败，未设置时沿用空持久化行为。</summary>
    internal Action<HistoryUpdateDetails, UaHistoryUpdateContext>? OnPersist { get; set; }

    /// <summary>把实际交付的持久化快照传给测试，异常按原扩展点向上传播。</summary>
    protected override void Persist(HistoryUpdateDetails details, UaHistoryUpdateContext context)
        => OnPersist?.Invoke(details, context);
}
