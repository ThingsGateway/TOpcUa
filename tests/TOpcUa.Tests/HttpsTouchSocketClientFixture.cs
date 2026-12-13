using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TLS客户端验证拥有自己的短期根、TouchSocket宿主和业务服务器，不共享端口或修改系统信任。</summary>
internal sealed class HttpsTouchSocketClientFixture : IAsyncDisposable
{
    /// <summary>独立签发本例证书，固定时间证书仅用作签发工具，不参与当前TLS有效期。</summary>
    private readonly CertificateFixture _issuer = new();

    /// <summary>业务值经正式服务读写，验证HTTP成功之外的实际副作用。</summary>
    internal static readonly UaNodeId ValueId = new("TouchSocketClientValue", 1);

    /// <summary>仅本例显式信任的当前短期根。</summary>
    internal X509Certificate2 Root { get; }

    /// <summary>Schannel兼容服务器私钥，宿主停止后才释放。</summary>
    internal X509Certificate2 Certificate { get; }

    /// <summary>原生HTTPS监听器只在本例内使用。</summary>
    internal HttpsTlsHost Host { get; }

    /// <summary>生产服务器拥有地址空间、Session和服务限额。</summary>
    internal UaServer Server { get; }

    /// <summary>HTTP入口只在实际监听地址确定后初始化。</summary>
    private UaHttpsEndpoint? _endpoint;

    /// <summary>记录真实业务请求使用的连接身份，不能以TLS回调次数代替HTTP到达。</summary>
    internal HashSet<string> Connections { get; } = new(StringComparer.Ordinal);

    /// <summary>实际业务请求数通过互斥访问累计。</summary>
    internal int Posts { get; private set; }

    /// <summary>系统分配端口后的完整UA地址。</summary>
    internal Uri Endpoint { get; private set; } = null!;

    /// <summary>创建独占PKI和宿主，正文仍走正式UA插件。</summary>
    internal HttpsTouchSocketClientFixture(string? hostName = "localhost", TimeProvider? timeProvider = null, UaServer? server = null)
    {
        Server = server ?? new("urn:touchsocket:client:server", timeProvider);
        var now = DateTimeOffset.UtcNow;
        Root = CertificateFixture.CreateAuthority(null, "CN=TouchSocket Client Test Root", notBefore: now.AddMinutes(-1), notAfter: now.AddDays(2));
        using var ephemeral = _issuer.CreateApplication("urn:touchsocket:client:server", hostName, issuer: Root,
            notBefore: now.AddMinutes(-1), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        try { Certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { pfx.AsSpan().Clear(); }
        Host = new(Certificate);
        Host.Run(async (session, context) =>
        {
            lock (Connections) { Connections.Add(session.Id); Posts++; }
            await HttpsTlsHost.HandleAsync(_endpoint!, session, context);
        });
        Server.AddressSpace.AddNode(new(ValueId, NodeClass.Variable, new(1, "Value"), new("Value"), UaNodeIds.Int32,
            new(UaVariant.FromInt32(19)), writable: true));
    }

    /// <summary>一次绑定原生端口后安装完整目标，Binary与JSON使用同一个业务运行时。</summary>
    internal async Task StartAsync(UaServiceMessageEncoding encoding, CancellationToken token, UaTextEncodingContext? jsonContext = null,
        UaHttpServiceMapping mapping = UaHttpServiceMapping.Message, bool openApi = false, bool openApiSchemas = false,
        UaSessionlessOptions? sessionless = null, UaHttpsIdentityProvider? identityProvider = null, bool allowAnonymous = true,
        UaWebApiServiceSet serviceSet = UaWebApiServiceSet.AllServices)
    {
        await Host.StartAsync(token);
        Endpoint = new(Host.Address, mapping == UaHttpServiceMapping.WebApi ? "/ua/api" : "/ua/native?tenant=client");
        _endpoint = new(await Server.CreateHttpsTransportAsync(Endpoint.AbsoluteUri,
            new()
            {
                MessageEncoding = encoding,
                JsonContext = jsonContext,
                ServiceMapping = mapping,
                ExposeOpenApiDocument = openApi,
                IncludeOpenApiSchemas = openApiSchemas,
                Sessionless = sessionless,
                AllowAnonymous = allowAnonymous,
                WebApiServiceSet = serviceSet
            }, token), identityProvider);
    }

    /// <summary>客户端直接使用正式原生连接池，所有请求均经过真实 TLS 与 HTTP 管线。</summary>
    internal UaHttpsConnectionPool CreateClient(int maximumConnections = 1, UaHttpServiceMapping mapping = UaHttpServiceMapping.Message,
        IReadOnlyDictionary<string, string>? requestHeaders = null)
        => new(Endpoint,
        new() { TrustedRoot = Root, MaximumConnections = maximumConnections, ServiceMapping = mapping, RequestHeaders = requestHeaders });

    /// <summary>先停止业务准入，再停止实际监听，最后释放借用证书。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await Server.DisposeAsync(); }
        finally
        {
            try { await Host.DisposeAsync(); }
            finally { Certificate.Dispose(); Root.Dispose(); _issuer.Dispose(); }
        }
    }
}
