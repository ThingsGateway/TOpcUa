using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>跨服务器实例保留事务的测试提供者，正文使用真实UABinaryFile与应用配置源生成codec。</summary>
internal sealed class ConfigurationFileProvider : IUaRecoverableConfigurationFileProvider
{
    /// <summary>旧配置、候选与事务发布共用同一短锁，不在锁内等待。</summary>
    private readonly object _gate = new();
    /// <summary>原子生效文件，不借用客户端请求数组。</summary>
    private byte[] _active = Encode(InitialVersion, "urn:configuration:initial");
    /// <summary>未确认更新保留原配置与候选，用于模拟提供者的持久原子记录。</summary>
    private byte[]? _previous, _candidate;
    /// <summary>准确持久事务在确认或回滚成功后清除。</summary>
    private UaPendingConfigurationUpdate? _pending;
    /// <summary>测试版本是标准VersionTime数据，不用于任何协议节点身份。</summary>
    internal const uint InitialVersion = 100, UpdatedVersion = 101;
    /// <summary>调用计数证明拒绝路径没有进入实际应用。</summary>
    internal int ApplyCalls, RevertCalls, ConfirmCalls;
    /// <summary>确定性屏障控制验证或读取，不依赖日志、线程延迟或反射。</summary>
    internal Func<CancellationToken, ValueTask>? BeforeValidate, BeforeRead;
    /// <summary>测试宿主明确控制失败，不改变生产默认策略。</summary>
    internal bool InterruptsSessions, RejectTarget, FailApply, FailRevert;
    /// <summary>验证记录目标的独占副本，用实际收到的数据证明线合同。</summary>
    internal ConfigurationUpdateTargetType[] LastTargets = Array.Empty<ConfigurationUpdateTargetType>();
    /// <summary>确认策略固定于测试提供者构造。</summary>
    public bool RequiresConfirmation { get; }
    /// <summary>真实当前版本从生效文件取得，候选不能提前改变。</summary>
    public uint CurrentVersion { get { lock (_gate) return Decode(_active).ConfigurationVersion; } }
    /// <summary>固定UTC夹具使标准属性与证书时间可重复验证。</summary>
    public DateTime LastUpdateTime => CertificateFixture.Now.UtcDateTime;
    /// <summary>测试提供者只支持应用身份配置，不伪造其它配置能力。</summary>
    public UaApplicationConfigurationCapabilities Capabilities { get; } = new()
    {
        AvailableNetworks = new[] { "loopback" },
        AvailablePorts = "1024:65535",
        MaxEndpoints = 1,
        MaxCertificateGroups = 1,
        SecurityPolicyUris = new[] { UaSecurityPolicies.Basic256Sha256 },
        CertificateTypes = new[] { UaServerConfigurationIds.RsaSha256ApplicationCertificateType },
        CertificateGroupPurposes = new[] { UaServerConfigurationIds.ApplicationCertificateType }
    };
    /// <summary>失败和确认策略由用例显式指定。</summary>
    internal ConfigurationFileProvider(bool confirmation = false) => RequiresConfirmation = confirmation;
    /// <summary>读返回稳定独占快照，可在外部控制慢提供者取消。</summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (BeforeRead != null) await BeforeRead(cancellationToken); cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return _active.AsSpan().ToArray();
    }
    /// <summary>真实解码先于计划返回，非法包和不支持目标不会进入实际应用。</summary>
    public async ValueTask<UaConfigurationUpdatePlan> ValidateAsync(ReadOnlyMemory<byte> configuration, ReadOnlyMemory<ConfigurationUpdateTargetType> targets, CancellationToken cancellationToken = default)
    {
        if (BeforeValidate != null) await BeforeValidate(cancellationToken); cancellationToken.ThrowIfCancellationRequested();
        var value = Decode(configuration); LastTargets = targets.ToArray();
        var statuses = new uint[targets.Length];
        for (var index = 0; index < targets.Length; index++)
            if (RejectTarget || targets.Span[index].Path != "ApplicationIdentity" || targets.Span[index].UpdateType != ConfigurationUpdateType.Replace) statuses[index] = UaStatusCodes.BadNotSupported;
        return new() { NewVersion = value.ConfigurationVersion, InterruptsSessions = InterruptsSessions, TargetResults = statuses };
    }
    /// <summary>成功只原子替换完整文件，失败在发布前抛出。</summary>
    public ValueTask ApplyAsync(ReadOnlyMemory<byte> configuration, ReadOnlyMemory<ConfigurationUpdateTargetType> targets, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); _ = Decode(configuration);
        lock (_gate)
        {
            if (FailApply) throw new UaException(UaStatusCodes.BadConfigurationError, "The test configuration could not be applied.");
            _active = configuration.ToArray(); ApplyCalls++;
        }
        return ValueTask.CompletedTask;
    }
    /// <summary>模拟提供者原子保存旧文件、候选与准确身份，已有事务不能覆盖。</summary>
    public ValueTask StageAsync(UaPendingConfigurationUpdate update, ReadOnlyMemory<byte> configuration, ReadOnlyMemory<ConfigurationUpdateTargetType> targets, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_pending != null) throw new UaException(UaStatusCodes.BadTransactionPending, "A durable test update is pending.");
            _previous = _active; _candidate = configuration.ToArray(); _pending = update;
        }
        return ValueTask.CompletedTask;
    }
    /// <summary>同一提供者重新挂载到服务器时读取准确待确认状态。</summary>
    public ValueTask<UaPendingConfigurationUpdate?> GetPendingAsync(CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); lock (_gate) return ValueTask.FromResult(_pending); }
    /// <summary>完整响应完成后只更新原准确候选的就绪状态与期限，不提前发布配置。</summary>
    public ValueTask ReadyAsync(UaPendingConfigurationUpdate update, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var current = Require(update.UpdateId);
            if (current.IsApplied || update.IsApplied || update.ResponsePending || current.NewVersion != update.NewVersion || current.PreviousVersion != update.PreviousVersion)
                throw new UaException(UaStatusCodes.BadInvalidState, "The test update readiness transition is invalid.");
            _pending = update;
        }
        return ValueTask.CompletedTask;
    }
    /// <summary>准确身份的重复应用不会再次计数，错误身份不能接管事务。</summary>
    public ValueTask ApplyPendingAsync(Guid updateId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var pending = Require(updateId); if (pending.IsApplied) return ValueTask.CompletedTask;
            if (pending.ResponsePending) throw new UaException(UaStatusCodes.BadInvalidState, "The test update has not completed its response.");
            if (FailApply) throw new UaException(UaStatusCodes.BadConfigurationError, "The durable test configuration could not be applied.");
            _active = _candidate!; _pending = pending with { IsApplied = true }; ApplyCalls++;
        }
        return ValueTask.CompletedTask;
    }
    /// <summary>只有准确已应用身份可以确认，确认不再次发布文件。</summary>
    public ValueTask ConfirmAsync(Guid updateId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!Require(updateId).IsApplied) throw new UaException(UaStatusCodes.BadInvalidState, "The test update is not applied.");
            _pending = null; _previous = null; _candidate = null; ConfirmCalls++;
        }
        return ValueTask.CompletedTask;
    }
    /// <summary>失败保留旧文件与候选，重试同一身份成功后才释放事务。</summary>
    public ValueTask RevertAsync(Guid updateId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _ = Require(updateId);
            if (FailRevert) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The test rollback store is unavailable.");
            _active = _previous!; _pending = null; _previous = null; _candidate = null; RevertCalls++;
        }
        return ValueTask.CompletedTask;
    }
    /// <summary>所有持久操作都核对准确身份，不把另一事务当作幂等重试。</summary>
    private UaPendingConfigurationUpdate Require(Guid id) => _pending is { } pending && pending.UpdateId == id ? pending
        : throw new UaException(UaStatusCodes.BadInvalidState, "The durable test update identifier is invalid.");
    /// <summary>示例正文为真实标准文件类型，Body承载应用配置ExtensionObject。</summary>
    internal static byte[] Encode(uint version, string uri) => UaMessageEncoding.EncodeExtension(new UABinaryFileDataType
    {
        Namespaces = new[] { UaBinarySchema.UaNamespaceUri },
        Body = new(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new ApplicationConfigurationDataType
        {
            ConfigurationVersion = version,
            ApplicationIdentity = new() { ApplicationUri = uri, ApplicationNames = new[] { new UaLocalizedText("Configuration file test") } }
        }))
    }).Body!;
    /// <summary>完整源生成解码同时验证文件外壳和Body，非法正文不会被当作任意字节成功。</summary>
    internal static ApplicationConfigurationDataType Decode(ReadOnlyMemory<byte> bytes)
    {
        var file = UaMessageEncoding.DecodeExtension(new(new(UaBinaryEncodingIds.UABinaryFileDataType), (byte)UaExtensionObjectEncodings.Binary, bytes.ToArray())) as UABinaryFileDataType;
        return file?.Body.Value is UaExtensionObject body && UaMessageEncoding.DecodeExtension(body) is ApplicationConfigurationDataType value ? value
            : throw new UaException(UaStatusCodes.BadDecodingError, "The test file has no application configuration body.");
    }
}
