using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>独立标准角色目录，配置和可浏览模型同事务提交，现有认证上下文按当前不可变代次重新解析。</summary>
public sealed class UaRoleManager
{
    /// <summary>九种标准角色始终存在并计入容量；三种保留映射不能修改，其余标准根不能删除。</summary>
    internal const int StandardRoleCount = 9;
    /// <summary>宿主回调持续修改配置时不能无限重读，超过界限拒绝本次授权。</summary>
    private const int MaximumResolutionAttempts = 3;
    /// <summary>服务器提供实例时钟、停止边界和唯一地址空间，不创建后台扫描任务。</summary>
    private readonly UaServer _server;
    /// <summary>低频配置变更串行化，稳定授权读取不进入该锁。</summary>
    private readonly object _gate = new();
    /// <summary>完整配置目录发布后不修改，角色缓存通过对象身份检测换代。</summary>
    private UaRoleCatalog _catalog = new(new(), 0);
    /// <summary>停止后拒绝新配置，旧会话也不能继续从该目录获取角色。</summary>
    private int _stopped;
    /// <summary>RoleSet管理根与方法保留原实例，外部替代模型不能接管内部目录。</summary>
    private readonly UaNode[] _roleSetNodes;

    /// <summary>构造阶段安装标准声明和初始九角色，宿主配置在首次实际使用时验证。</summary>
    internal UaRoleManager(UaServer server)
    {
        _server = server;
        var space = server.AddressSpace;
        space.AddNode(new(UaRoleIds.RoleSetType, NodeClass.ObjectType, new(0, "RoleSetType"), new("RoleSetType")));
        space.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, UaRoleIds.RoleSetType);
        space.AddNode(new(UaRoleIds.RoleSet, NodeClass.Object, new(0, "RoleSet"), new("RoleSet"), typeDefinition: UaRoleIds.RoleSetType));
        space.AddReference(UaNodeIds.Server, UaNodeIds.HasEventSource, UaRoleIds.RoleSet);
        var roles = new Dictionary<UaNodeId, UaRoleState>(); var mappings = 0;
        foreach (var owner in UaRoleDeclarations.Owners)
        {
            var configuration = new UaRoleConfiguration();
            if (owner.Id == UaRoleIds.Anonymous) configuration = configuration with
            {
                Identities = new[] {
                new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.Anonymous }, new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.AuthenticatedUser } }
            };
            else if (owner.Id == UaRoleIds.AuthenticatedUser) configuration = configuration with
            {
                Identities = new[] {
                new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.AuthenticatedUser } }
            };
            else if (owner.Id == UaRoleIds.TrustedApplication) configuration = configuration with
            {
                Identities = new[] {
                new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.TrustedApplication } }
            };
            var snapshot = new UaRoleSnapshot(configuration, new UaRoleOptions());
            var state = Create(owner, new(0, owner.Id == UaRoleIds.RoleNamePlaceholder ? "<RoleName>" : owner.Name), snapshot, true);
            for (var position = 0; position <= UaRoleDeclarations.Fields.Length; position++) space.AddNode(state.Nodes[position]);
            for (var position = 0; position < owner.Methods.Length; position++)
            {
                var methodPosition = 1 + UaRoleDeclarations.Fields.Length + position * 2;
                space.AddMethod(owner.Id, state.Nodes[methodPosition], owner.Inputs[position]);
                space.TryGetNode(owner.Inputs[position], out var arguments); state.Nodes[methodPosition + 1] = arguments!;
            }
            foreach (var reference in References(state)) space.AddReference(reference.Source, reference.ReferenceType, reference.Target);
            if (owner.Id == UaRoleIds.RoleType) space.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, owner.Id);
            else
            {
                space.AddReference(owner.Declaration ? UaRoleIds.RoleSetType : UaRoleIds.RoleSet, UaNodeIds.HasComponent, owner.Id);
                if (!owner.Declaration) space.AddReference(UaRoleIds.RoleSet, UaNodeIds.HasEventSource, owner.Id);
            }
            if (owner.Id == UaRoleIds.RoleNamePlaceholder) space.AddReference(owner.Id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptionalPlaceholder);
            if (!owner.Declaration) { roles.Add(owner.Id, state); mappings += snapshot.MappingCount; }
        }
        foreach (var method in UaRoleDeclarations.Methods)
        {
            InstallMethodType(method);
            if (!method.RoleSet) continue;
            space.AddMethod(UaRoleIds.RoleSetType, MethodNode(method.DeclarationIds[0], method, true),
                method.DeclarationIds[1], method.DeclarationIds.Length == 3 ? method.DeclarationIds[2] : default);
            space.AddReference(method.DeclarationIds[0], UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory);
            space.AddMethod(UaRoleIds.RoleSet, MethodNode(method.InstanceIds[0], method, false),
                method.InstanceIds[1], method.InstanceIds.Length == 3 ? method.InstanceIds[2] : default);
        }
        space.AddNode(new(UaRoleIds.AuditType, NodeClass.ObjectType, new(0, "RoleMappingRuleChangedAuditEventType"), new("RoleMappingRuleChangedAuditEventType"),
            options: new() { IsAbstract = true }));
        space.AddReference(UaNodeIds.AuditUpdateMethodEventType, UaNodeIds.HasSubtype, UaRoleIds.AuditType);
        _catalog = new(roles, mappings);
        var management = new List<UaNode>(); space.TryGetNode(UaRoleIds.RoleSet, out var roleSet); management.Add(roleSet!);
        foreach (var method in UaRoleDeclarations.Methods)
            if (method.RoleSet)
                foreach (var id in method.InstanceIds) { space.TryGetNode(id, out var node); management.Add(node!); }
        _roleSetNodes = management.ToArray();
    }

    /// <summary>标准能力模型就绪后只增加真实实例引用，失败的启动不留下半个角色目录。</summary>
    internal void AttachCapabilities() => _server.AddressSpace.AddReference(UaNodeIds.ServerCapabilities, UaNodeIds.HasComponent, UaRoleIds.RoleSet);

    /// <summary>真实Call完成后按原请求身份与结果报告角色审计；坏参数及授权拒绝不能伪报成功。</summary>
    internal void Audit(CallMethodRequest request, CallMethodResult result, UaAuthenticatedUser? user, string? auditEntryId)
    {
        if (Volatile.Read(ref _stopped) != 0) return;
        var catalog = Volatile.Read(ref _catalog); var source = UaRoleIds.RoleSet; var mapping = false; string? name = null;
        if (request.ObjectId == UaRoleIds.RoleSet)
        {
            foreach (var method in UaRoleDeclarations.Methods)
                if (method.RoleSet && (request.MethodId == method.InstanceIds[0] || request.MethodId == method.DeclarationIds[0])) { name = method.Name; break; }
        }
        else if (catalog.Roles.TryGetValue(request.ObjectId, out var state) && Owned(state))
        {
            var position = 0;
            foreach (var method in UaRoleDeclarations.Methods)
            {
                if (method.RoleSet) continue;
                if (request.MethodId == state.Owner.Methods[position] || request.MethodId == UaRoleDeclarations.Owners[0].Methods[position])
                { name = method.Name; source = request.ObjectId; mapping = true; break; }
                position++;
            }
        }
        if (name == null) return;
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
                    "InputArguments" => new(UaBuiltInType.Variant, request.InputArguments ?? Array.Empty<UaVariant>(), true),
                    "OutputArguments" => new(UaBuiltInType.Variant, result.OutputArguments ?? Array.Empty<UaVariant>(), true),
                    _ => default
                }));
        try
        {
            _server.ReportEvent(new UaEvent(mapping ? UaRoleIds.AuditType : UaNodeIds.AuditUpdateMethodEventType, source, "Role/" + name,
            now, new("Role method " + name + "."), UaEvent.MinimumSeverity, fields.ToArray()));
        }
        catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadNodeIdUnknown) { }
    }

    /// <summary>能力模型事务同时包含准确父类型和两组可选RoleSet声明，声明方法没有远程管理副作用。</summary>
    internal static void AppendCapabilityDeclarations(List<UaNode> nodes, List<UaModelReference> references)
    {
        nodes.Add(new(UaRoleIds.ServerTypeServerCapabilities, NodeClass.Object, new(0, "ServerCapabilities"), new("ServerCapabilities"),
            typeDefinition: UaNodeIds.ServerCapabilitiesType));
        references.Add(new(UaNodeIds.ServerType, UaNodeIds.HasComponent, UaRoleIds.ServerTypeServerCapabilities));
        references.Add(new(UaRoleIds.ServerTypeServerCapabilities, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
        foreach (var item in new[] { (UaRoleIds.ServerTypeRoleSet, UaRoleIds.ServerTypeServerCapabilities, true),
            (UaRoleIds.ServerCapabilitiesTypeRoleSet, UaNodeIds.ServerCapabilitiesType, false) })
        {
            nodes.Add(new(item.Item1, NodeClass.Object, new(0, "RoleSet"), new("RoleSet"), typeDefinition: UaRoleIds.RoleSetType));
            references.Add(new(item.Item2, UaNodeIds.HasComponent, item.Item1));
            references.Add(new(item.Item1, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
            foreach (var method in UaRoleDeclarations.Methods)
            {
                if (!method.RoleSet) continue;
                var ids = item.Item3 ? method.ServerDeclarationIds : method.CapabilitiesDeclarationIds;
                var signature = new UaMethod(method.Inputs, method.Outputs,
                    static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
                { Executable = false };
                nodes.Add(new(ids[0], NodeClass.Method, new(0, method.Name), new(method.Name), method: signature));
                nodes.Add(signature.CreateArgumentsNode(ids[1], true));
                references.Add(new(item.Item1, UaNodeIds.HasComponent, ids[0]));
                references.Add(new(ids[0], UaNodeIds.HasProperty, ids[1]));
                references.Add(new(ids[0], UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
                if (ids.Length == 3) { nodes.Add(signature.CreateArgumentsNode(ids[2], false)); references.Add(new(ids[0], UaNodeIds.HasProperty, ids[2])); }
            }
        }
    }

    /// <summary>新增角色的BrowseName按已注册URI限定，NodeId由本服务器分配，可信宿主可明确指定本地应用身份。</summary>
    public UaNodeId AddRole(string roleName, string? namespaceUri = null, UaNodeId nodeId = default, CancellationToken cancellationToken = default)
        => AddRoleCore(roleName, namespaceUri, nodeId, null, cancellationToken);

    /// <summary>移除自定义角色及其原属节点，标准角色、替代实例及取消均拒绝整个变更。</summary>
    public void RemoveRole(UaNodeId roleId, CancellationToken cancellationToken = default) => RemoveRoleCore(roleId, null, cancellationToken);

    /// <summary>可信宿主整份替换角色配置，先完整验证再发布；客户端使用标准逐项方法和两个布尔写属性。</summary>
    public void Configure(UaNodeId roleId, UaRoleConfiguration configuration, CancellationToken cancellationToken = default)
        => Change(roleId, _ => configuration, null, cancellationToken);

    /// <summary>增加一条已验证身份映射，等价条目返回BadAlreadyExists，不以成功掩盖重复。</summary>
    public void AddIdentity(UaNodeId roleId, IdentityMappingRuleType rule, CancellationToken cancellationToken = default)
        => ChangeIdentity(roleId, rule, false, null, cancellationToken);
    /// <summary>移除完整等价身份条件，未命中返回BadNotFound，保留其它规则顺序。</summary>
    public void RemoveIdentity(UaNodeId roleId, IdentityMappingRuleType rule, CancellationToken cancellationToken = default)
        => ChangeIdentity(roleId, rule, true, null, cancellationToken);
    /// <summary>添加需要已签名应用证明的URI，URI文本在配置边界一次验证。</summary>
    public void AddApplication(UaNodeId roleId, string applicationUri, CancellationToken cancellationToken = default)
        => ChangeApplication(roleId, applicationUri, false, null, cancellationToken);
    /// <summary>仅移除精确应用URI，大小写和尾斜线均参与身份比较。</summary>
    public void RemoveApplication(UaNodeId roleId, string applicationUri, CancellationToken cancellationToken = default)
        => ChangeApplication(roleId, applicationUri, true, null, cancellationToken);
    /// <summary>添加至少约束一个字段的端点规则，默认字段只在实际匹配时作为通配。</summary>
    public void AddEndpoint(UaNodeId roleId, EndpointType endpoint, CancellationToken cancellationToken = default)
        => ChangeEndpoint(roleId, endpoint, false, null, cancellationToken);
    /// <summary>按完整存储等价删除端点，不用通配匹配误删另一条规则。</summary>
    public void RemoveEndpoint(UaNodeId roleId, EndpointType endpoint, CancellationToken cancellationToken = default)
        => ChangeEndpoint(roleId, endpoint, true, null, cancellationToken);

    /// <summary>返回独占快照；缺失角色不制造可变占位对象。</summary>
    public bool TryGet(UaNodeId roleId, out UaRoleInfo? info)
    {
        if (Volatile.Read(ref _catalog).Roles.TryGetValue(roleId, out var state))
        { info = new(roleId, state.BrowseName, state.Owner.Reserved, state.WellKnown, state.Snapshot.Copy()); return true; }
        info = null; return false;
    }

    /// <summary>一次固定完整目录代次，所有返回数组及协议对象归调用者拥有。</summary>
    public UaRoleInfo[] GetRoles()
    {
        var catalog = Volatile.Read(ref _catalog); var result = new UaRoleInfo[catalog.Roles.Count]; var position = 0;
        foreach (var state in catalog.Roles.Values)
            result[position++] = new(state.Owner.Id, state.BrowseName, state.Owner.Reserved, state.WellKnown, state.Snapshot.Copy());
        return result;
    }

    /// <summary>稳定映射按会话复用解析结果；存在动态claims或自定义回调时每次重新裁决，不缓存撤权结果。</summary>
    internal UaRoleResolution Resolve(UaAuthenticatedUser user, UaRoleSessionIdentity? identity, UaRoleResolution? previous)
    {
        var options = Options(); var dynamic = options.ResolveClaims != null || options.ResolveCustomRole != null;
        for (var attempt = 0; attempt < MaximumResolutionAttempts; attempt++)
        {
            ThrowIfStopped(); var current = Volatile.Read(ref _catalog);
            var version = _server.AddressSpace.ModelVersion; var mutation = _server.AddressSpace.ModelMutationStamp;
            if (!dynamic && previous?.Catalog == current && previous.ModelVersion == version && previous.MutationStamp == mutation && ReferenceEquals(previous.Identity, identity)) return previous;
            RequireRoleSet();
            var claims = options.ResolveClaims?.Invoke(user); ValidateClaims(claims, options);
            var result = new List<UaNodeId>();
            foreach (var state in current.Roles.Values)
                if (Owned(state) && state.Snapshot.Matches(user, identity, claims, options.ResolveCustomRole, state.Owner.Id)) result.Add(state.Owner.Id);
            if (ReferenceEquals(current, Volatile.Read(ref _catalog)) && version == _server.AddressSpace.ModelVersion && mutation == _server.AddressSpace.ModelMutationStamp)
                return new(current, version, mutation, result.ToArray(), identity);
        }
        throw new UaException(UaStatusCodes.BadUserAccessDenied, "The role mapping changed repeatedly during authorization.");
    }

    /// <summary>停止只阻止新变更和授权，不修改已发布节点的最终配置。</summary>
    internal void Stop() { lock (_gate) Volatile.Write(ref _stopped, 1); }

    /// <summary>配置在监听前及每次使用时固定边界，标准根和其初始规则必须放得下。</summary>
    internal UaRoleOptions Options()
    {
        var options = _server.RoleOptions ?? throw new ArgumentException("Role options cannot be null.");
        if (options.MaximumRoles is < StandardRoleCount or > UaRolePermissions.MaximumRoles || options.MaximumMappings is < 4 or > 65536
            || options.MaximumTextBytes is < 1 or > 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(_server.RoleOptions), "Role options contain invalid capacity or text limits.");
        return options;
    }

    /// <summary>整批建立新角色图后在同一事务发布目录，错误和取消不会占用名称或泄漏字段节点。</summary>
    private UaNodeId AddRoleCore(string name, string? namespaceUri, UaNodeId id, UaMethodContext? context, CancellationToken token)
    {
        var options = Options(); UaRoleSnapshot.Text(name, options, false); UaRoleSnapshot.Text(namespaceUri, options, true);
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfStopped(); var current = Volatile.Read(ref _catalog);
            foreach (var role in current.Roles.Values) if (role.BrowseName.Name == name) throw new UaException(UaStatusCodes.BadAlreadyExists, "The role name already exists.");
            if (current.Roles.Count >= options.MaximumRoles) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The role directory is full.");
            ushort ns = 1;
            if (!string.IsNullOrEmpty(namespaceUri) && namespaceUri != UaNamespaceMetadataManager.StandardNamespaceUri)
            {
                var found = false; var namespaces = _server.AddressSpace.TextEncodingContext.NamespaceUris;
                for (var index = 0; index < namespaces.Count; index++) if (namespaces[index] == namespaceUri) { ns = (ushort)index; found = true; break; }
                if (!found) throw new UaException(UaStatusCodes.BadInvalidArgument, "The role BrowseName namespace URI is not registered.");
            }
            if (id.IsNull) id = ChildId();
            if (id.NamespaceIndex != 1) throw new UaException(UaStatusCodes.BadNodeIdInvalid, "A role identifier must belong to the server application namespace.");
            var fieldIds = new UaNodeId[UaRoleDeclarations.Fields.Length]; var methodIds = new UaNodeId[6]; var inputIds = new UaNodeId[methodIds.Length];
            for (var index = 0; index < fieldIds.Length; index++) fieldIds[index] = ChildId();
            for (var index = 0; index < methodIds.Length; index++) { methodIds[index] = ChildId(); inputIds[index] = ChildId(); }
            var owner = new UaRoleOwner(name, id, fieldIds, methodIds, inputIds, false, false);
            var state = Create(owner, new(ns, name), new(new(), options), false);
            var next = new Dictionary<UaNodeId, UaRoleState>(current.Roles) { [id] = state };
            var references = References(state); references.Add(new(UaRoleIds.RoleSet, UaNodeIds.HasComponent, id));
            references.Add(new(UaRoleIds.RoleSet, UaNodeIds.HasEventSource, id));
            var candidate = new UaRoleCatalog(next, current.MappingCount);
            _server.AddressSpace.ApplyManagedUpdate(_ => { RequireCurrent(current, context, PermissionType.Call); return new(state.Nodes, addedReferences: references); },
                () => Volatile.Write(ref _catalog, candidate), token);
            return id;
        }
    }

    /// <summary>删除前验证每个所属原实例，不能删除宿主在相同NodeId安装的后继对象。</summary>
    private void RemoveRoleCore(UaNodeId id, UaMethodContext? context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfStopped(); var current = Volatile.Read(ref _catalog); var state = Find(current, id, false);
            if (state.WellKnown) throw new UaException(UaStatusCodes.BadNoDeleteRights, "Well-known roles cannot be removed.");
            var next = new Dictionary<UaNodeId, UaRoleState>(current.Roles); next.Remove(id);
            var removed = Array.ConvertAll(state.Nodes, static node => node.NodeId); var candidate = new UaRoleCatalog(next, current.MappingCount - state.Snapshot.MappingCount);
            _server.AddressSpace.ApplyManagedUpdate(_ => { RequireCurrent(current, context, PermissionType.Call); RequireOwned(state); return new(removedNodes: removed); },
                () => Volatile.Write(ref _catalog, candidate), token);
        }
    }

    /// <summary>统一配置变更保留原节点，编译候选后复核原代次和原认证，发布动作只交换已经准备好的快照。</summary>
    private void Change(UaNodeId id, Func<UaRoleConfiguration, UaRoleConfiguration> change, UaMethodContext? context, CancellationToken token,
        UaAuthorizationContext? writer = null, UaNodeId writerNode = default)
    {
        token.ThrowIfCancellationRequested(); var options = Options();
        lock (_gate)
        {
            ThrowIfStopped(); var current = Volatile.Read(ref _catalog); var state = Find(current, id, true);
            if (context is { } call && Array.IndexOf(state.Owner.Methods, call.MethodId) < 0)
                throw new UaException(UaStatusCodes.BadMethodInvalid, "The role method belongs to an earlier instance.");
            if (!writerNode.IsNull && Array.IndexOf(state.Owner.Fields, writerNode) < 0)
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The role property belongs to an earlier instance.");
            var snapshot = new UaRoleSnapshot(change(state.Snapshot.Copy()), options);
            var mappings = current.MappingCount - state.Snapshot.MappingCount + snapshot.MappingCount;
            if (mappings > options.MaximumMappings) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The global role mapping budget has been reached.");
            var next = new Dictionary<UaNodeId, UaRoleState>(current.Roles) { [id] = state with { Snapshot = snapshot } }; var candidate = new UaRoleCatalog(next, mappings);
            _server.AddressSpace.ApplyManagedUpdate(_ =>
            {
                RequireCurrent(current, context, PermissionType.Call); RequireOwned(state);
                if (writer != null)
                {
                    var status = writer.Check(writerNode, PermissionType.Write);
                    if (status != UaStatusCodes.Good) throw new UaException(status, "The role property write authorization is no longer valid.");
                    RequireCurrent(current, null, PermissionType.Write);
                }
                return new();
            }, () => Volatile.Write(ref _catalog, candidate), token);
        }
    }

    /// <summary>身份条目的增删共用完整等价合同，未命中和重复不会改变目录代次。</summary>
    private void ChangeIdentity(UaNodeId id, IdentityMappingRuleType rule, bool remove, UaMethodContext? context, CancellationToken token)
    {
        var normalized = UaRoleSnapshot.Rule(rule, Options());
        Change(id, configuration => configuration with { Identities = Edit(configuration.Identities, normalized, remove, UaRoleSnapshot.Equivalent) }, context, token);
    }

    /// <summary>应用URI先验证再编辑，完整候选重新执行总量与重复核对。</summary>
    private void ChangeApplication(UaNodeId id, string uri, bool remove, UaMethodContext? context, CancellationToken token)
    {
        UaRoleSnapshot.Text(uri, Options(), false);
        if (!Uri.TryCreate(uri, UriKind.Absolute, out _)) throw new UaException(UaStatusCodes.BadInvalidArgument, "The application mapping URI must be absolute.");
        Change(id, configuration => configuration with { Applications = Edit(configuration.Applications, uri, remove, static (left, right) => left == right) }, context, token);
    }

    /// <summary>端点比较显式使用存储等价，不把默认字段的匹配通配扩展到增删操作。</summary>
    private void ChangeEndpoint(UaNodeId id, EndpointType endpoint, bool remove, UaMethodContext? context, CancellationToken token)
    {
        var normalized = UaRoleSnapshot.Endpoint(endpoint, Options());
        Change(id, configuration => configuration with { Endpoints = Edit(configuration.Endpoints, normalized, remove, UaRoleSnapshot.Equivalent) }, context, token);
    }

    /// <summary>三个真实列表消费者共用准确增删与顺序保持，不创建重复条目或删除未匹配对象。</summary>
    private static T[] Edit<T>(T[] source, T item, bool remove, Func<T, T, bool> equivalent)
    {
        var position = -1;
        for (var index = 0; index < source.Length; index++) if (equivalent(source[index], item)) { position = index; break; }
        if (remove && position < 0) throw new UaException(UaStatusCodes.BadNotFound, "The role mapping entry does not exist.");
        if (!remove && position >= 0) throw new UaException(UaStatusCodes.BadAlreadyExists, "The role mapping entry already exists.");
        var result = new T[source.Length + (remove ? -1 : 1)];
        if (!remove) { source.CopyTo(result, 0); result[^1] = item; }
        else { source.AsSpan(0, position).CopyTo(result); source.AsSpan(position + 1).CopyTo(result.AsSpan(position)); }
        return result;
    }

    /// <summary>方法分派使用已经生成的签名及真实原调用对象，在提交边界再次检查认证上下文。</summary>
    private ValueTask<CallMethodResult> Invoke(UaRoleMethod descriptor, UaMethodContext context, CancellationToken token)
    {
        if (descriptor.RoleSet)
        {
            if (context.ObjectId != UaRoleIds.RoleSet) throw new UaException(UaStatusCodes.BadMethodInvalid, "RoleSet methods require the standard RoleSet instance.");
            if (descriptor.Name == "AddRole")
            {
                var id = AddRoleCore((string)context.InputArguments.Span[0].Value!, (string?)context.InputArguments.Span[1].Value, default, context, token);
                return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.NodeId, id) } });
            }
            RemoveRoleCore((UaNodeId)context.InputArguments.Span[0].Value!, context, token);
        }
        else
        {
            var value = context.InputArguments.Span[0]; var id = context.ObjectId;
            switch (descriptor.Name)
            {
                case "AddIdentity": ChangeIdentity(id, Decode<IdentityMappingRuleType>(value), false, context, token); break;
                case "RemoveIdentity": ChangeIdentity(id, Decode<IdentityMappingRuleType>(value), true, context, token); break;
                case "AddApplication": ChangeApplication(id, (string)value.Value!, false, context, token); break;
                case "RemoveApplication": ChangeApplication(id, (string)value.Value!, true, context, token); break;
                case "AddEndpoint": ChangeEndpoint(id, Decode<EndpointType>(value), false, context, token); break;
                case "RemoveEndpoint": ChangeEndpoint(id, Decode<EndpointType>(value), true, context, token); break;
                default: throw new UaException(UaStatusCodes.BadMethodInvalid, "The role method is unknown.");
            }
        }
        return ValueTask.FromResult(new CallMethodResult());
    }

    /// <summary>协议结构只接受源生成的准确ExtensionObject类型，不以动态反射或字符串转换兜底。</summary>
    private static T Decode<T>(UaVariant value) where T : class, IUaEncodable
        => value.Value is UaExtensionObject extension && UaMessageEncoding.DecodeExtension(extension) is T typed ? typed
            : throw new UaException(UaStatusCodes.BadTypeMismatch, "The role method argument has an unexpected structure type.");

    /// <summary>受控布尔写操作保留原节点身份和认证上下文，类型、状态和权限失败均保留原配置。</summary>
    private uint WriteFlag(UaNodeId id, UaNodeId fieldId, string name, UaVariant value, UaAuthorizationContext? authorization)
    {
        try
        {
            Change(id, configuration => name == "ApplicationsExclude" ? configuration with { ApplicationsExclude = value.GetBoolean() }
                : configuration with { EndpointsExclude = value.GetBoolean() }, null, default, authorization, fieldId);
            return UaStatusCodes.Good;
        }
        catch (UaException exception) { return exception.StatusCode; }
        catch (ObjectDisposedException) { return UaStatusCodes.BadServerHalted; }
    }

    /// <summary>生成一组独占运行时节点，标准实例使用冻结身份，自定义实例保留相同线合同。</summary>
    private UaRoleState Create(UaRoleOwner owner, UaQualifiedName browseName, UaRoleSnapshot snapshot, bool wellKnown)
    {
        var nodes = new List<UaNode>(1 + UaRoleDeclarations.Fields.Length + owner.Methods.Length + owner.Inputs.Length);
        var declaration = owner.Declaration ? snapshot : null;
        var rootClass = owner.Id == UaRoleIds.RoleType ? NodeClass.ObjectType : NodeClass.Object;
        nodes.Add(new(owner.Id, rootClass, browseName, new(browseName.Name), typeDefinition: rootClass == NodeClass.Object ? UaRoleIds.RoleType : default,
            options: RootOptions()));
        for (var index = 0; index < UaRoleDeclarations.Fields.Length; index++)
        {
            var field = UaRoleDeclarations.Fields[index]; var id = owner.Fields[index];
            var options = AdminOptions(AccessRestrictionType.EncryptionRequired) with
            {
                ValueReader = () => new(ReadField(owner.Id, field.Name, declaration)),
                ContextValueWriter = field.Writable && !owner.Declaration ? (value, context) => WriteFlag(owner.Id, id, field.Name, value, context) : null
            };
            nodes.Add(new(id, NodeClass.Variable, new(0, field.Name), new(field.Name), field.DataType,
                new(snapshot.Read(field.Name)), writable: field.Writable && !owner.Declaration, valueRank: field.Rank, typeDefinition: UaNodeIds.PropertyType, options: options));
        }
        var position = 0;
        foreach (var method in UaRoleDeclarations.Methods)
        {
            if (method.RoleSet) continue;
            var node = MethodNode(owner.Methods[position], method, owner.Declaration); nodes.Add(node);
            nodes.Add(node.Method!.CreateArgumentsNode(owner.Inputs[position], true)); position++;
        }
        return new(owner, browseName, snapshot, nodes.ToArray(), wellKnown);
    }

    /// <summary>实例属性只从当前目录读取且不持有初始快照；类型声明保持静态初值，删除后旧回调拒绝读取。</summary>
    private UaVariant ReadField(UaNodeId id, string name, UaRoleSnapshot? declaration)
        => declaration != null ? declaration.Read(name) : Volatile.Read(ref _catalog).Roles.TryGetValue(id, out var state) ? state.Snapshot.Read(name)
            : throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The role has been removed.");

    /// <summary>将生成的字段、方法和参数身份连接成完整图，声明可选性只加在类型或占位成员上。</summary>
    private static List<UaModelReference> References(UaRoleState state)
    {
        var owner = state.Owner;
        var result = new List<UaModelReference>(owner.Fields.Length * (owner.Declaration ? 2 : 1)
            + owner.Methods.Length * (owner.Declaration ? 3 : 2));
        for (var index = 0; index < owner.Fields.Length; index++)
        {
            result.Add(new(owner.Id, UaNodeIds.HasProperty, owner.Fields[index]));
            if (owner.Declaration) result.Add(new(owner.Fields[index], UaNodeIds.HasModellingRule,
                UaRoleDeclarations.Fields[index].Optional ? UaNodeIds.ModellingRuleOptional : UaNodeIds.ModellingRuleMandatory));
        }
        for (var index = 0; index < owner.Methods.Length; index++)
        {
            result.Add(new(owner.Id, UaNodeIds.HasComponent, owner.Methods[index])); result.Add(new(owner.Methods[index], UaNodeIds.HasProperty, owner.Inputs[index]));
            if (owner.Declaration) result.Add(new(owner.Methods[index], UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
        }
        return result;
    }

    /// <summary>方法类型没有运行时副作用，实例方法的原认证由提交边界再次复核。</summary>
    private UaNode MethodNode(UaNodeId id, UaRoleMethod descriptor, bool declaration)
        => new(id, NodeClass.Method, new(0, descriptor.Name), new(descriptor.Name), method: new UaMethod(descriptor.Inputs, descriptor.Outputs,
            declaration ? static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable })
                : (context, token) => Invoke(descriptor, context, token))
        { Executable = !declaration },
            options: AdminOptions(descriptor.RoleSet ? AccessRestrictionType.SigningRequired : AccessRestrictionType.EncryptionRequired));

    /// <summary>独立MethodType及其参数元数据仍作为标准声明可浏览，不冒充可执行实例。</summary>
    private void InstallMethodType(UaRoleMethod descriptor)
    {
        var signature = new UaMethod(descriptor.Inputs, descriptor.Outputs,
            static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
        { Executable = false };
        var node = new UaNode(descriptor.TypeId, NodeClass.Method, new(0, descriptor.Name + "MethodType"), new(descriptor.Name + "MethodType"));
        var space = _server.AddressSpace; space.AddNode(node);
        space.AddNode(signature.CreateArgumentsNode(descriptor.InputId, true)); space.AddReference(node.NodeId, UaNodeIds.HasProperty, descriptor.InputId);
        if (!descriptor.OutputId.IsNull) { space.AddNode(signature.CreateArgumentsNode(descriptor.OutputId, false)); space.AddReference(node.NodeId, UaNodeIds.HasProperty, descriptor.OutputId); }
    }

    /// <summary>角色根对普通身份可见；管理权限只来自实际SecurityAdmin角色。</summary>
    private static UaNodeOptions RootOptions() => new()
    {
        RolePermissions = new[] {
        new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = PermissionType.Browse | PermissionType.Read },
        new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAuthenticatedUser, Permissions = PermissionType.Browse | PermissionType.Read },
        new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleSecurityAdmin, Permissions = UaRolePermissions.All } }
    };

    /// <summary>管理属性和方法显式固定标准角色及通道要求，不能被命名空间默认值放宽。</summary>
    private static UaNodeOptions AdminOptions(AccessRestrictionType restrictions) => new()
    {
        AccessRestrictions = restrictions,
        RolePermissions = new[] { new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleSecurityAdmin, Permissions = UaRolePermissions.All } }
    };

    /// <summary>自定义角色和成员使用服务器拥有的应用命名空间，数字身份不与浏览名URI混用。</summary>
    private static UaNodeId ChildId() => new(Guid.NewGuid(), 1);

    /// <summary>查询时区分未知、保留映射和已外部替换的实例，不能改动保留角色。</summary>
    private static UaRoleState Find(UaRoleCatalog catalog, UaNodeId id, bool mutable)
    {
        if (id.IsNull || !catalog.Roles.TryGetValue(id, out var state)) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The role does not exist.");
        if (mutable && state.Owner.Reserved) throw new UaException(UaStatusCodes.BadRequestNotAllowed, "Reserved role mappings cannot be modified.");
        return state;
    }

    /// <summary>模型事务内复核目录代次、停止状态和原调用权限，重入回调变更也必须完整拒绝旧候选。</summary>
    private void RequireCurrent(UaRoleCatalog expected, UaMethodContext? context, PermissionType permission)
    {
        ThrowIfStopped(); RequireRoleSet();
        if (context?.Authorization is { } authorization)
        {
            var status = authorization.Check(context.Value.MethodId, permission);
            if (status != UaStatusCodes.Good) throw new UaException(status, "The role management authorization is no longer valid.");
        }
        if (!ReferenceEquals(expected, Volatile.Read(ref _catalog))) throw new UaException(UaStatusCodes.BadInvalidState, "The role directory changed while the update was prepared.");
    }

    /// <summary>节点身份复核也覆盖布尔属性和方法，替代任何管理成员后旧规则不继续授予角色。</summary>
    private bool Owned(UaRoleState state)
    {
        if (state.Nodes[0].BrowseName != state.BrowseName || state.Nodes[0].TypeDefinition != UaRoleIds.RoleType) return false;
        foreach (var node in state.Nodes) if (!_server.AddressSpace.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(current, node)) return false;
        return true;
    }

    /// <summary>更新和删除不得接管同NodeId的外部后继节点。</summary>
    private void RequireOwned(UaRoleState state)
    {
        if (!Owned(state)) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "An owned role node has been removed or replaced.");
    }

    /// <summary>原RoleSet根或任何管理入口被删除、替换后拒绝配置与角色解析，防止目录和外部模型分离。</summary>
    private void RequireRoleSet()
    {
        foreach (var node in _roleSetNodes)
            if (!_server.AddressSpace.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(current, node))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "An owned RoleSet node has been removed or replaced.");
    }

    /// <summary>claims回调输出同样受全局文本及数量预算约束，损坏身份不能降级成无限列表或部分成功。</summary>
    private static void ValidateClaims(UaRoleClaims? claims, UaRoleOptions options)
    {
        if (claims == null) return;
        if ((long)claims.Roles.Length + claims.Groups.Length > options.MaximumMappings) throw new UaException(UaStatusCodes.BadUserAccessDenied, "The identity claims exceed their item budget.");
        UaRoleSnapshot.Text(claims.Issuer, options, true);
        foreach (var role in claims.Roles.Span) UaRoleSnapshot.Text(role, options, false);
        foreach (var group in claims.Groups.Span) UaRoleSnapshot.Text(group, options, false);
    }

    /// <summary>停止状态不依赖下一次维护扫描，调用同步观察实际服务器退场。</summary>
    private void ThrowIfStopped() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) != 0, this);
}

/// <summary>一个目录代次的映射和累计预算，发布后只读。</summary>
internal sealed record UaRoleCatalog(Dictionary<UaNodeId, UaRoleState> Roles, int MappingCount);
/// <summary>稳定角色图与当前配置的组合，配置变更保留原节点数组。</summary>
internal sealed record UaRoleState(UaRoleOwner Owner, UaQualifiedName BrowseName, UaRoleSnapshot Snapshot, UaNode[] Nodes, bool WellKnown);
/// <summary>某认证上下文的解析结果同时绑定目录、图代次和真实证书链证明，信任变更后不得复用旧链角色。</summary>
internal sealed record UaRoleResolution(UaRoleCatalog Catalog, long ModelVersion, long MutationStamp, UaNodeId[] Roles, UaRoleSessionIdentity? Identity);
