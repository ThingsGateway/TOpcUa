using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Https;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TouchSocket和独立TLS连接证明应用叶来自握手，两个受信客户端也不能交换Session令牌。</summary>
public sealed class HttpsApplicationTlsTests
{
    /// <summary>允许无证书发现，同时要求受保护业务具有精确原叶；每次请求使用新TLS连接仍保持同一逻辑会话。</summary>
    [TestCase(MessageSecurityMode.Sign, false)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, false)]
    [TestCase(MessageSecurityMode.Sign, true)]
    [TestCase(MessageSecurityMode.SignAndEncrypt, true)]
    public async Task MutualTlsBindsSessionsAcrossRealConnectionsAndRejectsTokenTheft(MessageSecurityMode mode, bool nativeClient)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var pki = new CertificateFixture();
        using var serverCertificate = CreateCertificate(pki, SecurityHandshakeFixture.ServerUri, "localhost");
        using var clientCertificate = CreateCertificate(pki, SecurityHandshakeFixture.ClientUri);
        using var otherCertificate = CreateCertificate(pki, SecurityHandshakeFixture.ClientUri);
        var serverTrust = new UaCertificateValidator(new() { TrustedCertificates = new[] { clientCertificate, otherCertificate }, CheckRevocation = false });
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri)
        {
            Security = new() { ApplicationCertificate = serverCertificate, CertificateValidator = serverTrust, SecurityMode = mode },
            UserNameValidator = (name, password) => name == "tls-operator" && password.SequenceEqual("tls-password"u8)
        };
        var valueId = new UaNodeId("MutualTlsValue", 1);
        server.AddressSpace.AddNode(new(valueId, NodeClass.Variable, new(1, "Value"), new("Value"), UaNodeIds.Int32,
            new(UaVariant.FromInt32(73)), writable: true));
        var connections = new HashSet<string>(StringComparer.Ordinal);
        var leaves = new HashSet<string>(StringComparer.Ordinal);
        UaHttpsEndpoint? endpoint = null;
        await using var app = new HttpsTlsHost(serverCertificate, (_, certificate, _, _) =>
        {
            if (certificate == null) return true;
            var raw = certificate.GetRawCertData();
            return raw.AsSpan().SequenceEqual(clientCertificate.RawDataMemory.Span) || raw.AsSpan().SequenceEqual(otherCertificate.RawDataMemory.Span);
        });
        app.Run(async (session, context) =>
        {
            lock (connections)
            {
                connections.Add(session.Id);
                leaves.Add(HttpsTlsHost.ClientThumbprint(session));
            }
            await HttpsTlsHost.HandleAsync(endpoint!, session, context);
        });
        await app.StartAsync(budget.Token);
        try
        {
            var uri = new Uri(app.Address, "/ua/mutual");
            endpoint = new(await server.CreateHttpsTransportAsync(uri.AbsoluteUri, new() { RequireClientCertificate = true }, budget.Token));
            using var missingHttp = new HttpsTestClient(Handler(uri, nativeClient, serverCertificate));
            await using var missing = new UaHttpsTransport(uri, missingHttp, new() { SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 });
            var discovered = (await missing.GetEndpointsAsync(new(), budget.Token)).Endpoints!.Single();
            Assert.That(discovered.SecurityMode, Is.EqualTo(mode));
            var denied = await Assert.ThrowsAsync<UaException>(async () => await missing.CreateSessionAsync(new(), budget.Token));
            Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateInvalid));
            using var http = new HttpsTestClient(Handler(uri, nativeClient, serverCertificate, clientCertificate)) { Timeout = Timeout.InfiniteTimeSpan };
            await using var client = new UaHttpsClient(uri, http, new()
            {
                ApplicationUri = SecurityHandshakeFixture.ClientUri,
                Security = new()
                {
                    ApplicationCertificate = clientCertificate,
                    ServerCertificate = serverCertificate.RawDataMemory,
                    SecurityMode = mode,
                    ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                    CertificateValidator = new(new() { TrustedCertificates = new[] { serverCertificate }, CheckRevocation = false })
                },
                UserIdentity = new() { UserName = "tls-operator", PasswordUtf8 = "tls-password"u8.ToArray() }
            });
            await client.OpenSessionAsync(budget.Token);
            var read = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = valueId, AttributeId = UaAttributeIds.Value } } };
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(73));
            using var otherHttp = new HttpsTestClient(Handler(uri, nativeClient, serverCertificate, otherCertificate));
            await using var stolen = new UaHttpsTransport(uri, otherHttp, new()
            {
                SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256,
                AuthenticationToken = client.AuthenticationToken
            });
            var theft = await Assert.ThrowsAsync<UaException>(async () => await stolen.ReadAsync(read, budget.Token));
            Assert.That(theft!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateInvalid));
            var write = await client.WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue { NodeId = valueId,
                AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(74)) } }
            }, budget.Token);
            Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(74));
            var token = client.AuthenticationToken;
            await client.CloseSessionAsync(budget.Token);
            await using var retired = new UaHttpsTransport(uri, http, new() { SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256, AuthenticationToken = token });
            var closed = await Assert.ThrowsAsync<UaException>(async () => await retired.ReadAsync(read, budget.Token));
            Assert.That(closed!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
            lock (connections)
            {
                if (nativeClient) Assert.That(connections.Count, Is.EqualTo(3));
                else Assert.That(connections.Count, Is.GreaterThanOrEqualTo(10));
                Assert.That(leaves, Is.EquivalentTo(new[] { "none", clientCertificate.Thumbprint, otherCertificate.Thumbprint }));
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(cleanup.Token);
        }
    }

    /// <summary>两种真实网络实现分别验证池复用与新连接，均精确信任服务器叶且保留平台主机名检查。</summary>
    private static HttpMessageHandler Handler(Uri endpoint, bool nativeClient, X509Certificate2 server, X509Certificate2? client = null)
        => nativeClient ? new HttpsPoolMessageHandler(new UaHttpsConnectionPool(endpoint, new() { TrustedRoot = server, ClientCertificate = client, MaximumConnections = 1 })) : new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            SslOptions = new()
            {
                ClientCertificates = client == null ? null : new X509CertificateCollection { client },
                RemoteCertificateValidationCallback = (_, supplied, _, errors) => supplied != null
                    && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
                    && supplied.GetRawCertData().AsSpan().SequenceEqual(server.RawDataMemory.Span)
            }
        };

    /// <summary>当前短窗口自签叶使用默认可释放密钥容器，Schannel能使用私钥且不会安装到系统信任。</summary>
    private static X509Certificate2 CreateCertificate(CertificateFixture fixture, string uri, string? host = null)
    {
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = fixture.CreateApplication(uri, host, selfSigned: true, notBefore: now.AddMinutes(-1), notAfter: now.AddDays(1));
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { pfx.AsSpan().Clear(); }
    }
}
