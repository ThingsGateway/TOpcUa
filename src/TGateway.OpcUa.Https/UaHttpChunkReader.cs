using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Https;

/// <summary>在TouchSocket实际管线上严格消费HTTP分块正文，验证每个CRLF及完整尾部，不缓存整条UA消息。</summary>
internal sealed class UaHttpChunkReader(PipeReader reader)
{
    /// <summary>分块大小行及扩展的独立预算，不让缺少CRLF的头部无限累积。</summary>
    private const int MaximumChunkLineBytes = 1024;

    /// <summary>当前块剩余字节，正文总预算由共同UA传输入口执行。</summary>
    private long _remaining;

    /// <summary>普通块正文结束后必须先消费准确CRLF，才允许读取下一个大小。</summary>
    private bool _needDelimiter;

    /// <summary>最后零块及全部尾字段完整消费后才发布EOF。</summary>
    private bool _completed;

    /// <summary>仅在完整零块及尾部结束后返回零，空目标缓冲不改变协议状态。</summary>
    internal async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
    {
        if (destination.IsEmpty) return 0;
        while (!_completed)
        {
            if (_remaining != 0)
            {
                var result = await reader.ReadAsync(token).ConfigureAwait(false);
                var buffer = result.Buffer;
                if (buffer.IsEmpty)
                {
                    reader.AdvanceTo(buffer.Start, buffer.End);
                    if (result.IsCanceled) throw new OperationCanceledException(token);
                    if (result.IsCompleted) throw new EndOfStreamException("The HTTPS chunk body ended before its declared size.");
                    continue;
                }
                var count = (int)Math.Min(Math.Min(_remaining, destination.Length), buffer.Length);
                buffer.Slice(0, count).CopyTo(destination.Span);
                reader.AdvanceTo(buffer.GetPosition(count));
                _remaining -= count;
                if (_remaining == 0) _needDelimiter = true;
                return count;
            }
            if (_needDelimiter)
            {
                if (await ReadLineAsync(2, token).ConfigureAwait(false) != string.Empty)
                    throw new InvalidDataException("The HTTPS chunk body has an invalid CRLF delimiter.");
                _needDelimiter = false;
            }
            var line = await ReadLineAsync(MaximumChunkLineBytes, token).ConfigureAwait(false);
            var separator = line.IndexOf(';');
            var digits = separator < 0 ? line.AsSpan() : line.AsSpan(0, separator);
            if (digits.IsEmpty || digits.Length > 16 || !long.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _remaining)
                || _remaining < 0)
                throw new InvalidDataException("The HTTPS chunk size is invalid or exceeds its size budget.");
            foreach (var character in digits)
                if (!char.IsAsciiHexDigit(character)) throw new InvalidDataException("The HTTPS chunk size contains an invalid digit.");
            if (_remaining == 0)
            {
                await ReadTrailersAsync(token).ConfigureAwait(false);
                _completed = true;
            }
        }
        return 0;
    }

    /// <summary>分块元数据只物化有界ASCII行；不推进未完整行，所有AdvanceTo与实际消费一致。</summary>
    private async ValueTask<string> ReadLineAsync(int maximumBytes, CancellationToken token)
    {
        while (true)
        {
            var result = await reader.ReadAsync(token).ConfigureAwait(false);
            var buffer = result.Buffer;
            if (TryLine(buffer, maximumBytes, out var line, out var bytes))
            {
                reader.AdvanceTo(buffer.GetPosition(bytes));
                return line;
            }
            reader.AdvanceTo(buffer.Start, buffer.End);
            if (buffer.Length >= maximumBytes) throw new InvalidDataException("The HTTPS chunk metadata exceeds its byte budget.");
            if (result.IsCanceled) throw new OperationCanceledException(token);
            if (result.IsCompleted) throw new EndOfStreamException("The HTTPS chunk metadata ended before CRLF.");
        }
    }

    /// <summary>有界元数据跨管线分段时复制到小栈缓冲，禁止控制字节及非ASCII分帧文字。</summary>
    private static bool TryLine(ReadOnlySequence<byte> buffer, int maximumBytes, out string line, out long bytes)
    {
        var sequence = new SequenceReader<byte>(buffer.Slice(0, Math.Min(buffer.Length, maximumBytes)));
        if (!sequence.TryReadTo(out ReadOnlySequence<byte> content, "\r\n"u8, advancePastDelimiter: true))
        { line = string.Empty; bytes = 0; return false; }
        Span<byte> scratch = stackalloc byte[MaximumChunkLineBytes];
        if (content.Length > scratch.Length) throw new InvalidDataException("The HTTPS chunk metadata exceeds its line budget.");
        var text = scratch[..checked((int)content.Length)];
        content.CopyTo(text);
        foreach (var value in text)
            if (value < (byte)' ' && value != (byte)'\t' || value >= 127)
                throw new InvalidDataException("The HTTPS chunk metadata contains an invalid character.");
        line = Encoding.ASCII.GetString(text);
        bytes = sequence.Consumed;
        return true;
    }

    /// <summary>有限尾字段只提供传输元数据，不能覆盖已经验证的身份、目标、分帧或媒体；空行完整结束正文。</summary>
    private async Task ReadTrailersAsync(CancellationToken token)
    {
        var total = 0;
        var fields = 0;
        while (true)
        {
            var line = await ReadLineAsync(MaximumChunkLineBytes, token).ConfigureAwait(false);
            total += line.Length + 2;
            if (total > UaHttpHeaders.MaximumBytes) throw new InvalidDataException("The HTTPS chunk trailers exceed their byte budget.");
            if (line.Length == 0) return;
            if (++fields > 100) throw new InvalidDataException("The HTTPS chunk trailers exceed their field budget.");
            var colon = line.IndexOf(':');
            if (colon <= 0) throw new InvalidDataException("The HTTPS chunk trailer field is invalid.");
            var name = line.AsSpan(0, colon);
            foreach (var value in name)
                if (!UaHttpHeaders.IsToken((byte)value)) throw new InvalidDataException("The HTTPS chunk trailer name is invalid.");
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                || name.Equals("OPCUA-SecurityPolicy", StringComparison.OrdinalIgnoreCase) || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The HTTPS chunk trailer cannot override a protected header.");
        }
    }
}
