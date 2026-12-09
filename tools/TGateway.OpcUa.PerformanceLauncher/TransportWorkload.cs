using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.TransportBenchmarks;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>当前驱动的客户端与服务器在同一进程通过真实回环 TCP 通信，复用原网络负载和校验。</summary>
internal sealed class TransportWorkload(string workload, int batch, int securityChoice, string directory) : ProfileWorkload
{
    /// <summary>一组完整准备创建一个服务器，切换场景时关闭其端口和后台资源。</summary>
    private CandidateServer? _server;

    /// <summary>当前场景只拥有一个客户端；并发请求由原负载自身创建。</summary>
    private CandidateClient? _client;

    /// <summary>菜单按 None、各 RSA 策略的 Sign 和 SignAndEncrypt 顺序选择保护参数。</summary>
    internal static readonly string[] SecurityNames =
    {
        nameof(MessageSecurityMode.None),
        $"{nameof(UaSecurityPolicies.Basic256Sha256)} / {nameof(MessageSecurityMode.Sign)}",
        $"{nameof(UaSecurityPolicies.Basic256Sha256)} / {nameof(MessageSecurityMode.SignAndEncrypt)}",
        $"{nameof(UaSecurityPolicies.Aes128_Sha256_RsaOaep)} / {nameof(MessageSecurityMode.Sign)}",
        $"{nameof(UaSecurityPolicies.Aes128_Sha256_RsaOaep)} / {nameof(MessageSecurityMode.SignAndEncrypt)}",
        $"{nameof(UaSecurityPolicies.Aes256_Sha256_RsaPss)} / {nameof(MessageSecurityMode.Sign)}",
        $"{nameof(UaSecurityPolicies.Aes256_Sha256_RsaPss)} / {nameof(MessageSecurityMode.SignAndEncrypt)}"
    };

    /// <summary>准备独占证书、回环端口及真实会话；当前进程中无需控制子进程。</summary>
    internal override async ValueTask PrepareAsync(CancellationToken cancellationToken)
    {
        if (securityChoice < 1 || securityChoice > SecurityNames.Length) throw new ArgumentOutOfRangeException(nameof(securityChoice));
        var security = TransportSecurity.None;
        if (securityChoice > 1)
        {
            var pki = Path.Combine(directory, "pki");
            TransportCertificates.Create(pki);
            var policy = securityChoice switch
            {
                2 or 3 => nameof(UaSecurityPolicies.Basic256Sha256),
                4 or 5 => nameof(UaSecurityPolicies.Aes128_Sha256_RsaOaep),
                _ => nameof(UaSecurityPolicies.Aes256_Sha256_RsaPss)
            };
            security = new TransportSecurity(policy, securityChoice % 2 == 0 ? nameof(MessageSecurityMode.Sign) : nameof(MessageSecurityMode.SignAndEncrypt), pki);
        }
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var endpoint = $"opc.tcp://localhost:{port}";
        _server = await CandidateServer.StartAsync(endpoint, workload, security, cancellationToken).ConfigureAwait(false);
        _client = new CandidateClient(workload, batch, security);
        await _client.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>逐次执行原业务请求和完整结果断言，通信双方的线程分配都属于这个 PID。</summary>
    internal override async ValueTask ExecuteAsync(int count, CancellationToken cancellationToken)
    {
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _client!.InvokeAsync((int)(CompletedOperations % int.MaxValue), cancellationToken).ConfigureAwait(false);
            CompletedOperations++;
        }
    }

    /// <summary>即使客户端释放失败也关闭服务器，避免下一个场景遗留连接和端口。</summary>
    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (_client != null) await _client.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_server != null) await _server.DisposeAsync().ConfigureAwait(false);
        }
    }
}
