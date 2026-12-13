using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>以独立SslStream对端验证真实HTTPS载荷及TLS拒绝，不修改机器证书绑定或全局信任。</summary>
public sealed class HttpsBinaryTlsTests
{
    /// <summary>真实连接返回的业务值用于证明HttpClient已经处理TLS和HTTP分块。</summary>
    private const int ExpectedValue = 314;

    /// <summary>真实TLS端点保留原路径与查询，明确区分HTTP分块和UA Binary正文。</summary>
    [TestCase(false, false, TestName = "HttpsTls_DeclaredLengthNonePolicy")]
    [TestCase(true, false, TestName = "HttpsTls_ChunkedNonePolicy")]
    [TestCase(false, true, TestName = "HttpsTls_DeclaredLengthExplicitPolicy")]
    [TestCase(true, true, TestName = "HttpsTls_ChunkedExplicitPolicy")]
    public async Task RealTlsPostPreservesTheOriginalPathAndBinaryService(bool chunked, bool explicitPolicy)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new CertificateFixture();
        using var certificate = CreateTlsCertificate(fixture);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/ua/binary?tenant=tls");
        var policy = explicitPolicy ? UaSecurityPolicies.Basic256Sha256 : UaSecurityPolicies.None;
        var peer = ServeAsync(listener, certificate, endpoint.PathAndQuery, policy, chunked, budget.Token);
        var validations = 0;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new()
            {
                RemoteCertificateValidationCallback = (_, supplied, _, errors) =>
            {
                Interlocked.Increment(ref validations);
                return supplied != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
                    && supplied.GetRawCertData().AsSpan().SequenceEqual(certificate.RawDataMemory.Span);
            }
            }
        };
        using var http = new HttpsTestClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        await using var transport = new UaHttpsTransport(endpoint, http, new() { SecurityPolicyUri = policy });
        try
        {
            var response = await transport.ReadAsync(HttpsBinaryTransportTests.NewRequest(), budget.Token);
            Assert.That(HttpsBinaryTransportTests.Value(response), Is.EqualTo(ExpectedValue));
            await peer.WaitAsync(budget.Token);
            Assert.That(validations, Is.EqualTo(1));
        }
        finally
        {
            await budget.CancelAsync();
            listener.Stop();
            try { await peer; } catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
        }
    }

    /// <summary>真实TLS拒绝发生在任何HTTP业务字节之前，传输准确返回安全错误。</summary>
    [Test]
    public async Task RealTlsCertificateRejectionDoesNotSendAnyServiceBody()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new CertificateFixture();
        using var certificate = CreateTlsCertificate(fixture);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/ua/binary");
        var peer = ObserveRejectedHandshakeAsync(listener, certificate, budget.Token);
        var validations = 0;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => { Interlocked.Increment(ref validations); return false; } }
        };
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(endpoint, http);
        try
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await transport.ReadAsync(HttpsBinaryTransportTests.NewRequest(), budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
            Assert.That(await peer.WaitAsync(budget.Token), Is.Zero);
            Assert.That(validations, Is.EqualTo(1));
        }
        finally
        {
            await budget.CancelAsync();
            listener.Stop();
            try { await peer; } catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
        }
    }

    /// <summary>逐字节读取HTTP头避免StreamReader预读UA正文；对端本身也使用有限预算。</summary>
    private static async Task ServeAsync(TcpListener listener, X509Certificate2 certificate, string path, string policy, bool chunked, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        using var tls = new SslStream(connection.GetStream(), false);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, token);
        var headers = new List<byte>();
        var single = new byte[1];
        while (headers.Count < 16384)
        {
            await tls.ReadExactlyAsync(single, token);
            headers.Add(single[0]);
            if (headers.Count >= 4 && headers[^4] == '\r' && headers[^3] == '\n' && headers[^2] == '\r' && headers[^1] == '\n') break;
        }
        var lines = Encoding.ASCII.GetString(headers.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines[0], Is.EqualTo($"POST {path} HTTP/1.1"));
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines[1..])
        {
            var separator = line.IndexOf(':');
            fields.Add(line[..separator], line[(separator + 1)..].Trim());
        }
        Assert.That(fields["Content-Type"], Is.EqualTo("application/octet-stream"));
        Assert.That(fields["Accept"], Is.EqualTo("application/octet-stream"));
        if (policy == UaSecurityPolicies.None) Assert.That(fields.ContainsKey("OPCUA-SecurityPolicy"), Is.False);
        else Assert.That(fields["OPCUA-SecurityPolicy"], Is.EqualTo(policy));
        var length = int.Parse(fields["Content-Length"], CultureInfo.InvariantCulture);
        Assert.That(length, Is.InRange(1, 4096));
        var body = new byte[length];
        await tls.ReadExactlyAsync(body, token);
        var request = HttpsBinaryTransportTests.DecodeRequest(body);
        var reply = HttpsBinaryTransportTests.EncodeResponse(request.RequestHeader.RequestHandle, ExpectedValue);
        var framing = chunked ? "Transfer-Encoding: chunked\r\n" : $"Content-Length: {reply.Length.ToString(CultureInfo.InvariantCulture)}\r\n";
        await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: Application/Octet-Stream\r\n" + framing + "Connection: close\r\n\r\n"), token);
        if (chunked)
        {
            var half = reply.Length / 2;
            await WriteChunkAsync(tls, reply.AsMemory(0, half), token);
            await WriteChunkAsync(tls, reply.AsMemory(half), token);
            await tls.WriteAsync("0\r\n\r\n"u8.ToArray(), token);
        }
        else await tls.WriteAsync(reply, token);
        await tls.FlushAsync(token);
    }

    /// <summary>HTTP分块长度用十六进制文本，数据本身不包含UA TCP分块头。</summary>
    private static async Task WriteChunkAsync(SslStream tls, ReadOnlyMemory<byte> chunk, CancellationToken token)
    {
        await tls.WriteAsync(Encoding.ASCII.GetBytes(chunk.Length.ToString("X", CultureInfo.InvariantCulture) + "\r\n"), token);
        await tls.WriteAsync(chunk, token);
        await tls.WriteAsync("\r\n"u8.ToArray(), token);
    }

    /// <summary>客户端拒绝证书时服务器可能在握手或首读观察关闭，两条路径都必须没有HTTP字节。</summary>
    private static async Task<int> ObserveRejectedHandshakeAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        using var tls = new SslStream(connection.GetStream(), false);
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, token);
            return await tls.ReadAsync(new byte[1], token);
        }
        catch (AuthenticationException) { return 0; }
        catch (IOException) { return 0; }
    }

    /// <summary>Schannel不接受纯临时句柄；导入证书拥有自动清理的默认密钥容器，不安装证书或持久保留密钥。</summary>
    private static X509Certificate2 CreateTlsCertificate(CertificateFixture fixture)
    {
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = fixture.CreateApplication(selfSigned: true, notBefore: now.AddMinutes(-1), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { pfx.AsSpan().Clear(); }
    }
}
