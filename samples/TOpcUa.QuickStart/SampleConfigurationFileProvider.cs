using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>示例应用身份配置提供者，以独占租约和原子文件展示持久确认及回滚，不修改系统目录。</summary>
internal sealed class SampleConfigurationFileProvider : IUaRecoverableConfigurationFileProvider, IDisposable
{
    /// <summary>示例只存应用名称，完整二进制文件及日志分别受固定字节预算限制。</summary>
    private const int MaximumFileBytes = 256 * 1024, MaximumJournalBytes = 2 * 1024 * 1024;
    /// <summary>应用配置文件目录由宿主显式指定，与证书目录分开管理。</summary>
    private readonly string _path;
    /// <summary>同一配置文件同时只能有一个提供者拥有，重挂必须先停止旧服务器并释放租约。</summary>
    private readonly FileStream _lease;
    /// <summary>异步持久操作串行，读取只取得不可变生效快照。</summary>
    private readonly SemaphoreSlim _operation = new(1, 1);
    /// <summary>磁盘原子替换成功后才发布新记录，不在原记录数组上原地写入。</summary>
    private SampleConfigurationFileState _state;
    /// <summary>版本从实际生效标准正文读取，不把候选版本当作当前值。</summary>
    public uint CurrentVersion => Decode(Volatile.Read(ref _state).Active).ConfigurationVersion;
    /// <summary>时间与同一原子持久代次发布。</summary>
    public DateTime LastUpdateTime => Volatile.Read(ref _state).LastUpdateTimeUtc;
    /// <summary>示例明确演示确认后才清除旧配置。</summary>
    public bool RequiresConfirmation => true;
    /// <summary>示例只配置应用名称，端点与证书组配额不被伪造成可用能力。</summary>
    public UaApplicationConfigurationCapabilities Capabilities { get; } = new();

    /// <summary>读取有界持久记录并取得独占租约；无记录时创建初始标准正文，首次暂存时才写文件。</summary>
    internal SampleConfigurationFileProvider(string path)
    {
        _path = Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _lease = new(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(_path))
            {
                if (new FileInfo(_path).Length > MaximumJournalBytes) throw new InvalidDataException("The sample configuration journal exceeds its limit.");
                _state = JsonSerializer.Deserialize(File.ReadAllBytes(_path), SampleConfigurationFileJson.Default.SampleConfigurationFileState)
                    ?? throw new InvalidDataException("The sample configuration journal is empty.");
                ValidateState(_state);
            }
            else _state = new() { Active = Encode(1, "Initial application"), LastUpdateTimeUtc = DateTime.UtcNow };
        }
        catch { _lease.Dispose(); throw; }
    }

    /// <summary>返回不可变代次的正文，驱动随后为文件句柄取得独占副本。</summary>
    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult<ReadOnlyMemory<byte>>(Volatile.Read(ref _state).Active); }
    /// <summary>只验证所选应用身份，不支持的目标逐项拒绝；应用URI不能与现有证书身份分离。</summary>
    public ValueTask<UaConfigurationUpdatePlan> ValidateAsync(ReadOnlyMemory<byte> configuration, ReadOnlyMemory<ConfigurationUpdateTargetType> targets, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); var value = Decode(configuration); var statuses = new uint[targets.Length];
        if (value.ApplicationIdentity?.ApplicationUri != SampleSecurity.ServerApplicationUri || value.ApplicationIdentity.ApplicationNames is not { Length: > 0 })
            throw new UaException(UaStatusCodes.BadInvalidArgument, "The sample configuration requires its original application URI and a name.");
        for (var index = 0; index < targets.Length; index++)
            if (targets.Span[index].Path != "ApplicationIdentity" || targets.Span[index].UpdateType != ConfigurationUpdateType.Replace) statuses[index] = UaStatusCodes.BadNotSupported;
        return ValueTask.FromResult(new UaConfigurationUpdatePlan { NewVersion = value.ConfigurationVersion, TargetResults = statuses });
    }
    /// <summary>本提供者固定要求确认，不能绕过持久事务直接发布文件。</summary>
    public ValueTask ApplyAsync(ReadOnlyMemory<byte> configuration, ReadOnlyMemory<ConfigurationUpdateTargetType> targets, CancellationToken cancellationToken = default)
        => throw new UaException(UaStatusCodes.BadInvalidState, "The sample provider requires a durable update transaction.");
    /// <summary>暂存时只合并已选择的应用身份，候选中的端点、证书和其它内容保持原生效值。</summary>
    public async ValueTask StageAsync(UaPendingConfigurationUpdate update, ReadOnlyMemory<byte> configuration, ReadOnlyMemory<ConfigurationUpdateTargetType> targets, CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state.Pending != null) throw new UaException(UaStatusCodes.BadTransactionPending, "A sample configuration update is already pending.");
            if (update.UpdateId == Guid.Empty || update.UpdateId == _state.LastConfirmedId || update.UpdateId == _state.LastRevertedId)
                throw new UaException(UaStatusCodes.BadInvalidState, "The sample configuration update identifier cannot be reused.");
            var current = Decode(_state.Active); var proposed = Decode(configuration);
            if (current.ConfigurationVersion != update.PreviousVersion || proposed.ConfigurationVersion != update.NewVersion || targets.IsEmpty
                || targets.ToArray().Any(target => target.Path != "ApplicationIdentity" || target.UpdateType != ConfigurationUpdateType.Replace))
                throw new UaException(UaStatusCodes.BadInvalidState, "The sample configuration transaction is inconsistent.");
            current.ConfigurationVersion = proposed.ConfigurationVersion; current.ApplicationIdentity = proposed.ApplicationIdentity;
            var candidate = Wrap(current);
            await SaveAsync(_state with { Previous = _state.Active, Candidate = candidate, Pending = update }, cancellationToken).ConfigureAwait(false);
        }
        finally { _operation.Release(); }
    }
    /// <summary>重建提供者后由驱动在监听前读取同一持久身份与确认期限。</summary>
    public ValueTask<UaPendingConfigurationUpdate?> GetPendingAsync(CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Volatile.Read(ref _state).Pending); }
    /// <summary>只将准确未应用候选标记为已完整回包，不改变配置正文。</summary>
    public async ValueTask ReadyAsync(UaPendingConfigurationUpdate update, CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Require(update.UpdateId);
            if (current.IsApplied || update.IsApplied || update.ResponsePending || current.NewVersion != update.NewVersion || current.PreviousVersion != update.PreviousVersion)
                throw new UaException(UaStatusCodes.BadInvalidState, "The sample configuration readiness transition is invalid.");
            await SaveAsync(_state with { Pending = update }, cancellationToken).ConfigureAwait(false);
        }
        finally { _operation.Release(); }
    }
    /// <summary>应用与IsApplied在同一磁盘替换中提交，重复应用准确身份不会再次改变版本。</summary>
    public async ValueTask ApplyPendingAsync(Guid updateId, CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pending = Require(updateId); if (pending.IsApplied) return;
            if (pending.ResponsePending || pending.ApplyAtUtc > DateTime.UtcNow) throw new UaException(UaStatusCodes.BadInvalidState, "The sample configuration is not ready to apply.");
            await SaveAsync(_state with { Active = _state.Candidate!, Pending = pending with { IsApplied = true }, LastUpdateTimeUtc = DateTime.UtcNow }, cancellationToken).ConfigureAwait(false);
        }
        finally { _operation.Release(); }
    }
    /// <summary>确认只删除原准确事务的回滚材料，已确认相同身份的重试由驱动保持幂等。</summary>
    public async ValueTask ConfirmAsync(Guid updateId, CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state.Pending == null && updateId != Guid.Empty && _state.LastConfirmedId == updateId) return;
            if (!Require(updateId).IsApplied) throw new UaException(UaStatusCodes.BadInvalidState, "The sample configuration update has not been applied.");
            await SaveAsync(_state with { Previous = null, Candidate = null, Pending = null, LastConfirmedId = updateId }, cancellationToken).ConfigureAwait(false);
        }
        finally { _operation.Release(); }
    }
    /// <summary>失败保留整份原记录，成功把旧文件与清除事务一同原子提交。</summary>
    public async ValueTask RevertAsync(Guid updateId, CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state.Pending == null && updateId != Guid.Empty && _state.LastRevertedId == updateId) return;
            _ = Require(updateId);
            await SaveAsync(_state with { Active = _state.Previous!, Previous = null, Candidate = null, Pending = null, LastRevertedId = updateId, LastUpdateTimeUtc = DateTime.UtcNow }, cancellationToken).ConfigureAwait(false);
        }
        finally { _operation.Release(); }
    }
    /// <summary>每个持久操作只接受准确身份，不能用其它Guid确认或回滚当前事务。</summary>
    private UaPendingConfigurationUpdate Require(Guid id) => _state.Pending is { } pending && pending.UpdateId == id ? pending
        : throw new UaException(UaStatusCodes.BadInvalidState, "The sample configuration update identifier is unknown.");
    /// <summary>重建前同时校验三份标准正文、版本、期限及回执，残缺日志不能作为可恢复事务发布。</summary>
    private static void ValidateState(SampleConfigurationFileState state)
    {
        var active = Decode(state.Active);
        if (state.LastUpdateTimeUtc.Kind != DateTimeKind.Utc || state.LastConfirmedId != Guid.Empty && state.LastConfirmedId == state.LastRevertedId)
            throw new InvalidDataException("The sample configuration journal has invalid timestamps or receipts.");
        if (state.Pending is not { } pending)
        {
            if (state.Previous != null || state.Candidate != null) throw new InvalidDataException("The sample configuration journal contains orphaned rollback files.");
            return;
        }
        if (state.Previous == null || state.Candidate == null || pending.UpdateId == Guid.Empty || pending.UpdateId == state.LastConfirmedId
            || pending.UpdateId == state.LastRevertedId || pending.NewVersion == pending.PreviousVersion || pending.ApplyAtUtc.Kind != DateTimeKind.Utc
            || pending.ResponsePending && pending.IsApplied || pending.RevertAtUtc is { } deadline && (deadline.Kind != DateTimeKind.Utc || deadline < pending.ApplyAtUtc)
            || Decode(state.Previous).ConfigurationVersion != pending.PreviousVersion || Decode(state.Candidate).ConfigurationVersion != pending.NewVersion
            || active.ConfigurationVersion != (pending.IsApplied ? pending.NewVersion : pending.PreviousVersion))
            throw new InvalidDataException("The sample configuration journal has inconsistent transaction files or metadata.");
    }
    /// <summary>同目录临时文件刷新后原子替换，成功之后才发布内存代次，失败删除本次临时文件。</summary>
    private async ValueTask SaveAsync(SampleConfigurationFileState candidate, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(candidate, SampleConfigurationFileJson.Default.SampleConfigurationFileState);
        if (bytes.Length > MaximumJournalBytes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The sample configuration journal exceeds its byte limit.");
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            { await stream.WriteAsync(bytes, token).ConfigureAwait(false); await stream.FlushAsync(token).ConfigureAwait(false); stream.Flush(true); }
            token.ThrowIfCancellationRequested(); File.Move(temporary, _path, true); Volatile.Write(ref _state, candidate);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    /// <summary>示例标准正文只改变应用名称，其它配置目标不被顺带替换。</summary>
    internal static byte[] Encode(uint version, string name) => Wrap(new ApplicationConfigurationDataType
    {
        ConfigurationVersion = version,
        ApplicationIdentity = new() { ApplicationUri = SampleSecurity.ServerApplicationUri, ApplicationNames = new[] { new UaLocalizedText(name) } }
    });
    /// <summary>文件外壳与结构体均由静态Binary codec编码。</summary>
    private static byte[] Wrap(ApplicationConfigurationDataType value) => UaMessageEncoding.EncodeExtension(new UABinaryFileDataType
    {
        Namespaces = new[] { UaBinarySchema.UaNamespaceUri },
        Body = new(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(value))
    }, Limits()).Body!;
    /// <summary>文件和Body必须完整通过有界源生成解码，不接受任意JSON或不匹配的结构正文。</summary>
    internal static ApplicationConfigurationDataType Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaximumFileBytes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The sample configuration file exceeds its byte limit.");
        var file = UaMessageEncoding.DecodeExtension(new(new(UaBinaryEncodingIds.UABinaryFileDataType), (byte)UaExtensionObjectEncodings.Binary, bytes.ToArray()), Limits()) as UABinaryFileDataType;
        return file?.Body.Value is UaExtensionObject body && UaMessageEncoding.DecodeExtension(body, Limits()) is ApplicationConfigurationDataType value ? value
            : throw new UaException(UaStatusCodes.BadDecodingError, "The sample configuration file has no application configuration body.");
    }
    /// <summary>文件预算同时约束数组、字符串和消息深度。</summary>
    private static UaEncodingLimits Limits() => new(MaximumFileBytes, MaximumFileBytes, 128);
    /// <summary>宿主必须先等待服务器停止，再释放提供者的独占存储租约。</summary>
    public void Dispose() => _lease.Dispose();
}
