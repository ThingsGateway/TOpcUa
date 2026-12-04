using System;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Https;

using TouchSocket.Core;
using TouchSocket.Http;
using TouchSocket.Sockets;

namespace TGateway.OpcUa.Tests;

/// <summary>每例独占TouchSocket HTTPS监听与随机端口，观察回调只读取正式连接的TLS身份。</summary>
internal sealed class HttpsTlsHost : PluginBase, IHttpPlugin, IAsyncDisposable
{
    /// <summary>真实TouchSocket宿主使用正式TLS配置与会话实现，测试不修改框架内部状态。</summary>
    private readonly UaHttpsService _service;

    /// <summary>启动前固定该例的HTTP观察及正式UA入口调用。</summary>
    private Func<UaHttpsSessionClient, HttpContext, Task>? _handler;

    /// <summary>实际绑定后的HTTPS地址只取本宿主的监听socket，不预占端口。</summary>
    internal Uri Address { get; private set; } = null!;

    /// <summary>借用本例证书和可选客户端叶验证，清理不释放调用方证书。</summary>
    internal HttpsTlsHost(X509Certificate2 certificate, RemoteCertificateValidationCallback? clientValidation = null)
        => _service = new(certificate, clientValidation);

    /// <summary>在线组用例复用正式动态证书宿主，独立客户端信任由组目录真实消费。</summary>
    internal HttpsTlsHost(UaServerConfiguration configuration, RemoteCertificateValidationCallback? clientValidation = null)
        => _service = new(configuration, clientValidation);

    /// <summary>所有HTTP请求经过正式插件链，再由该例保留的回调验证线上状态。</summary>
    internal void Run(Func<UaHttpsSessionClient, HttpContext, Task> handler) => _handler = handler;

    /// <summary>配置端口零由操作系统分配，本例无需全局服务或共享测试端口。</summary>
    internal async Task StartAsync(CancellationToken token)
    {
        await _service.SetupAsync(_service.CreateConfiguration(new IPHost(IPAddress.Loopback.ToString() + ":0"))
            .ConfigurePlugins(plugins => plugins.Add(this)));
        await _service.StartAsync(token);
        var endpoint = (IPEndPoint)_service.Monitors.Single().Socket.LocalEndPoint!;
        Address = new("https://" + endpoint);
    }

    /// <summary>真实收到请求后才计数或观察证书，不以日志或TLS回调次数代替HTTP到达。</summary>
    public Task OnHttpRequest(IHttpSessionClient client, HttpContextEventArgs e)
        => (_handler ?? throw new InvalidOperationException("The HTTPS test handler is not configured."))((UaHttpsSessionClient)client, e.Context);

    /// <summary>复用正式插件方法，不建立绕过TLS验证的业务入口。</summary>
    internal static Task HandleAsync(UaHttpsEndpoint endpoint, UaHttpsSessionClient session, HttpContext context)
        => endpoint.OnHttpRequest(session, new(context));

    /// <summary>只有实际TLS公共叶才参与指纹断言，空身份明确记录为none。</summary>
    internal static string ClientThumbprint(UaHttpsSessionClient session)
    {
        if (session.TlsClientCertificate.IsEmpty) return "none";
        using var certificate = X509CertificateLoader.LoadCertificate(session.TlsClientCertificate.Span);
        return certificate.Thumbprint;
    }

    /// <summary>显式停止仅处理本例TouchSocket资源，失败保持可观察。</summary>
    internal async Task StopAsync(CancellationToken token)
    {
        var result = await _service.StopAsync(token);
        if (!result.IsSuccess) throw new InvalidOperationException("The HTTPS test service failed to stop: " + result.Message);
    }

    /// <summary>即使启动或正文失败也停止所属服务，借用证书和业务服务器由各自所有者释放。</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await StopAsync(cleanup.Token);
        }
        finally { _service.Dispose(); }
    }
}
