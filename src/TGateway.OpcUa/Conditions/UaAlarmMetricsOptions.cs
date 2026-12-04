namespace TGateway.OpcUa;

/// <summary>标准指标安装到实际事件通知对象，所有统计周期以分钟配置，不创建周期定时器。</summary>
public sealed record UaAlarmMetricsOptions
{
    /// <summary>业务命名空间内唯一身份，实例、字段和Reset一起原子安装。</summary>
    public required UaNodeId NodeId { get; init; }
    /// <summary>父对象中的指标浏览名，空白或超额名称不允许。</summary>
    public required string Name { get; init; }
    /// <summary>必须是允许事件订阅的Object，默认覆盖服务器全部告警来源。</summary>
    public UaNodeId ParentId { get; init; } = UaNodeIds.Server;
    /// <summary>Rate分钟结束后发布该区间的数量；零周期无定义，必须拒绝。</summary>
    public ushort Rate { get; init; } = 1;
    /// <summary>根、字段及方法的静态权限，安装时复制，不能借用外部可变权限数组。</summary>
    public UaNodeOptions? NodeOptions { get; init; }
}
