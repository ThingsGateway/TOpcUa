using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TUtility;

namespace TOpcUa;

/// <summary>标准应用配置文件，复用Session文件引擎并拥有版本、持久确认及延迟应用的协议状态。</summary>
public sealed class UaConfigurationFile : IUaOpenFileOwner
{
    /// <summary>配置事务准入与模型所有权由同一配置管理器仲裁。</summary>
    private readonly UaServerConfiguration _configuration;
    /// <summary>真实Session、单调时钟和停止生命周期均来自当前服务器。</summary>
    private readonly UaServer _server;
    /// <summary>固定预算只在启用时验证，普通服务器不创建配置文件对象。</summary>
    private readonly UaConfigurationFileOptions _options;
    /// <summary>宿主拥有提供者，驱动停止只等待自己的调用退出。</summary>
    private readonly IUaConfigurationFileProvider _provider;
    /// <summary>确认或中断会话的更新必须有持久候选和旧配置。</summary>
    private readonly IUaRecoverableConfigurationFileProvider? _recoverable;
    /// <summary>确认策略在安装时固定，不能在事务中途改变。</summary>
    private readonly bool _requiresConfirmation;
    /// <summary>能力数组在安装时独占复制，后继宿主修改不改变已发布合同。</summary>
    private readonly UaApplicationConfigurationCapabilities _capabilities;
    /// <summary>短锁保护句柄与排期，不在锁内等待或调用宿主。</summary>
    private readonly object _gate = new();
    /// <summary>提供者读取、验证、应用、确认和恢复串行，避免跨await持有监视器。</summary>
    private readonly SemaphoreSlim _operation = new(1, 1);
    /// <summary>真实I/O期间的Busy阻止空闲维护提前关闭仍在工作的句柄。</summary>
    private readonly Dictionary<uint, (UaOpenFile File, long LastActivity, int Busy)> _handles = new();
    /// <summary>共享引擎持有标准属性及写者标记，节点归模型安装事务。</summary>
    private readonly UaFileObject _file;
    /// <summary>生命周期取消独立于响应后的客户端请求，服务器停止时取消提供者工作。</summary>
    private readonly CancellationTokenSource _lifetime = new();
    /// <summary>迟到回调仍使用保存令牌，不重新读取已释放的令牌源。</summary>
    private readonly CancellationToken _lifetimeToken;
    /// <summary>只有真实文件或待完成事务才创建单次调度，空闲实例不运行轮询。</summary>
    private TimerX? _timer;
    /// <summary>写者取得的配置独占预留，在流退出且无待确认事务后才释放。</summary>
    private object? _reservation;
    /// <summary>提交与流退役之间保持独占，不让关闭回调过早放行证书事务。</summary>
    private bool _transitioning;
    /// <summary>持久事务的准确身份与期限，候选正文由提供者持久拥有。</summary>
    private UaPendingConfigurationUpdate? _pending;
    /// <summary>延迟更新先等待完整响应，发送失败沿同一TimerX路径放弃持久候选。</summary>
    private bool _waitingForResponse, _abandonPending;
    /// <summary>只有本实例确认完整响应成功后才允许持久候选转为可应用；重启不能推测曾经回包成功。</summary>
    private bool _readyPending;
    /// <summary>中断更新的期限从完整响应完成时计算，不被提供者暂存或同批其它方法提前消耗。</summary>
    private TimeSpan _restartDelay, _revertDelay;
    /// <summary>仅延迟应用保留发起上下文用于实际提交审计；重启恢复不虚构已消失的远端身份。</summary>
    private UaMethodContext? _pendingAudit;
    /// <summary>记录已确认身份，使同一服务器中的重复确认幂等且不能误确认后继事务。</summary>
    private Guid _lastConfirmed;
    /// <summary>句柄终生不回绕复用，耗尽后准确报告资源不足。</summary>
    private uint _lastHandle;
    /// <summary>停止先关闭准入，多个停止调用共享真实排空任务。</summary>
    private bool _stopped;
    /// <summary>停止任务包含取消回调、提供者操作及真实流释放。</summary>
    private Task? _stopTask;
    /// <summary>后台失败保持可观察，回滚失败继续保留事务并允许后继重试。</summary>
    private Exception? _lastBackgroundError;
    /// <summary>流释放异常单独计数，不能把尚未退出的资源算作已释放。</summary>
    private long _closeFailures;
    /// <summary>后台存储失败的重试下限以毫秒计，避免在已过期限上形成忙循环。</summary>
    private const int BackgroundRetryMilliseconds = 1000;

    /// <summary>标准应用配置文件实例身份。</summary>
    public UaNodeId NodeId => UaConfigurationFileIds.Instance;
    /// <summary>实际未释放的文件资源数，包括正在打开和关闭的流。</summary>
    public int OpenCount { get { lock (_gate) return _handles.Count; } }
    /// <summary>当前等待应用或确认的准确事务身份；空表示没有持久事务。</summary>
    public Guid? PendingUpdateId { get { lock (_gate) return _pending?.UpdateId; } }
    /// <summary>最近一次后台应用或回滚异常，宿主可以观察真实失败并处理其配置存储。</summary>
    public Exception? LastBackgroundError => Volatile.Read(ref _lastBackgroundError);
    /// <summary>真实文件释放失败累计值。</summary>
    public long CloseFailureCount => Interlocked.Read(ref _closeFailures);

    /// <summary>启用前验证预算、固定能力和确认合同，不在构造阶段同步等待宿主异步代码。</summary>
    internal UaConfigurationFile(UaServerConfiguration configuration, UaServer server, UaConfigurationFileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options.Provider);
        if (options.MaximumBytes is < 1 or > 64 * 1024 * 1024 || options.MaximumBlockBytes < 1 || options.MaximumBlockBytes > options.MaximumBytes
            || options.MaximumOpenFiles is < 1 or > 256 || options.MaximumTargets is < 1 or > 4096 || options.MaximumTargetPathCharacters is < 1 or > 65536
            || options.ActivityTimeout < TimeSpan.Zero || options.ActivityTimeout > TimeSpan.FromDays(1)
            || options.MaximumTransitionDelay <= TimeSpan.Zero || options.MaximumTransitionDelay > TimeSpan.FromDays(30))
            throw new ArgumentOutOfRangeException(nameof(options), "The configuration file budgets are invalid.");
        _configuration = configuration; _server = server; _options = options; _provider = options.Provider;
        _recoverable = options.Provider as IUaRecoverableConfigurationFileProvider; _requiresConfirmation = _provider.RequiresConfirmation;
        if (_requiresConfirmation && _recoverable == null) throw new ArgumentException("Confirmation requires a durable configuration provider.", nameof(options));
        var capabilities = _provider.Capabilities ?? throw new ArgumentException("Configuration capabilities are required.", nameof(options));
        if (capabilities.SupportedDataType.IsNull || capabilities.AvailableNetworks.Length > options.MaximumTargets || capabilities.SecurityPolicyUris.Length > options.MaximumTargets
            || capabilities.UserTokenTypes.Length > options.MaximumTargets || capabilities.CertificateTypes.Length > options.MaximumTargets || capabilities.CertificateGroupPurposes.Length > options.MaximumTargets)
            throw new ArgumentException("The configuration capabilities exceed their limits.", nameof(options));
        _capabilities = capabilities with
        {
            AvailableNetworks = capabilities.AvailableNetworks.ToArray(),
            SecurityPolicyUris = capabilities.SecurityPolicyUris.ToArray(),
            CertificateTypes = capabilities.CertificateTypes.ToArray(),
            CertificateGroupPurposes = capabilities.CertificateGroupPurposes.ToArray(),
            UserTokenTypes = capabilities.UserTokenTypes.ToArray().Select(static value => value == null ? throw new ArgumentException("A user token policy is null.", nameof(options))
                : new UserTokenPolicy
                {
                    PolicyId = value.PolicyId,
                    TokenType = value.TokenType,
                    IssuedTokenType = value.IssuedTokenType,
                    IssuerEndpointUrl = value.IssuerEndpointUrl,
                    SecurityPolicyUri = value.SecurityPolicyUri
                }).ToArray()
        };
        _lifetimeToken = _lifetime.Token;
        _file = new(new(string.Empty, false, 0, true, DateTime.MinValue), "ApplicationConfigurationFile", NodeId);
    }

    /// <summary>完整四级模型加入同一安装事务，未配置提供者时仍保留标准类型和声明。</summary>
    internal static void AppendModel(UaConfigurationFile? instance, List<UaNode> nodes, List<UaModelReference> references)
    {
        foreach (var method in UaConfigurationFileDeclarations.MethodTypes)
        {
            var signature = Declaration(method); nodes.Add(new(method.Id, NodeClass.Method, new(0, method.Name + "MethodType"), new(method.Name + "MethodType")));
            nodes.Add(signature.CreateArgumentsNode(method.InputId, true)); references.Add(new(method.Id, UaNodeIds.HasProperty, method.InputId));
            if (!method.OutputId.IsNull) { nodes.Add(signature.CreateArgumentsNode(method.OutputId, false)); references.Add(new(method.Id, UaNodeIds.HasProperty, method.OutputId)); }
        }
        foreach (var layout in UaConfigurationFileDeclarations.Layouts)
        {
            var active = layout.Name == "Instance"; if (active && instance == null) continue;
            var type = layout.Name is "Type" or "ApplicationType"; var name = type ? layout.Name == "Type" ? "ConfigurationFileType" : "ApplicationConfigurationFileType" : "ConfigurationFile";
            var parent = layout.Name switch
            {
                "Type" => UaNodeIds.FileType,
                "ApplicationType" => UaConfigurationFileIds.Type,
                "Declaration" => UaServerConfigurationIds.TypeId,
                _ => UaServerConfigurationIds.InstanceId
            };
            var root = new UaNode(layout.Id, type ? NodeClass.ObjectType : NodeClass.Object, new(0, name), new(name),
                typeDefinition: type ? default : UaConfigurationFileIds.ApplicationType, options: Access());
            nodes.Add(root); references.Add(new(parent, type ? UaNodeIds.HasSubtype : UaNodeIds.HasComponent, layout.Id));
            if (active) { instance!._file.Nodes.Add(root); references.Add(new(UaServerConfigurationIds.InstanceId, UaNodeIds.HasEventSource, layout.Id)); }
            if (layout.Name == "Declaration") references.Add(new(layout.Id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
            foreach (var property in layout.Properties)
            {
                Func<UaDataValue> reader;
                if (active)
                {
                    var propertyName = property.Name;
                    reader = () => instance!.ReadProperty(propertyName);
                }
                else reader = DeclarationValue;
                var node = new UaNode(property.Id, NodeClass.Variable, new(0, property.Name), new(property.Name), property.DataType,
                    valueRank: property.ValueRank, typeDefinition: UaNodeIds.PropertyType,
                    options: Access() with { ValueReader = reader });
                nodes.Add(node); references.Add(new(layout.Id, UaNodeIds.HasProperty, property.Id));
                if (active) { instance!._file.Nodes.Add(node); instance._file.Properties.Add(property.Name, node); }
                else references.Add(new(property.Id, UaNodeIds.HasModellingRule, property.Name is "MimeType" or "MaxByteStringLength" or "LastModifiedTime" ? UaNodeIds.ModellingRuleOptional : UaNodeIds.ModellingRuleMandatory));
            }
            foreach (var method in layout.Methods)
            {
                var signature = active ? new UaMethod(method.Inputs, method.Outputs, (context, token) => instance!.InvokeAsync(method, context, token)) : Declaration(method);
                UaFileModel.AppendMethod(nodes, references, layout.Id, method.Id, method.InputId, method.OutputId, method.Name, signature, Access());
                if (!active) references.Add(new(method.Id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
            }
        }
    }

    /// <summary>类型声明方法不能执行实例副作用。</summary>
    private static UaMethod Declaration(UaConfigurationFileMethod method) => new(method.Inputs, method.Outputs,
        static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
    { Executable = false };
    /// <summary>配置正文可能含私钥及凭据，所有文件方法要求真实SecurityAdmin、Session与加密通道。</summary>
    private static UaNodeOptions Access() => new()
    {
        AccessRestrictions = AccessRestrictionType.SessionRequired | AccessRestrictionType.SigningRequired | AccessRestrictionType.EncryptionRequired,
        RolePermissions = new[] { new RolePermissionType { RoleId = UaRoleIds.SecurityAdmin, Permissions = UaRolePermissions.All } }
    };
    /// <summary>无实例的属性只声明合同，不读取宿主配置或制造可用值。</summary>
    private static UaDataValue DeclarationValue() => new(null, UaStatusCodes.BadOutOfService);
    /// <summary>Size按标准明确不支持，其他属性不从未验证的写候选推测当前配置。</summary>
    private UaDataValue ReadProperty(string name)
    {
        if (name == "Size") return new(null, UaStatusCodes.BadNotSupported);
        var value = name switch
        {
            "Writable" or "UserWritable" => UaVariant.FromBoolean(true),
            "OpenCount" => UaVariant.FromUInt16(checked((ushort)OpenCount)),
            "MimeType" => new(UaBuiltInType.String, "application/octet-stream"),
            "MaxByteStringLength" => UaVariant.FromUInt32((uint)_options.MaximumBlockBytes),
            "LastModifiedTime" or "LastUpdateTime" => UaVariant.FromDateTime(_provider.LastUpdateTime),
            "CurrentVersion" => UaVariant.FromUInt32(_provider.CurrentVersion),
            "ActivityTimeout" => new(UaBuiltInType.Double, _options.ActivityTimeout.TotalMilliseconds),
            "SupportedDataType" => new(UaBuiltInType.NodeId, _capabilities.SupportedDataType),
            "AvailableNetworks" => new(UaBuiltInType.String, _capabilities.AvailableNetworks.ToArray(), true),
            "AvailablePorts" => new(UaBuiltInType.String, _capabilities.AvailablePorts),
            "MaxEndpoints" => UaVariant.FromUInt16(_capabilities.MaxEndpoints),
            "MaxCertificateGroups" => UaVariant.FromUInt16(_capabilities.MaxCertificateGroups),
            "SecurityPolicyUris" => new(UaBuiltInType.String, _capabilities.SecurityPolicyUris.ToArray(), true),
            "UserTokenTypes" => new(UaBuiltInType.ExtensionObject, _capabilities.UserTokenTypes.ToArray().Select(static value => UaMessageEncoding.EncodeExtension(value)).ToArray(), true),
            "CertificateTypes" => new(UaBuiltInType.NodeId, _capabilities.CertificateTypes.ToArray(), true),
            "CertificateGroupPurposes" => new(UaBuiltInType.NodeId, _capabilities.CertificateGroupPurposes.ToArray(), true),
            _ => throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The configuration file property is unknown.")
        };
        return new(value);
    }

    /// <summary>方法先退出接收及Session锁，真实提供者异步工作不能阻塞原接收管线。</summary>
    private async ValueTask<CallMethodResult> InvokeAsync(UaConfigurationFileMethod method, UaMethodContext context, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken); token = linked.Token;
        if (context.ObjectId != NodeId || context.MethodId != method.Id) throw new UaException(UaStatusCodes.BadMethodInvalid, "The configuration file method requires its standard instance.");
        _configuration.RequireTrustContext(context, token);
        if (context.User is not { } user || user.SessionToken.IsNull) throw new UaException(UaStatusCodes.BadSessionIdInvalid, "Configuration files require an authenticated session.");
        var session = _server.FindSession(user.SessionToken);
        if (method.Name == "Open") return await OpenAsync(session, (UaFileOpenMode)context.InputArguments.Span[0].GetByte(), context, token).ConfigureAwait(false);
        if (method.Name == "ConfirmUpdate") return await ConfirmAsync((Guid)context.InputArguments.Span[0].Value!, context, token).ConfigureAwait(false);
        var file = Acquire(session, context.InputArguments.Span[0].GetUInt32());
        try
        {
            if (method.Name == "CloseAndUpdate") return await UpdateAsync(file, context, token).ConfigureAwait(false);
            var standard = method.Name switch
            {
                "Close" => UaNodeIds.FileTypeClose,
                "Read" => UaNodeIds.FileTypeRead,
                "Write" => UaNodeIds.FileTypeWrite,
                "GetPosition" => UaNodeIds.FileTypeGetPosition,
                "SetPosition" => UaNodeIds.FileTypeSetPosition,
                _ => throw new UaException(UaStatusCodes.BadMethodInvalid, "The configuration file operation is unknown.")
            };
            return await file.InvokeAsync(standard, context.InputArguments, _options.MaximumBlockBytes, _options.MaximumBytes, token).ConfigureAwait(false);
        }
        finally { ReleaseActivity(file); }
    }

    /// <summary>写者先保留配置独占，再登记Session资源；打开失败必须沿真实文件引擎归还预留。</summary>
    private async ValueTask<CallMethodResult> OpenAsync(UaServerSession session, UaFileOpenMode mode, UaMethodContext context, CancellationToken token)
    {
        if (mode != UaFileOpenMode.Read && mode != (UaFileOpenMode.Write | UaFileOpenMode.EraseExisting))
            throw new UaException(UaStatusCodes.BadInvalidArgument, "A configuration file must be opened for reading or erased writing.");
        var writing = (mode & UaFileOpenMode.Write) != 0; object? reservation = null; UaOpenFile? file = null;
        if (writing) reservation = _configuration.ReserveConfigurationFile(context, token);
        try
        {
            lock (session.Gate)
            {
                RequireSession(session);
                lock (_gate)
                {
                    RequireActive();
                    if (_file.HasWriter || writing && (_handles.Count != 0 || _pending != null || _transitioning))
                        throw new UaException(UaStatusCodes.BadInvalidState, "The configuration file has conflicting access or a pending update.");
                    if (_handles.Count >= _options.MaximumOpenFiles || _lastHandle == uint.MaxValue)
                        throw new UaException(UaStatusCodes.BadResourceUnavailable, "The configuration file handle limit was reached.");
                    file = new(this, ++_lastHandle, _file, session, mode); _handles.Add(file.Handle, (file, _server.TimeProvider.GetTimestamp(), 1));
                    if (writing) { _reservation = reservation; reservation = null; _file.HasWriter = true; }
                    (session.OpenFiles ??= new()).Add(file); _file.OpenCount++;
                }
            }
            await file.OpenAsync(_options.MaximumBytes, token).ConfigureAwait(false); _configuration.RequireTrustContext(context, token);
            return new() { OutputArguments = new[] { UaVariant.FromUInt32(file.Handle) } };
        }
        catch { if (file != null) await file.Retire().ConfigureAwait(false); throw; }
        finally { if (reservation != null) _configuration.ReleaseConfigurationFile(reservation); if (file != null) ReleaseActivity(file); }
    }

    /// <summary>准确句柄和Session共同授予I/O能力；活动计数保证空闲关闭不误伤在途调用。</summary>
    private UaOpenFile Acquire(UaServerSession session, uint handle)
    {
        lock (session.Gate)
        {
            RequireSession(session);
            lock (_gate)
            {
                RequireActive();
                if (!_handles.TryGetValue(handle, out var entry) || !ReferenceEquals(entry.File.Session, session))
                    throw new UaException(UaStatusCodes.BadInvalidState, "The configuration file handle is unknown or belongs to another session.");
                _handles[handle] = (entry.File, _server.TimeProvider.GetTimestamp(), entry.Busy + 1); return entry.File;
            }
        }
    }
    /// <summary>每次真实方法完成重新计算单调空闲期限，已经释放的句柄不再进入排期。</summary>
    private void ReleaseActivity(UaOpenFile file)
    {
        lock (_gate)
        {
            if (_handles.TryGetValue(file.Handle, out var entry)) _handles[file.Handle] = (entry.File, _server.TimeProvider.GetTimestamp(), entry.Busy - 1);
            ScheduleLocked();
        }
    }

    /// <summary>只有读快照调用宿主，复制后的缓冲独归文件引擎；写者从空文件开始。</summary>
    async ValueTask<Stream> IUaOpenFileOwner.OpenStreamAsync(UaOpenFile file, CancellationToken token)
    {
        if ((file.Mode & UaFileOpenMode.Write) != 0) return new MemoryStream();
        await _operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var data = await _provider.ReadAsync(token).ConfigureAwait(false); token.ThrowIfCancellationRequested();
            if (data.Length > _options.MaximumBytes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The configuration snapshot exceeds its byte limit.");
            return new MemoryStream(data.ToArray(), false);
        }
        finally { _operation.Release(); }
    }

    /// <summary>全部验证在文件串行门内，CloseAndUpdate无论成功或失败都关闭有效写句柄。</summary>
    private async ValueTask<CallMethodResult> UpdateAsync(UaOpenFile file, UaMethodContext context, CancellationToken token)
    {
        if ((file.Mode & UaFileOpenMode.Write) == 0) throw new UaException(UaStatusCodes.BadInvalidState, "Only a write handle can update configuration.");
        await _operation.WaitAsync(token).ConfigureAwait(false); CallMethodResult? result = null; var deferredApply = false; var oldVersion = _provider.CurrentVersion;
        try
        {
            lock (_gate)
            {
                RequireActive();
                if (!_handles.TryGetValue(file.Handle, out var entry) || !ReferenceEquals(file, entry.File))
                    throw new UaException(UaStatusCodes.BadInvalidState, "The configuration writer has already closed.");
                _transitioning = true;
            }
            await file.CommitAsync(async (stream, cancellation) =>
            {
                _configuration.RequireTrustContext(context, cancellation);
                var arguments = context.InputArguments; var version = arguments.Span[1].GetUInt32(); var targets = Targets(arguments.Span[2]);
                var revert = Duration(arguments.Span[3]); var restart = Duration(arguments.Span[4]);
                if (version != _provider.CurrentVersion) throw new UaException(UaStatusCodes.BadInvalidState, "The configuration version has changed.");
                lock (_gate) if (_pending != null) throw new UaException(UaStatusCodes.BadInvalidState, "A configuration update is pending.");
                var bytes = new byte[checked((int)stream.Length)]; await stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
                var plan = await _provider.ValidateAsync(bytes, targets, cancellation).ConfigureAwait(false)
                    ?? throw new UaException(UaStatusCodes.BadInternalError, "The configuration provider returned no validation plan.");
                var statuses = plan.TargetResults.IsEmpty ? new uint[targets.Length] : plan.TargetResults.ToArray();
                if (statuses.Length != targets.Length) throw new UaException(UaStatusCodes.BadInternalError, "The configuration target result count is invalid.");
                if (Array.Exists(statuses, static status => status != UaStatusCodes.Good)) { result = Updated(statuses, 0, Guid.Empty, UaStatusCodes.Uncertain); return; }
                if (plan.NewVersion == version) throw new UaException(UaStatusCodes.BadInternalError, "A configuration update must change its version.");
                if (plan.InterruptsSessions && _recoverable == null) throw new UaException(UaStatusCodes.BadNotSupported, "An interrupting update requires a durable configuration provider.");
                _configuration.RequireTrustContext(context, cancellation);
                if (_provider.CurrentVersion != version) throw new UaException(UaStatusCodes.BadInvalidState, "The configuration version changed during validation.");
                if (_requiresConfirmation || plan.InterruptsSessions)
                {
                    var now = _server.TimeProvider.GetUtcNow().UtcDateTime; var applyAt = now + (plan.InterruptsSessions ? restart : TimeSpan.Zero);
                    var pending = new UaPendingConfigurationUpdate(Guid.NewGuid(), version, plan.NewVersion, applyAt,
                        _requiresConfirmation && revert > TimeSpan.Zero ? applyAt + revert : null, false, plan.InterruptsSessions);
                    try { await _recoverable!.StageAsync(pending, bytes, targets, cancellation).ConfigureAwait(false); }
                    catch { await CleanupStagingAsync(pending.UpdateId).ConfigureAwait(false); throw; }
                    lock (_gate)
                    {
                        _pending = pending; _waitingForResponse = plan.InterruptsSessions; _abandonPending = false; _readyPending = false;
                        _restartDelay = restart; _revertDelay = revert; _pendingAudit = plan.InterruptsSessions ? context : null;
                    }
                    if (!plan.InterruptsSessions)
                    {
                        try { await ApplyPendingAsync(pending, cancellation).ConfigureAwait(false); }
                        catch { await RevertPendingAsync(pending.UpdateId, _lifetimeToken).ConfigureAwait(false); throw; }
                    }
                    result = Updated(statuses, plan.NewVersion, _requiresConfirmation ? pending.UpdateId : Guid.Empty);
                    if (plan.InterruptsSessions)
                    {
                        deferredApply = true;
                        if (context.DeferredResponse is { } deferred) deferred.Register(result, sent => ResponseCompleted(pending.UpdateId, sent, context));
                        else ResponseCompleted(pending.UpdateId, true, context);
                    }
                }
                else
                {
                    await _provider.ApplyAsync(bytes, targets, cancellation).ConfigureAwait(false);
                    if (_provider.CurrentVersion != plan.NewVersion) throw new UaException(UaStatusCodes.BadInternalError, "The applied configuration version differs from the validation plan.");
                    result = Updated(statuses, plan.NewVersion, Guid.Empty);
                }
            }, token).ConfigureAwait(false);
            if (!deferredApply) _configuration.AuditConfigurationFile(context, result!.StatusCode, oldVersion, _provider.CurrentVersion);
            return result!;
        }
        catch (Exception error)
        {
            _configuration.AuditConfigurationFile(context, error is UaException ua ? ua.StatusCode : error is OperationCanceledException ? UaStatusCodes.BadRequestCancelledByClient : UaStatusCodes.BadUnexpectedError,
                oldVersion, _provider.CurrentVersion);
            throw;
        }
        finally
        {
            try { await file.Retire().ConfigureAwait(false); }
            finally
            {
                lock (_gate) { _transitioning = false; ScheduleLocked(); }
                ReleaseReservationIfIdle(); _operation.Release();
            }
        }
    }

    /// <summary>目标数、路径及枚举在复制前受限，宿主只收到独占且完整的标准结构。</summary>
    private ConfigurationUpdateTargetType[] Targets(UaVariant argument)
    {
        if (argument.Value is not UaExtensionObject[] values || values.Length < 1 || values.Length > _options.MaximumTargets)
            throw new UaException(UaStatusCodes.BadInvalidArgument, "At least one bounded configuration target is required.");
        var result = new ConfigurationUpdateTargetType[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            if (UaMessageEncoding.DecodeExtension(values[index]) is not ConfigurationUpdateTargetType value || string.IsNullOrEmpty(value.Path)
                || value.Path.Length > _options.MaximumTargetPathCharacters || !Enum.IsDefined(value.UpdateType))
                throw new UaException(UaStatusCodes.BadInvalidArgument, "A configuration target path or update type is invalid.");
            result[index] = new() { Path = value.Path, UpdateType = value.UpdateType };
        }
        return result;
    }
    /// <summary>标准Duration以毫秒传输，NaN、无穷、负值和预算外延迟不能进入排期。</summary>
    private TimeSpan Duration(UaVariant argument)
    {
        var value = (double)argument.Value!;
        if (!double.IsFinite(value) || value < 0 || value > _options.MaximumTransitionDelay.TotalMilliseconds)
            throw new UaException(UaStatusCodes.BadOutOfRange, "The configuration transition duration is outside its limit.");
        return TimeSpan.FromMilliseconds(value);
    }
    /// <summary>三个标准输出保留目标原顺序，拒绝目标时不伪造新版本或更新身份。</summary>
    private static CallMethodResult Updated(uint[] statuses, uint version, Guid id, uint status = UaStatusCodes.Good) => new()
    {
        StatusCode = status,
        OutputArguments = new[] { new UaVariant(UaBuiltInType.StatusCode, statuses, true), UaVariant.FromUInt32(version), new(UaBuiltInType.Guid, id) }
    };

    /// <summary>完整成功响应才允许延迟应用；失败放弃持久候选，不执行会中断会话的更新。</summary>
    private void ResponseCompleted(Guid id, bool sent, UaMethodContext context)
    {
        if (sent)
        {
            try { _configuration.RequireTrustContext(context, _lifetimeToken); }
            catch (Exception error) { Volatile.Write(ref _lastBackgroundError, error); sent = false; }
        }
        lock (_gate)
        {
            if (_stopped || _pending?.UpdateId != id || !_waitingForResponse) return;
            var applyAt = _server.TimeProvider.GetUtcNow().UtcDateTime + _restartDelay;
            _pending = _pending.Value with { ApplyAtUtc = applyAt, RevertAtUtc = _requiresConfirmation && _revertDelay > TimeSpan.Zero ? applyAt + _revertDelay : null };
            _waitingForResponse = false; _abandonPending = !sent; _readyPending = sent; ScheduleLocked();
        }
    }
    /// <summary>只确认准确且已生效的事务，过期确认先回滚；重复已确认身份保持幂等。</summary>
    private async ValueTask<CallMethodResult> ConfirmAsync(Guid id, UaMethodContext context, CancellationToken token)
    {
        await _operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _configuration.RequireTrustContext(context, token); UaPendingConfigurationUpdate? pending;
            lock (_gate)
            {
                RequireActive(); pending = _pending;
                if (pending == null && id != Guid.Empty && id == _lastConfirmed) return new();
            }
            if (id == Guid.Empty || pending == null || pending.Value.UpdateId != id || !pending.Value.IsApplied || !_requiresConfirmation)
                throw new UaException(UaStatusCodes.BadInvalidState, "The configuration confirmation does not identify an applied pending update.");
            if (pending.Value.RevertAtUtc is { } deadline && _server.TimeProvider.GetUtcNow().UtcDateTime >= deadline)
            {
                await RevertPendingAsync(id, token).ConfigureAwait(false);
                throw new UaException(UaStatusCodes.BadInvalidState, "The configuration confirmation deadline has expired.");
            }
            await _recoverable!.ConfirmAsync(id, token).ConfigureAwait(false);
            lock (_gate) { _pending = null; _lastConfirmed = id; ScheduleLocked(); }
            return new();
        }
        finally { ReleaseReservationIfIdle(); _operation.Release(); }
    }

    /// <summary>应用持久候选后核对真实版本，非确认模式立即清除持久事务。</summary>
    private async ValueTask ApplyPendingAsync(UaPendingConfigurationUpdate pending, CancellationToken token)
    {
        await _recoverable!.ApplyPendingAsync(pending.UpdateId, token).ConfigureAwait(false);
        if (_provider.CurrentVersion != pending.NewVersion) throw new UaException(UaStatusCodes.BadInternalError, "The durable configuration version differs from its validation plan.");
        lock (_gate) _pending = pending with { IsApplied = true };
        UaMethodContext? audit; lock (_gate) { audit = _pendingAudit; _pendingAudit = null; }
        if (audit != null) _configuration.AuditConfigurationFile(audit, UaStatusCodes.Good, pending.PreviousVersion, pending.NewVersion);
        if (!_requiresConfirmation)
        {
            await _recoverable.ConfirmAsync(pending.UpdateId, token).ConfigureAwait(false);
            lock (_gate) _pending = null;
        }
    }
    /// <summary>回滚失败不清除协议身份和配置预留，后继维护仍可重试同一持久事务。</summary>
    private async ValueTask RevertPendingAsync(Guid id, CancellationToken token)
    {
        await _recoverable!.RevertAsync(id, token).ConfigureAwait(false);
        lock (_gate) if (_pending?.UpdateId == id) { _pending = null; _waitingForResponse = false; _abandonPending = false; _pendingAudit = null; }
    }
    /// <summary>暂存异常后只清理本次准确身份，不会回滚提供者里另一项已有事务。</summary>
    private async ValueTask CleanupStagingAsync(Guid id)
    {
        try
        {
            var pending = await _recoverable!.GetPendingAsync(_lifetimeToken).ConfigureAwait(false);
            if (pending?.UpdateId == id) { lock (_gate) { _pending = pending; _abandonPending = true; } await RevertPendingAsync(id, _lifetimeToken).ConfigureAwait(false); }
        }
        catch (Exception error) { Volatile.Write(ref _lastBackgroundError, error); }
    }

    /// <summary>监听前恢复持久候选；过期优先回滚，尚未到期的更新继续保持独占并排期。</summary>
    internal async ValueTask RecoverAsync(CancellationToken token)
    {
        if (_recoverable == null) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken); token = linked.Token;
        await _operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var pending = await _recoverable.GetPendingAsync(token).ConfigureAwait(false); if (pending == null) return;
            var value = pending.Value;
            if (value.UpdateId == Guid.Empty || value.NewVersion == value.PreviousVersion || value.ApplyAtUtc.Kind != DateTimeKind.Utc
                || value.ResponsePending && value.IsApplied || _provider.CurrentVersion != (value.IsApplied ? value.NewVersion : value.PreviousVersion)
                || value.RevertAtUtc is { } revert && (revert.Kind != DateTimeKind.Utc || revert < value.ApplyAtUtc))
                throw new UaException(UaStatusCodes.BadConfigurationError, "The durable configuration update has invalid identity, versions or deadlines.");
            var reservation = _configuration.ReserveConfigurationFile(null, token);
            try { lock (_gate) { RequireActive(); _reservation = reservation; _pending = pending; } }
            catch { _configuration.ReleaseConfigurationFile(reservation); throw; }
            await ProcessPendingAsync(token).ConfigureAwait(false);
            lock (_gate) ScheduleLocked();
        }
        finally { ReleaseReservationIfIdle(); _operation.Release(); }
    }

    /// <summary>排期始终按当前期限重算，单次TimerX到期后不能被当作永久唤醒器复用。</summary>
    private void ScheduleLocked()
    {
        _timer?.Dispose(); _timer = null; if (_stopped) return;
        var delay = TimeSpan.MaxValue;
        if (_options.ActivityTimeout > TimeSpan.Zero)
            foreach (var entry in _handles.Values)
                if (entry.Busy == 0) delay = Min(delay, _options.ActivityTimeout - _server.TimeProvider.GetElapsedTime(entry.LastActivity));
        if (_pending is { } pending && !_waitingForResponse)
        {
            var now = _server.TimeProvider.GetUtcNow().UtcDateTime;
            if (_abandonPending) delay = TimeSpan.Zero;
            else if (pending.ResponsePending) delay = TimeSpan.Zero;
            else if (!pending.IsApplied) delay = Min(delay, pending.ApplyAtUtc - now);
            else if (!_requiresConfirmation) delay = TimeSpan.Zero;
            else if (pending.RevertAtUtc is { } revert) delay = Min(delay, revert - now);
        }
        if (delay == TimeSpan.MaxValue) return;
        var milliseconds = (int)Math.Clamp(Math.Ceiling(delay.TotalMilliseconds), 1, int.MaxValue);
        _timer = new TimerX(MaintainAsync, null, milliseconds, -1);
    }
    /// <summary>持续时间比较避免将未排期期限转换为可能溢出的毫秒整数。</summary>
    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;
    /// <summary>单次维护处理空闲句柄和持久事务，提供者失败可观察且不释放事务独占。</summary>
    private async ValueTask MaintainAsync(object? state)
    {
        try
        {
            await _operation.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            try
            {
                UaOpenFile[] expired;
                lock (_gate)
                {
                    if (_stopped) return;
                    expired = _options.ActivityTimeout <= TimeSpan.Zero ? Array.Empty<UaOpenFile>() : _handles.Values
                        .Where(entry => entry.Busy == 0 && _server.TimeProvider.GetElapsedTime(entry.LastActivity) >= _options.ActivityTimeout).Select(static entry => entry.File).ToArray();
                }
                foreach (var file in expired) await file.Retire().ConfigureAwait(false);
                await ProcessPendingAsync(_lifetimeToken).ConfigureAwait(false);
                Volatile.Write(ref _lastBackgroundError, null);
            }
            finally { ReleaseReservationIfIdle(); _operation.Release(); }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
        catch (Exception error) { Volatile.Write(ref _lastBackgroundError, error); }
        finally
        {
            lock (_gate)
            {
                ScheduleLocked();
                if (_lastBackgroundError != null && _timer != null) _timer.SetNext(BackgroundRetryMilliseconds);
            }
        }
    }
    /// <summary>UTC恢复期限先判断回滚，防止停机期间已经过期的候选被短暂错误应用。</summary>
    private async ValueTask ProcessPendingAsync(CancellationToken token)
    {
        UaPendingConfigurationUpdate? pending; bool abandon, ready;
        lock (_gate) { if (_waitingForResponse) return; pending = _pending; abandon = _abandonPending; ready = _readyPending; }
        if (pending is not { } value) return;
        if (value.ResponsePending)
        {
            if (abandon || !ready) { await RevertPendingAsync(value.UpdateId, token).ConfigureAwait(false); return; }
            value = value with { ResponsePending = false };
            await _recoverable!.ReadyAsync(value, token).ConfigureAwait(false);
            lock (_gate) { _pending = value; _readyPending = false; }
        }
        var now = _server.TimeProvider.GetUtcNow().UtcDateTime;
        if (abandon || value.RevertAtUtc is { } deadline && now >= deadline) { await RevertPendingAsync(value.UpdateId, token).ConfigureAwait(false); return; }
        if (!value.IsApplied && now >= value.ApplyAtUtc)
        {
            try { await ApplyPendingAsync(value, token).ConfigureAwait(false); }
            catch { lock (_gate) _abandonPending = true; await RevertPendingAsync(value.UpdateId, token).ConfigureAwait(false); throw; }
        }
        else if (value.IsApplied && !_requiresConfirmation) { await _recoverable!.ConfirmAsync(value.UpdateId, token).ConfigureAwait(false); lock (_gate) _pending = null; }
    }

    /// <summary>真实流退出后才删除Session资源并归还容量；配置门始终在Session和句柄锁之外进入。</summary>
    void IUaOpenFileOwner.Release(UaOpenFile file)
    {
        lock (file.Session.Gate)
        {
            file.Session.OpenFiles?.Remove(file);
            lock (_gate)
            {
                if (!_handles.Remove(file.Handle)) return;
                _file.OpenCount--; if ((file.Mode & UaFileOpenMode.Write) != 0) _file.HasWriter = false; ScheduleLocked();
            }
        }
        ReleaseReservationIfIdle();
    }
    /// <summary>仅在流与持久事务均退出时归还原准确预留，读句柄不拥有配置写事务。</summary>
    private void ReleaseReservationIfIdle()
    {
        object? reservation;
        lock (_gate)
        {
            if (_transitioning || _file.HasWriter || _pending != null) return;
            reservation = _reservation; _reservation = null;
        }
        if (reservation != null) _configuration.ReleaseConfigurationFile(reservation);
    }
    /// <summary>失败流继续由真实引擎保留并重试，诊断计数不代替实际资源释放。</summary>
    void IUaOpenFileOwner.RecordCloseFailure() => Interlocked.Increment(ref _closeFailures);
    /// <summary>打开和每次I/O都核对同一真实Session，不把物理断线等同于逻辑会话退场。</summary>
    private void RequireSession(UaServerSession session)
    {
        if (session.Retired || !session.Activated || session.IsExpired(_server.TimeProvider))
            throw new UaException(UaStatusCodes.BadSessionClosed, "The configuration file owner session has closed or expired.");
    }
    /// <summary>停止后迟到方法准确拒绝，不访问已释放的宿主资源。</summary>
    private void RequireActive()
    {
        if (_stopped) throw new UaException(UaStatusCodes.BadInvalidState, "The configuration file has stopped.");
    }
    /// <summary>停止只取消本实例工作，保留已持久候选供下次启动恢复，不自动回滚已返回成功的更新。</summary>
    internal Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopTask != null) return _stopTask;
            _stopped = true; _timer?.Dispose(); _timer = null; return _stopTask = DrainAsync();
        }
    }
    /// <summary>先退出调用者配置门再取消和等待，防止文件释放回调与服务器停止形成锁环。</summary>
    private async Task DrainAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await _lifetime.CancelAsync().ConfigureAwait(false);
        UaOpenFile[] handles; lock (_gate) handles = _handles.Values.Select(static entry => entry.File).ToArray();
        await Task.WhenAll(handles.Select(static file => file.Retire())).ConfigureAwait(false);
        await _operation.WaitAsync().ConfigureAwait(false);
        try { _lifetime.Dispose(); }
        finally { _operation.Release(); }
    }
}
