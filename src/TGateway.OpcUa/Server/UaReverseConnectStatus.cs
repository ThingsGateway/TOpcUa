using System;

namespace TGateway.OpcUa;

/// <summary>
/// 持续反向目标的不可变观察结果，RHE发送成功不等同于安全通道或用户会话成功。
/// </summary>
public sealed record UaReverseConnectStatus
{
    /// <summary>
    /// 实际目标监听地址在登记前解析，后续不借用可变配置。
    /// </summary>
    public required Uri ListenerEndpoint { get; init; }

    /// <summary>
    /// 首次OPN已完成且本地传输当前在线，不表示远端已创建或激活Session。
    /// </summary>
    public bool IsConnected { get; init; }

    /// <summary>
    /// 停机已经停止接纳新尝试，在途握手正在取消或排空。
    /// </summary>
    public bool IsStopping { get; init; }

    /// <summary>
    /// 维护任务、在途尝试和当前连接均已收尾。
    /// </summary>
    public bool IsStopped { get; init; }

    /// <summary>
    /// 实际发起的建连次数，空闲维护不增加计数。
    /// </summary>
    public long ConnectionAttempts { get; init; }

    /// <summary>
    /// 连续失败次数，完整OPN成功后归零。
    /// </summary>
    public int ConsecutiveFailures { get; init; }

    /// <summary>
    /// 最近协议结果；普通本地或系统网络异常没有协议状态时为空。
    /// </summary>
    public uint? LastStatusCode { get; init; }

    /// <summary>
    /// 最近失败的英文诊断，不包含用户秘密；成功后清除。
    /// </summary>
    public string? LastError { get; init; }

    /// <summary>
    /// 下一次维护或重试延迟，单位毫秒，停止后为零。
    /// </summary>
    public int NextAttemptDelay { get; init; }
}
