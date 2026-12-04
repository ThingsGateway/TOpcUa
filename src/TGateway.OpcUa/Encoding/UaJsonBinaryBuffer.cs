using System;
using System.Buffers;

namespace TGateway.OpcUa;

/// <summary>
/// 已知内联JSON结构转为Binary正文时，在申请输出空间前扣减同条消息的累计预算。
/// </summary>
internal sealed class UaJsonBinaryBuffer(UaJsonDecodingState state) : IBufferWriter<byte>, IDisposable
{
    /// <summary>
    /// Binary编码仅使用此调用独占的缓冲，不向返回模型转移可增长的底层数组。
    /// </summary>
    private readonly ArrayBufferWriter<byte> _output = new();

    /// <summary>
    /// 已登记的正文高水位，重复取得同一空间不重复扣减。
    /// </summary>
    private int _reserved;

    /// <summary>
    /// 分配前登记新的有效正文空间，再交给Binary编码器同步填充。
    /// </summary>
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return _output.GetSpan(sizeHint);
    }

    /// <summary>
    /// Memory入口遵守与Span入口相同的共享预算和缓冲所有权。
    /// </summary>
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return _output.GetMemory(sizeHint);
    }

    /// <summary>
    /// 只提交已经申请的正文，不能绕过预约直接扩大有效内容。
    /// </summary>
    public void Advance(int count)
    {
        if (count < 0 || count > _reserved - _output.WrittenCount)
            throw new InvalidOperationException("The binary JSON conversion advanced beyond its reserved output.");
        _output.Advance(count);
    }

    /// <summary>
    /// 返回独占最终正文前登记复制成本，临时增长缓冲随后即可回收。
    /// </summary>
    internal byte[] GetEncodedBytes()
    {
        state.Claim(_output.WrittenCount);
        return _output.WrittenSpan.ToArray();
    }

    /// <summary>正常返回和编码异常都清零独占的Binary中间正文，最终模型副本仍归调用方。</summary>
    public void Dispose() => _output.Clear();

    /// <summary>
    /// 保留字节数与已写字节数分别计量，长度运算先提升避免溢出。
    /// </summary>
    private void Reserve(int sizeHint)
    {
        if (sizeHint < 0)
            throw new ArgumentOutOfRangeException(nameof(sizeHint));
        var required = (long)_output.WrittenCount + Math.Max(1, sizeHint);
        if (required > _reserved)
        {
            state.Claim(required - _reserved);
            _reserved = checked((int)required);
        }
    }
}
