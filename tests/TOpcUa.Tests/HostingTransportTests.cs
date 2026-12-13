using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using NUnit.Framework;

using TOpcUa.Hosting;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TCP贯通具名DI服务器、客户端、发现专用连接和资源退场，不以注册描述符存在代替可用行为。</summary>
public sealed class HostingTransportTests
{
    /// <summary>默认工厂从容器取得所属时钟，真实读回使用同一UTC时刻，停止仍完整回收会话和监听。</summary>
    [Test]
    public async Task DefaultFactoriesUseTheExplicitlyRegisteredTimeProvider()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var now = new DateTimeOffset(2026, 12, 2, 4, 5, 6, TimeSpan.Zero);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new CertificateClock(now));
        services.AddOpcUa(new()
        {
            Servers = new[] { new UaHostedServerOptions { Name = "clock", EndpointUrl = endpoint } },
            Clients = new[] { new UaHostedClientOptions { Name = "clock", EndpointUrl = endpoint } }
        });
        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToArray();
        foreach (var service in hosted) await service.StartAsync(timeout.Token);
        var response = await provider.GetOpcUaClient("clock").ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = UaNodeIds.ServerStatusCurrentTime, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(response.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.Results![0].Value!.Value.Value, Is.EqualTo(now.UtcDateTime));
        Assert.That(provider.GetOpcUaServer("clock").ServerStatus.StartTime, Is.EqualTo(now.UtcDateTime));
        foreach (var service in hosted.Reverse()) await service.StopAsync(timeout.Token);
        Assert.That(provider.GetOpcUaServer("clock").Diagnostics.Summary.CurrentSessionCount, Is.Zero);
        using var listener = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port); listener.Start();
    }

    /// <summary>同名Client/Server和第二组独立实例同时提供真实服务，分别停止后会话归零且另一组继续运行。</summary>
    [Test]
    public async Task NamedServersAndClientsRemainIsolatedThroughServicesAndShutdown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoints = new[] { SecurityHandshakeFixture.AllocateEndpoint(), SecurityHandshakeFixture.AllocateEndpoint() };
        var configuration = new UaHostingConfiguration
        {
            Servers = new[] {
                new UaHostedServerOptions { Name = "first", EndpointUrl = endpoints[0], ApplicationUri = "urn:host:first",
                    MaximumSessions = 2, Information = new() { ProductName = "First Hosted" } },
                new UaHostedServerOptions { Name = "second", EndpointUrl = endpoints[1], ApplicationUri = "urn:host:second",
                    MaximumSessions = 3, Information = new() { ProductName = "Second Hosted" } } },
            Clients = new[] { new UaHostedClientOptions { Name = "first", EndpointUrl = endpoints[0] },
                new UaHostedClientOptions { Name = "second", EndpointUrl = endpoints[1] } }
        };
        var services = new ServiceCollection(); services.AddOpcUa(configuration);
        configuration.Servers[0] = configuration.Servers[1]; configuration.Clients[0] = configuration.Clients[1];
        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToArray(); Assert.That(hosted, Has.Length.EqualTo(4));
        foreach (var service in hosted) await service.StartAsync(timeout.Token);
        var first = provider.GetOpcUaServer("first"); var second = provider.GetOpcUaServer("second");
        Assert.That(provider.GetOpcUaServer("first"), Is.SameAs(first)); Assert.That(first, Is.Not.SameAs(second));
        Assert.That(first.ApplicationUri, Is.EqualTo("urn:host:first")); Assert.That(second.ApplicationUri, Is.EqualTo("urn:host:second"));
        foreach (var item in new[] { (Name: "first", Product: "First Hosted", Capacity: 2u), (Name: "second", Product: "Second Hosted", Capacity: 3u) })
        {
            var client = provider.GetOpcUaClient(item.Name); Assert.That(client.AuthenticationToken.IsNull, Is.False);
            var read = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[] {
                UaNodeIds.ServerStatusBuildInfoProductName, UaNodeIds.ServerCapabilitiesMaxSessions }.Select(id => new ReadValueId
                {
                    NodeId = id,
                    AttributeId = UaAttributeIds.Value
                }).ToArray()
            }, timeout.Token);
            Assert.That(read.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
            Assert.That(read.Results![0].Value!.Value.Value, Is.EqualTo(item.Product));
            Assert.That(read.Results[1].Value!.Value.GetUInt32(), Is.EqualTo(item.Capacity));
        }
        await provider.GetRequiredKeyedService<UaHostedInstance<UaClient>>("first").StopAsync(timeout.Token);
        Assert.That(first.Diagnostics.Summary.CurrentSessionCount, Is.Zero);
        Assert.That(second.Diagnostics.Summary.CurrentSessionCount, Is.EqualTo(1));
        await provider.GetRequiredKeyedService<UaHostedInstance<UaServer>>("first").StopAsync(timeout.Token);
        Assert.That(first.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        var continued = await provider.GetOpcUaClient("second").ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(continued.Results!.Single().Value!.Value.GetInt32(), Is.EqualTo((int)ServerState.Running));
        await provider.GetRequiredKeyedService<UaHostedInstance<UaClient>>("second").StopAsync(timeout.Token);
        Assert.That(second.Diagnostics.Summary.CurrentSessionCount, Is.Zero);
        await provider.GetRequiredKeyedService<UaHostedInstance<UaServer>>("second").StopAsync(timeout.Token);
        foreach (var endpoint in endpoints)
        {
            using var listener = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port); listener.Start();
        }
        Assert.Throws<InvalidOperationException>(() => provider.GetOpcUaClient("unknown"));
    }

    /// <summary>显式工厂仅创建一次实例并安装实际业务模型，发现专用客户端不隐式创建Session。</summary>
    [Test]
    public async Task StaticFactoriesConfigureBusinessModelsAndDiscoveryOnlyConnections()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); var valueId = new UaNodeId("hosted-value", 1);
        var count = 0; var services = new ServiceCollection();
        services.AddOpcUaServer(new() { Name = "server", EndpointUrl = endpoint }, (provider, options) =>
        {
            Interlocked.Increment(ref count); var server = options.CreateServer();
            server.AddressSpace.AddNode(new UaNode(valueId, NodeClass.Variable, new(1, "Value"), new("Value"),
                UaNodeIds.Int32, new(UaVariant.FromInt32(57)))); return server;
        });
        services.AddOpcUaClient(new() { Name = "discovery", EndpointUrl = endpoint, OpenSession = false });
        await using var provider = services.BuildServiceProvider();
        foreach (var service in provider.GetServices<IHostedService>()) await service.StartAsync(timeout.Token);
        var client = provider.GetOpcUaClient("discovery");
        var found = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = endpoint }, timeout.Token);
        Assert.That(found.Endpoints!.Single().Server.ApplicationUri, Is.EqualTo(provider.GetOpcUaServer("server").ApplicationUri));
        Assert.That(client.AuthenticationToken.IsNull, Is.True); Assert.That(provider.GetOpcUaServer("server").Diagnostics.Summary.CurrentSessionCount, Is.Zero);
        await client.OpenSessionAsync(timeout.Token);
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = valueId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results![0].Value!.Value.GetInt32(), Is.EqualTo(57));
        Assert.That(count, Is.EqualTo(1));
        await provider.GetRequiredKeyedService<UaHostedInstance<UaClient>>("discovery").StopAsync(timeout.Token);
        Assert.That(provider.GetOpcUaServer("server").Diagnostics.Summary.CurrentSessionCount, Is.Zero);
    }

    /// <summary>真实监听冲突不留下可重用半启动资源，拥有者保留初次失败且同端口解除后可创建新的独立实例。</summary>
    [Test]
    public async Task ListenerFailureAndCancelledStartupReleaseTheOwnedResources()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var blocker = new TcpListener(IPAddress.Loopback, 0); blocker.Start();
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)blocker.LocalEndpoint).Port}/host-failure";
        var services = new ServiceCollection(); services.AddOpcUaServer(new() { Name = "blocked", EndpointUrl = endpoint });
        await using (var provider = services.BuildServiceProvider())
        {
            var owner = provider.GetRequiredKeyedService<UaHostedInstance<UaServer>>("blocked");
            Assert.That(async () => await owner.StartAsync(timeout.Token), Throws.Exception);
            Assert.That(owner.Instance.Endpoint, Is.Null); Assert.That(owner.Instance.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
            await owner.StopAsync(timeout.Token);
        }
        blocker.Stop();
        var retry = new ServiceCollection(); retry.AddOpcUaServer(new() { Name = "fresh", EndpointUrl = endpoint });
        await using (var provider = retry.BuildServiceProvider())
        {
            var owner = provider.GetRequiredKeyedService<UaHostedInstance<UaServer>>("fresh"); await owner.StartAsync(timeout.Token);
            Assert.That(owner.Instance.ServerStatus.State, Is.EqualTo(ServerState.Running)); await owner.StopAsync(timeout.Token);
        }
        var cancelled = new ServiceCollection(); cancelled.AddOpcUaServer(new() { Name = "cancelled", EndpointUrl = endpoint });
        await using (var provider = cancelled.BuildServiceProvider())
        {
            var owner = provider.GetRequiredKeyedService<UaHostedInstance<UaServer>>("cancelled");
            using var stopped = new CancellationTokenSource(); stopped.Cancel();
            await Assert.ThrowsAsync<TaskCanceledException>(async () => await owner.StartAsync(stopped.Token));
            Assert.That(owner.Instance.Endpoint, Is.Null); Assert.That(owner.Instance.ServerStatus.ServiceLevel, Is.Zero);
        }
        using var available = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port); available.Start();
    }
}
