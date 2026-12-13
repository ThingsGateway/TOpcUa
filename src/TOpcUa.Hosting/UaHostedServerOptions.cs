using System;

namespace TOpcUa.Hosting;

/// <summary>独立具名服务器的可序列化配置；证书、授权和实际存储通过显式静态工厂注入，不写入JSON。</summary>
public sealed record UaHostedServerOptions
{
    /// <summary>同类服务内区分实例的精确名称，比较采用Ordinal。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>本实例实际监听的端点，不从其他服务器或全局配置推断。</summary>
    public string EndpointUrl { get; set; } = string.Empty;
    /// <summary>服务器应用身份，沿用协议核心的缺省值和显式部署策略。</summary>
    public string ApplicationUri { get; set; } = "urn:TOpcUa:Server";
    /// <summary>实际同时保留的会话预算。</summary>
    public int MaximumSessions { get; set; } = 1024;
    /// <summary>反向连接与监听业务共用同一实例生命周期。</summary>
    public int MaximumReverseConnections { get; set; } = 256;
    /// <summary>文件系统注册目录的实例上限。</summary>
    public int MaximumFileSystems { get; set; } = 16;
    /// <summary>临时传输目录的实例上限。</summary>
    public int MaximumTemporaryFileTransfers { get; set; } = 16;
    /// <summary>通用状态机容量，零保持核心禁止创建的语义。</summary>
    public int MaximumStateMachines { get; set; } = 1024;
    /// <summary>条件实例容量，零明确关闭创建。</summary>
    public int MaximumConditions { get; set; } = 1024;
    /// <summary>自动告警指标容量。</summary>
    public int MaximumAlarmMetrics { get; set; } = 64;
    /// <summary>自动告警汇总容量。</summary>
    public int MaximumAlarmSummaries { get; set; } = 64;
    /// <summary>条件历史分支的全局预算。</summary>
    public int MaximumConditionBranches { get; set; } = 8192;
    /// <summary>仍可操作的事件身份预算。</summary>
    public int MaximumConditionEventIds { get; set; } = 1_048_576;
    /// <summary>标准构建信息和发现描述使用同一份启动配置。</summary>
    public UaServerInformation Information { get; set; } = new();
    /// <summary>实际订阅、监控、队列与调度预算，直接传递核心合同。</summary>
    public UaSubscriptionOptions SubscriptionOptions { get; set; } = new();
    /// <summary>别名分类、映射和查询的实例预算，通过同一源生成配置闭包读取。</summary>
    public UaAliasOptions AliasOptions { get; set; } = new();
    /// <summary>控制本实例审计，不改变核心认证或部署默认值。</summary>
    public bool Auditing { get; set; }
    /// <summary>调用者停止等待之后，资源仍由本实例排空；该预算用于有网络交互的优雅停止。</summary>
    public int ShutdownTimeout { get; set; } = 10000;

    /// <summary>注册前完整拒绝非法配置，不留下半个DI注册或先创建监听。</summary>
    internal void Validate()
    {
        UaHostingConfiguration.ValidateEndpoint(Name, EndpointUrl, ApplicationUri, ShutdownTimeout);
        if (MaximumSessions < 1 || MaximumReverseConnections < 1 || MaximumFileSystems < 1 || MaximumTemporaryFileTransfers < 1
            || MaximumStateMachines < 0 || MaximumConditions < 0 || MaximumAlarmMetrics < 0 || MaximumAlarmSummaries < 0
            || MaximumConditionBranches < 0 || MaximumConditionEventIds < 1)
            throw new ArgumentOutOfRangeException(nameof(UaHostedServerOptions), "Hosted server capacities are invalid.");
        ArgumentNullException.ThrowIfNull(Information); Information.Validate();
        ArgumentNullException.ThrowIfNull(SubscriptionOptions); SubscriptionOptions.Validate();
        ArgumentNullException.ThrowIfNull(AliasOptions); AliasOptions.Validate();
    }

    /// <summary>默认静态工厂只装配配置；调用者可自行提供工厂设置安全、存储和业务模型。</summary>
    public UaServer CreateServer(TimeProvider? timeProvider = null)
    {
        Validate();
        return new(ApplicationUri, timeProvider)
        {
            Information = Information,
            MaximumSessions = MaximumSessions,
            MaximumReverseConnections = MaximumReverseConnections,
            MaximumFileSystems = MaximumFileSystems,
            MaximumTemporaryFileTransfers = MaximumTemporaryFileTransfers,
            MaximumStateMachines = MaximumStateMachines,
            MaximumConditions = MaximumConditions,
            MaximumAlarmMetrics = MaximumAlarmMetrics,
            MaximumAlarmSummaries = MaximumAlarmSummaries,
            MaximumConditionBranches = MaximumConditionBranches,
            MaximumConditionEventIds = MaximumConditionEventIds,
            SubscriptionOptions = SubscriptionOptions,
            AliasOptions = AliasOptions,
            Auditing = Auditing
        };
    }
}
