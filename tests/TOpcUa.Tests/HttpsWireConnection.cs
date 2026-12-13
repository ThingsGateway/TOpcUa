using System;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.Tests;

/// <summary>测试拥有的原始TLS客户端，可只发送HTTP头部或半截正文，以验证宿主不依赖HttpClient替其收尾。</summary>
internal sealed class HttpsWireConnection : IAsyncDisposable
{
    /// <summary>完整OpenAPI组件文档允许超过普通服务小正文，仍以固定字节预算拒绝无界分配。</summary>
    private const int MaximumResponseBodyBytes = 4 * 1024 * 1024;

    /// <summary>只归本连接拥有的真实TCP套接字。</summary>
    private readonly TcpClient _socket = new();

    /// <summary>真实BCL TLS流保留主机名校验，测试仅显式信任固定服务器叶。</summary>
    internal SslStream Stream { get; private set; } = null!;

    /// <summary>每个实例独立完成一次TCP和TLS握手，不借用HTTP连接池。</summary>
    internal async Task ConnectAsync(Uri endpoint, X509Certificate2 server, CancellationToken token, X509Certificate2? client = null)
    {
        await _socket.ConnectAsync(endpoint.Host, endpoint.Port, token);
        Stream = new(_socket.GetStream(), false, (_, supplied, _, errors) => supplied != null
            && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
            && supplied.GetRawCertData().AsSpan().SequenceEqual(server.RawDataMemory.Span));
        await Stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = endpoint.Host,
            ClientCertificates = client == null ? null : new X509CertificateCollection { client }
        }, token);
    }

    /// <summary>请求字节完全由该例提供，允许构造不完整正文和重复或冲突HTTP头。</summary>
    internal ValueTask SendAsync(string bytes, CancellationToken token) => Stream.WriteAsync(Encoding.ASCII.GetBytes(bytes), token);

    /// <summary>逐字节消费有界HTTP头后精确读取声明正文，避免文本读取器预取导致二进制字节丢失。</summary>
    internal async Task<(string Header, byte[] Body)> ReadResponseAsync(CancellationToken token)
    {
        const int maximumHeaderBytes = 16 * 1024;
        using var header = new MemoryStream();
        var single = new byte[1];
        var tail = 0;
        while (tail != 4)
        {
            if (header.Length == maximumHeaderBytes) throw new InvalidDataException("The test HTTP response header is too large.");
            if (await Stream.ReadAsync(single, token) == 0) throw new EndOfStreamException("The HTTPS response ended before its header.");
            header.WriteByte(single[0]);
            tail = single[0] == (tail % 2 == 0 ? '\r' : '\n') ? tail + 1 : single[0] == '\r' ? 1 : 0;
        }
        var text = Encoding.ASCII.GetString(header.GetBuffer(), 0, checked((int)header.Length));
        var length = 0;
        foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(line.AsSpan("Content-Length:".Length), CultureInfo.InvariantCulture);
        if (length is < 0 or > MaximumResponseBodyBytes) throw new InvalidDataException("The test HTTP response body is too large.");
        var body = new byte[length];
        await Stream.ReadExactlyAsync(body, token);
        return (text, body);
    }

    /// <summary>中断尚未发送完的HTTP正文，只关闭本测试客户端，不操作服务器内部状态。</summary>
    public async ValueTask DisposeAsync()
    {
        try { if (Stream != null) await Stream.DisposeAsync(); }
        finally { _socket.Dispose(); }
    }
}
