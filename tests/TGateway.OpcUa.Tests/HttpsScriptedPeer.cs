using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>独立BCL TLS对端按测试字节读写HTTP，不使用TouchSocket解析器生成预期分帧。</summary>
internal sealed class HttpsScriptedPeer : IAsyncDisposable
{
    /// <summary>只监听本例系统分配的回环端口。</summary>
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    /// <summary>借用调用方服务器私钥，停止后由调用方释放。</summary>
    private readonly X509Certificate2 _certificate;

    /// <summary>每个已握手连接使用独立脚本，编号来自实际accept。</summary>
    private readonly Func<SslStream, int, CancellationToken, Task> _script;

    /// <summary>释放取消属于本例的accept、TLS及脚本，不访问其它进程。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>只有accept循环添加任务，停止循环后统一排空。</summary>
    private readonly List<Task> _connections = new();

    /// <summary>监听任务覆盖全部实际接收连接。</summary>
    private readonly Task _run;

    /// <summary>真实接收数量用于观察取消排队、重定向及连接重建。</summary>
    private int _accepted;

    /// <summary>测试使用实际绑定地址，不抢占固定端口。</summary>
    internal Uri Endpoint { get; }

    /// <summary>创建时启动本例监听，业务验证不依赖日志或固定等待。</summary>
    internal HttpsScriptedPeer(X509Certificate2 certificate, Func<SslStream, int, CancellationToken, Task> script)
    {
        _certificate = certificate;
        _script = script;
        _listener.Start();
        Endpoint = new("https://" + _listener.LocalEndpoint + "/ua/wire?tenant=raw");
        _run = AcceptAsync();
    }

    /// <summary>连接数只表示真实accept，HTTP业务到达由每例脚本独立记录。</summary>
    internal int Accepted => Volatile.Read(ref _accepted);

    /// <summary>接收循环允许多个连接并行，取消或半截旧响应不能阻塞后继连接。</summary>
    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                _connections.Add(HandleAsync(client, Interlocked.Increment(ref _accepted)));
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    /// <summary>真实TLS握手后才执行脚本；远端主动关闭和本例取消属于预期清理，业务断言异常仍向上传递。</summary>
    private async Task HandleAsync(TcpClient socket, int sequence)
    {
        using (socket)
        await using (var stream = new SslStream(socket.GetStream()))
        {
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _shutdown.Token);
                await _script(stream, sequence, _shutdown.Token);
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
            catch (IOException) { }
        }
    }

    /// <summary>精确消费有界原始头和声明正文，不让文本读取器预取，返回实际线上请求供独立断言。</summary>
    internal static async Task<(string Header, byte[] Body)> ReadRequestAsync(SslStream stream, CancellationToken token)
    {
        const int maximumHeader = 16 * 1024;
        const int maximumBody = 1024 * 1024;
        using var header = new MemoryStream();
        var single = new byte[1];
        var tail = 0;
        while (tail != 4)
        {
            if (header.Length == maximumHeader) throw new InvalidDataException("The scripted HTTP header exceeded its limit.");
            if (await stream.ReadAsync(single, token) == 0) throw new EndOfStreamException();
            header.WriteByte(single[0]);
            tail = single[0] == (tail % 2 == 0 ? '\r' : '\n') ? tail + 1 : single[0] == '\r' ? 1 : 0;
        }
        var text = Encoding.ASCII.GetString(header.GetBuffer(), 0, checked((int)header.Length));
        var length = -1;
        foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(line.AsSpan("Content-Length:".Length).Trim(), CultureInfo.InvariantCulture);
        if (length is < 0 or > maximumBody) throw new InvalidDataException("The scripted HTTP body length is invalid.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, token);
        return (text, body);
    }

    /// <summary>只向本连接写入测试明确指定的ASCII报文，不经过产品HTTP编码器。</summary>
    internal static ValueTask WriteAsync(SslStream stream, string wire, CancellationToken token)
        => stream.WriteAsync(Encoding.ASCII.GetBytes(wire), token);

    /// <summary>取消accept及所有脚本，排空后再释放本例监听与取消源。</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _shutdown.CancelAsync();
            await _run;
            await Task.WhenAll(_connections).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { _listener.Stop(); _shutdown.Dispose(); }
    }
}
