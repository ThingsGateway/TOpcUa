using System;
using System.IO;

namespace TGateway.OpcUa;

/// <summary>
/// 限制模型与协议 XML 的实际 UTF-8 输出字节数，XML 转义扩张也计入预算，不向调用方暴露半份文档。
/// </summary>
internal sealed class UaModelExportStream(int maximumLength) : MemoryStream
{
    /// <summary>
    /// XmlWriter 的数组输出在扩容之前检查实际字节数。
    /// </summary>
    public override void Write(byte[] buffer, int offset, int count)
    {
        CheckLength(count);
        base.Write(buffer, offset, count);
    }

    /// <summary>
    /// Span 输出遵守同一预算，不能从另一写入重载绕过最大文档长度。
    /// </summary>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        CheckLength(buffer.Length);
        base.Write(buffer);
    }

    /// <summary>
    /// 单字节输出同样在缓冲增长前受限。
    /// </summary>
    public override void WriteByte(byte value)
    {
        CheckLength(1);
        base.WriteByte(value);
    }

    /// <summary>
    /// 以剩余预算作差避免长度加法溢出，失败不提交当前写入。
    /// </summary>
    private void CheckLength(int count)
    {
        if (count < 0 || count > maximumLength - Length)
        {
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The UA XML output exceeds its byte limit.");
        }
    }
}
