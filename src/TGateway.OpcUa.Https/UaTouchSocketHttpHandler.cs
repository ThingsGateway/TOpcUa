using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Http;
using TouchSocket.Sockets;

using HttpMethod = System.Net.Http.HttpMethod;
using HttpStatusCode = System.Net.HttpStatusCode;
using HttpVersion = System.Net.HttpVersion;

namespace TGateway.OpcUa.Https;

/// <summary>固定UA端点的TouchSocket HTTP/1.1消息管线；全部网络I/O走TouchSocket，不自动重定向、重发或缓存完整响应。</summary>
public sealed class UaTouchSocketHttpHandler : HttpMessageHandler
{
    /// <summary>路径和查询也属于固定入口，不能使用同一处理器发送到其它地址。</summary>
    private readonly Uri _endpoint;

    /// <summary>安装后的选项不可变，借用证书的生命周期由宿主保证。</summary>
    private readonly UaTouchSocketHttpOptions _options;

    /// <summary>固定数量的空闲槽避免动态增长；许可直到响应正文释放才归还。</summary>
    private readonly Channel<int> _available;

    /// <summary>每个槽最多拥有一条连接，失败后先销毁再在下次租用时重建。</summary>
    private readonly UaTouchSocketHttpConnection?[] _connections;

    /// <summary>只保护连接创建与处理器停止，不在锁内执行网络I/O。</summary>
    private readonly object _gate = new();

    /// <summary>取消排队、建连及正文读取，不影响其它处理器。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>保存令牌以便处理器释放取消源后，在途流仍可观察停止状态。</summary>
    internal CancellationToken Stopping { get; }

    /// <summary>停止与新连接创建在同一短锁内串行化。</summary>
    private bool _disposed;

    /// <summary>创建有界原生HTTP连接池，不建立网络连接或修改系统信任。</summary>
    public UaTouchSocketHttpHandler(Uri endpoint, UaTouchSocketHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("A credential-free absolute HTTPS endpoint without a fragment is required.", nameof(endpoint));
        options ??= new();
        if (options.ServiceMapping is not (UaHttpServiceMapping.Message or UaHttpServiceMapping.WebApi)
            || options.ServiceMapping == UaHttpServiceMapping.WebApi && endpoint.Query.Length != 0)
            throw new ArgumentException("The WebApi handler requires a service root without a query.", nameof(options));
        if (options.MaximumConnections <= 0) throw new ArgumentOutOfRangeException(nameof(options), "The HTTPS connection budget must be positive.");
        if (options.ClientCertificate is { HasPrivateKey: false })
            throw new ArgumentException("The TLS client certificate must have a private key.", nameof(options));
        _endpoint = endpoint;
        _options = options;
        Stopping = _shutdown.Token;
        _connections = new UaTouchSocketHttpConnection[options.MaximumConnections];
        _available = Channel.CreateBounded<int>(new BoundedChannelOptions(options.MaximumConnections)
        { FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false });
        for (var slot = 0; slot < _connections.Length; slot++) _available.Writer.TryWrite(slot);
    }

    /// <summary>响应头返回后转移连接租约给正文流；发送或握手失败关闭当前连接，绝不重放可能已执行的UA请求。</summary>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!MatchesTarget(request.RequestUri) || request.Method != HttpMethod.Post || request.Content == null)
            throw new HttpRequestException("The TouchSocket UA handler requires a POST with content to its exact HTTPS endpoint.");
        if (request.Version.Major > 1 && request.VersionPolicy == HttpVersionPolicy.RequestVersionExact)
            throw new HttpRequestException("The TouchSocket UA handler supports HTTP/1.1.");
        if (request.Content.Headers.ContentLength is not { } length || length < 0 || request.Headers.TransferEncodingChunked == true)
            throw new HttpRequestException("The TouchSocket UA handler requires a declared request content length.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
        var slot = await _available.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
        UaTouchSocketHttpConnection? connection = null;
        UaTouchSocketResponseStream? body = null;
        try
        {
            lock (_gate)
            {
                if (_disposed) throw new OperationCanceledException("The TouchSocket HTTPS handler is stopping.", Stopping);
                if (_connections[slot] is { Initialized: true } previous && previous.ClosedToken.IsCancellationRequested)
                {
                    previous.Dispose();
                    _connections[slot] = null;
                }
                connection = _connections[slot] ??= new();
            }
            using var cancellation = linked.Token.Register(static value => ((UaTouchSocketHttpConnection)value!).Dispose(), connection);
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
            linked.Token.ThrowIfCancellationRequested();
            if (!connection.Online) await connection.ConnectAsync(linked.Token).ConfigureAwait(false);
            var outgoing = new HttpRequest { Method = TouchSocket.Http.HttpMethod.Post, URL = request.RequestUri!.PathAndQuery,
                Content = new UaTouchSocketRequestContent(request.Content, connection) };
            foreach (var header in request.Headers) outgoing.Headers.Add(header.Key, string.Join(", ", header.Value));
            foreach (var header in request.Content.Headers) outgoing.Headers.Add(header.Key, string.Join(", ", header.Value));
            var result = await connection.SendOnceAsync(outgoing, linked.Token).ConfigureAwait(false);
            body = new(this, slot, connection, result);
            linked.Token.ThrowIfCancellationRequested();
            var response = new HttpResponseMessage((HttpStatusCode)result.Response.StatusCode)
            { RequestMessage = request, Version = result.Response.ProtocolVersion == "1.0" ? HttpVersion.Version10 : HttpVersion.Version11, Content = new StreamContent(body) };
            foreach (var header in result.Response.Headers)
            {
                if (!connection.ResponseHasFraming && string.Equals(header.Key, HttpHeaders.ContentLength, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var value in header.Value)
                    if (!response.Headers.TryAddWithoutValidation(header.Key, value))
                        response.Content.Headers.TryAddWithoutValidation(header.Key, value);
            }
            return response;
        }
        catch (Exception error)
        {
            if (body != null) body.Dispose();
            else Release(slot, connection, reusable: false);
            linked.Token.ThrowIfCancellationRequested();
            if (error is HttpRequestException or OperationCanceledException) throw;
            throw new HttpRequestException(error is AuthenticationException ? HttpRequestError.SecureConnectionError : HttpRequestError.ConnectionError,
                "The TouchSocket HTTPS request failed without automatic replay.", error);
        }
    }

    /// <summary>路由模式仍限定同一协议、主机、端口和准确基路径，不能通过相似前缀、查询或任意后缀转发UA身份。</summary>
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

    /// <summary>基础验证始终严格；自定义根替换链信任而保留平台主机名错误，附加回调只能进一步收紧。</summary>
    private bool ValidateServerCertificate(object sender, X509Certificate? certificate, X509Chain? platformChain, SslPolicyErrors errors)
        => UaTlsServerValidation.Validate(sender, certificate, platformChain, errors, _options.TrustedRoot,
            _options.CheckCertificateRevocation, _options.ServerCertificateValidation);

    /// <summary>连接完整消费才保留；失败、取消、提前释放及处理器停止都释放真实网络资源并归还唯一槽。</summary>
    internal void Release(int slot, UaTouchSocketHttpConnection? connection, bool reusable)
    {
        var close = false;
        lock (_gate)
        {
            close = !reusable || _disposed || connection?.ClosedToken.IsCancellationRequested == true;
            if (close && ReferenceEquals(_connections[slot], connection)) _connections[slot] = null;
        }
        if (close) connection?.Dispose();
        _available.Writer.TryWrite(slot);
    }

    /// <summary>关闭本池全部连接并取消排队操作；调用方证书和其它HttpClient资源保持各自所有权。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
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
        base.Dispose(disposing);
    }
}
