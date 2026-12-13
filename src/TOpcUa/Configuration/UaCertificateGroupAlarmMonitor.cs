using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

using TUtility;

namespace TOpcUa;

/// <summary>配置组共用的证书与目录期限监视；只消费已提交公开元数据，不借用可被轮换释放的证书句柄。</summary>
internal sealed class UaCertificateGroupAlarmMonitor
{
    /// <summary>Part12的默认到期预告窗口，客户端写入非正窗口时同样采用此值。</summary>
    internal static readonly TimeSpan DefaultExpirationLimit = TimeSpan.FromDays(14);
    /// <summary>与标准服务端一致的预告和已到期严重程度。</summary>
    internal const ushort WarningSeverity = 500, ExpiredSeverity = 900;
    /// <summary>在启用时取得真实条件目录，停机不能再经过会拒绝访问的服务器懒加载属性。</summary>
    private readonly UaConditionManager _manager;
    /// <summary>组实例取决于真实已启用目录，声明布局不受可选实例开关影响。</summary>
    private readonly bool _https, _user;
    /// <summary>节点、关系及原配置对象必须在每次实际评估前仍然有效。</summary>
    private readonly Action _requireOwnership;
    /// <summary>管理字段及方法沿用配置目录的角色和安全限制。</summary>
    private readonly UaNodeOptions _access;
    /// <summary>周期只影响重新评估频率，不改变标准UTC到期边界。</summary>
    private readonly int _period;
    /// <summary>配置提交只发布不可变输入，定时评估不取得配置门。</summary>
    private UaCertificateGroupAlarmInputs? _inputs;
    /// <summary>实例顺序与清单一致，只有真实实例占用条件和分支预算。</summary>
    private readonly List<(UaCondition Condition, UaCertificateGroupAlarmLayout Layout)> _instances = new();
    /// <summary>登记阶段复用同一条件集合，不重新构造模型或条件对象。</summary>
    internal List<UaCondition> Conditions { get; } = new();
    /// <summary>一个默认调度器上的非重入周期任务服务全部组。</summary>
    private TimerX? _timer;
    /// <summary>停止后旧回调只能退场，不能继续报告或重启调度。</summary>
    private bool _stopped;
    /// <summary>后台评估失败显式累计；容量或所有权错误不能被报告为正常。</summary>
    private long _failures;
    /// <summary>监视器运行期间累计的后台告警评估失败次数。</summary>
    internal long FailureCount => Interlocked.Read(ref _failures);

    /// <summary>检查调度预算后只保存生命周期依赖，安装成功前不创建TimerX。</summary>
    internal UaCertificateGroupAlarmMonitor(UaServer server, UaServerConfigurationOptions options, bool https, bool user, UaNodeOptions access, Action requireOwnership)
    {
        if (options.CertificateAlarmCheckInterval <= TimeSpan.Zero || options.CertificateAlarmCheckInterval.TotalMilliseconds > int.MaxValue
            || options.CertificateAlarmCheckInterval.TotalMilliseconds < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "The certificate alarm check interval is invalid.");
        _manager = server.Conditions; _https = https; _user = user; _access = access; _requireOwnership = requireOwnership;
        _period = checked((int)Math.Ceiling(options.CertificateAlarmCheckInterval.TotalMilliseconds));
    }

    /// <summary>提交路径在配置门内复制公开输入，旧周期回调不会读取新私钥或已释放证书。</summary>
    internal void Publish(X509Certificate2 application, UaNodeId applicationType, X509Certificate2? https, UaTrustList applicationTrust, UaTrustList? httpsTrust, UaTrustList? userTrust)
    {
        var previous = Volatile.Read(ref _inputs);
        Volatile.Write(ref _inputs, new(
            Certificate(application, applicationType, previous?.Application),
            Certificate(https, UaServerConfigurationIds.HttpsCertificateType, previous?.Https),
            Certificate(null, UaServerConfigurationIds.UserCertificateType, previous?.User),
            Trust(applicationTrust, previous?.ApplicationTrust), Trust(httpsTrust, previous?.HttpsTrust), Trust(userTrust, previous?.UserTrust)));
    }

    /// <summary>不变正文复用原不可变输入，避免无关配置提交重建全部事件快照。</summary>
    private static UaCertificateAlarmOptions Certificate(X509Certificate2? certificate, UaNodeId type, UaCertificateAlarmOptions? previous)
    {
        var expiration = certificate?.NotAfter.ToUniversalTime() ?? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var bytes = certificate?.RawData ?? Array.Empty<byte>();
        if (previous != null && previous.ExpirationDate == expiration && previous.CertificateType == type && previous.Certificate.Span.SequenceEqual(bytes)) return previous;
        return new() { ExpirationDate = expiration, ExpirationLimit = DefaultExpirationLimit, CertificateType = type, Certificate = bytes };
    }

    /// <summary>只有已提交的更新时间改变输入；未启用目录保持空值，不凭空建立认证或信任。</summary>
    private static UaTrustListAlarmOptions? Trust(UaTrustList? list, UaTrustListAlarmOptions? previous)
        => list == null ? null : previous?.LastUpdateTime == list.Active.UpdatedAt ? previous
            : new() { TrustListId = list.NodeId, LastUpdateTime = list.Active.UpdatedAt };

    /// <summary>声明和实例全部加入外层原子图；声明不可执行、不入目录，真实实例沿用完整条件引擎。</summary>
    internal void AppendModel(List<UaNode> nodes, List<UaModelReference> references)
    {
        var inputs = _inputs!;
        foreach (var layout in UaCertificateGroupAlarms.Layouts)
        {
            if (layout.Instance && (layout.Owner == UaServerConfigurationIds.DefaultHttpsGroup && !_https
                || layout.Owner == UaServerConfigurationIds.DefaultUserTokenGroup && !_user)) continue;
            var certificate = layout.EventType == UaNodeIds.CertificateExpirationAlarmType;
            var source = layout.Owner == UaServerConfigurationIds.DefaultHttpsGroup ? inputs.Https
                : layout.Owner == UaServerConfigurationIds.DefaultUserTokenGroup ? inputs.User : inputs.Application;
            var trust = layout.Owner == UaServerConfigurationIds.DefaultHttpsGroup ? inputs.HttpsTrust
                : layout.Owner == UaServerConfigurationIds.DefaultUserTokenGroup ? inputs.UserTrust : inputs.ApplicationTrust;
            var condition = new UaCondition(_manager, new()
            {
                NodeId = layout.NodeId,
                SourceNode = layout.Owner,
                Name = layout.Name,
                EventType = layout.EventType,
                Severity = UaEvent.MinimumSeverity,
                Groups = Array.Empty<UaNodeId>(),
                CertificateAlarm = certificate ? source : null,
                TrustListAlarm = certificate ? null : trust,
                NodeOptions = UaFileModel.CopyOptions(_access)
            }, layout, layout.Instance ? _requireOwnership : null);
            var model = condition.CreateModel();
            nodes.AddRange(model.AddedNodes); references.AddRange(model.AddedReferences);
            if (layout.Instance) { Conditions.Add(condition); _instances.Add((condition, layout)); }
        }
    }

    /// <summary>图及目录成功登记后开始共享周期；首次激活由正常评估报告，构造和安装自身保持安静。</summary>
    internal void Start()
    {
        lock (_manager.Gate)
        {
            if (Volatile.Read(ref _stopped) || _timer != null) return;
            _timer = new TimerX(Refresh, null, _period, _period) { Async = true };
        }
    }

    /// <summary>成功提交和周期调度共用评估边界；先复核全部所有权，再隔离单条件容量拒绝，稳定输入不生成新快照或EventId。</summary>
    internal void Evaluate()
    {
        lock (_manager.Gate)
        {
            if (Volatile.Read(ref _stopped) || _manager.IsStopped) return;
            _requireOwnership();
            foreach (var (condition, _) in _instances)
                if (!_manager.Owns(condition)) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "A configuration alarm is no longer owned by its directory.");
            var inputs = Volatile.Read(ref _inputs)!;
            foreach (var (condition, layout) in _instances)
            {
                var certificate = layout.EventType == UaNodeIds.CertificateExpirationAlarmType;
                try
                {
                    condition.EvaluateConfiguration(certificate ? layout.Owner == UaServerConfigurationIds.DefaultHttpsGroup ? inputs.Https
                        : layout.Owner == UaServerConfigurationIds.DefaultUserTokenGroup ? inputs.User : inputs.Application : null,
                        certificate ? null : layout.Owner == UaServerConfigurationIds.DefaultHttpsGroup ? inputs.HttpsTrust
                        : layout.Owner == UaServerConfigurationIds.DefaultUserTokenGroup ? inputs.UserTrust : inputs.ApplicationTrust);
                }
                catch (UaException error) when (error.StatusCode == UaStatusCodes.BadResourceUnavailable)
                {
                    if (!Volatile.Read(ref _stopped) && !_manager.IsStopped) Interlocked.Increment(ref _failures);
                }
            }
        }
    }

    /// <summary>后台错误保留计数并允许后续周期重试，不让单组容量错误永久关闭监视。</summary>
    internal void Refresh(object? state = null)
    {
        try { Evaluate(); }
        catch (Exception error) when (error is UaException or ObjectDisposedException)
        { if (!Volatile.Read(ref _stopped) && !_manager.IsStopped) Interlocked.Increment(ref _failures); }
    }

    /// <summary>停止后续调度且禁止旧回调报告，不等待TimerX，也不接触任何证书资源。</summary>
    internal void Stop()
    {
        Volatile.Write(ref _stopped, true);
        lock (_manager.Gate)
        { _timer?.Dispose(); _timer = null; }
    }
}

/// <summary>一次配置提交的公开输入快照，证书正文独占且不含私钥，整个代次通过易失引用发布。</summary>
internal sealed record UaCertificateGroupAlarmInputs(UaCertificateAlarmOptions Application, UaCertificateAlarmOptions Https, UaCertificateAlarmOptions User,
    UaTrustListAlarmOptions? ApplicationTrust, UaTrustListAlarmOptions? HttpsTrust, UaTrustListAlarmOptions? UserTrust);
