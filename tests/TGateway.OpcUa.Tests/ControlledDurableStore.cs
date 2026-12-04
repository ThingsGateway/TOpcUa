using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 检查点存储替身只在正式读写合同中设置屏障和失败，不通过日志、反射或生产测试入口安排交错。
/// </summary>
internal sealed class ControlledDurableStore : IUaDurableSubscriptionStore
{
    /// <summary>
    /// 提交正文和有序写入记录由独立锁保护，测试读取的快照也不借用可变内部数组。
    /// </summary>
    private readonly object _gate = new();
    /// <summary>
    /// 最近提交值与历史列表仅保留完整成功写入，失败不追加记录。
    /// </summary>
    private byte[] _content = Array.Empty<byte>();
    /// <summary>
    /// 有序保存记录用于核对旧写者不能在新保存点之后覆盖状态。
    /// </summary>
    private readonly List<byte[]> _writes = new();
    /// <summary>
    /// 读取屏障属于测试存储自己的异步接口，不改变生产状态机。
    /// </summary>
    internal Func<CancellationToken, ValueTask>? BeforeLoad { get; set; }
    /// <summary>
    /// 写入屏障在实际提交之前执行，用于准确控制已接纳写者和停机之间的交错。
    /// </summary>
    internal Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? BeforeSave { get; set; }
    /// <summary>
    /// 完整提交记录的独占快照，未完成或失败的调用不计作保存成功。
    /// </summary>
    internal byte[][] Writes
    {
        get
        {
            lock (_gate)
            {
                var values = new byte[_writes.Count][];
                for (var index = 0; index < values.Length; index++) values[index] = _writes[index].AsSpan().ToArray();
                return values;
            }
        }
    }

    /// <summary>
    /// 完成读取屏障后返回独占正文，取消不泄露未提交的调用方输入。
    /// </summary>
    public async ValueTask<ReadOnlyMemory<byte>> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (BeforeLoad != null) await BeforeLoad(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return _content.AsSpan().ToArray();
    }

    /// <summary>
    /// 在屏障和取消检查之后一次提交，保持与真实存储相同的失败保留旧内容合同。
    /// </summary>
    public async ValueTask SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken = default)
    {
        if (BeforeSave != null) await BeforeSave(checkpoint, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var owned = checkpoint.ToArray();
        lock (_gate)
        {
            _content = owned;
            _writes.Add(owned);
        }
    }
}
