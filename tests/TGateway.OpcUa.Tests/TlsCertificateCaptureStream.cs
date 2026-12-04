using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>旁录真实TLS客户端收到的记录，直接读取TLS1.2明文证书消息以排除系统链缓存补全造成的假通过。</summary>
internal sealed class TlsCertificateCaptureStream : Stream
{
    /// <summary>TLS记录头由内容类型、协议版本和双字节长度组成。</summary>
    private const int RecordHeaderLength = 5;
    /// <summary>TLS记录头中的正文长度起始位置。</summary>
    private const int RecordLengthOffset = 3;
    /// <summary>TLS握手消息头由消息类型和三字节长度组成。</summary>
    private const int HandshakeHeaderLength = 4;
    /// <summary>TLS证书列表及单个DER证书均使用三字节长度。</summary>
    private const int CertificateLengthSize = 3;
    /// <summary>TLS握手记录的标准内容类型。</summary>
    private const byte HandshakeRecordType = 22;
    /// <summary>TLS1.2更换加密状态后不再解析明文握手消息。</summary>
    private const byte ChangeCipherSpecRecordType = 20;
    /// <summary>TLS1.2服务器证书握手消息的标准类型。</summary>
    private const byte CertificateHandshakeType = 11;
    /// <summary>只旁录本例短握手，异常对端不能造成无界测试内存。</summary>
    private const int MaximumCaptureBytes = 1024 * 1024;
    /// <summary>实际TCP流由包装器拥有，释放时与旁录缓冲一并归还。</summary>
    private readonly Stream _source;
    /// <summary>仅保存对端输入，客户端发送由实际SslStream原样写入TCP。</summary>
    private readonly MemoryStream _received = new();

    /// <summary>接管已连接的测试TCP流，不添加证书、信任或TLS协商逻辑。</summary>
    internal TlsCertificateCaptureStream(Stream source) => _source = source;

    /// <summary>保留实际网络流的可读状态。</summary>
    public override bool CanRead => _source.CanRead;
    /// <summary>网络旁录不支持定位。</summary>
    public override bool CanSeek => false;
    /// <summary>保留实际网络流的可写状态。</summary>
    public override bool CanWrite => _source.CanWrite;
    /// <summary>网络旁录没有可查询的文件长度。</summary>
    public override long Length => throw new NotSupportedException();
    /// <summary>网络旁录没有文件位置。</summary>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>同步读取仍从实际网络取得正文，只附加有界旁录。</summary>
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        Capture(buffer.AsSpan(offset, read));
        return read;
    }

    /// <summary>实际异步TLS读取得到相同字节，旁录发生在交回SslStream之前。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Capture(buffer.Span[..read]);
        return read;
    }

    /// <summary>同步TLS发送直接交给网络流，不生成或重写任何协议消息。</summary>
    public override void Write(byte[] buffer, int offset, int count) => _source.Write(buffer, offset, count);
    /// <summary>异步TLS发送保留实际流的取消及所有权合同。</summary>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => _source.WriteAsync(buffer, cancellationToken);
    /// <summary>同步刷新交给实际网络流。</summary>
    public override void Flush() => _source.Flush();
    /// <summary>异步刷新交给实际网络流。</summary>
    public override Task FlushAsync(CancellationToken cancellationToken) => _source.FlushAsync(cancellationToken);
    /// <summary>网络输入不能按文件位置重读。</summary>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <summary>网络输入不能调整文件长度。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>限制单次握手的累计旁录量，原样保留可能跨记录或跨读取边界的字节。</summary>
    private void Capture(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumCaptureBytes - _received.Length)
            throw new InvalidDataException("The TLS certificate capture exceeded its byte limit.");
        _received.Write(bytes);
    }

    /// <summary>重组加密切换之前的握手分片，只返回线上Certificate消息中的DER，不执行系统建链。</summary>
    internal byte[][] ReadCertificates()
    {
        var records = _received.GetBuffer().AsSpan(0, checked((int)_received.Length));
        using var handshake = new MemoryStream();
        while (!records.IsEmpty)
        {
            if (records.Length < RecordHeaderLength) throw new InvalidDataException("The TLS record header is incomplete.");
            var type = records[0];
            var length = BinaryPrimitives.ReadUInt16BigEndian(records.Slice(RecordLengthOffset));
            records = records[RecordHeaderLength..];
            if (type == ChangeCipherSpecRecordType) break;
            if (records.Length < length) throw new InvalidDataException("The TLS record body is incomplete.");
            if (type == HandshakeRecordType) handshake.Write(records[..length]);
            records = records[length..];
        }
        var messages = handshake.GetBuffer().AsSpan(0, checked((int)handshake.Length));
        while (!messages.IsEmpty)
        {
            if (messages.Length < HandshakeHeaderLength) throw new InvalidDataException("The TLS handshake header is incomplete.");
            var type = messages[0];
            var length = ReadLength(messages[1..]);
            messages = messages[HandshakeHeaderLength..];
            if (messages.Length < length) throw new InvalidDataException("The TLS handshake body is incomplete.");
            if (type == CertificateHandshakeType) return ReadCertificateList(messages[..length]);
            messages = messages[length..];
        }
        throw new InvalidDataException("The TLS handshake did not send a certificate message.");
    }

    /// <summary>证书列表及每个DER都须完整落在其声明范围内，不从后继握手消息补齐。</summary>
    private static byte[][] ReadCertificateList(ReadOnlySpan<byte> body)
    {
        if (body.Length < CertificateLengthSize || ReadLength(body) != body.Length - CertificateLengthSize)
            throw new InvalidDataException("The TLS certificate list length is invalid.");
        body = body[CertificateLengthSize..];
        var certificates = new List<byte[]>();
        while (!body.IsEmpty)
        {
            var length = ReadLength(body);
            body = body[CertificateLengthSize..];
            if (length == 0 || body.Length < length) throw new InvalidDataException("The TLS certificate length is invalid.");
            certificates.Add(body[..length].ToArray());
            body = body[length..];
        }
        return certificates.ToArray();
    }

    /// <summary>解析TLS标准无符号三字节长度，截断时明确拒绝。</summary>
    private static int ReadLength(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < CertificateLengthSize) throw new InvalidDataException("The TLS length field is incomplete.");
        return bytes[0] << 16 | bytes[1] << 8 | bytes[2];
    }

    /// <summary>测试连接结束后归还原网络流及旁录缓冲，不保留跨例状态。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _source.Dispose(); _received.Dispose(); }
        base.Dispose(disposing);
    }
}
