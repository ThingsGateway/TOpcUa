using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.Tests;

/// <summary>测试响应流把内容和对端消息绑定为一个释放单元。</summary>
internal sealed class HttpsTestResponseStream(HttpResponseMessage response, Stream stream) : Stream
{
    /// <summary>继承对端正文的读取能力。</summary>
    public override bool CanRead => stream.CanRead;
    /// <summary>测试正文按顺序消费。</summary>
    public override bool CanSeek => false;
    /// <summary>响应不接受写入。</summary>
    public override bool CanWrite => false;
    /// <summary>长度由对端头提供。</summary>
    public override long Length => throw new NotSupportedException();
    /// <summary>不暴露随机定位。</summary>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    /// <summary>保持测试流原有取消和错误行为。</summary>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => stream.ReadAsync(buffer, cancellationToken);
    /// <summary>同步读取保持同一对端。</summary>
    public override int Read(byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);
    /// <summary>释放消息会同时释放内容及其底层流。</summary>
    protected override void Dispose(bool disposing) { if (disposing) response.Dispose(); base.Dispose(disposing); }
    /// <summary>只读流没有待提交输出。</summary>
    public override void Flush() { }
    /// <summary>不支持定位。</summary>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <summary>不支持改变正文。</summary>
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <summary>不支持写入。</summary>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
