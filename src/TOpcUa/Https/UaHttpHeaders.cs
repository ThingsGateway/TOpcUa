using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.Https;

/// <summary>在TouchSocket解析前有界预检原始HTTP/1头，不消费字节；重复关键字段不能被框架覆盖后隐藏。</summary>
internal static class UaHttpHeaders
{
    /// <summary>包括请求行、字段及终止CRLF的完整头部字节上限，与UA正文配额分别计量。</summary>
    internal const int MaximumBytes = 16 * 1024;

    /// <summary>头部字段总数独立受限，避免大量空短字段产生无界字典项。</summary>
    private const int MaximumFields = 100;

    /// <summary>一次交换最多跳过八个信息响应，防止远端无限发送1xx逃避服务响应和头部预算。</summary>
    private const int MaximumInformationalResponses = 8;

    /// <summary>提前拒绝不读取正文，发送后关闭连接，因此响应不保活。</summary>
    private static readonly byte[] BadRequest = "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();

    /// <summary>超过原始头字节预算时使用准确HTTP状态，不进入协议或账户运行时。</summary>
    private static readonly byte[] TooLarge = "HTTP/1.1 431 Request Header Fields Too Large\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();

    /// <summary>成功时原字节保留给框架；失败返回独占静态拒绝正文，EOF或关闭只结束连接。</summary>
    /// <remarks>只有独立的头部超时才创建取消源，否则沿用当前请求或连接的取消令牌。</remarks>
    internal static async ValueTask<(bool Accepted, ReadOnlyMemory<byte> Rejection, bool HasFraming)> InspectAsync(PipeReader reader,
        CancellationToken closed, bool response, TimeSpan? timeout = null)
    {
        using var deadline = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(closed) : null;
        if (timeout.HasValue) deadline!.CancelAfter(timeout.Value);
        var token = deadline?.Token ?? closed;
        var informational = 0;
        while (true)
        {
            var result = await reader.ReadAsync(token).ConfigureAwait(false);
            var buffer = result.Buffer;
            var inspected = Inspect(buffer, response, out var headerLength, out var hasFraming);
            if (inspected != 0)
            {
                if (response && inspected is >= 100 and < 200)
                {
                    if (inspected == 101 || hasFraming || ++informational > MaximumInformationalResponses)
                    {
                        reader.AdvanceTo(buffer.Start, buffer.Start);
                        return (false, ReadOnlyMemory<byte>.Empty, false);
                    }
                    reader.AdvanceTo(buffer.GetPosition(headerLength));
                    continue;
                }
                reader.AdvanceTo(buffer.Start, buffer.Start);
                return (inspected > 0, inspected > 0 ? ReadOnlyMemory<byte>.Empty : inspected == -2 ? TooLarge : BadRequest, hasFraming);
            }
            if (result.IsCanceled || result.IsCompleted)
            {
                reader.AdvanceTo(buffer.Start, buffer.Start);
                return (false, headerLength == 0 ? ReadOnlyMemory<byte>.Empty : BadRequest, false);
            }
            reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    /// <summary>只扫描最多预算加一字节，不复制整份头部；返回正数成功、零等待、负数拒绝。</summary>
    private static int Inspect(ReadOnlySequence<byte> buffer, bool response, out long headerLength, out bool hasFraming)
    {
        hasFraming = false;
        var bounded = buffer.Slice(0, Math.Min(buffer.Length, MaximumBytes + 1L));
        var reader = new SequenceReader<byte>(bounded);
        if (!reader.TryReadTo(out ReadOnlySequence<byte> header, "\r\n\r\n"u8, advancePastDelimiter: true))
        {
            headerLength = bounded.Length;
            return bounded.Length > MaximumBytes ? -2 : 0;
        }
        headerLength = reader.Consumed;
        if (headerLength > MaximumBytes) return -2;
        var lines = new SequenceReader<byte>(buffer.Slice(0, headerLength - 2));
        if (!lines.TryReadTo(out ReadOnlySequence<byte> firstLine, "\r\n"u8, advancePastDelimiter: true) || !ValidStartLine(firstLine, response, out var statusCode)) return -1;
        var lengths = 0;
        var encodings = 0;
        var media = 0;
        var hosts = 0;
        var policies = 0;
        var fields = 0;
        Span<byte> name = stackalloc byte[32];
        while (lines.TryReadTo(out ReadOnlySequence<byte> line, "\r\n"u8, advancePastDelimiter: true))
        {
            if (++fields > MaximumFields || line.IsEmpty) return -1;
            var pair = new SequenceReader<byte>(line);
            if (!pair.TryReadTo(out ReadOnlySequence<byte> key, (byte)':', advancePastDelimiter: true) || key.IsEmpty) return -1;
            var rawValue = pair.UnreadSequence;
            foreach (var segment in key)
                foreach (var value in segment.Span)
                    if (!IsToken(value)) return -1;
            while (pair.TryRead(out var value))
                if (value < (byte)' ' && value != (byte)'\t' || value == 127) return -1;
            if (key.Length > name.Length) continue;
            key.CopyTo(name);
            var keySpan = name[..checked((int)key.Length)];
            if (Ascii.EqualsIgnoreCase(keySpan, "Content-Length"u8) && (++lengths > 1 || !ValidLength(rawValue))) return -1;
            if (Ascii.EqualsIgnoreCase(keySpan, "Transfer-Encoding"u8) && (++encodings > 1 || !ValidTransferEncoding(rawValue))) return -1;
            if (Ascii.EqualsIgnoreCase(keySpan, "Content-Type"u8) && ++media > 1) return -1;
            if (Ascii.EqualsIgnoreCase(keySpan, "Host"u8) && ++hosts > 1) return -1;
            if (Ascii.EqualsIgnoreCase(keySpan, "OPCUA-SecurityPolicy"u8) && ++policies > 1) return -1;
        }
        hasFraming = lengths != 0 || encodings != 0;
        return lengths != 0 && encodings != 0 ? -1 : response ? statusCode : 1;
    }

    /// <summary>请求只进入HTTP/1.1解析，拒绝HTTP/2前言；响应允许HTTP/1.0但仍严格检查三位状态和原因短语。</summary>
    private static bool ValidStartLine(ReadOnlySequence<byte> line, bool response, out int statusCode)
    {
        statusCode = 0;
        var parts = new SequenceReader<byte>(line);
        if (!parts.TryReadTo(out ReadOnlySequence<byte> first, (byte)' ', advancePastDelimiter: true) || first.IsEmpty
            || !parts.TryReadTo(out ReadOnlySequence<byte> second, (byte)' ', advancePastDelimiter: true) || second.IsEmpty) return false;
        if (response)
        {
            if (!ValidVersion(first, allowOld: true) || second.Length != 3) return false;
            Span<byte> status = stackalloc byte[3];
            second.CopyTo(status);
            if (status[0] is < (byte)'1' or > (byte)'5' || status[1] is < (byte)'0' or > (byte)'9'
                || status[2] is < (byte)'0' or > (byte)'9') return false;
            statusCode = (status[0] - '0') * 100 + (status[1] - '0') * 10 + status[2] - '0';
            foreach (var segment in parts.UnreadSequence)
                foreach (var value in segment.Span)
                    if (value < (byte)' ' && value != (byte)'\t' || value == 127) return false;
            return true;
        }
        foreach (var segment in first)
            foreach (var value in segment.Span)
                if (!IsToken(value)) return false;
        foreach (var segment in second)
            foreach (var value in segment.Span)
                if (value is <= (byte)' ' or >= 127) return false;
        return ValidVersion(parts.UnreadSequence, allowOld: false);
    }

    /// <summary>固定八字节ASCII版本不创建字符串，旧版只用于客户端接收并强制关闭的响应。</summary>
    private static bool ValidVersion(ReadOnlySequence<byte> version, bool allowOld)
    {
        if (version.Length != 8) return false;
        Span<byte> bytes = stackalloc byte[8];
        version.CopyTo(bytes);
        return bytes.SequenceEqual("HTTP/1.1"u8) || allowOld && bytes.SequenceEqual("HTTP/1.0"u8);
    }

    /// <summary>声明长度只接受十进制非负整数及两侧OWS，拒绝符号、列表、溢出及空值。</summary>
    private static bool ValidLength(ReadOnlySequence<byte> raw)
    {
        var digits = 0;
        var trailing = false;
        long length = 0;
        foreach (var segment in raw)
            foreach (var value in segment.Span)
            {
                if (value is (byte)' ' or (byte)'\t') { if (digits != 0) trailing = true; continue; }
                if (trailing || value is < (byte)'0' or > (byte)'9' || length > (long.MaxValue - (value - (byte)'0')) / 10) return false;
                digits++; length = length * 10 + value - (byte)'0';
            }
        return digits != 0;
    }

    /// <summary>UA直接HTTP端点只接受准确chunked分帧，OWS可以存在，压缩传输编码或组合列表明确拒绝。</summary>
    private static bool ValidTransferEncoding(ReadOnlySequence<byte> raw)
    {
        ReadOnlySpan<byte> expected = "chunked"u8;
        var index = 0;
        foreach (var segment in raw)
            foreach (var value in segment.Span)
            {
                if (value is (byte)' ' or (byte)'\t') { if (index != 0 && index != expected.Length) return false; continue; }
                if (index == expected.Length || (value | 32) != expected[index++]) return false;
            }
        return index == expected.Length;
    }

    /// <summary>字段名使用RFC token的ASCII集合，不让空格、控制符或折叠行绕过重复字段识别。</summary>
    internal static bool IsToken(byte value) => value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z'
        or >= (byte)'0' and <= (byte)'9' or (byte)'!' or (byte)'#' or (byte)'$' or (byte)'%' or (byte)'&' or (byte)'\''
        or (byte)'*' or (byte)'+' or (byte)'-' or (byte)'.' or (byte)'^' or (byte)'_' or (byte)'`' or (byte)'|' or (byte)'~';
}
