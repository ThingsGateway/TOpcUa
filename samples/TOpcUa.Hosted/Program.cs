using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Hosting;

using TOpcUa.Hosting;
using TOpcUa.Protocol;

namespace TOpcUa.Hosted;

/// <summary>真正的Generic Host独立例子；在关闭JSON反射的进程中读取源生成配置并启动两组具名Client/Server。</summary>
internal static class Program
{
    /// <summary>显式端点仅由例子调用者分配，启动有界并验证真实协议，失败也会最终释放所属Host。</summary>
    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: TOpcUa.Hosted <first-opc.tcp-endpoint> <second-opc.tcp-endpoint>"); return 2;
        }
        IHost? host = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            if (JsonSerializer.IsReflectionEnabledByDefault)
                throw new InvalidOperationException("This example must run with reflection-based JSON serialization disabled.");
            var configuration = new UaHostingConfiguration
            {
                Servers = new[] {
                new UaHostedServerOptions { Name = "first", EndpointUrl = args[0], ApplicationUri = "urn:hosted:first",
                    Information = new() { ProductName = "First independent server" } },
                new UaHostedServerOptions { Name = "second", EndpointUrl = args[1], ApplicationUri = "urn:hosted:second",
                    Information = new() { ProductName = "Second independent server" } } },
                Clients = new[] { new UaHostedClientOptions { Name = "first", EndpointUrl = args[0] },
                    new UaHostedClientOptions { Name = "second", EndpointUrl = args[1] } }
            };
            var json = JsonSerializer.SerializeToUtf8Bytes(configuration, UaHostingJsonContext.Default.UaHostingConfiguration);
            var parsed = UaHostingConfiguration.Parse(json);
            var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
            builder.Services.AddOpcUa(parsed); host = builder.Build();
            await host.StartAsync(timeout.Token);
            foreach (var item in new[] { (Name: "first", Product: "First independent server"), (Name: "second", Product: "Second independent server") })
            {
                var client = host.Services.GetOpcUaClient(item.Name);
                var response = await client.ReadAsync(new ReadRequest
                {
                    NodesToRead = new[] {
                    UaNodeIds.ServerStatusState, UaNodeIds.ServerStatusBuildInfoProductName }.Select(id => new ReadValueId
                    {
                        NodeId = id,
                        AttributeId = UaAttributeIds.Value
                    }).ToArray()
                }, timeout.Token);
                if (response.Results is not { Length: 2 } values || values.Any(value => value.StatusCode != UaStatusCodes.Good)
                    || values[0].Value!.Value.GetInt32() != (int)ServerState.Running || (string?)values[1].Value!.Value.Value != item.Product)
                    throw new InvalidOperationException("The named hosted client did not observe its own server model.");
            }
            await host.StopAsync(timeout.Token);
            foreach (var name in new[] { "first", "second" })
            {
                var server = host.Services.GetOpcUaServer(name);
                if (server.ServerStatus.State != ServerState.Shutdown || server.Diagnostics.Summary.CurrentSessionCount != 0
                    || !host.Services.GetOpcUaClient(name).AuthenticationToken.IsNull)
                    throw new InvalidOperationException("A stopped hosted instance retained its listener, session or running state.");
            }
            Console.WriteLine("PASS: generated JSON without reflection, two named Generic Host servers and clients, actual reads and complete shutdown.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            if (host is IAsyncDisposable asynchronous) await asynchronous.DisposeAsync(); else host?.Dispose();
        }
    }
}
