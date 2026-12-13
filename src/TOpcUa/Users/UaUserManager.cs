using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>独立Part18账户目录，源生成模型、盐散列凭据和标准方法共享同一不可变发布代次。</summary>
public sealed class UaUserManager
{
    /// <summary>实现支持的标准配置与密码选项，未知位不被静默吞掉。</summary>
    private const UserConfigurationMask KnownConfiguration = UserConfigurationMask.NoDelete | UserConfigurationMask.Disabled
        | UserConfigurationMask.NoChangeByUser | UserConfigurationMask.MustChangePassword;
    /// <summary>标准能力和四种字符要求构成完整允许集。</summary>
    private const PasswordOptionsMask KnownOptions = PasswordOptionsMask.SupportInitialPasswordChange | PasswordOptionsMask.SupportDisableUser
        | PasswordOptionsMask.SupportDisableDeleteForUser | PasswordOptionsMask.SupportNoChangeForUser | PasswordOptionsMask.SupportDescriptionForUser
        | PasswordOptionsMask.RequiresUpperCaseCharacters | PasswordOptionsMask.RequiresLowerCaseCharacters
        | PasswordOptionsMask.RequiresDigitCharacters | PasswordOptionsMask.RequiresSpecialCharacters;
    /// <summary>总量和单项上界防止配置产生无界目录或散列缓冲。</summary>
    private const int MaximumCapacity = 65536, MaximumTextBytes = 1024 * 1024, MaximumPasswordCharacters = 4096;
    /// <summary>策略、生命周期和地址空间由当前独立服务器拥有。</summary>
    private readonly UaServer _server;
    /// <summary>启用后固定的预算，不暴露可变密码资料。</summary>
    private readonly UaUserManagementOptions _options;
    /// <summary>低频管理串行，稳定认证和授权不进入此锁。</summary>
    private readonly object _gate = new();
    /// <summary>发布后不再修改的账户字典，Ordinal比较保留原用户名语义。</summary>
    private Dictionary<string, UaManagedUser> _users = new(StringComparer.Ordinal);
    /// <summary>显式文件模式独占写租约；内存模式不分配文件资源。</summary>
    private readonly UaUserCredentialStore? _store;
    /// <summary>源生成目录构造的原节点，外部同NodeId替代不能接管管理操作。</summary>
    private readonly UaNode[] _nodes;
    /// <summary>共享配置根保持原节点身份与结构，账户管理不能接管同编号的无关模型。</summary>
    private readonly UaNode[] _sharedRoots;
    /// <summary>原始管理图关系也属于安装合同，删引用不能让孤立旧方法继续修改账户。</summary>
    private readonly List<UaModelReference> _references;
    /// <summary>停止即时阻止认证；串行锁负责排空已经准入的管理操作。</summary>
    private int _stopped;
    /// <summary>宿主授权回调重入时拒绝嵌套变更，不允许旧候选覆盖新配置。</summary>
    private bool _writing;

    /// <summary>先验证完整策略和持久目录，再准备模型，失败不会安装半套标准节点。</summary>
    internal UaUserManager(UaServer server, UaUserManagementOptions options)
    {
        _server = server; _options = options; ValidateOptions(options);
        try
        {
            _store = options.CredentialFile == null ? null : new(options.CredentialFile, options.MaximumStoredBytes);
            var loaded = _store?.Load() ?? Array.Empty<UaStoredUser>();
            if (loaded.Length > options.MaximumUsers) throw new InvalidDataException("The stored user directory exceeds its account budget.");
            foreach (var user in loaded)
            {
                if (user == null) throw new InvalidDataException("The stored user directory contains a null record.");
                ValidateName(user.UserName); ValidateConfiguration(user.Flags); ValidateDescription(user.Description);
                if (user.Salt is not { Length: UaUserCredential.SaltLength } || user.Hash is not { Length: UaUserCredential.HashLength }
                    || user.Iterations is < UaUserCredential.MinimumIterations or > UaUserCredential.MaximumIterations
                    || !_users.TryAdd(user.UserName, new(user, new object()))) throw new InvalidDataException("A stored credential record is invalid or duplicated.");
            }
            _nodes = CreateModel(out var references, out var sharedRoots);
            _references = references;
            _sharedRoots = sharedRoots;
            RequireSharedRoots();
            Installation = new(_nodes, addedReferences: references);
        }
        catch { _store?.Dispose(); throw; }
    }

    /// <summary>只在显式启用时使用的完整模型批次，图发布与服务器管理器指针一起提交。</summary>
    internal UaAddressSpaceUpdate Installation { get; }

    /// <summary>模型锁内再次核对借用的根，构造与实际发布之间的模型变化不能混入安装事务。</summary>
    internal UaAddressSpaceUpdate PrepareInstallation()
    {
        RequireSharedRoots();
        return Installation;
    }

    /// <summary>可信宿主创建账户；默认配置不要求首次改密，角色仍由独立角色目录授予。</summary>
    public void AddUser(string userName, string password, UserConfigurationMask configuration = default, string? description = null,
        CancellationToken cancellationToken = default) => Add(userName, password, configuration, description, null, cancellationToken);

    /// <summary>标准选择位为false时完全忽略对应值，不把占位密码或未知配置误当成修改请求。</summary>
    public void ModifyUser(string userName, bool modifyPassword, string? password, bool modifyUserConfiguration,
        UserConfigurationMask configuration, bool modifyDescription, string? description, CancellationToken cancellationToken = default)
        => Modify(userName, modifyPassword, password, modifyUserConfiguration, configuration, modifyDescription, description, null, cancellationToken);

    /// <summary>可信宿主删除账户，NoDelete仍受标准配置约束，不复活任何同名旧会话。</summary>
    public void RemoveUser(string userName, CancellationToken cancellationToken = default) => Remove(userName, null, cancellationToken);

    /// <summary>公开快照只含标准元数据，每个对象归调用方独占，不返回盐、散列或账户代次。</summary>
    public UserManagementDataType[] GetUsers()
    {
        ThrowIfStopped(); var current = Volatile.Read(ref _users); var result = new UserManagementDataType[current.Count]; var index = 0;
        foreach (var user in current.Values) result[index++] = new()
        {
            UserName = user.Credential.UserName,
            UserConfiguration = user.Credential.Flags,
            Description = user.Credential.Description
        };
        Array.Sort(result, static (left, right) => StringComparer.Ordinal.Compare(left.UserName, right.UserName)); return result;
    }

    /// <summary>真实调用审计只保留非密码输入，坏参数中的额外输入也清空，避免明文进入事件与历史。</summary>
    internal void Audit(CallMethodRequest request, CallMethodResult result, UaAuthenticatedUser? user, string? auditEntryId)
    {
        if (Volatile.Read(ref _stopped) != 0 || request.ObjectId != UaUserManagementIds.InstanceId) return;
        UaUserManagementMethod? descriptor = null;
        foreach (var method in UaUserManagementDeclarations.Methods)
            if (request.MethodId == method.InstanceId || request.MethodId == method.DeclarationId) { descriptor = method; break; }
        if (descriptor is not { } selected) return;
        var inputs = request.InputArguments ?? Array.Empty<UaVariant>(); var sanitized = new UaVariant[inputs.Length];
        for (var index = 0; index < inputs.Length && index < selected.Inputs.Length; index++)
            if (selected.Inputs[index].DataType != UaNodeIds.String || !selected.Inputs[index].Name!.EndsWith("Password", StringComparison.Ordinal)) sanitized[index] = inputs[index];
        var now = _server.TimeProvider.GetUtcNow().UtcDateTime; var fields = new List<UaEventField>();
        foreach (var field in UaConditionDeclarations.Fields)
            if (_server.AddressSpace.IsSubtypeOf(UaNodeIds.AuditUpdateMethodEventType, field.Owner))
                fields.Add(new(field.BrowsePath, field.Path switch
                {
                    "ActionTimeStamp" => UaVariant.FromDateTime(now),
                    "Status" => UaVariant.FromBoolean((result.StatusCode & UaStatusCodeMasks.Severity) == 0),
                    "StatusCodeId" => UaVariant.FromStatusCode(result.StatusCode),
                    "ServerId" => new(UaBuiltInType.String, _server.ApplicationUri),
                    "ClientAuditEntryId" => new(UaBuiltInType.String, auditEntryId),
                    "ClientUserId" => new(UaBuiltInType.String, user?.Subject),
                    "ClientApplicationUri" => new(UaBuiltInType.String, user?.ApplicationUri),
                    "MethodId" => new(UaBuiltInType.NodeId, request.MethodId),
                    "InputArguments" => new(UaBuiltInType.Variant, sanitized, true),
                    "OutputArguments" => new(UaBuiltInType.Variant, Array.Empty<UaVariant>(), true),
                    _ => default
                }));
        try
        {
            _server.ReportEvent(new UaEvent(UaNodeIds.AuditUpdateMethodEventType, UaUserManagementIds.InstanceId, "UserManagement/" + selected.Name,
            now, new("User management method " + selected.Name + "."), UaEvent.MinimumSeverity, fields.ToArray()));
        }
        catch (UaException error) when (error.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadNodeIdUnknown) { }
    }

    /// <summary>认证成本仅为一次有界散列与两次字典读取，管理变更不阻塞其它账户的认证读取。</summary>
    internal UaManagedUser? Authenticate(string name, ReadOnlySpan<byte> password)
    {
        if (Volatile.Read(ref _stopped) != 0 || name == null || !Volatile.Read(ref _users).TryGetValue(name, out var user)
            || (user.Credential.Flags & UserConfigurationMask.Disabled) != 0 || !UaUserCredential.Verify(user.Credential, password, _options)) return null;
        return Volatile.Read(ref _stopped) == 0 && Volatile.Read(ref _users).TryGetValue(name, out var current) && ReferenceEquals(current, user) ? user : null;
    }

    /// <summary>激活持会话锁后短暂取得目录锁；管理提交不在此锁内等待任何会话锁。</summary>
    internal void CommitActivation(UaUserSessionIdentity identity, Action activate)
    {
        lock (_gate)
        {
            ThrowIfStopped();
            if (!IsCurrent(identity) || !ReferenceEquals(Volatile.Read(ref _users)[identity.Record!.Credential.UserName], identity.Record))
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The credential changed before session activation completed.");
            activate();
        }
    }

    /// <summary>会话证明绑定实际账户代次；删除、禁用、停止都在下一次授权立即可见。</summary>
    internal bool IsCurrent(UaUserSessionIdentity identity) => Volatile.Read(ref _stopped) == 0 && ReferenceEquals(identity.Manager, this)
        && identity.Record is { } proven && Volatile.Read(ref _users).TryGetValue(proven.Credential.UserName, out var current)
        && ReferenceEquals(current.Account, proven.Account) && (current.Credential.Flags & UserConfigurationMask.Disabled) == 0;

    /// <summary>后续强制改密配置可收窄现有会话，旧受限会话不会因清位自动升权。</summary>
    internal bool RequiresPasswordChange(UaUserSessionIdentity identity) => identity.Record is { } proven
        && Volatile.Read(ref _users).TryGetValue(proven.Credential.UserName, out var current)
        && (current.Credential.Flags & UserConfigurationMask.MustChangePassword) != 0;

    /// <summary>发布停止状态后排空已准入管理提交，再解除凭据目录与文件租约；重入停止由提交的退出阶段完成。</summary>
    internal void Stop()
    {
        Volatile.Write(ref _stopped, 1);
        lock (_gate) { if (!_writing) ReleaseResources(); }
    }

    /// <summary>在目录锁内、管理提交退出后移除最终目录根，已被读者取得的不可变凭据仍由读者保留。</summary>
    private void ReleaseResources()
    {
        if (_users.Count != 0)
            Volatile.Write(ref _users, new(StringComparer.Ordinal));
        _store?.Dispose();
    }

    /// <summary>完整候选与盐散列在发布前准备，拒绝重复和容量超限不会生成半个账户。</summary>
    private void Add(string name, string? password, UserConfigurationMask configuration, string? description, UaMethodContext? context, CancellationToken token)
    {
        ValidateName(name); ValidateConfiguration(configuration); ValidateDescription(description); token.ThrowIfCancellationRequested();
        Mutate(context, token, current =>
        {
            if (current.ContainsKey(name)) throw new UaException(UaStatusCodes.BadAlreadyExists, "The user name already exists.");
            if (current.Count >= _options.MaximumUsers) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The user directory is full.");
            var next = new Dictionary<string, UaManagedUser>(current, StringComparer.Ordinal)
            {
                [name] = new(UaUserCredential.Create(name, password, configuration, description, _options), new object())
            };
            return (next, null);
        });
    }

    /// <summary>元数据和重置密码一次提交；自身禁用被拒绝，禁用账户全部旧代次在锁外退场。</summary>
    private void Modify(string name, bool passwordChanged, string? password, bool configurationChanged, UserConfigurationMask configuration,
        bool descriptionChanged, string? description, UaMethodContext? context, CancellationToken token)
    {
        ValidateName(name);
        if (configurationChanged) ValidateConfiguration(configuration); if (descriptionChanged) ValidateDescription(description);
        Mutate(context, token, current =>
        {
            var old = Find(current, name); var flags = configurationChanged ? configuration : old.Credential.Flags;
            if ((old.Credential.Flags & UserConfigurationMask.Disabled) == 0 && (flags & UserConfigurationMask.Disabled) != 0 && IsSelf(context, name))
                throw new UaException(UaStatusCodes.BadInvalidSelfReference, "A user cannot disable its own active account.");
            var text = descriptionChanged ? description : old.Credential.Description;
            var credential = passwordChanged ? UaUserCredential.Create(name, password, flags, text, _options)
                : old.Credential with { Configuration = (uint)flags, Description = text };
            var revoke = (flags & UserConfigurationMask.Disabled) != 0 && (old.Credential.Flags & UserConfigurationMask.Disabled) == 0;
            var next = new Dictionary<string, UaManagedUser>(current, StringComparer.Ordinal) { [name] = new(credential, revoke ? new object() : old.Account) };
            return (next, revoke ? old.Account : null);
        });
    }

    /// <summary>删除保留NoDelete与自身约束，提交后同名新账户具有独立运行时身份。</summary>
    private void Remove(string name, UaMethodContext? context, CancellationToken token)
    {
        ValidateName(name);
        Mutate(context, token, current =>
        {
            var old = Find(current, name);
            if ((old.Credential.Flags & UserConfigurationMask.NoDelete) != 0) throw new UaException(UaStatusCodes.BadNotSupported, "The user cannot be deleted.");
            if (IsSelf(context, name)) throw new UaException(UaStatusCodes.BadInvalidSelfReference, "A user cannot remove its own active account.");
            var next = new Dictionary<string, UaManagedUser>(current, StringComparer.Ordinal); next.Remove(name); return (next, old.Account);
        });
    }

    /// <summary>自助改密只接受本管理器实际认证的用户名会话，旧密码和受限角色不能由Subject伪造。</summary>
    private void ChangePassword(string? oldPassword, string? newPassword, UaMethodContext context, CancellationToken token)
    {
        var identity = context.Authorization?.ManagedUser;
        if (context.User?.TokenType != UserTokenType.UserName || identity == null || !IsCurrent(identity))
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "Password changes require the authenticated managed user name identity.");
        var name = identity.Record!.Credential.UserName;
        Mutate(context, token, current =>
        {
            var old = Find(current, name);
            if (!ReferenceEquals(old.Account, identity.Record.Account)) throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The account identity was replaced.");
            if ((old.Credential.Flags & UserConfigurationMask.NoChangeByUser) != 0) throw new UaException(UaStatusCodes.BadNotSupported, "The user cannot change its password.");
            if (!UaUserCredential.Verify(old.Credential, oldPassword, _options)) throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The old password is invalid.");
            if (UaUserCredential.Verify(old.Credential, newPassword, _options)) throw new UaException(UaStatusCodes.BadAlreadyExists, "The new password matches the existing password.");
            var credential = UaUserCredential.Create(name, newPassword, old.Credential.Flags & ~UserConfigurationMask.MustChangePassword, old.Credential.Description, _options);
            var next = new Dictionary<string, UaManagedUser>(current, StringComparer.Ordinal) { [name] = new(credential, old.Account) }; return (next, null);
        });
    }

    /// <summary>目录是真正的账户状态；慢速落盘在模型锁外，最终替换成功后只发布快照，不再伪报取消或回滚。</summary>
    private void Mutate(UaMethodContext? context, CancellationToken token,
        Func<Dictionary<string, UaManagedUser>, (Dictionary<string, UaManagedUser> Next, object? Revoked)> prepare)
    {
        object? revoked;
        lock (_gate)
        {
            ThrowIfStopped(); token.ThrowIfCancellationRequested();
            if (_writing) throw new UaException(UaStatusCodes.BadInvalidState, "A user management mutation is already in progress on this context.");
            _writing = true;
            try
            {
                var current = Volatile.Read(ref _users); RequireCurrent(current, context); var candidate = prepare(current);
                if (_store != null)
                {
                    var records = new UaStoredUser[candidate.Next.Count]; var index = 0;
                    foreach (var user in candidate.Next.Values) records[index++] = user.Credential;
                    try { _store.Save(records, () => RequireCurrent(current, context), token); }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                    { throw new UaException(UaStatusCodes.BadResourceUnavailable, "The credential directory could not be persisted.", error); }
                }
                else { RequireCurrent(current, context); token.ThrowIfCancellationRequested(); }
                Volatile.Write(ref _users, candidate.Next); revoked = candidate.Revoked;
            }
            finally { _writing = false; if (Volatile.Read(ref _stopped) != 0) ReleaseResources(); }
        }
        if (revoked != null) _server.RetireManagedUser(revoked);
    }

    /// <summary>提交前后均检查原节点和认证代次；宿主回调改变目录、停止或退役身份时拒绝旧候选。</summary>
    private void RequireCurrent(Dictionary<string, UaManagedUser> expected, UaMethodContext? context)
    {
        ThrowIfStopped(); RequireOwned();
        if (context?.Authorization is { } authorization)
        {
            var status = authorization.Check(context.Value.MethodId, PermissionType.Call);
            if (status != UaStatusCodes.Good) throw new UaException(status, "The user management authorization is no longer valid.");
        }
        ThrowIfStopped(); RequireOwned();
        if (!ReferenceEquals(expected, Volatile.Read(ref _users))) throw new UaException(UaStatusCodes.BadInvalidState, "The user directory changed during the operation.");
    }

    /// <summary>标准方法按生成签名分派，类型声明不能调用真实账户操作。</summary>
    private ValueTask<CallMethodResult> Invoke(UaUserManagementMethod method, UaMethodContext context, CancellationToken token)
    {
        if (context.ObjectId != UaUserManagementIds.InstanceId || context.MethodId != method.InstanceId)
            throw new UaException(UaStatusCodes.BadMethodInvalid, "User management methods require the standard instance.");
        var inputs = context.InputArguments.Span;
        switch (method.Name)
        {
            case "AddUser": Add((string)inputs[0].Value!, (string?)inputs[1].Value, (UserConfigurationMask)(uint)inputs[2].Value!, (string?)inputs[3].Value, context, token); break;
            case "ModifyUser":
                Modify((string)inputs[0].Value!, (bool)inputs[1].Value!, (string?)inputs[2].Value, (bool)inputs[3].Value!,
                (UserConfigurationMask)(uint)inputs[4].Value!, (bool)inputs[5].Value!, (string?)inputs[6].Value, context, token); break;
            case "RemoveUser": Remove((string)inputs[0].Value!, context, token); break;
            case "ChangePassword": ChangePassword((string?)inputs[0].Value, (string?)inputs[1].Value, context, token); break;
            default: throw new UaException(UaStatusCodes.BadMethodInvalid, "The user management method is unknown.");
        }
        return ValueTask.FromResult(new CallMethodResult());
    }

    /// <summary>创建类型、四属性、四独立方法类型、类型成员与实例，不在运行时读取XML。</summary>
    private UaNode[] CreateModel(out List<UaModelReference> references, out UaNode[] sharedRoots)
    {
        var nodes = new List<UaNode>(); var shared = new List<UaNode>(); references = new();
        if (_server.AddressSpace.TryGetNode(UaUserManagementIds.ConfigurationTypeId, out var configurationType)) shared.Add(configurationType!);
        else
        {
            nodes.Add(new(UaUserManagementIds.ConfigurationTypeId, NodeClass.ObjectType, new(0, "ServerConfigurationType"), new("ServerConfigurationType")));
            references.Add(new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaUserManagementIds.ConfigurationTypeId));
        }
        if (_server.AddressSpace.TryGetNode(UaUserManagementIds.ConfigurationId, out var configuration)) shared.Add(configuration!);
        else
        {
            nodes.Add(new(UaUserManagementIds.ConfigurationId, NodeClass.Object, new(0, "ServerConfiguration"), new("ServerConfiguration"), typeDefinition: UaUserManagementIds.ConfigurationTypeId));
            references.Add(new(UaNodeIds.Server, UaNodeIds.HasComponent, UaUserManagementIds.ConfigurationId));
        }
        nodes.Add(new(UaUserManagementIds.TypeId, NodeClass.ObjectType, new(0, "UserManagementType"), new("UserManagementType"), options: RootAccess()));
        references.Add(new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaUserManagementIds.TypeId));
        nodes.Add(new(UaUserManagementIds.InstanceId, NodeClass.Object, new(0, "UserManagement"), new("UserManagement"), typeDefinition: UaUserManagementIds.TypeId, options: RootAccess()));
        references.Add(new(UaUserManagementIds.ConfigurationId, UaNodeIds.HasComponent, UaUserManagementIds.InstanceId));
        references.Add(new(UaNodeIds.Server, UaNodeIds.HasEventSource, UaUserManagementIds.InstanceId));
        foreach (var field in UaUserManagementDeclarations.Fields)
        {
            foreach (var declaration in new[] { true, false })
            {
                var id = declaration ? field.DeclarationId : field.InstanceId;
                var options = Access(field.Name == "Users", false) with { ValueReader = () => new(ReadField(field.Name)) };
                nodes.Add(new(id, NodeClass.Variable, new(0, field.Name), new(field.Name), field.DataType, valueRank: field.Rank,
                    typeDefinition: UaNodeIds.PropertyType, options: options));
                references.Add(new(declaration ? UaUserManagementIds.TypeId : UaUserManagementIds.InstanceId, UaNodeIds.HasProperty, id));
                if (declaration) references.Add(new(id, UaNodeIds.HasModellingRule, field.Optional ? UaNodeIds.ModellingRuleOptional : UaNodeIds.ModellingRuleMandatory));
            }
        }
        foreach (var method in UaUserManagementDeclarations.Methods)
        {
            foreach (var kind in new[] { 0, 1, 2 })
            {
                var instance = kind == 2; var id = kind == 0 ? method.TypeId : kind == 1 ? method.DeclarationId : method.InstanceId;
                var argumentId = kind == 0 ? method.InputTypeId : kind == 1 ? method.InputDeclarationId : method.InputInstanceId;
                var signature = new UaMethod(method.Inputs, null, instance ? (context, token) => Invoke(method, context, token)
                    : static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
                { Executable = instance };
                var name = method.Name + (kind == 0 ? "MethodType" : string.Empty);
                nodes.Add(new(id, NodeClass.Method, new(0, name), new(name), method: kind == 0 ? null : signature,
                    options: Access(method.Name != "ChangePassword", instance)));
                nodes.Add(signature.CreateArgumentsNode(argumentId, true)); references.Add(new(id, UaNodeIds.HasProperty, argumentId));
                if (kind != 0) references.Add(new(instance ? UaUserManagementIds.InstanceId : UaUserManagementIds.TypeId, UaNodeIds.HasComponent, id));
                if (kind == 1) references.Add(new(id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
            }
        }
        sharedRoots = shared.ToArray();
        return nodes.ToArray();
    }

    /// <summary>公开策略保持准确标准线类型，Users每次仅编码公开元数据。</summary>
    private UaVariant ReadField(string name) => name switch
    {
        "Users" => new(UaBuiltInType.ExtensionObject, EncodeUsers(), true),
        "PasswordLength" => new(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new Protocol.Range { Low = _options.MinimumPasswordLength, High = _options.MaximumPasswordLength })),
        "PasswordOptions" => UaVariant.FromUInt32((uint)_options.PasswordOptions),
        "PasswordRestrictions" => new(UaBuiltInType.LocalizedText, _options.PasswordRestrictions),
        _ => throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The user management property is unknown.")
    };

    /// <summary>结构数组按实际标准编码返回，不暴露内部凭据记录。</summary>
    private UaExtensionObject[] EncodeUsers()
    {
        var users = GetUsers(); var result = new UaExtensionObject[users.Length];
        for (var index = 0; index < result.Length; index++) result[index] = UaMessageEncoding.EncodeExtension(users[index]); return result;
    }

    /// <summary>公开策略可读；管理操作要求SecurityAdmin及加密；改密入口允许受限角色通过后再核对真实用户名。</summary>
    private static UaNodeOptions Access(bool admin, bool method) => new()
    {
        AccessRestrictions = admin || method ? AccessRestrictionType.EncryptionRequired : default,
        RolePermissions = admin ? new[] { new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleSecurityAdmin, Permissions = UaRolePermissions.All } }
            : new[] { new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = PermissionType.Browse | PermissionType.Read | (method ? PermissionType.Call : default) },
                new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAuthenticatedUser, Permissions = PermissionType.Browse | PermissionType.Read | (method ? PermissionType.Call : default) } }
    };

    /// <summary>标准根的匿名角色仅拥有可见和调用权限，普通用户不能借节点管理服务向管理图增加成员。</summary>
    private static UaNodeOptions RootAccess() => new()
    {
        RolePermissions = new[] {
        new RolePermissionType { RoleId = UaRoleIds.SecurityAdmin, Permissions = UaRolePermissions.All },
        new RolePermissionType { RoleId = UaRoleIds.Anonymous, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Call },
        new RolePermissionType { RoleId = UaRoleIds.AuthenticatedUser, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Call } }
    };

    /// <summary>所有原成员仍需属于本管理器；图替代后拒绝旧方法闭包继续更新凭据。</summary>
    private void RequireOwned()
    {
        RequireSharedRoots();
        foreach (var node in _nodes)
            if (!_server.AddressSpace.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(node, current))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "An owned user management node was removed or replaced.");
        foreach (var reference in _references) RequireReference(reference);
    }

    /// <summary>现有标准根必须具有准确类别、命名空间、类型和父关系，后续变更也不能使借用根脱离原图。</summary>
    private void RequireSharedRoots()
    {
        foreach (var node in _sharedRoots)
        {
            var type = node.NodeId == UaUserManagementIds.ConfigurationTypeId;
            if (!_server.AddressSpace.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(current, node))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "A shared server configuration root was removed or replaced.");
            if (node.NodeClass != (type ? NodeClass.ObjectType : NodeClass.Object)
                || node.BrowseName != new UaQualifiedName(0, type ? "ServerConfigurationType" : "ServerConfiguration")
                || type && node.IsAbstract || !type && node.TypeDefinition != UaUserManagementIds.ConfigurationTypeId)
                throw new UaException(UaStatusCodes.BadNodeIdExists, "The existing server configuration identifier belongs to an incompatible node.");
            RequireReference(type ? new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, node.NodeId)
                : new(UaNodeIds.Server, UaNodeIds.HasComponent, node.NodeId));
            if (!type) RequireReference(new(node.NodeId, UaNodeIds.HasTypeDefinition, UaUserManagementIds.ConfigurationTypeId));
        }
    }

    /// <summary>保留实际引用所有权，删除关系后孤立的方法闭包不能继续写入凭据。</summary>
    private void RequireReference(UaModelReference reference)
    {
        foreach (var target in _server.AddressSpace.Browse(new()
        {
            NodeId = reference.Source,
            ReferenceTypeId = reference.ReferenceType,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }))
            if (target.NodeId == new UaExpandedNodeId(reference.Target)) return;
        throw new UaException(UaStatusCodes.BadNodeIdUnknown, "A required user management reference was removed or replaced.");
    }

    /// <summary>标准用户名令牌才参与自身操作判断，证书主体相同不代表同一用户名。</summary>
    private static bool IsSelf(UaMethodContext? context, string name) => context?.User is { TokenType: UserTokenType.UserName } user && user.Subject == name;
    /// <summary>不存在账户返回准确状态，不能被当成默认配置修改。</summary>
    private static UaManagedUser Find(Dictionary<string, UaManagedUser> users, string name) => users.TryGetValue(name, out var user)
        ? user : throw new UaException(UaStatusCodes.BadNotFound, "The user does not exist.");
    /// <summary>用户名不裁剪或大小写归一，空名及非法UTF16在录入边界拒绝。</summary>
    private void ValidateName(string? name) { if (string.IsNullOrWhiteSpace(name)) throw new UaException(UaStatusCodes.BadInvalidArgument, "A user name is required."); Text(name); }
    /// <summary>说明只在实际被修改时验证，未广告支持不能接受非空说明。</summary>
    private void ValidateDescription(string? description)
    {
        Text(description);
        if (!string.IsNullOrEmpty(description) && (_options.PasswordOptions & PasswordOptionsMask.SupportDescriptionForUser) == 0)
            throw new UaException(UaStatusCodes.BadNotSupported, "User descriptions are not supported by the configured policy.");
    }
    /// <summary>所有公开文本使用同一严格UTF8字节预算，非法代理字符不以替换字符存储。</summary>
    private void Text(string? value)
    {
        if (value == null) return;
        try { if (value.Length > _options.MaximumTextBytes || UaUserCredential.Utf8.GetByteCount(value) > _options.MaximumTextBytes) throw new EncoderFallbackException(); }
        catch (EncoderFallbackException) { throw new UaException(UaStatusCodes.BadOutOfRange, "The user management text is invalid or exceeds its UTF8 budget."); }
    }
    /// <summary>标志组合与广告支持逐项检查，不自动清除调用方请求的未知位。</summary>
    private void ValidateConfiguration(UserConfigurationMask flags)
    {
        if ((flags & ~KnownConfiguration) != 0) throw new UaException(UaStatusCodes.BadNotSupported, "The user configuration contains unsupported flags.");
        if ((flags & (UserConfigurationMask.MustChangePassword | UserConfigurationMask.NoChangeByUser)) == (UserConfigurationMask.MustChangePassword | UserConfigurationMask.NoChangeByUser))
            throw new UaException(UaStatusCodes.BadConfigurationError, "Mandatory password change conflicts with prohibiting user password changes.");
        var options = _options.PasswordOptions;
        if ((flags & UserConfigurationMask.MustChangePassword) != 0 && (options & PasswordOptionsMask.SupportInitialPasswordChange) == 0
            || (flags & UserConfigurationMask.Disabled) != 0 && (options & PasswordOptionsMask.SupportDisableUser) == 0
            || (flags & UserConfigurationMask.NoDelete) != 0 && (options & PasswordOptionsMask.SupportDisableDeleteForUser) == 0
            || (flags & UserConfigurationMask.NoChangeByUser) != 0 && (options & PasswordOptionsMask.SupportNoChangeForUser) == 0)
            throw new UaException(UaStatusCodes.BadNotSupported, "The requested user configuration is not advertised by this server.");
    }
    /// <summary>启用边界验证预算与密码要求，所有位必须对应实际实现能力。</summary>
    private static void ValidateOptions(UaUserManagementOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaximumUsers is < 1 or > MaximumCapacity || options.MaximumTextBytes is < 1 or > MaximumTextBytes
            || options.MinimumPasswordLength < 1 || options.MaximumPasswordLength < options.MinimumPasswordLength || options.MaximumPasswordLength > MaximumPasswordCharacters
            || options.PasswordIterations is < UaUserCredential.MinimumIterations or > UaUserCredential.MaximumIterations
            || (options.PasswordOptions & ~KnownOptions) != 0 || options.MaximumStoredBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "The user management policy contains invalid flags or budgets.");
        try
        {
            if (UaUserCredential.Utf8.GetByteCount(options.PasswordRestrictions.Text ?? string.Empty) > options.MaximumTextBytes
                || UaUserCredential.Utf8.GetByteCount(options.PasswordRestrictions.Locale ?? string.Empty) > options.MaximumTextBytes)
                throw new ArgumentException("The password restriction text exceeds its UTF8 budget.", nameof(options));
        }
        catch (EncoderFallbackException error) { throw new ArgumentException("The password restriction text is invalid.", nameof(options), error); }
    }
    /// <summary>停止后的账户与存储不接受新的同步操作。</summary>
    private void ThrowIfStopped() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) != 0, this);
}
