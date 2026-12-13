using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Http;
using TouchSocket.Sockets;

namespace TOpcUa.Https;

/// <summary>固定 UA 端点的原生 HTTP/1.1 连接池；租约持续到响应正文释放，失败请求不自动重发。</summary>
public class UaHttpsConnectionPool : IDisposable
{
    /// <summary>完整端点限定每个请求可访问的主机、路径和查询。</summary>
    private readonly Uri _endpoint;
    /// <summary>池创建时固定 TLS 与容量配置，证书继续由宿主拥有。</summary>
    private readonly UaHttpsConnectionOptions _options;
    /// <summary>附加请求头在建池时形成快照，防止宿主并发修改在途认证和报文。</summary>
    private readonly Dictionary<string, string>? _requestHeaders;
    /// <summary>未归还正文租约的槽位不能被后继请求取用。</summary>
    private readonly Channel<int> _available;
    /// <summary>每个槽最多拥有一条连接，错误后重新建立该槽的连接。</summary>
    private readonly UaTouchSocketHttpConnection?[] _connections;
    /// <summary>只同步连接目录与停止状态，网络操作始终在锁外执行。</summary>
    private readonly object _gate = new();
    /// <summary>关闭池时取消排队、握手与所有在途正文。</summary>
    private readonly CancellationTokenSource _shutdown = new();
    /// <summary>令牌可在取消源释放后由尚未退出的正文读取观察。</summary>
    internal CancellationToken Stopping { get; }
    /// <summary>停止状态和新连接登记使用同一同步边界。</summary>
    private bool _disposed;

    /// <summary>只配置固定端点与有界容量，首个请求到来时才建立网络连接。</summary>
    public UaHttpsConnectionPool(Uri endpoint, UaHttpsConnectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("A credential-free absolute HTTPS endpoint without a fragment is required.", nameof(endpoint));
        options ??= new();
        if (options.ServiceMapping is not (UaHttpServiceMapping.Message or UaHttpServiceMapping.WebApi)
            || options.ServiceMapping == UaHttpServiceMapping.WebApi && endpoint.Query.Length != 0)
            throw new ArgumentException("The WebApi pool requires a service root without a query.", nameof(options));
        if (options.MaximumConnections <= 0) throw new ArgumentOutOfRangeException(nameof(options), "The HTTPS connection budget must be positive.");
        if (options.ClientCertificate is { HasPrivateKey: false })
            throw new ArgumentException("The TLS client certificate must have a private key.", nameof(options));
        if (options.RequestHeaders is { Count: > 0 } headers)
        {
            _requestHeaders = new(StringComparer.OrdinalIgnoreCase);
            foreach (var header in headers)
            {
                ArgumentException.ThrowIfNullOrEmpty(header.Key);
                ArgumentNullException.ThrowIfNull(header.Value);
                foreach (var character in header.Key)
                    if (character > 127 || !UaHttpHeaders.IsToken((byte)character))
                        throw new ArgumentException("The HTTP header name is invalid.", nameof(options));
                foreach (var character in header.Value)
                    if (character < ' ' && character != '\t' || character == '\u007f' || character > '\u00ff')
                        throw new ArgumentException("The HTTP header value is invalid.", nameof(options));
                if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals(UaHttpsServerTransport.SecurityPolicyHeader, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("The HTTP framing and UA content headers are owned by the connection pool.", nameof(options));
                _requestHeaders.Add(header.Key, header.Value);
            }
        }
        _endpoint = endpoint;
        _options = options;
        Stopping = _shutdown.Token;
        _connections = new UaTouchSocketHttpConnection[options.MaximumConnections];
        _available = Channel.CreateBounded<int>(new BoundedChannelOptions(options.MaximumConnections)
        { FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false });
        for (var slot = 0; slot < _connections.Length; slot++) _available.Writer.TryWrite(slot);
    }

    /// <summary>借用已编码正文发送一次 POST；调用方须释放 Body，且在释放前才能访问响应头。</summary>
    /// <remarks>正文内存在发送完成前必须保持有效；返回的正文流独占连接，读到末尾再释放才允许连接复用。排队及建连链接停止令牌，已连接的空闲槽位由停池集中关闭。</remarks>
    public virtual async ValueTask<(HttpResponse Response, Stream Body)> SendAsync(Uri target, ReadOnlyMemory<byte> body,
        string contentType, string? securityPolicy = null, CancellationToken cancellationToken = default)
    {
        if (!MatchesTarget(target)) throw new ArgumentException("The request must use the pool's exact HTTPS endpoint.", nameof(target));
        ArgumentException.ThrowIfNullOrEmpty(contentType);
        if (contentType.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0
            || securityPolicy != null && securityPolicy.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
            throw new ArgumentException("HTTP content headers cannot contain line breaks or null characters.");
        cancellationToken.ThrowIfCancellationRequested();
        Stopping.ThrowIfCancellationRequested();
        CancellationTokenSource? linked = null;
        var slot = -1;
        UaTouchSocketHttpConnection? connection = null;
        UaTouchSocketResponseStream? stream = null;
        try
        {
            if (!_available.Reader.TryRead(out slot))
            {
                slot = -1;
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
                slot = await _available.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
            }
            lock (_gate)
            {
                if (_disposed) throw new OperationCanceledException("The HTTPS connection pool is stopping.", Stopping);
                if (_connections[slot] is { Initialized: true } previous && previous.ClosedToken.IsCancellationRequested)
                {
                    previous.Dispose();
                    _connections[slot] = null;
                }
                connection = _connections[slot] ??= new();
            }
            if (!connection.Online) linked ??= CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
            var token = linked?.Token ?? cancellationToken;
            using var cancellation = token.Register(static value => ((UaTouchSocketHttpConnection)value!).Dispose(), connection);
            if (!connection.Initialized)
            {
                await connection.SetupAsync(new TouchSocketConfig().SetRemoteIPHost(new IPHost(_endpoint.GetLeftPart(UriPartial.Authority)))
                    .SetClientSslOption(ssl =>
                    {
                        ssl.TargetHost = _endpoint.IdnHost;
                        ssl.CheckCertificateRevocation = _options.CheckCertificateRevocation;
                        ssl.CertificateValidationCallback = ValidateServerCertificate;
                        if (_options.ClientCertificate is { } identity) ssl.ClientCertificates.Add(identity);
                    })).ConfigureAwait(false);
                connection.Initialized = true;
            }
            token.ThrowIfCancellationRequested();
            if (!connection.Online) await connection.ConnectAsync(token).ConfigureAwait(false);
            var request = new HttpRequest
            {
                Method = HttpMethod.Post,
                URL = target.PathAndQuery,
                Content = new UaTouchSocketRequestContent(body, contentType, connection)
            };
            request.Headers.Add(HttpHeaders.Accept, contentType);
            if (_requestHeaders != null)
                foreach (var header in _requestHeaders) request.Headers.Add(header.Key, header.Value);
            if (securityPolicy != null) request.Headers.Add(UaHttpsServerTransport.SecurityPolicyHeader, securityPolicy);
            var result = await connection.SendOnceAsync(request, token).ConfigureAwait(false);
            stream = new(this, slot, connection, result);
            cancellationToken.ThrowIfCancellationRequested();
            Stopping.ThrowIfCancellationRequested();
            if (!connection.ResponseHasFraming) result.Response.Headers.Remove(HttpHeaders.ContentLength);
            return (result.Response, stream);
        }
        catch (Exception error)
        {
            if (stream != null) stream.Dispose();
            else if (slot >= 0) Release(slot, connection, reusable: false);
            cancellationToken.ThrowIfCancellationRequested();
            Stopping.ThrowIfCancellationRequested();
            if (error is IOException or AuthenticationException or OperationCanceledException) throw;
            throw new IOException("The TouchSocket HTTPS request failed without automatic replay.", error);
        }
        finally { linked?.Dispose(); }
    }

    /// <summary>WebApi 只允许同一原点及准确服务根下的标准路由，普通消息要求完整端点一致。</summary>
    private bool MatchesTarget(Uri? target)
    {
        if (target == null || !target.IsAbsoluteUri) return false;
        if (_options.ServiceMapping == UaHttpServiceMapping.Message) return target == _endpoint;
        if (target.Scheme != _endpoint.Scheme || target.IdnHost != _endpoint.IdnHost || target.Port != _endpoint.Port
            || target.Query.Length != 0 || target.Fragment.Length != 0 || target.UserInfo.Length != 0) return false;
        var root = _endpoint.AbsolutePath.TrimEnd('/');
        return target.AbsolutePath.StartsWith(root + "/", StringComparison.Ordinal)
            && UaWebApiCatalog.TryGetRoute(target.AbsolutePath[root.Length..], out _);
    }

    /// <summary>基础链、用途及主机名检查通过后才运行宿主的附加信任限制。</summary>
    private bool ValidateServerCertificate(object sender, X509Certificate? certificate, X509Chain? platformChain, SslPolicyErrors errors)
        => UaTlsServerValidation.Validate(sender, certificate, platformChain, errors, _options.TrustedRoot,
            _options.CheckCertificateRevocation, _options.ServerCertificateValidation);

    /// <summary>完整消费才允许复用；错误、停止及提前释放先销毁连接，再恢复池容量。</summary>
    internal void Release(int slot, UaTouchSocketHttpConnection? connection, bool reusable)
    {
        bool close;
        lock (_gate)
        {
            close = !reusable || _disposed || connection?.ClosedToken.IsCancellationRequested == true;
            if (close && ReferenceEquals(_connections[slot], connection)) _connections[slot] = null;
        }
        if (close) connection?.Dispose();
        _available.Writer.TryWrite(slot);
    }

    /// <summary>关闭本池的所有连接和等待者，借用证书及其他连接池仍由各自宿主拥有。</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>派生池可在同一生命周期边界释放自己的网络资源。</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;
        UaTouchSocketHttpConnection?[] connections;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            connections = (UaTouchSocketHttpConnection?[])_connections.Clone();
            Array.Clear(_connections);
        }
        try { _shutdown.Cancel(); }
        finally
        {
            _available.Writer.TryComplete();
            foreach (var connection in connections) connection?.Dispose();
            _shutdown.Dispose();
        }
    }
}
