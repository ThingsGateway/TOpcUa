using System;

namespace TGateway.OpcUa.Hosting;

/// <summary>独立具名客户端的端点和会话生命周期配置，身份与证书通过显式工厂提供。</summary>
public sealed record UaHostedClientOptions
{
    /// <summary>同类客户端中的稳定名称，不共享服务器或其他客户端的资源。</summary>
    public string Name { get; init; } = string.Empty;
    /// <summary>客户端主动连接的准确端点。</summary>
    public string EndpointUrl { get; init; } = string.Empty;
    /// <summary>客户端应用身份沿用核心默认值。</summary>
    public string ApplicationUri { get; init; } = "urn:TGateway.OpcUa:Client";
    /// <summary>握手与服务操作的有界等待，单位毫秒。</summary>
    public int OperationTimeout { get; init; } = 10000;
    /// <summary>发现客户端可以只建安全通道，普通业务客户端默认建立会话。</summary>
    public bool OpenSession { get; init; } = true;
    /// <summary>正常停机关闭会话时是否删除订阅，未知结果的业务请求不会由Hosting自动重放。</summary>
    public bool DeleteSubscriptionsOnStop { get; init; } = true;
    /// <summary>优雅关闭会话的独立毫秒预算，耗尽后仍尝试释放实际连接。</summary>
    public int ShutdownTimeout { get; init; } = 10000;

    /// <summary>在创建DI描述或连接之前验证可序列化配置。</summary>
    internal void Validate()
    {
        UaHostingConfiguration.ValidateEndpoint(Name, EndpointUrl, ApplicationUri, ShutdownTimeout);
        ArgumentOutOfRangeException.ThrowIfLessThan(OperationTimeout, 1);
    }

    /// <summary>显式静态默认工厂，无程序集扫描或动态构造。</summary>
    public UaClient CreateClient(TimeProvider? timeProvider = null)
    {
        Validate();
        return new() { ApplicationUri = ApplicationUri, OperationTimeout = OperationTimeout, TimeProvider = timeProvider ?? TimeProvider.System };
    }
}
