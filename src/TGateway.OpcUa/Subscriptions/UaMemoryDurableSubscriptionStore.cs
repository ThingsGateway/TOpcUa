using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 以独占正文原子替换的内存检查点；存储实例可交给后继服务器，但不提供进程退出后的保留。
/// </summary>
public sealed class UaMemoryDurableSubscriptionStore : IUaDurableSubscriptionStore
{
    /// <summary>
    /// 读者取得独立副本，写者只在完整复制及取消检查后发布新正文。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 单个检查点的字节上限，与服务器自己的编码预算分别检查。
    /// </summary>
    private readonly int _maximumBytes;

    /// <summary>
    /// 最近一次成功提交的不可变存储副本，外部不能修改此数组。
    /// </summary>
    private byte[] _checkpoint = Array.Empty<byte>();

    /// <summary>
    /// 创建有界的独立内存存储，不注册后台任务。
    /// </summary>
    public UaMemoryDurableSubscriptionStore(int maximumSnapshotBytes = 64 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSnapshotBytes, UaEncodingLimits.MinimumMessageLength);
        _maximumBytes = maximumSnapshotBytes;
    }

    /// <summary>
    /// 在同一提交锁内复制最后一次完整正文，空存储不分配数组。
    /// </summary>
    public ValueTask<ReadOnlyMemory<byte>> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var checkpoint = _checkpoint.AsSpan().ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(checkpoint);
        }
    }

    /// <summary>
    /// 先检查预算及复制，再一次提交；拒绝正文或取消不会清空已有检查点。
    /// </summary>
    public ValueTask SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (checkpoint.IsEmpty || checkpoint.Length > _maximumBytes)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The durable checkpoint exceeds the memory store capacity.");
        var copy = checkpoint.ToArray();
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _checkpoint = copy;
        }
        return ValueTask.CompletedTask;
    }
}
