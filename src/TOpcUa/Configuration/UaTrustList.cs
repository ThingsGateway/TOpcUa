using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>证书组独占的标准信任目录，复用真实Session文件句柄，所有修改经配置事务暂存和生效。</summary>
public sealed class UaTrustList : IUaOpenFileOwner
{
    /// <summary>配置目录拥有内容事务和文件持久化，本对象只拥有标准文件资源。</summary>
    private readonly UaServerConfiguration _configuration;
    /// <summary>真实逻辑会话、时钟和AddressSpace属于同一服务器。</summary>
    private readonly UaServer _server;
    /// <summary>启用前固定的目录、块和句柄配额。</summary>
    private readonly UaServerConfigurationOptions _options;
    /// <summary>目录保留自身用途的验证策略和时钟，不能从另一证书组继承信任。</summary>
    private readonly UaCertificateValidator _initialValidator;
    /// <summary>锁顺序为Session门再句柄门，内容准备和密码运算不占句柄门。</summary>
    private readonly object _gate = new();
    /// <summary>句柄与掩码绑定，Session转移不会变更其原始所有者。</summary>
    private readonly Dictionary<uint, (UaOpenFile File, uint Masks)> _handles = new();
    /// <summary>共享文件引擎的标准对象，公开节点使用源生成的准确身份。</summary>
    private readonly UaFileObject _file;
    /// <summary>句柄终生不复用，耗尽后明确拒绝而非回绕接管旧客户端。</summary>
    private uint _lastHandle;
    /// <summary>停止后禁止任何新文件及目录变更。</summary>
    private bool _stopped;
    /// <summary>证书目录变更保留文件准入，解析和密码运算期间不占句柄门且不允许交错Open。</summary>
    private bool _changing;
    /// <summary>完整生效目录和验证器以同一不可变代次发布。</summary>
    private UaTrustListState _active;
    /// <summary>句柄释放异常由服务器最终收尾观察，不能隐去真实失败。</summary>
    private long _closeFailures;

    /// <summary>准确标准实例身份，不要求用户散写数字节点。</summary>
    public UaNodeId NodeId { get; }
    /// <summary>尚未真实退出的文件资源计入打开数量，关闭请求发起不提前归还容量。</summary>
    public int OpenCount { get { lock (_gate) return _handles.Count; } }
    /// <summary>共享流引擎的真实退出失败数，正常内存流应保持零。</summary>
    public long CloseFailureCount => Interlocked.Read(ref _closeFailures);
    /// <summary>后继握手只消费当前代次，暂存变更不会提前改变信任决策。</summary>
    internal UaCertificateValidator Validator => Volatile.Read(ref _active).Validator;
    /// <summary>配置事务借用不可变目录，外部只能通过Read取得独占副本。</summary>
    internal UaTrustListState Active => Volatile.Read(ref _active);

    /// <summary>提交期间保留文件准入，已有写句柄必须先关闭；读句柄继续持有原快照。</summary>
    internal void BeginApply()
    {
        lock (_gate)
        {
            RequireActive();
            if (_changing || _file.HasWriter) throw new UaException(UaStatusCodes.BadInvalidState, "A trust list is still open for writing.");
            _changing = true;
        }
    }

    /// <summary>以宿主显式信任和本地应用链初始化，不增加受信根且不导出任何私钥。</summary>
    internal UaTrustList(UaServerConfiguration configuration, UaServer server, UaServerConfigurationOptions options, bool userToken = false, bool https = false)
    {
        _configuration = configuration; _server = server; _options = options;
        NodeId = https ? UaTrustListIds.HttpsInstance : userToken ? UaTrustListIds.UserInstance : UaTrustListIds.Instance;
        _initialValidator = https ? options.HttpsCertificate!.CertificateValidator
            : userToken ? server.UserCertificateAuthentication!.CertificateValidator : server.Security!.CertificateValidator;
        var data = _initialValidator.ExportTrustList();
        if (!userToken && !https)
        {
            using var chain = UaCertificateChain.Read(server.Security!.ApplicationCertificateChain.IsEmpty
                ? server.Security.ApplicationCertificate.RawDataMemory : server.Security.ApplicationCertificateChain);
            var issuers = new List<byte[]?>(data.IssuerCertificates!);
            foreach (var issuer in chain.Issuers)
                if (!issuers.Exists(bytes => bytes.AsSpan().SequenceEqual(issuer.RawDataMemory.Span))) issuers.Add(issuer.RawData);
            data.IssuerCertificates = issuers.ToArray();
        }
        _active = Prepare(data, null);
        _file = new(new(string.Empty, false, (ulong)_active.Encoded.Length, true, DateTime.MinValue), https ? "HttpsTrustList" : userToken ? "UserTokenTrustList" : "ApplicationTrustList", NodeId);
    }

    /// <summary>可信宿主取得独立快照；掩码外的列表保持null，不能把未选择解释成清空。</summary>
    public TrustListDataType Read(uint masks = (uint)TrustListMasks.All) => Select(_configuration.ReadTrustList(this).Data, masks);
    /// <summary>可信宿主暂存指定列表，未选择的列表保留前一候选，统一ApplyChanges后生效。</summary>
    public void Update(TrustListDataType value, CancellationToken cancellationToken = default)
        => _configuration.StageTrustList(this, value, null, cancellationToken);
    /// <summary>可信宿主暂存单个证书，重复添加幂等且不改变原缓冲。</summary>
    public void AddCertificate(byte[] certificate, bool isTrustedCertificate, CancellationToken cancellationToken = default)
        => ChangeCertificate(certificate, null, isTrustedCertificate, true, null, cancellationToken);
    /// <summary>SHA1指纹是标准证书标识，删除不存在项明确失败；不会按主体字符串批量删除。</summary>
    public void RemoveCertificate(string thumbprint, bool isTrustedCertificate, CancellationToken cancellationToken = default)
        => ChangeCertificate(null, thumbprint, isTrustedCertificate, false, null, cancellationToken);

    /// <summary>共用声明只安装一次，各组实例仅绑定其原目录，声明方法不能执行实例副作用。</summary>
    internal void AppendModel(List<UaNode> nodes, List<UaModelReference> references)
    {
        foreach (var type in NodeId == UaTrustListIds.Instance ? UaTrustListDeclarations.MethodTypes : Array.Empty<UaTrustListMethod>())
        {
            var method = new UaMethod(type.Inputs, type.Outputs, static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable })) { Executable = false };
            nodes.Add(new(type.Id, NodeClass.Method, new(0, type.Name + "MethodType"), new(type.Name + "MethodType")));
            nodes.Add(method.CreateArgumentsNode(type.InputId, true)); references.Add(new(type.Id, UaNodeIds.HasProperty, type.InputId));
            if (!type.OutputId.IsNull) { nodes.Add(method.CreateArgumentsNode(type.OutputId, false)); references.Add(new(type.Id, UaNodeIds.HasProperty, type.OutputId)); }
        }
        foreach (var layout in UaTrustListDeclarations.Layouts)
        {
            if (NodeId == UaTrustListIds.UserInstance ? layout.Name != "UserInstance"
                : NodeId == UaTrustListIds.HttpsInstance ? layout.Name != "HttpsInstance" : layout.Name is "UserInstance" or "HttpsInstance") continue;
            var type = layout.Name == "Type"; var instance = layout.Id == NodeId;
            var parent = layout.Name switch
            {
                "Group" => UaServerConfigurationIds.CertificateGroupType,
                "Declaration" => UaServerConfigurationIds.DefaultApplicationGroupDeclaration,
                "Folder" => UaServerConfigurationIds.DefaultApplicationGroupFolderDeclaration,
                "UserFolder" => UaServerConfigurationIds.DefaultUserTokenGroupFolderDeclaration,
                "UserDeclaration" => UaServerConfigurationIds.DefaultUserTokenGroupDeclaration,
                "UserInstance" => UaServerConfigurationIds.DefaultUserTokenGroup,
                "HttpsFolder" => UaServerConfigurationIds.DefaultHttpsGroupFolderDeclaration,
                "HttpsDeclaration" => UaServerConfigurationIds.DefaultHttpsGroupDeclaration,
                "HttpsInstance" => UaServerConfigurationIds.DefaultHttpsGroup,
                "Instance" => UaServerConfigurationIds.DefaultApplicationGroup,
                _ => UaNodeIds.FileType
            };
            var access = Access();
            var root = new UaNode(layout.Id, type ? NodeClass.ObjectType : NodeClass.Object, new(0, type ? "TrustListType" : "TrustList"),
                new(type ? "TrustListType" : "TrustList"), typeDefinition: type ? default : UaTrustListIds.Type, options: access);
            nodes.Add(root); if (instance) _file.Nodes.Add(root);
            references.Add(new(parent, type ? UaNodeIds.HasSubtype : UaNodeIds.HasComponent, layout.Id));
            if (instance) references.Add(new(UaServerConfigurationIds.InstanceId, UaNodeIds.HasEventSource, layout.Id));
            if (!type && !instance) references.Add(new(layout.Id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
            foreach (var property in layout.Properties)
            {
                var node = new UaNode(property.Id, NodeClass.Variable, new(0, property.Name), new(property.Name), property.DataType, typeDefinition: UaNodeIds.PropertyType,
                    options: access with { ValueReader = () => new(ReadProperty(property.Name, instance)) });
                nodes.Add(node); references.Add(new(layout.Id, UaNodeIds.HasProperty, property.Id));
                if (instance) { _file.Nodes.Add(node); _file.Properties.Add(property.Name, node); }
                else references.Add(new(property.Id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
            }
            foreach (var method in layout.Methods)
            {
                var bound = new UaMethod(method.Inputs, method.Outputs, instance ? (context, token) => Invoke(method, context, token)
                    : static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
                { Executable = instance };
                UaFileModel.AppendMethod(nodes, references, layout.Id, method.Id, method.InputId, method.OutputId, method.Name, bound, access);
                if (!instance) references.Add(new(method.Id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
            }
        }
    }

    /// <summary>标准属性使用准确的文件快照和真实资源计数，不公布尚未成功提交的时间。</summary>
    private UaVariant ReadProperty(string name, bool instance) => name switch
    {
        "Size" => UaVariant.FromUInt64(instance ? (ulong)_configuration.ReadTrustList(this).Encoded.Length : 0),
        "Writable" or "UserWritable" => UaVariant.FromBoolean(true),
        "OpenCount" => UaVariant.FromUInt16(instance ? checked((ushort)OpenCount) : (ushort)0),
        "LastUpdateTime" => UaVariant.FromDateTime(instance ? Active.UpdatedAt : DateTime.MinValue),
        _ => throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The trust list property is unknown.")
    };
    /// <summary>标准信任目录要求真实SecurityAdmin、签名及Session，保持已有宿主默认安全策略。</summary>
    private static UaNodeOptions Access() => new()
    {
        AccessRestrictions = AccessRestrictionType.SessionRequired | AccessRestrictionType.SigningRequired,
        RolePermissions = new[] { new RolePermissionType { RoleId = UaRoleIds.SecurityAdmin, Permissions = UaRolePermissions.All } }
    };

    /// <summary>所有实例方法先复核原模型及Session；文件句柄始终沿原真实Session生命周期。</summary>
    private async ValueTask<CallMethodResult> Invoke(UaTrustListMethod method, UaMethodContext context, CancellationToken token)
    {
        if (context.ObjectId != NodeId || context.MethodId != method.Id) throw new UaException(UaStatusCodes.BadMethodInvalid, "The trust list method requires its standard instance.");
        _configuration.RequireTrustContext(context, token);
        if (context.User is not { } user || user.SessionToken.IsNull) throw new UaException(UaStatusCodes.BadSessionIdInvalid, "Trust list file methods require an authenticated session.");
        var session = _server.FindSession(user.SessionToken); var args = context.InputArguments;
        if (method.Name is "Open" or "OpenWithMasks")
        {
            var mode = method.Name == "Open" ? (UaFileOpenMode)args.Span[0].GetByte() : UaFileOpenMode.Read;
            var masks = method.Name == "OpenWithMasks" ? args.Span[0].GetUInt32() : (uint)TrustListMasks.All; RequireMasks(masks);
            if (mode != UaFileOpenMode.Read && mode != (UaFileOpenMode.Write | UaFileOpenMode.EraseExisting))
                throw new UaException(UaStatusCodes.BadInvalidArgument, "A trust list must be opened for reading or erased writing.");
            if ((mode & UaFileOpenMode.Write) != 0) _configuration.RequireTrustMutationContext(context, token);
            UaOpenFile opened;
            lock (session.Gate)
            {
                RequireSession(session);
                lock (_gate)
                {
                    RequireActive();
                    if (_changing) throw new UaException(UaStatusCodes.BadInvalidState, "The trust list is being changed.");
                    if (_handles.Count >= _options.MaximumOpenTrustLists || _lastHandle == uint.MaxValue)
                        throw new UaException(UaStatusCodes.BadResourceUnavailable, "The trust list handle limit was reached.");
                    var write = (mode & UaFileOpenMode.Write) != 0;
                    if (_file.HasWriter || write && _handles.Count != 0) throw new UaException(UaStatusCodes.BadInvalidState, "The trust list is already open with conflicting access.");
                    opened = new(this, ++_lastHandle, _file, session, mode); _handles.Add(opened.Handle, (opened, masks));
                    (session.OpenFiles ??= new()).Add(opened); _file.HasWriter = write; _file.OpenCount++;
                }
            }
            try { await opened.OpenAsync(_options.MaximumTrustListBytes, token).ConfigureAwait(false); _configuration.RequireTrustContext(context, token); }
            catch { await opened.Retire().ConfigureAwait(false); throw; }
            return new() { OutputArguments = new[] { UaVariant.FromUInt32(opened.Handle) } };
        }
        if (method.Name is "AddCertificate" or "RemoveCertificate")
        {
            ChangeCertificate(method.Name == "AddCertificate" ? (byte[]?)args.Span[0].Value : null,
                method.Name == "RemoveCertificate" ? (string?)args.Span[0].Value : null, args.Span[1].GetBoolean(), method.Name == "AddCertificate", context, token);
            return new();
        }
        if (method.Name is "Write" or "CloseAndUpdate") _configuration.RequireTrustMutationContext(context, token);
        UaOpenFile file;
        lock (session.Gate)
        {
            RequireSession(session);
            lock (_gate)
            {
                RequireActive();
                if (!_handles.TryGetValue(args.Span[0].GetUInt32(), out var entry) || !ReferenceEquals(entry.File.Session, session))
                    throw new UaException(UaStatusCodes.BadInvalidState, "The trust list handle belongs to another session or no longer exists.");
                file = entry.File;
            }
        }
        if (method.Name == "CloseAndUpdate")
        {
            await file.CommitAsync(async (stream, cancellation) =>
            {
                var bytes = new byte[checked((int)stream.Length)]; await stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
                _configuration.StageTrustList(this, Decode(bytes), context, cancellation);
            }, token).ConfigureAwait(false);
            return new() { OutputArguments = new[] { UaVariant.FromBoolean(true) } };
        }
        var standard = method.Name switch
        {
            "Close" => UaNodeIds.FileTypeClose,
            "Read" => UaNodeIds.FileTypeRead,
            "Write" => UaNodeIds.FileTypeWrite,
            "GetPosition" => UaNodeIds.FileTypeGetPosition,
            "SetPosition" => UaNodeIds.FileTypeSetPosition,
            _ => throw new UaException(UaStatusCodes.BadMethodInvalid, "The trust list operation is unknown.")
        };
        return await file.InvokeAsync(standard, args, _options.MaximumTrustListBlockBytes, _options.MaximumTrustListBytes, token).ConfigureAwait(false);
    }

    /// <summary>证书方法在配置门内合并与提交，防止并发添加读取同一旧快照而丢失更新。</summary>
    private void ChangeCertificate(byte[]? certificate, string? thumbprint, bool trusted, bool adding, UaMethodContext? context, CancellationToken token)
        => _configuration.ChangeTrustCertificate(this, certificate, thumbprint, trusted, adding, context, token);

    /// <summary>配置门内保留目录独占准入，文件资源释放前不允许单证书或本地目录修改。</summary>
    internal void BeginDirectoryChange()
    {
        lock (_gate)
        {
            RequireActive();
            if (_changing || _handles.Count != 0) throw new UaException(UaStatusCodes.BadInvalidState, "An open or changing trust list cannot be modified by this operation.");
            _changing = true;
        }
    }

    /// <summary>配置事务退出后恢复Open准入，停止标志独立保留而不因失败回滚重启目录。</summary>
    internal void EndDirectoryChange() { lock (_gate) _changing = false; }

    /// <summary>指定列表按完整目录合并，严格验证证书/CRL及总预算后才可成为新候选。</summary>
    internal UaTrustListState Prepare(TrustListDataType value, UaTrustListState? baseline, CancellationToken token = default)
    {
        RequireMasks(value.SpecifiedLists);
        var old = baseline?.Data; var mask = value.SpecifiedLists;
        var merged = new TrustListDataType
        {
            SpecifiedLists = (uint)TrustListMasks.All,
            TrustedCertificates = Copy((mask & (uint)TrustListMasks.TrustedCertificates) != 0 ? value.TrustedCertificates : old?.TrustedCertificates),
            TrustedCrls = Copy((mask & (uint)TrustListMasks.TrustedCrls) != 0 ? value.TrustedCrls : old?.TrustedCrls),
            IssuerCertificates = Copy((mask & (uint)TrustListMasks.IssuerCertificates) != 0 ? value.IssuerCertificates : old?.IssuerCertificates),
            IssuerCrls = Copy((mask & (uint)TrustListMasks.IssuerCrls) != 0 ? value.IssuerCrls : old?.IssuerCrls)
        };
        token.ThrowIfCancellationRequested(); var encoded = Encode(merged);
        try { return new(merged, (baseline?.Validator ?? _initialValidator).WithTrustList(merged, token), encoded); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadCertificateChainIncomplete)
        { throw new UaException(UaStatusCodes.BadCertificateInvalid, "The resulting trust list has an incomplete certificate chain.", error); }
        catch (Exception error) when (error is ArgumentException or CryptographicException)
        { throw new UaException(UaStatusCodes.BadCertificateInvalid, "The trust list contains invalid certificate or revocation data.", error); }
    }
    /// <summary>最终配置提交中只发布已准备代次，不再执行解析、磁盘或密码操作。</summary>
    internal void Publish(UaTrustListState state) => Volatile.Write(ref _active, state);
    /// <summary>完整编码使用既有源生成Binary codec，文件正文不带ExtensionObject外壳。</summary>
    internal byte[] Encode(TrustListDataType value)
    {
        var bytes = UaMessageEncoding.EncodeExtension(value, Limits()).Body!;
        if (bytes.Length > _options.MaximumTrustListBytes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The trust list exceeds its byte limit.");
        return bytes;
    }
    /// <summary>反序列化同时检查尾部、数组和消息配额，坏文件不能静默忽略剩余内容。</summary>
    internal TrustListDataType Decode(byte[] bytes)
    {
        if (bytes.Length > _options.MaximumTrustListBytes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The trust list exceeds its byte limit.");
        return (TrustListDataType)(UaMessageEncoding.DecodeExtension(new(new(UaBinaryEncodingIds.TrustListDataType), (byte)UaExtensionObjectEncodings.Binary, bytes), Limits())
            ?? throw new UaException(UaStatusCodes.BadDecodingError, "The trust list file is not a standard binary body."));
    }
    /// <summary>目录预算约束数组复制和解码，不能先分配无界输入再判断文件长度。</summary>
    private UaEncodingLimits Limits() => new(_options.MaximumTrustListBytes, _options.MaximumTrustListBytes, 256);
    /// <summary>四个标准选择位之外一律拒绝，None是合法的空选择而不是All。</summary>
    private static void RequireMasks(uint masks)
    {
        if ((masks & ~(uint)TrustListMasks.All) != 0) throw new UaException(UaStatusCodes.BadInvalidArgument, "The trust list mask contains undefined bits.");
    }
    /// <summary>复制前检查单组和单项预算，公有API的可变数组不能进入共享状态。</summary>
    private byte[][] Copy(byte[]?[]? items)
    {
        if (items == null) return Array.Empty<byte[]>();
        if (items.Length > 256) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The trust list exceeds its item limit.");
        var result = new byte[items.Length][]; var bytes = 0L;
        for (var index = 0; index < items.Length; index++)
        {
            var item = items[index]; bytes += item?.Length ?? 0;
            if (item is not { Length: > 0 }) throw new UaException(UaStatusCodes.BadCertificateInvalid, "A trust list item is empty.");
            if (bytes > _options.MaximumTrustListBytes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The trust list exceeds its byte limit.");
            result[index] = item.AsSpan().ToArray();
        }
        return result;
    }
    /// <summary>掩码读取仅复制所选目录，不把未选数组作为删除指令返回。</summary>
    private TrustListDataType Select(TrustListDataType data, uint masks)
    {
        RequireMasks(masks);
        return new()
        {
            SpecifiedLists = masks,
            TrustedCertificates = (masks & (uint)TrustListMasks.TrustedCertificates) == 0 ? null : Copy(data.TrustedCertificates),
            TrustedCrls = (masks & (uint)TrustListMasks.TrustedCrls) == 0 ? null : Copy(data.TrustedCrls),
            IssuerCertificates = (masks & (uint)TrustListMasks.IssuerCertificates) == 0 ? null : Copy(data.IssuerCertificates),
            IssuerCrls = (masks & (uint)TrustListMasks.IssuerCrls) == 0 ? null : Copy(data.IssuerCrls)
        };
    }
    /// <summary>流在保留真实句柄后创建，读者使用独立快照，写者从空文件开始且Close默认放弃。</summary>
    ValueTask<Stream> IUaOpenFileOwner.OpenStreamAsync(UaOpenFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); uint masks;
        lock (_gate) { RequireActive(); masks = _handles[file.Handle].Masks; }
        return ValueTask.FromResult<Stream>((file.Mode & UaFileOpenMode.Write) != 0 ? new MemoryStream()
            : new MemoryStream(masks == (uint)TrustListMasks.All ? _configuration.ReadTrustList(this).Encoded : Encode(Read(masks)), false));
    }
    /// <summary>实际流退出后才归还Session及文件容量，失败或取消的Open也沿同一入口收尾。</summary>
    void IUaOpenFileOwner.Release(UaOpenFile file)
    {
        lock (file.Session.Gate)
        {
            file.Session.OpenFiles?.Remove(file);
            lock (_gate) { if (!_handles.Remove(file.Handle)) return; _file.OpenCount--; if ((file.Mode & UaFileOpenMode.Write) != 0) _file.HasWriter = false; }
        }
    }
    /// <summary>异常退出保留可观察计数，不能将资源失败误计为成功关闭。</summary>
    void IUaOpenFileOwner.RecordCloseFailure() => Interlocked.Increment(ref _closeFailures);
    /// <summary>文件入口不能借用已退出或超时的Session创建新的管理资源。</summary>
    private void RequireSession(UaServerSession session)
    {
        if (session.Retired || !session.Activated || session.IsExpired(_server.TimeProvider)) throw new UaException(UaStatusCodes.BadSessionClosed, "The trust list owner session has closed or expired.");
    }
    /// <summary>停止发布后新入口立即拒绝，即使模型尚待服务器统一释放。</summary>
    private void RequireActive() { if (_stopped) throw new UaException(UaStatusCodes.BadInvalidState, "The trust list has stopped."); }
    /// <summary>关闭准入并发起所有流退役，服务器最终异步收尾等待同一组真实资源。</summary>
    internal Task StopAsync()
    {
        UaOpenFile[] handles; lock (_gate) { _stopped = true; handles = _handles.Values.Select(static item => item.File).ToArray(); }
        return Task.WhenAll(handles.Select(static file => file.Retire()));
    }
}
