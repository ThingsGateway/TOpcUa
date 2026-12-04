using System;
using System.IO;

namespace TGateway.OpcUa;

/// <summary>凭据JSON同步写入的有界文件流，在每次实际落盘之前检查正文总预算。</summary>
internal sealed class UaUserCredentialWriteStream : FileStream
{
    /// <summary>整份凭据文件的上界，不能先写完无界正文再检查。</summary>
    private readonly int _maximumBytes;

    /// <summary>独占创建同目录临时文件，写入完成后由存储显式刷盘并原子替换。</summary>
    internal UaUserCredentialWriteStream(string path, int maximumBytes)
        : base(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, FileOptions.WriteThrough) => _maximumBytes = maximumBytes;

    /// <summary>JSON序列化器的跨度写入在真实文件增长前验证剩余预算。</summary>
    public override void Write(ReadOnlySpan<byte> buffer) { RequireCapacity(buffer.Length); base.Write(buffer); }
    /// <summary>数组写入也不能绕过正文预算，参数合法性由FileStream保留。</summary>
    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer); ArgumentOutOfRangeException.ThrowIfNegative(offset); ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > buffer.Length - count) throw new ArgumentException("The write buffer range is invalid.");
        RequireCapacity(count); base.Write(buffer, offset, count);
    }
    /// <summary>单字节写入保留同一精确边界。</summary>
    public override void WriteByte(byte value) { RequireCapacity(sizeof(byte)); base.WriteByte(value); }
    /// <summary>溢出或容量不足在副作用前拒绝，不扩展临时文件。</summary>
    private void RequireCapacity(int count)
    {
        if (count > _maximumBytes - Position) throw new InvalidDataException("The credential directory exceeds its storage budget.");
    }
}
