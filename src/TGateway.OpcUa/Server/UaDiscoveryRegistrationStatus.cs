using System;

namespace TGateway.OpcUa;

/// <summary>
/// 一次注册生命周期的不可变观察快照，不将本地发送成功等同于远端接受。
/// </summary>
public sealed record UaDiscoveryRegistrationStatus
{
    /// <summary>
    /// 已开始停止接纳注册，后继回调不能再续租。
    /// </summary>
    public bool IsStopping { get; init; }

    /// <summary>
    /// 在途操作、离线注销和本地身份已经收尾，最终失败仍保留在快照中。
    /// </summary>
    public bool IsStopped { get; init; }

    /// <summary>
    /// 曾提交在线注册且尚未得到成功离线确认，不能据此断言远端租约仍然有效。
    /// </summary>
    public bool RegistrationMayExist { get; init; }

    /// <summary>
    /// 最近一次得到成功服务响应的注册操作是否为在线；不代表发现服务器当前可达。
    /// </summary>
    public bool LastConfirmedOnline { get; init; }

    /// <summary>
    /// 远端明确拒绝 RegisterServer2 后，当前生命周期固定使用基础注册服务。
    /// </summary>
    public bool UsesLegacyService { get; init; }

    /// <summary>
    /// 已开始的在线注册周期数，包含连接失败，不包含停机注销。
    /// </summary>
    public long RegistrationAttempts { get; init; }

    /// <summary>
    /// 是否开始过独立预算的停机注销，未提交在线操作时不发送离线消息。
    /// </summary>
    public bool UnregistrationAttempted { get; init; }

    /// <summary>
    /// 连续在线失败次数，完整服务及配置成功后归零。
    /// </summary>
    public int ConsecutiveFailures { get; init; }

    /// <summary>
    /// 最近操作的服务状态；传输或本地错误没有远端服务状态时为空。
    /// </summary>
    public uint? LastServiceResult { get; init; }

    /// <summary>
    /// 最近 mDNS 配置的单项结果；没有提交配置或未得到合法结果时为空。
    /// </summary>
    public uint? LastConfigurationResult { get; init; }

    /// <summary>
    /// 最近失败的英文诊断，成功后清空，不以日志承担状态同步。
    /// </summary>
    public string? LastError { get; init; }

    /// <summary>
    /// 最近一次在线或离线操作的 UTC 开始时刻。
    /// </summary>
    public DateTime? LastAttemptTime { get; init; }

    /// <summary>
    /// 最近一次完整在线服务及配置成功的 UTC 时刻。
    /// </summary>
    public DateTime? LastRegistrationTime { get; init; }

    /// <summary>
    /// 本轮完成后实际安排的延迟，单位毫秒；操作中或停止后为空。
    /// </summary>
    public int? NextAttemptDelay { get; init; }
}
