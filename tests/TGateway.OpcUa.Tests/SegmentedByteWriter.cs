using System;
using System.Buffers;
using System.IO;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 每次申请都返回独立区域，提交后立即破坏旧区域，用于验证编码器只保留当前有效借用。
/// </summary>
internal sealed class SegmentedByteWriter : IBufferWriter<byte>, IDisposable
{
    /// <summary>
    /// 仅保存已提交字节，不把未提交区域视为输出。
    /// </summary>
    private readonly MemoryStream _committed = new();

    /// <summary>
    /// 当前一次申请的独占存储，提交后失效。
    /// </summary>
    private byte[]? _pending;

    /// <summary>
    /// 下一次申请可选择抛出一次异常，以便验证已有提交和后继编码。
    /// </summary>
    public bool RejectNextRequest { get; set; }

    /// <summary>
    /// 向调用方交付与内部缓冲无关的完整已提交快照。
    /// </summary>
    public byte[] ToArray() => _committed.ToArray();

    /// <summary>
    /// 提交合法范围后污染并丢弃原申请，越界或没有申请时明确拒绝。
    /// </summary>
    public void Advance(int count)
    {
        var pending = _pending ?? throw new InvalidOperationException("No writable segment is active.");
        if ((uint)count > (uint)pending.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        _committed.Write(pending.AsSpan(0, count));
        Array.Fill(pending, byte.MaxValue);
        _pending = null;
    }

    /// <summary>
    /// 为 Memory 接口提供与 Span 相同的区域有效期。
    /// </summary>
    public Memory<byte> GetMemory(int sizeHint = 0) => Allocate(sizeHint);

    /// <summary>
    /// 严格按最小需求申请，不能依赖数组写入器额外提供的尾部容量。
    /// </summary>
    public Span<byte> GetSpan(int sizeHint = 0) => Allocate(sizeHint);

    /// <summary>
    /// 未提交区域不能被隐式当作已提交；故障只触发一次，后续申请可恢复。
    /// </summary>
    private byte[] Allocate(int sizeHint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        if (RejectNextRequest)
        {
            RejectNextRequest = false;
            throw new IOException("The writable segment request was rejected.");
        }
        if (_pending != null)
        {
            Array.Fill(_pending, byte.MaxValue);
        }
        return _pending = new byte[Math.Max(1, sizeHint)];
    }

    /// <summary>
    /// 释放测试输出，防止辅助存储跨用例持有。
    /// </summary>
    public void Dispose() => _committed.Dispose();
}
