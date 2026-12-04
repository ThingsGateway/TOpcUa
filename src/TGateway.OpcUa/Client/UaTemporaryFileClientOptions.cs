using System;

namespace TGateway.OpcUa;

/// <summary>
/// 临时传输客户端的块、调用次数和清理期限；总字节预算由每次上传或下载显式提供。
/// </summary>
public sealed record UaTemporaryFileClientOptions
{
    /// <summary>单块最多64KiB，较小服务器可进一步收紧。</summary>
    public int BlockSize { get; init; } = 65536;

    /// <summary>包含空EOF探测的最大远端Read次数，短的非空响应不能提前视为EOF。</summary>
    public int MaximumReadCalls { get; init; } = 1024;

    /// <summary>一次便利上传允许的最大远端Write次数。</summary>
    public int MaximumWriteCalls { get; init; } = 1024;

    /// <summary>请求取消后仍独立尝试关闭原会话句柄的最长时间。</summary>
    public TimeSpan CleanupTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>等待非空完成状态机的单次总期限。</summary>
    public TimeSpan CompletionTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>读取状态之间的有界等待，不创建永久后台轮询。</summary>
    public TimeSpan CompletionPollInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>即使对端不断返回非终态，也不得无限增加状态读取次数。</summary>
    public int MaximumCompletionPolls { get; init; } = 1024;

    /// <summary>所有预算在任何Generate请求之前校验，拒绝无限或溢出的期限。</summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(BlockSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BlockSize, 65536);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumReadCalls, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumWriteCalls, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumCompletionPolls, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumCompletionPolls, 10000);
        if (CleanupTimeout <= TimeSpan.Zero || CleanupTimeout > TimeSpan.FromMinutes(5)) throw new ArgumentOutOfRangeException(nameof(CleanupTimeout));
        if (CompletionTimeout <= TimeSpan.Zero || CompletionTimeout > TimeSpan.FromDays(1)) throw new ArgumentOutOfRangeException(nameof(CompletionTimeout));
        if (CompletionPollInterval <= TimeSpan.Zero || CompletionPollInterval > CompletionTimeout) throw new ArgumentOutOfRangeException(nameof(CompletionPollInterval));
    }
}
