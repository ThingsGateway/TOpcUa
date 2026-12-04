using System;
using System.Buffers;

namespace TGateway.OpcUa;

/// <summary>
/// 已知 XML 扩展正文转为 Binary 时继续扣减原读取器预算，输出租借与最终独占副本分别计量。
/// </summary>
internal sealed class UaXmlBinaryBuffer : IBufferWriter<byte>
{
    /// <summary>
    /// 输入字段和转换输出共用这一消息所有者，不在子转换中重置累计配额。
    /// </summary>
    private readonly UaXmlReader _reader;

    /// <summary>
    /// 转换仅持有本次独占增长缓冲，不能把其可变底层数组交给返回模型。
    /// </summary>
    private readonly ArrayBufferWriter<byte> _output = new();

    /// <summary>
    /// 输出高水位避免同一区域被多次申请时重复扣减预算。
    /// </summary>
    private int _reserved;

    /// <summary>
    /// 包装分配也归原始读取器计量，不能用大量空扩展对象绕过预算。
    /// </summary>
    internal UaXmlBinaryBuffer(UaXmlReader reader)
    {
        _reader = reader;
        reader.ClaimAllocation(64);
    }

    /// <summary>
    /// Span 申请在缓冲增长前验证剩余预算，保持同步写入器的借用合同。
    /// </summary>
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return _output.GetSpan(sizeHint);
    }

    /// <summary>
    /// Memory 申请与 Span 使用相同高水位及累计预算。
    /// </summary>
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return _output.GetMemory(sizeHint);
    }

    /// <summary>
    /// 只能提交已预约的空间，不能绕过分配检查扩大正文。
    /// </summary>
    public void Advance(int count)
    {
        if (count < 0 || count > _reserved - _output.WrittenCount)
            throw new InvalidOperationException("The XML conversion advanced beyond its reserved output.");
        _output.Advance(count);
    }

    /// <summary>
    /// 返回前登记最终独占数组；调用方可以立即释放转换缓冲而不影响模型。
    /// </summary>
    internal byte[] GetEncodedBytes()
    {
        _reader.ClaimAllocation(24L + _output.WrittenCount);
        return _output.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 使用提升后的长度运算检查新的有效空间，负申请直接拒绝。
    /// </summary>
    private void Reserve(int sizeHint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        var required = (long)_output.WrittenCount + Math.Max(1, sizeHint);
        if (required <= _reserved) return;
        _reader.ClaimAllocation(required - _reserved);
        _reserved = checked((int)required);
    }
}
