using System;
using System.Collections.Generic;
using System.Text.Json;

namespace TGateway.OpcUa.Hosting;

/// <summary>有界独立部署配置，只使用编译期JSON类型信息读取，不开启反射解析或动态配置绑定。</summary>
public sealed record UaHostingConfiguration
{
    /// <summary>配置是启动冷路径输入，限制一MiB避免无界JSON分配。</summary>
    public const int MaximumJsonBytes = 1024 * 1024;
    /// <summary>一份部署配置的实例总量预算，不增加后台实例或隐式发现。</summary>
    public const int MaximumInstances = 256;
    /// <summary>服务器按声明顺序注册，客户端在其后注册。</summary>
    public UaHostedServerOptions[] Servers { get; init; } = Array.Empty<UaHostedServerOptions>();
    /// <summary>每个客户端都有独立通道与会话。</summary>
    public UaHostedClientOptions[] Clients { get; init; } = Array.Empty<UaHostedClientOptions>();

    /// <summary>拒绝null、未知字段、超预算和重复名称；解析后仍完整验证当前契约。</summary>
    public static UaHostingConfiguration Parse(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length > MaximumJsonBytes)
            throw new ArgumentOutOfRangeException(nameof(utf8Json), "The hosting JSON exceeds its byte budget.");
        var configuration = JsonSerializer.Deserialize(utf8Json, UaHostingJsonContext.Default.UaHostingConfiguration)
            ?? throw new JsonException("A hosting configuration object is required.");
        configuration.Validate(); return configuration;
    }

    /// <summary>验证整份配置之后才允许添加服务，错误后服务集合应与调用前完全相同。</summary>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Servers); ArgumentNullException.ThrowIfNull(Clients);
        if (Servers.Length > MaximumInstances || Clients.Length > MaximumInstances - Servers.Length)
            throw new ArgumentOutOfRangeException(nameof(UaHostingConfiguration), "The hosting configuration exceeds its instance budget.");
        var names = new HashSet<(Type, string)>();
        foreach (var server in Servers)
        {
            ArgumentNullException.ThrowIfNull(server); server.Validate();
            if (!names.Add((typeof(UaServer), server.Name))) throw new ArgumentException("Duplicate hosted server name.");
        }
        foreach (var client in Clients)
        {
            ArgumentNullException.ThrowIfNull(client); client.Validate();
            if (!names.Add((typeof(UaClient), client.Name))) throw new ArgumentException("Duplicate hosted client name.");
        }
    }

    /// <summary>当前传输仅接受准确opc.tcp端点，未实现的协议不得在配置中被静默降级。</summary>
    internal static void ValidateEndpoint(string name, string endpointUrl, string applicationUri, int shutdownTimeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name); ArgumentException.ThrowIfNullOrWhiteSpace(applicationUri);
        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "opc.tcp" || endpoint.Port < 1
            || !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment) || !string.IsNullOrEmpty(endpoint.Query))
            throw new ArgumentException("Expected an opc.tcp endpoint with a port and no credentials, fragment or query.", nameof(endpointUrl));
        ArgumentOutOfRangeException.ThrowIfLessThan(shutdownTimeout, 1);
    }
}
