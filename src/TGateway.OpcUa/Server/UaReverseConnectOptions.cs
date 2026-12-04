namespace TGateway.OpcUa;

/// <summary>
/// 单个持续反向目标的独立预算，服务器使用自身应用身份且不会按重试隐式降低安全策略。
/// </summary>
public sealed class UaReverseConnectOptions
{
    /// <summary>
    /// 目标客户端的opc.tcp监听地址，与服务器公布的业务端点分别配置。
    /// </summary>
    public required string ListenerUrl { get; init; }

    /// <summary>
    /// 已连接状态的维护及断线重建间隔，单位毫秒，默认十五秒。
    /// </summary>
    public int ReconnectInterval { get; init; } = 15000;

    /// <summary>
    /// 建连失败后的首次延迟，单位毫秒，后继按二倍增加至最大值。
    /// </summary>
    public int InitialRetryDelay { get; init; } = 1000;

    /// <summary>
    /// 失败退避的上限，单位毫秒，必须不小于首次延迟。
    /// </summary>
    public int MaximumRetryDelay { get; init; } = 60000;

    /// <summary>
    /// 单次TCP/RHE/HEL/OPN的总预算，单位毫秒，取消不重放任何业务。
    /// </summary>
    public int OperationTimeout { get; init; } = 10000;
}
