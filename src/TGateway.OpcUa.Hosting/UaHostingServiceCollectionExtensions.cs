using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Hosting;

/// <summary>独立Client/Server的显式具名静态注册，不扫描程序集，不使用动态类型激活或反射配置绑定。</summary>
public static class UaHostingServiceCollectionExtensions
{
    /// <summary>整份配置先核对，重复名字或非法项不向原集合添加任何服务；服务器先于客户端启动。</summary>
    public static IServiceCollection AddOpcUa(this IServiceCollection services, UaHostingConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services); ArgumentNullException.ThrowIfNull(configuration); configuration.Validate();
        var servers = configuration.Servers.AsSpan().ToArray(); var clients = configuration.Clients.AsSpan().ToArray();
        foreach (var server in servers) EnsureAvailable<UaServer>(services, server.Name);
        foreach (var client in clients) EnsureAvailable<UaClient>(services, client.Name);
        foreach (var server in servers) services.AddOpcUaServer(server);
        foreach (var client in clients) services.AddOpcUaClient(client);
        return services;
    }

    /// <summary>默认按配置创建服务器；自定义工厂可显式注入安全、实际存储和业务模型，每次解析共享所属拥有者。</summary>
    public static IServiceCollection AddOpcUaServer(this IServiceCollection services, UaHostedServerOptions options,
        Func<IServiceProvider, UaHostedServerOptions, UaServer>? factory = null)
    {
        ArgumentNullException.ThrowIfNull(services); ArgumentNullException.ThrowIfNull(options); options.Validate();
        EnsureAvailable<UaServer>(services, options.Name);
        services.AddKeyedSingleton<UaHostedInstance<UaServer>>(options.Name, (provider, _) => {
            var server = factory == null ? options.CreateServer(provider.GetService<TimeProvider>()) : factory(provider, options);
            if (server == null) throw new InvalidOperationException("The hosted server factory returned no instance.");
            return new(options.Name, server, (instance, token) => instance.StartAsync(options.EndpointUrl, token), null, options.ShutdownTimeout);
        });
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredKeyedService<UaHostedInstance<UaServer>>(options.Name));
        return services;
    }

    /// <summary>客户端由独立工厂创建，启动先连接再按配置建Session；停止关闭该Session再释放连接。</summary>
    public static IServiceCollection AddOpcUaClient(this IServiceCollection services, UaHostedClientOptions options,
        Func<IServiceProvider, UaHostedClientOptions, UaClient>? factory = null)
    {
        ArgumentNullException.ThrowIfNull(services); ArgumentNullException.ThrowIfNull(options); options.Validate();
        EnsureAvailable<UaClient>(services, options.Name);
        services.AddKeyedSingleton<UaHostedInstance<UaClient>>(options.Name, (provider, _) => {
            var client = factory == null ? options.CreateClient(provider.GetService<TimeProvider>()) : factory(provider, options);
            if (client == null) throw new InvalidOperationException("The hosted client factory returned no instance.");
            return new(options.Name, client, async (instance, token) => {
                await instance.ConnectAsync(options.EndpointUrl, token).ConfigureAwait(false);
                if (options.OpenSession) await instance.OpenSessionAsync(token).ConfigureAwait(false);
            }, (instance, token) => CloseClientAsync(instance, options.DeleteSubscriptionsOnStop, token), options.ShutdownTimeout);
        });
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredKeyedService<UaHostedInstance<UaClient>>(options.Name));
        return services;
    }

    /// <summary>只借用准确名称的服务器，不创建隐式默认实例；资源仍归注册的拥有者。</summary>
    public static UaServer GetOpcUaServer(this IServiceProvider provider, string name)
        => provider.GetRequiredKeyedService<UaHostedInstance<UaServer>>(name).Instance;
    /// <summary>只借用准确名称的客户端，不能把另一实例的Session或通道当作默认后备。</summary>
    public static UaClient GetOpcUaClient(this IServiceProvider provider, string name)
        => provider.GetRequiredKeyedService<UaHostedInstance<UaClient>>(name).Instance;

    /// <summary>仅当Session仍然活动时发送关闭，发现专用连接直接释放；关闭失败仍由拥有者最终回收。</summary>
    private static async ValueTask CloseClientAsync(UaClient client, bool deleteSubscriptions, CancellationToken cancellationToken)
    {
        if (!client.AuthenticationToken.IsNull)
            await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = deleteSubscriptions }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>服务类型与精确名称共同标识实例；Client和Server可同名，同类重复注册必须原子拒绝。</summary>
    private static void EnsureAvailable<T>(IServiceCollection services, string name) where T : class, IAsyncDisposable
    {
        foreach (var descriptor in services)
            if (descriptor.ServiceType == typeof(UaHostedInstance<T>) && descriptor.IsKeyedService && Equals(descriptor.ServiceKey, name))
                throw new ArgumentException("A hosted instance with the same type and name is already registered.", nameof(name));
    }
}
