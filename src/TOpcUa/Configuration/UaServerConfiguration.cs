using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>独立Part12应用证书配置，CSR及证书先暂存，ApplyChanges才原子发布新的监听身份。</summary>
public sealed class UaServerConfiguration
{
    /// <summary>Nonce最少字节数及主体文本预算，避免管理请求进入无界密码处理。</summary>
    private const int MinimumNonceBytes = 32, MaximumSubjectCharacters = 4096;
    /// <summary>自签证书缺省有效期以日计，主机条目及其长度在密码运算前有界检查。</summary>
    private const int DefaultCertificateLifetimeInDays = 365, MaximumHostNames = 256, MaximumHostNameCharacters = 253;
    /// <summary>RSA SHA256应用证书只接受标准定义的三种密钥位数。</summary>
    private const int RsaMinimumKeyBits = 2048, RsaIntermediateKeyBits = 3072, RsaMaximumKeyBits = 4096;
    /// <summary>传统RSA证书槽允许的最小位数，只有宿主显式采用该身份时才配置此槽。</summary>
    private const int RsaLegacyKeyBits = 1024;
    /// <summary>附带TLS签发链只允许有限层级，在加载任何证书句柄前拒绝超额数组。</summary>
    private const int MaximumIssuerCertificates = 16;
    /// <summary>Part12规定自签证书在调用前一天开始有效，生效校验仍使用服务器实际时钟。</summary>
    private static readonly TimeSpan CertificateStartOffset = TimeSpan.FromDays(1);
    /// <summary>所有资源归当前服务器，不能被其它监听实例共享可变配置。</summary>
    private readonly UaServer _server;
    /// <summary>固定预算和可选文件合同，监听期间不替换。</summary>
    private readonly UaServerConfigurationOptions _options;
    /// <summary>证书槽类型由初始身份固定，合法换钥不会改写CertificateTypes标准合同。</summary>
    private readonly UaNodeId _certificateType;
    /// <summary>低频配置、CSR密钥和拒绝目录串行；正常消息不取得此锁。</summary>
    private readonly object _gate = new();
    /// <summary>显式文件模式持有独占租约，内存模式保持空值。</summary>
    private readonly UaApplicationCertificateStore? _store;
    /// <summary>尚未生效的私钥身份由本管理器独占，成功生效后转交服务器。</summary>
    private UaApplicationIdentity? _pending;
    /// <summary>生效TLS身份归配置管理，连接在握手时取得本代完整链引用。</summary>
    private UaTlsCertificateIdentity? _https;
    /// <summary>TLS候选与应用候选分别拥有资源，同一次Apply才共同发布。</summary>
    private UaTlsCertificateIdentity? _pendingHttps;
    /// <summary>删除TLS槽只影响本事务，未补回身份时不能提交。</summary>
    private bool _pendingHttpsDeletion;
    /// <summary>删除仅改变事务中的槽位占用；Apply不得让正在使用的端点失去身份。</summary>
    private bool _pendingDeletion;
    /// <summary>空引用表示没有事务，Null节点表示可信宿主事务；远端使用真实认证令牌隔离同名管理员。</summary>
    private UaNodeId? _transactionOwner;
    /// <summary>事务诊断只在配置门内替换，数组始终内部拥有，读取时复制给本次响应。</summary>
    private UaConfigurationTransactionDiagnostics _transactionDiagnostics = new(DateTime.MinValue, DateTime.MinValue, UaStatusCodes.Good,
        Array.Empty<UaNodeId>(), Array.Empty<UaNodeId>(), Array.Empty<TransactionErrorType>());
    /// <summary>与证书共用一个提交边界的完整信任目录候选，未生效时不影响后续握手。</summary>
    private UaTrustListState? _pendingTrust;
    /// <summary>用户信任候选与应用信任分别保存，共享事务失败时一并放弃。</summary>
    private UaTrustListState? _pendingUserTrust;
    /// <summary>TLS客户端信任候选不能提前影响握手或其它两个目录。</summary>
    private UaTrustListState? _pendingHttpsTrust;
    /// <summary>标准信任目录及文件句柄由本配置管理器唯一拥有。</summary>
    public UaTrustList TrustList { get; } = null!;
    /// <summary>显式启用的用户证书信任目录，只影响用户身份认证，不拥有应用私钥。</summary>
    public UaTrustList? UserTokenTrustList { get; }
    /// <summary>显式HTTPS组的TLS客户端信任，应用证明和用户令牌不使用该目录。</summary>
    public UaTrustList? HttpsTrustList { get; }
    /// <summary>原生宿主只在成功提交TLS变更后安排旧连接复核，普通请求没有事件分配。</summary>
    public event Action? HttpsChanged;
    /// <summary>TLS握手是否请求客户端证书，由启用时的宿主配置固定。</summary>
    public bool RequestsHttpsClientCertificate => _options.HttpsCertificate?.RequestClientCertificate == true;
    /// <summary>握手和轮换复核消费同一已提交目录，稳定连接只保存轻量代次。</summary>
    public UaCertificateValidator HttpsValidator => HttpsTrustList?.Validator
        ?? throw new InvalidOperationException("The HTTPS certificate group is not enabled.");
    /// <summary>连接代次比较不需要复制私钥或保留完整历史身份。</summary>
    public object? HttpsIdentityEpoch => Volatile.Read(ref _https)?.Epoch;
    /// <summary>仅显式提供宿主配置实现时安装标准文件实例，普通证书配置不创建文件工作。</summary>
    public UaConfigurationFile? ConfigurationFile { get; }
    /// <summary>配置文件的完整写入、提交与待确认事务共用一个准确预留，阻止证书和信任事务交错。</summary>
    private object? _configurationFileReservation;
    /// <summary>停止排空包含文件提供者、定时转换及Session文件流。</summary>
    private Task? _configurationFileShutdown;
    /// <summary>服务器停机等待真实信任目录文件资源退出，重复停止共享同一排空任务。</summary>
    private Task? _trustShutdown;
    /// <summary>只有显式恢复提供者才拥有延后响应和关机调度；普通证书配置不分配恢复资源。</summary>
    private readonly UaServerConfigurationReset? _reset;
    /// <summary>安装失败和正常停止共用恢复取消与排空任务，未启动的可选恢复资源也必须释放。</summary>
    private Task? _resetShutdown;
    /// <summary>最后一次成功CSR生成的新密钥，只允许对应公钥的证书接管。</summary>
    private AsymmetricAlgorithm? _signingKey;
    /// <summary>TLS CSR只保留本组最后一次私钥，不能与应用CSR互相接管。</summary>
    private AsymmetricAlgorithm? _httpsSigningKey;
    /// <summary>已成功准备、尚未由启动入口采用的文件恢复状态。</summary>
    private UaStoredApplicationCertificate? _restored;
    /// <summary>拒绝列表只保存公开叶证书，获取时返回独占副本。</summary>
    private readonly List<byte[]> _rejected = new();
    /// <summary>用户认证拒绝的公开叶独立限额，不能混入应用组的拒绝目录。</summary>
    private readonly List<byte[]> _rejectedUsers = new();
    /// <summary>真实TLS认证拒绝的公开叶独立有界保留。</summary>
    private readonly List<byte[]> _rejectedHttps = new();
    /// <summary>所有原节点和关系参与提交复核，外部同编号替代不能接管方法闭包。</summary>
    private readonly UaNode[] _nodes;
    /// <summary>当前管理模型所要求的标准引用，包括共享配置根的父关系。</summary>
    private readonly UaModelReference[] _references;
    /// <summary>整体安装事务只发布尚未存在的节点和关系，保留原共享根对象。</summary>
    private readonly UaAddressSpaceUpdate _installation;
    /// <summary>配置组拥有唯一共享监视器，输入只在成功提交后发布，停止先于证书资源释放。</summary>
    internal UaCertificateGroupAlarmMonitor Alarms { get; }
    /// <summary>周期或提交后告警评估失败的累计次数；停止退场不计为失败，后继周期仍可重试。</summary>
    public long CertificateAlarmFailureCount => Alarms.FailureCount;
    /// <summary>阻止角色回调重入覆盖外层暂存结果，停止后拒绝全部后继操作。</summary>
    private bool _writing, _stopped;
    /// <summary>会话关闭不等待配置锁，争用时由服务器现有Session维护任务继续清理。</summary>
    private int _sessionCleanupRequested;
    /// <summary>只有真实退场与配置锁争用时才延长既有维护任务，不增加专用计时器或线程池工作。</summary>
    internal bool NeedsSessionCleanup => !Volatile.Read(ref _stopped) && Volatile.Read(ref _sessionCleanupRequested) != 0;

    /// <summary>先验证文件与预算再准备完整模型，调用方负责安装失败时释放租约。</summary>
    internal UaServerConfiguration(UaServer server, UaServerConfigurationOptions options)
    {
        _server = server; _options = options;
        _certificateType = CertificateType(server.Security!.ApplicationCertificate,
            server.Security.SecurityPolicyUri is UaSecurityPolicies.Basic128Rsa15 or UaSecurityPolicies.Basic256);
        if (options.MaximumCertificateBytes is < 1 or > 64 * 1024
            || options.MaximumPrivateKeyBytes is < 1 or > 16 * 1024 * 1024 || options.MaximumRejectedCertificates is < 0 or > 256
            || options.MaximumStoredBytes is < 1 or > 64 * 1024 * 1024 || options.MaximumTrustListBytes is < 64 or > 32 * 1024 * 1024
            || options.MaximumOpenTrustLists is < 1 or > 256 || options.MaximumTrustListBlockBytes < 1 || options.MaximumTrustListBlockBytes > options.MaximumTrustListBytes
            || options.ResetShutdownDelay < TimeSpan.Zero || options.ResetShutdownDelay > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(options), "The server configuration budgets are invalid.");
        try
        {
            if (options.EnableUserTokenGroup && server.UserCertificateAuthentication == null)
                throw new InvalidOperationException("The user token certificate group requires certificate user authentication.");
            _store = options.CertificateFile == null ? null : new(options);
            _reset = options.ResetProvider == null ? null : new(server, options.ResetProvider, options.ResetShutdownDelay);
            TrustList = new(this, server, options);
            UserTokenTrustList = options.EnableUserTokenGroup ? new(this, server, options, userToken: true) : null;
            if (options.HttpsCertificate is { } tls)
            {
                ArgumentNullException.ThrowIfNull(tls.CertificateValidator);
                _https = new(tls.Certificate, tls.CertificateChain, server.TimeProvider);
                HttpsTrustList = new(this, server, options, https: true);
            }
            ConfigurationFile = options.ConfigurationFile == null ? null : new(this, server, options.ConfigurationFile);
            _restored = _store?.Read();
            if (_restored != null)
            {
                using var certificate = _store!.Load(_restored);
                using var checkedIdentity = CreateIdentity(certificate, _restored.Chain, null);
                if (_restored.TrustList is { } bytes) TrustList.Publish(TrustList.Prepare(TrustList.Decode(bytes), TrustList.Active)
                    with
                { UpdatedAt = _server.TimeProvider.GetUtcNow().UtcDateTime });
                if (_restored.UserTokenTrustList is { } userBytes)
                {
                    if (UserTokenTrustList == null) throw new InvalidDataException("The stored user trust list requires its enabled certificate group.");
                    UserTokenTrustList.Publish(UserTokenTrustList.Prepare(UserTokenTrustList.Decode(userBytes), UserTokenTrustList.Active)
                        with
                    { UpdatedAt = _server.TimeProvider.GetUtcNow().UtcDateTime });
                }
                if (_restored.HttpsPfx != null || _restored.HttpsChain != null || _restored.HttpsTrustList != null)
                {
                    if (HttpsTrustList == null || _restored.HttpsPfx is not { Length: > 0 } || _restored.HttpsChain is not { Length: > 0 }
                        || _restored.HttpsTrustList == null) throw new InvalidDataException("The stored HTTPS identity requires its enabled certificate group and complete state.");
                    using var tlsCertificate = _store!.LoadHttps(_restored);
                    var restoredHttps = new UaTlsCertificateIdentity(tlsCertificate, _restored.HttpsChain, server.TimeProvider);
                    _https?.Dispose(); _https = restoredHttps;
                    HttpsTrustList.Publish(HttpsTrustList.Prepare(HttpsTrustList.Decode(_restored.HttpsTrustList), HttpsTrustList.Active)
                        with
                    { UpdatedAt = _server.TimeProvider.GetUtcNow().UtcDateTime });
                }
            }
            Alarms = new(server, options, HttpsTrustList != null, UserTokenTrustList != null, AdminAccess(false), RequireAlarmOwnership);
            using (var initial = _restored == null ? null : _store!.Load(_restored))
                Alarms.Publish(initial ?? server.Security.ApplicationCertificate, _certificateType, _https?.Certificate, TrustList, HttpsTrustList, UserTokenTrustList);
            _installation = CreateModel(out _nodes, out _references);
        }
        catch { Stop(); throw; }
    }

    /// <summary>安装前复核共享根结构，避免借用编号相同但语义不匹配的对象。</summary>
    internal UaAddressSpaceUpdate PrepareInstallation()
    {
        foreach (var node in _nodes)
        {
            if (!_server.AddressSpace.TryGetNode(node.NodeId, out var current)) continue;
            if (!ReferenceEquals(node, current)) throw new UaException(UaStatusCodes.BadNodeIdExists, "A server configuration identity is already in use.");
            var type = node.NodeId == UaServerConfigurationIds.TypeId;
            if (node.NodeId != UaServerConfigurationIds.TypeId && node.NodeId != UaServerConfigurationIds.InstanceId
                || node.NodeClass != (type ? NodeClass.ObjectType : NodeClass.Object) || node.IsAbstract
                || node.BrowseName != new UaQualifiedName(0, type ? "ServerConfigurationType" : "ServerConfiguration")
                || !type && node.TypeDefinition != UaServerConfigurationIds.TypeId)
                throw new UaException(UaStatusCodes.BadNodeIdExists, "An existing configuration root has an incompatible standard contract.");
            RequireReference(type ? new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, node.NodeId) : new(UaNodeIds.Server, UaNodeIds.HasComponent, node.NodeId));
            if (!type) RequireReference(new(node.NodeId, UaNodeIds.HasTypeDefinition, UaServerConfigurationIds.TypeId));
        }
        _server.Conditions.PrepareStandardRegistration(Alarms.Conditions);
        return _installation;
    }

    /// <summary>与配置图处于同一提交边界，真实标准实例不能晚于外部模型通知才进入条件目录。</summary>
    internal void CommitInstallation() => _server.Conditions.CommitStandardRegistration(Alarms.Conditions);

    /// <summary>告警持有模型门时只检查停止及图身份，不反向取得低频配置门。</summary>
    private void RequireAlarmOwnership() { ThrowIfStopped(); RequireOwned(); }

    /// <summary>启动恢复使用准确保存链；缺省身份仍来自宿主安全配置，不自动签发证书。</summary>
    internal UaApplicationIdentity CreateInitialIdentity(string hostName)
    {
        lock (_gate)
        {
            ThrowIfStopped();
            if (_restored == null) return CreateIdentity(_server.Security!.ApplicationCertificate, _server.Security.ApplicationCertificateChain, hostName);
            using var certificate = _store!.Load(_restored);
            return CreateIdentity(certificate, _restored.Chain, hostName);
        }
    }

    /// <summary>原生TLS宿主在握手时取得身份引用，轮换和停止不能在复制期间释放原上下文。</summary>
    public UaTlsCertificateIdentity CopyHttpsIdentity()
    {
        lock (_gate)
        {
            ThrowIfStopped();
            return _https?.Copy() ?? throw new InvalidOperationException("The HTTPS certificate group is not enabled.");
        }
    }

    /// <summary>启动时用真实HTTPS/WSS广告主机复核TLS身份，TCP监听不借应用主机约束独立TLS槽。</summary>
    internal void ValidateHttpsEndpoint(Uri endpoint)
    {
        lock (_gate)
            if (_https != null && endpoint.Scheme is "https" or "wss" or "opc.wss")
                UaCertificateValidator.ValidateTlsIdentity(_https.Certificate, _server.TimeProvider.GetUtcNow(), true, endpoint.Host);
    }

    /// <summary>获取当前已生效应用证书，暂存更新和未签发CSR不能提前改变结果。</summary>
    public UaConfiguredCertificates GetCertificates(UaNodeId certificateGroupId = default)
    {
        lock (_gate)
        {
            ThrowIfStopped(); RequireOwned();
            if (certificateGroupId == UaServerConfigurationIds.DefaultUserTokenGroup && UserTokenTrustList != null)
                return new(Array.Empty<UaNodeId>(), Array.Empty<byte[]>());
            RequireGroup(certificateGroupId);
            if (certificateGroupId == UaServerConfigurationIds.DefaultHttpsGroup)
                return new(new[] { UaServerConfigurationIds.HttpsCertificateType }, new[] { _https!.Certificate.RawData });
            using var identity = _server.CopyIdentity();
            return new(new[] { _certificateType }, new[] { identity.Certificate.RawData });
        }
    }

    /// <summary>拒绝记录按原顺序返回独立存储，调用方不能修改服务器的审计材料。</summary>
    public byte[][] GetRejectedList()
    {
        lock (_gate)
        {
            ThrowIfStopped(); RequireOwned();
            var result = new List<byte[]>(_rejected.Count + _rejectedUsers.Count + _rejectedHttps.Count);
            foreach (var item in _rejected) result.Add(item.AsSpan().ToArray());
            foreach (var item in _rejectedUsers)
                if (!result.Exists(existing => existing.AsSpan().SequenceEqual(item))) result.Add(item.AsSpan().ToArray());
            foreach (var item in _rejectedHttps)
                if (!result.Exists(existing => existing.AsSpan().SequenceEqual(item))) result.Add(item.AsSpan().ToArray());
            return result.ToArray();
        }
    }

    /// <summary>按公开叶证书的十六进制 SHA-1 指纹从全部拒绝目录移除记录，后续验证失败仍可重新登记。</summary>
    public bool RemoveRejectedCertificate(string thumbprint)
    {
        lock (_gate)
        {
            ThrowIfStopped(); RequireOwned();
            if (thumbprint == null || thumbprint.Length != SHA1.HashSizeInBytes * 2)
                throw new UaException(UaStatusCodes.BadInvalidArgument, "A certificate thumbprint requires a SHA1 identifier.");
            byte[] identifier;
            try { identifier = Convert.FromHexString(thumbprint); }
            catch (FormatException) { throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate thumbprint is invalid."); }
            var removed = RemoveRejected(_rejected, identifier);
            removed |= RemoveRejected(_rejectedUsers, identifier);
            removed |= RemoveRejected(_rejectedHttps, identifier);
            return removed;
        }
    }

    /// <summary>可信宿主生成标准PKCS10请求，保留应用URI、DNS/IP及用途；新私钥不离开服务器。</summary>
    public byte[] CreateSigningRequest(UaNodeId certificateGroupId, UaNodeId certificateTypeId, string? subjectName = null,
        bool regeneratePrivateKey = false, byte[]? nonce = null, CancellationToken cancellationToken = default)
        => SigningRequest(certificateGroupId, certificateTypeId, subjectName, regeneratePrivateKey, nonce, null, cancellationToken);

    /// <summary>可信宿主暂存证书，PFX/PEM可导入私钥，空私钥使用当前或最后一次CSR密钥。</summary>
    public bool UpdateCertificate(UaNodeId certificateGroupId, UaNodeId certificateTypeId, byte[]? certificate, byte[][]? issuerCertificates = null,
        string? privateKeyFormat = null, byte[]? privateKey = null, CancellationToken cancellationToken = default)
        => Update(certificateGroupId, certificateTypeId, certificate, issuerCertificates, privateKeyFormat, privateKey, null, cancellationToken);

    /// <summary>为事务中的空槽位生成自签身份，返回公开DER；私钥只在Apply成功后交给监听器。</summary>
    public byte[] CreateSelfSignedCertificate(UaNodeId certificateGroupId, UaNodeId certificateTypeId, string? subjectName = null,
        string[]? dnsNames = null, string[]? ipAddresses = null, ushort lifetimeInDays = 0, ushort keySizeInBits = 0, CancellationToken cancellationToken = default)
        => SelfSigned(certificateGroupId, certificateTypeId, subjectName, dnsNames, ipAddresses, lifetimeInDays, keySizeInBits, null, cancellationToken);

    /// <summary>暂存删除指定槽位；删除后可在同一事务创建或更新，仍被端点使用的空槽位不能提交。</summary>
    public void DeleteCertificate(UaNodeId certificateGroupId, UaNodeId certificateTypeId, CancellationToken cancellationToken = default)
        => Delete(certificateGroupId, certificateTypeId, null, cancellationToken);

    /// <summary>可信宿主原子保存并发布暂存证书；旧通道固定原身份，网络入口在回复后关闭受影响通道。</summary>
    public void ApplyChanges(CancellationToken cancellationToken = default) => Apply(null, cancellationToken);

    /// <summary>丢弃尚未生效的证书、信任目录和CSR密钥，当前监听身份与持久目录保持不变。</summary>
    public void CancelChanges(CancellationToken cancellationToken = default) => Cancel(null, cancellationToken);

    /// <summary>可信宿主显式请求恢复供应商默认配置，宽限后成功恢复才停止服务器；不自动重启或创建账户。</summary>
    public void ResetToServerDefaults(CancellationToken cancellationToken = default) => Reset(null, cancellationToken);

    /// <summary>等待最近一次恢复及其最终停机，提供者或停机失败准确抛出；取消等待不撤回已接受的恢复。</summary>
    public Task WaitForResetAsync(CancellationToken cancellationToken = default) => _reset?.WaitAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>返回当前或最近一次事务的独占诊断快照，调用方修改错误数组不会污染后续读取。</summary>
    public UaConfigurationTransactionDiagnostics GetTransactionDiagnostics()
    {
        lock (_gate)
        {
            ThrowIfStopped(); RequireOwned(); DiscardClosedTransaction(); var snapshot = _transactionDiagnostics;
            var errors = new TransactionErrorType[snapshot.Errors.Length];
            for (var index = 0; index < errors.Length; index++)
                errors[index] = new() { TargetId = snapshot.Errors[index].TargetId, Error = snapshot.Errors[index].Error, Message = snapshot.Errors[index].Message };
            return snapshot with
            {
                AffectedTrustLists = snapshot.AffectedTrustLists.AsSpan().ToArray(),
                AffectedCertificateGroups = snapshot.AffectedCertificateGroups.AsSpan().ToArray(),
                Errors = errors
            };
        }
    }

    /// <summary>仅在配置门内借用不可变候选；对外读取由TrustList复制，不暴露内部可变数组。</summary>
    internal UaTrustListState ReadTrustList(UaTrustList directory) { lock (_gate) { ThrowIfStopped(); return PendingTrust(directory) ?? directory.Active; } }

    /// <summary>候选必须属于当前配置原目录，不能把应用目录的候选误用于用户认证。</summary>
    private UaTrustListState? PendingTrust(UaTrustList directory)
    {
        if (ReferenceEquals(directory, TrustList)) return _pendingTrust;
        if (ReferenceEquals(directory, UserTokenTrustList)) return _pendingUserTrust;
        if (ReferenceEquals(directory, HttpsTrustList)) return _pendingHttpsTrust;
        throw new UaException(UaStatusCodes.BadInvalidArgument, "The trust list does not belong to this configuration.");
    }

    /// <summary>成功准备的完整目录按原对象归属保存，提交和取消仍共享同一事务。</summary>
    private void SetPendingTrust(UaTrustList directory, UaTrustListState state)
    {
        if (ReferenceEquals(directory, TrustList)) _pendingTrust = state;
        else if (ReferenceEquals(directory, UserTokenTrustList)) _pendingUserTrust = state;
        else if (ReferenceEquals(directory, HttpsTrustList)) _pendingHttpsTrust = state;
        else throw new UaException(UaStatusCodes.BadInvalidArgument, "The trust list does not belong to this configuration.");
    }

    /// <summary>统一提交或配置文件预留必须取得全部目录准入，后续目录失败时归还已经取得的准入。</summary>
    private void BeginTrustApply()
    {
        TrustList.BeginApply();
        try
        {
            UserTokenTrustList?.BeginApply();
            try { HttpsTrustList?.BeginApply(); }
            catch { UserTokenTrustList?.EndDirectoryChange(); throw; }
        }
        catch { TrustList.EndDirectoryChange(); throw; }
    }

    /// <summary>提交退出只归还准入，不撤销已发布状态，也不恢复停止的目录。</summary>
    private void EndTrustApply() { TrustList.EndDirectoryChange(); UserTokenTrustList?.EndDirectoryChange(); HttpsTrustList?.EndDirectoryChange(); }
    /// <summary>信任文件的每次I/O准入核对同一模型和当前认证，独立Session资源仍由文件引擎管理。</summary>
    internal void RequireTrustContext(UaMethodContext context, CancellationToken token) { lock (_gate) RequireCurrent(context, token); }
    /// <summary>写文件也遵守真实事务拥有者，不能借文件缓冲绕过其它Session的目录修改限制。</summary>
    internal void RequireTrustMutationContext(UaMethodContext context, CancellationToken token)
    {
        lock (_gate)
        {
            RequireCurrent(context, token); RequireTransactionOwner(context, false);
            if (_configurationFileReservation != null) throw new UaException(UaStatusCodes.BadTransactionPending, "A configuration file update is pending.");
        }
    }
    /// <summary>配置文件从首个写句柄到最终确认独占全部Push配置事务，已有TrustList写者也必须先退出。</summary>
    internal object ReserveConfigurationFile(UaMethodContext? context, CancellationToken token)
    {
        lock (_gate)
        {
            RequireCurrent(context, token); DiscardClosedTransaction();
            if (_writing || _transactionOwner.HasValue || _configurationFileReservation != null || _reset?.IsPending == true)
                throw new UaException(UaStatusCodes.BadTransactionPending, "Another server configuration transaction is pending.");
            BeginTrustApply();
            return _configurationFileReservation = new object();
        }
    }
    /// <summary>只有原准确预留可以归还独占，迟到释放不能接管后继文件事务。</summary>
    internal void ReleaseConfigurationFile(object reservation)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_configurationFileReservation, reservation)) return;
            _configurationFileReservation = null; EndTrustApply();
        }
    }
    /// <summary>监听之前恢复持久配置事务，错误使启动失败而不是带着未校验候选开始接收请求。</summary>
    internal ValueTask RecoverConfigurationFileAsync(CancellationToken token) => ConfigurationFile?.RecoverAsync(token) ?? ValueTask.CompletedTask;
    /// <summary>完整验证及独占复制后才替换目录候选，失败保留上次成功暂存结果。</summary>
    internal void StageTrustList(UaTrustList directory, TrustListDataType value, UaMethodContext? context, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            Begin(context, token); var admitted = false;
            try
            {
                if (context == null) { directory.BeginDirectoryChange(); admitted = true; }
                var state = directory.Prepare(value, PendingTrust(directory) ?? directory.Active, token);
                ClaimTransaction(context, token, trust: directory); SetPendingTrust(directory, state);
            }
            finally { if (admitted) directory.EndDirectoryChange(); EndWrite(); }
        }
    }
    /// <summary>读改写共用配置门，证书指纹只能删除准确项，并发添加不覆盖前一成功候选。</summary>
    internal void ChangeTrustCertificate(UaTrustList directory, byte[]? certificate, string? thumbprint, bool trusted, bool adding, UaMethodContext? context, CancellationToken token)
    {
        lock (_gate)
        {
            Begin(context, token); var admitted = false;
            try
            {
                directory.BeginDirectoryChange(); admitted = true;
                if (adding && certificate is not { Length: > 0 }) throw new UaException(UaStatusCodes.BadInvalidArgument, "A certificate is required.");
                if (adding && !trusted) throw new UaException(UaStatusCodes.BadCertificateInvalid, "Issuer certificates must be uploaded with their CRLs through the trust list file.");
                if (adding && certificate!.Length > _options.MaximumTrustListBytes) throw new UaException(UaStatusCodes.BadRequestTooLarge, "The certificate exceeds the trust list byte limit.");
                var baseline = PendingTrust(directory) ?? directory.Active;
                var values = new List<byte[]?>((trusted ? baseline.Data.TrustedCertificates : baseline.Data.IssuerCertificates) ?? Array.Empty<byte[]>());
                var crls = trusted ? baseline.Data.TrustedCrls : baseline.Data.IssuerCrls;
                if (adding)
                {
                    if (!values.Exists(item => item.AsSpan().SequenceEqual(certificate))) values.Add(certificate);
                }
                else
                {
                    byte[] identifier;
                    try { identifier = Convert.FromHexString(thumbprint ?? string.Empty); }
                    catch (FormatException) { throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate thumbprint is invalid."); }
                    if (identifier.Length != SHA1.HashSizeInBytes) throw new UaException(UaStatusCodes.BadInvalidArgument, "A certificate thumbprint requires a SHA1 identifier.");
                    var index = values.FindIndex(item => SHA1.HashData(item!).AsSpan().SequenceEqual(identifier));
                    if (index < 0) throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate thumbprint does not identify a directory entry.");
                    using var removed = X509CertificateLoader.LoadCertificate(values[index]!);
                    var retainedCrls = new List<byte[]?>();
                    foreach (var crl in crls ?? Array.Empty<byte[]>())
                    {
                        token.ThrowIfCancellationRequested();
                        if (!new UaCertificateRevocationList(crl!).AuthenticatesIssuer(removed)) retainedCrls.Add(crl);
                    }
                    crls = retainedCrls.ToArray();
                    values.RemoveAt(index);
                }
                var value = new TrustListDataType
                {
                    SpecifiedLists = (uint)(trusted ? TrustListMasks.TrustedCertificates | TrustListMasks.TrustedCrls : TrustListMasks.IssuerCertificates | TrustListMasks.IssuerCrls),
                    TrustedCertificates = trusted ? values.ToArray() : null,
                    IssuerCertificates = trusted ? null : values.ToArray(),
                    TrustedCrls = trusted ? crls : null,
                    IssuerCrls = trusted ? null : crls
                };
                UaTrustListState state;
                try { state = directory.Prepare(value, baseline, token); }
                catch (UaException error) when (!adding && error.InnerException is UaException { StatusCode: UaStatusCodes.BadCertificateChainIncomplete })
                { throw new UaException(UaStatusCodes.BadCertificateChainIncomplete, "A remaining certificate still requires the removed issuer.", error); }
                ClaimTransaction(context, token, trust: directory); SetPendingTrust(directory, state);
            }
            finally { if (admitted) directory.EndDirectoryChange(); EndWrite(); }
        }
    }

    /// <summary>真实Call结束后报告成功和失败，私钥、Nonce及额外参数均不进入任何审计正文。</summary>
    internal void Audit(CallMethodRequest request, CallMethodResult result, UaAuthenticatedUser? user, string? auditEntryId)
    {
        if (Volatile.Read(ref _stopped)) return;
        if (request.ObjectId == UaTrustListIds.Instance || UserTokenTrustList != null && request.ObjectId == UserTokenTrustList.NodeId
            || HttpsTrustList != null && request.ObjectId == HttpsTrustList.NodeId)
        {
            foreach (var layout in UaTrustListDeclarations.Layouts)
                foreach (var method in layout.Methods)
                    if (request.MethodId == method.Id && method.Name is "CloseAndUpdate" or "AddCertificate" or "RemoveCertificate")
                    {
                        ReportAudit(UaNodeIds.TrustListUpdateRequestedAuditEventType, request, result, user, auditEntryId, method.Name, method.Inputs);
                        return;
                    }
            return;
        }
        if (request.ObjectId != UaServerConfigurationIds.InstanceId) return;
        UaServerConfigurationMethod? selected = null;
        foreach (var method in UaServerConfigurationDeclarations.Methods)
            if (request.MethodId == method.InstanceId || request.MethodId == method.DeclarationId) { selected = method; break; }
        if (selected is not { } descriptor) return;
        ReportAudit(descriptor.Name == "UpdateCertificate" ? UaNodeIds.CertificateUpdateRequestedAuditEventType : UaNodeIds.AuditUpdateMethodEventType,
            request, result, user, auditEntryId, descriptor.Name, descriptor.Inputs);
    }

    /// <summary>专用类型和通用审计共用源生成字段，私钥、Nonce及超出声明的参数始终保持空Variant。</summary>
    private void ReportAudit(UaNodeId type, CallMethodRequest request, CallMethodResult result, UaAuthenticatedUser? user,
        string? auditEntryId, string name, Argument[] declared, uint? oldVersion = null, uint? newVersion = null, UaTrustList? directory = null)
    {
        if (!_server.Auditing || Volatile.Read(ref _stopped)) return;
        var inputs = request.InputArguments ?? Array.Empty<UaVariant>(); var sanitized = new UaVariant[inputs.Length];
        var directoryId = directory?.NodeId ?? request.ObjectId;
        var groupId = directoryId == UaTrustListIds.UserInstance ? UaServerConfigurationIds.DefaultUserTokenGroup
            : directoryId == UaTrustListIds.HttpsInstance ? UaServerConfigurationIds.DefaultHttpsGroup : UaServerConfigurationIds.DefaultApplicationGroup;
        if (declared.Length > 0 && declared[0].Name == "CertificateGroupId" && inputs.Length > 0 && inputs[0].Value is UaNodeId requested && !requested.IsNull)
            groupId = requested;
        var certificateType = groupId == UaServerConfigurationIds.DefaultUserTokenGroup ? default
            : groupId == UaServerConfigurationIds.DefaultHttpsGroup ? UaServerConfigurationIds.HttpsCertificateType : _certificateType;
        var trustId = groupId == UaServerConfigurationIds.DefaultUserTokenGroup ? UaTrustListIds.UserInstance
            : groupId == UaServerConfigurationIds.DefaultHttpsGroup ? UaTrustListIds.HttpsInstance : UaTrustListIds.Instance;
        for (var index = 0; index < inputs.Length && index < declared.Length; index++)
            if (declared[index].Name is not ("PrivateKey" or "Nonce")) sanitized[index] = inputs[index];
        var now = _server.TimeProvider.GetUtcNow().UtcDateTime; var fields = new List<UaEventField>();
        foreach (var field in UaConditionDeclarations.Fields)
            if (_server.AddressSpace.IsSubtypeOf(type, field.Owner))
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
                    "CertificateGroup" => new(UaBuiltInType.NodeId, groupId),
                    "CertificateType" => new(UaBuiltInType.NodeId, certificateType),
                    "TrustListId" => new(UaBuiltInType.NodeId, trustId),
                    "OldVersion" => oldVersion.HasValue ? UaVariant.FromUInt32(oldVersion.Value) : default,
                    "NewVersion" => newVersion.HasValue ? UaVariant.FromUInt32(newVersion.Value) : default,
                    _ => default
                }));
        try
        {
            _server.ReportEvent(new UaEvent(type, request.ObjectId, "ServerConfiguration/" + name,
            now, new("Server configuration method " + name + "."), UaEvent.MinimumSeverity, fields.ToArray()));
        }
        catch (UaException error) when (error.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadNodeIdUnknown) { }
    }

    /// <summary>配置文件实际验证或应用结果使用准确版本与发起身份，文件正文始终不进入审计参数。</summary>
    internal void AuditConfigurationFile(UaMethodContext? context, uint status, uint oldVersion, uint newVersion)
    {
        if (!_server.Auditing || Volatile.Read(ref _stopped)) return;
        ReportAudit(UaNodeIds.ConfigurationUpdatedAuditEventType, new()
        {
            ObjectId = UaConfigurationFileIds.Instance,
            MethodId = context?.MethodId ?? default,
            InputArguments = context?.InputArguments.ToArray()
        }, new() { StatusCode = status },
            context?.User, context?.AuditEntryId, "ConfigurationFile", UaConfigurationFileDeclarations.Layouts[^1].Methods[^2].Inputs, oldVersion, newVersion);
    }

    /// <summary>验证失败后有界登记已解析的公开叶，坏证书编码不会进入拒绝目录。</summary>
    public void RecordRejected(ReadOnlySpan<byte> certificate, bool userToken = false, bool https = false)
    {
        if (certificate.Length == 0 || certificate.Length > _options.MaximumCertificateBytes || _options.MaximumRejectedCertificates == 0) return;
        lock (_gate)
        {
            if (_stopped) return;
            var rejected = https ? _rejectedHttps : userToken ? _rejectedUsers : _rejected;
            foreach (var existing in rejected) if (certificate.SequenceEqual(existing)) return;
            if (rejected.Count == _options.MaximumRejectedCertificates) rejected.RemoveAt(0);
            rejected.Add(certificate.ToArray());
        }
    }

    /// <summary>在配置锁内按证书指纹移除匹配项，保留其他记录的容量与先后顺序。</summary>
    private static bool RemoveRejected(List<byte[]> rejected, ReadOnlySpan<byte> identifier)
    {
        Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
        var removed = false;
        for (var index = rejected.Count - 1; index >= 0; index--)
        {
            SHA1.HashData(rejected[index], hash);
            if (!hash.SequenceEqual(identifier)) continue;
            rejected.RemoveAt(index);
            removed = true;
        }
        return removed;
    }

    /// <summary>CSR或证书变更只允许一个配置操作，所有生成结果在复核原授权后才接管资源。</summary>
    private byte[] SigningRequest(UaNodeId group, UaNodeId type, string? subject, bool regenerate, byte[]? nonce, UaMethodContext? context, CancellationToken token)
    {
        lock (_gate)
        {
            Begin(context, token);
            AsymmetricAlgorithm? candidate = null;
            try
            {
                RequireGroup(group); var https = group == UaServerConfigurationIds.DefaultHttpsGroup;
                using var identity = https ? null : _server.CopyIdentity();
                var certificate = identity?.Certificate ?? _https!.Certificate; var policy = identity?.Policy ?? UaRsaSecurityPolicies.Basic256Sha256;
                RequireType(type, certificate, group);
                if (subject?.Length > MaximumSubjectCharacters || nonce?.Length > _options.MaximumCertificateBytes
                    || regenerate && (nonce == null || nonce.Length < MinimumNonceBytes))
                    throw new UaException(UaStatusCodes.BadInvalidArgument, "The signing request subject or nonce is invalid.");
                var name = string.IsNullOrEmpty(subject) ? certificate.SubjectName : new X500DistinguishedName(subject);
                CertificateRequest request;
                using var rsa = certificate.GetRSAPrivateKey(); using var ecc = certificate.GetECDsaPrivateKey();
                if (rsa != null)
                {
                    candidate = regenerate ? UaCertificateKeyGenerator.Create(certificate, nonce, token) : certificate.GetRSAPrivateKey();
                    request = new(name, (RSA)candidate!, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }
                else if (ecc != null)
                {
                    candidate = regenerate ? UaCertificateKeyGenerator.Create(certificate, nonce, token) : certificate.GetECDsaPrivateKey();
                    request = new(name, (ECDsa)candidate!, policy.SignatureHash);
                }
                else throw new UaException(UaStatusCodes.BadNotSupported, "The application certificate key cannot create a signing request.");
                foreach (var extension in certificate.Extensions)
                    if (extension.Oid?.Value is UaCertificateOids.SubjectAlternativeName or UaCertificateOids.KeyUsage or UaCertificateOids.ExtendedKeyUsage or UaCertificateOids.BasicConstraints)
                        request.CertificateExtensions.Add(new X509Extension(extension.Oid!, extension.RawData, extension.Critical));
                var encoded = request.CreateSigningRequest(); RequireCurrent(context, token);
                ClaimTransaction(context, token, certificateGroup: https ? group : UaServerConfigurationIds.DefaultApplicationGroup);
                if (https) { _httpsSigningKey?.Dispose(); _httpsSigningKey = candidate; }
                else { _signingKey?.Dispose(); _signingKey = candidate; }
                candidate = null;
                return encoded;
            }
            catch (Exception error) when (error is CryptographicException or ArgumentException)
            { throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate signing request could not be created.", error); }
            finally { candidate?.Dispose(); EndWrite(); }
        }
    }

    /// <summary>完整准备后才替换候选；应用组按Part12要求忽略附带签发者，只用关联TrustList验证，失败保留原候选。</summary>
    private bool Update(UaNodeId group, UaNodeId type, byte[]? certificate, byte[][]? issuers, string? format, byte[]? privateKey,
        UaMethodContext? context, CancellationToken token)
    {
        lock (_gate)
        {
            Begin(context, token); UaApplicationIdentity? candidate = null; UaTlsCertificateIdentity? tlsCandidate = null;
            try
            {
                RequireGroup(group); var https = group == UaServerConfigurationIds.DefaultHttpsGroup;
                using var current = https ? null : _server.CopyIdentity(); var currentCertificate = current?.Certificate ?? _https!.Certificate;
                RequireType(type, currentCertificate, group);
                if (certificate is not { Length: > 0 } || certificate.Length > _options.MaximumCertificateBytes
                    || privateKey?.Length > _options.MaximumPrivateKeyBytes || https && issuers?.Length > MaximumIssuerCertificates)
                    throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate update exceeds its configured limits.");
                using var leaf = X509CertificateLoader.LoadCertificate(certificate);
                if (!leaf.RawDataMemory.Span.SequenceEqual(certificate)) throw new UaException(UaStatusCodes.BadCertificateInvalid, "The application certificate contains trailing data.");
                RequireType(type, leaf, group);
                using var keyed = AttachKey(leaf, currentCertificate, format, privateKey, https ? _httpsSigningKey : _signingKey);
                if (https)
                {
                    if (issuers != null)
                        foreach (var issuer in issuers)
                            if (issuer is not { Length: > 0 } || issuer.Length > _options.MaximumCertificateBytes)
                                throw new UaException(UaStatusCodes.BadInvalidArgument, "An HTTPS issuer exceeds its encoding limit.");
                    var chain = UaCertificateValidator.BuildHttpsChain(leaf, issuers, _server.TimeProvider, HttpsHost());
                    if (chain.Length > _options.MaximumTrustListBytes) throw new UaException(UaStatusCodes.BadRequestTooLarge, "The HTTPS certificate chain exceeds its byte limit.");
                    tlsCandidate = new(keyed, chain, _server.TimeProvider, HttpsHost());
                }
                else
                {
                    var chain = (_pendingTrust ?? TrustList.Active).Validator.BuildApplicationChain(leaf, _server.ApplicationUri, _server.Endpoint?.Host, _server.Security!.SecurityPolicyUri);
                    candidate = CreateIdentity(keyed, chain, _server.Endpoint?.Host);
                }
                ClaimTransaction(context, token, certificateGroup: https ? group : UaServerConfigurationIds.DefaultApplicationGroup);
                if (https) { _pendingHttps?.Dispose(); _pendingHttps = tlsCandidate; tlsCandidate = null; _pendingHttpsDeletion = false; }
                else { _pending?.Dispose(); _pending = candidate; candidate = null; _pendingDeletion = false; }
                return true;
            }
            catch (Exception error) when (error is CryptographicException or ArgumentException)
            { throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The certificate update does not match a usable application identity.", error); }
            finally { candidate?.Dispose(); tlsCandidate?.Dispose(); EndWrite(); }
        }
    }

    /// <summary>请求参数和完整身份全部验证后才替换候选，创建失败保留删除状态及之前成功的信任目录。</summary>
    private byte[] SelfSigned(UaNodeId group, UaNodeId type, string? subject, string[]? dnsNames, string[]? ipAddresses,
        ushort lifetime, ushort bits, UaMethodContext? context, CancellationToken token)
    {
        lock (_gate)
        {
            Begin(context, token); UaApplicationIdentity? candidate = null; UaTlsCertificateIdentity? tlsCandidate = null;
            try
            {
                RequireGroup(group); var https = group == UaServerConfigurationIds.DefaultHttpsGroup;
                using var current = https ? null : _server.CopyIdentity(); var currentCertificate = current?.Certificate ?? _https!.Certificate;
                var policy = current?.Policy ?? UaRsaSecurityPolicies.Basic256Sha256; RequireType(type, currentCertificate, group);
                if (subject?.Length > MaximumSubjectCharacters || (long)(dnsNames?.Length ?? 0) + (ipAddresses?.Length ?? 0) > MaximumHostNames)
                    throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate subject or host list exceeds its limit.");
                if (https && string.IsNullOrEmpty(subject)) throw new UaException(UaStatusCodes.BadInvalidArgument, "An HTTPS certificate subject is required.");
                var alternativeNames = new SubjectAlternativeNameBuilder();
                if (!https) alternativeNames.AddUri(new Uri(_server.ApplicationUri));
                var hosts = 0;
                foreach (var name in dnsNames ?? Array.Empty<string>())
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(name)) continue;
                    if (name.Length > MaximumHostNameCharacters || Uri.CheckHostName(name) != UriHostNameType.Dns)
                        throw new UaException(UaStatusCodes.BadInvalidArgument, "A certificate DNS name is invalid.");
                    alternativeNames.AddDnsName(name); hosts++;
                }
                foreach (var address in ipAddresses ?? Array.Empty<string>())
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(address)) continue;
                    if (address.Length > MaximumHostNameCharacters || !IPAddress.TryParse(address, out var parsed)
                        || parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && parsed.ScopeId != 0)
                        throw new UaException(UaStatusCodes.BadInvalidArgument, "A certificate IP address is invalid.");
                    alternativeNames.AddIpAddress(parsed); hosts++;
                }
                if (hosts == 0) throw new UaException(UaStatusCodes.BadInvalidArgument, "At least one DNS name or IP address is required.");
                using var rsa = currentCertificate.GetRSAPublicKey(); using var ecc = currentCertificate.GetECDsaPublicKey();
                var legacy = type == UaServerConfigurationIds.RsaMinApplicationCertificateType;
                var size = bits == 0 ? rsa?.KeySize ?? ecc!.KeySize : bits;
                var supported = rsa == null ? size == ecc!.KeySize : legacy
                    ? size is RsaLegacyKeyBits or RsaMinimumKeyBits
                    : size is RsaMinimumKeyBits or RsaIntermediateKeyBits or RsaMaximumKeyBits;
                if (!supported)
                    throw new UaException(UaStatusCodes.BadOutOfRange, "The key size is unsupported for the certificate type.");
                if (!(https ? _pendingHttpsDeletion : _pendingDeletion)) throw new UaException(UaStatusCodes.BadInvalidState, "The certificate slot is occupied. Delete it before creating a certificate.");
                var nameValue = string.IsNullOrEmpty(subject) ? currentCertificate.SubjectName : new X500DistinguishedName(subject);
                if (https && !SubjectMatchesHost(nameValue, dnsNames, ipAddresses))
                    throw new UaException(UaStatusCodes.BadInvalidArgument, "The HTTPS subject common name must match a supplied domain or address.");
                token.ThrowIfCancellationRequested();
                using AsymmetricAlgorithm key = rsa != null ? RSA.Create(size) : ECDsa.Create(ecc!.ExportParameters(false).Curve);
                var request = key is RSA rsaKey ? new CertificateRequest(nameValue, rsaKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                    : new CertificateRequest(nameValue, (ECDsa)key, policy.SignatureHash);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(https ? X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment : policy.ApplicationKeyUsage, true));
                var purposes = new OidCollection { new(UaCertificateOids.ServerAuthentication) };
                if (!https) purposes.Add(new(UaCertificateOids.ClientAuthentication));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purposes, false));
                request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
                request.CertificateExtensions.Add(alternativeNames.Build());
                var now = _server.TimeProvider.GetUtcNow();
                var notBefore = now - DateTimeOffset.MinValue < CertificateStartOffset ? DateTimeOffset.MinValue : now - CertificateStartOffset;
                using var certificate = request.CreateSelfSigned(notBefore, now.AddDays(lifetime == 0 ? DefaultCertificateLifetimeInDays : lifetime));
                var encoded = certificate.RawData;
                if (encoded.Length > _options.MaximumCertificateBytes) throw new UaException(UaStatusCodes.BadRequestTooLarge, "The generated certificate exceeds its byte limit.");
                if (https) tlsCandidate = new(certificate, encoded, _server.TimeProvider, HttpsHost());
                else candidate = CreateIdentity(certificate, encoded, _server.Endpoint?.Host);
                ClaimTransaction(context, token, certificateGroup: https ? group : UaServerConfigurationIds.DefaultApplicationGroup);
                if (https)
                { _pendingHttps?.Dispose(); _pendingHttps = tlsCandidate; tlsCandidate = null; _pendingHttpsDeletion = false; _httpsSigningKey?.Dispose(); _httpsSigningKey = null; }
                else
                { _pending?.Dispose(); _pending = candidate; candidate = null; _pendingDeletion = false; _signingKey?.Dispose(); _signingKey = null; }
                return encoded;
            }
            catch (ArgumentOutOfRangeException error) { throw new UaException(UaStatusCodes.BadOutOfRange, "The certificate lifetime is outside the supported range.", error); }
            catch (Exception error) when (error is CryptographicException or ArgumentException)
            { throw new UaException(UaStatusCodes.BadInvalidArgument, "The self-signed certificate could not be created.", error); }
            finally { candidate?.Dispose(); tlsCandidate?.Dispose(); EndWrite(); }
        }
    }

    /// <summary>只改变未生效状态；槽位重复删除明确失败，实际端点引用在Apply边界复核。</summary>
    private void Delete(UaNodeId group, UaNodeId type, UaMethodContext? context, CancellationToken token)
    {
        lock (_gate)
        {
            Begin(context, token);
            try
            {
                RequireGroup(group); var https = group == UaServerConfigurationIds.DefaultHttpsGroup;
                using var current = https ? null : _server.CopyIdentity(); RequireType(type, current?.Certificate ?? _https!.Certificate, group);
                if (https ? _pendingHttpsDeletion : _pendingDeletion) throw new UaException(UaStatusCodes.BadInvalidState, "The certificate slot is already empty in this transaction.");
                ClaimTransaction(context, token, certificateGroup: https ? group : UaServerConfigurationIds.DefaultApplicationGroup);
                if (https)
                { _pendingHttps?.Dispose(); _pendingHttps = null; _httpsSigningKey?.Dispose(); _httpsSigningKey = null; _pendingHttpsDeletion = true; }
                else
                { _pending?.Dispose(); _pending = null; _signingKey?.Dispose(); _signingKey = null; _pendingDeletion = true; }
            }
            finally { EndWrite(); }
        }
    }

    /// <summary>只接管明确匹配的私钥；PEM/PFX输入不改变调用方缓冲，也不会把公钥证书当作可用身份。</summary>
    private X509Certificate2 AttachKey(X509Certificate2 leaf, X509Certificate2 current, string? format, byte[]? bytes, AsymmetricAlgorithm? signingKey)
    {
        if (bytes is { Length: > 0 })
        {
            if (format == "PFX")
            {
                var imported = X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                if (!imported.HasPrivateKey || !imported.RawDataMemory.Span.SequenceEqual(leaf.RawDataMemory.Span))
                { imported.Dispose(); throw new CryptographicException("The imported private key does not identify the supplied certificate."); }
                return imported;
            }
            if (format != "PEM") throw new UaException(UaStatusCodes.BadNotSupported, "The private key format is unsupported.");
            var characters = new UTF8Encoding(false, true).GetChars(bytes);
            try
            {
                using var publicRsa = leaf.GetRSAPublicKey();
                if (publicRsa != null) { using var key = RSA.Create(); key.ImportFromPem(characters); return leaf.CopyWithPrivateKey(key); }
                using var ecc = ECDsa.Create(); ecc.ImportFromPem(characters); return leaf.CopyWithPrivateKey(ecc);
            }
            finally { characters.AsSpan().Clear(); }
        }
        using var rsa = current.GetRSAPrivateKey(); using var ec = current.GetECDsaPrivateKey();
        return signingKey switch
        {
            RSA key when key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(leaf.PublicKey.ExportSubjectPublicKeyInfo()) => leaf.CopyWithPrivateKey(key),
            ECDsa key when key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(leaf.PublicKey.ExportSubjectPublicKeyInfo()) => leaf.CopyWithPrivateKey(key),
            _ when rsa != null => leaf.CopyWithPrivateKey(rsa),
            _ when ec != null => leaf.CopyWithPrivateKey(ec),
            _ => throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "No matching private key is available for the application certificate.")
        };
    }

    /// <summary>慢文件准备只占配置门；最终原子替换和身份发布共用服务器生命周期门。</summary>
    private void Apply(UaMethodContext? context, CancellationToken token)
    {
        var certificateChanged = false; var trustChanged = false; var userTrustChanged = false;
        var httpsCertificateChanged = false; var httpsTrustChanged = false; var reconfigureHttps = false;
        lock (_gate)
        {
            Begin(context, token, completing: true); string? temporary = null; var attemptTime = DateTime.MinValue; var admitted = false;
            try
            {
                if (!_transactionOwner.HasValue) throw new UaException(UaStatusCodes.BadNothingToDo, "There is no active configuration transaction.");
                BeginTrustApply(); admitted = true;
                attemptTime = _server.TimeProvider.GetUtcNow().UtcDateTime;
                RequireCurrent(context, token);
                if (_pendingDeletion || _pendingHttpsDeletion) throw new UaException(UaStatusCodes.BadInvalidState, "The certificate is still referenced by the secure endpoint.");
                if (_pending == null && _pendingHttps == null && _pendingTrust == null && _pendingUserTrust == null && _pendingHttpsTrust == null)
                {
                    _transactionDiagnostics = _transactionDiagnostics with { EndTime = attemptTime, Result = UaStatusCodes.Good, IsActive = false, Errors = Array.Empty<TransactionErrorType>() };
                    _signingKey?.Dispose(); _signingKey = null;
                    _httpsSigningKey?.Dispose(); _httpsSigningKey = null;
                    _transactionOwner = null; return;
                }
                using var current = _server.CopyIdentity(); var candidate = _pending ?? current;
                var trust = _pendingTrust is { } prepared ? prepared with { UpdatedAt = _server.TimeProvider.GetUtcNow().UtcDateTime } : null;
                var userTrust = _pendingUserTrust is { } userPrepared ? userPrepared with { UpdatedAt = _server.TimeProvider.GetUtcNow().UtcDateTime } : null;
                var httpsTrust = _pendingHttpsTrust is { } tlsPrepared ? tlsPrepared with { UpdatedAt = _server.TimeProvider.GetUtcNow().UtcDateTime } : null;
                if (_server.Auditing)
                {
                    certificateChanged = _pending != null && !current.Encoded.AsSpan().SequenceEqual(_pending.Encoded);
                    trustChanged = trust != null && !TrustList.Active.Encoded.AsSpan().SequenceEqual(trust.Encoded);
                    userTrustChanged = userTrust != null && !UserTokenTrustList!.Active.Encoded.AsSpan().SequenceEqual(userTrust.Encoded);
                    httpsCertificateChanged = _pendingHttps != null && !_https!.Encoded.AsSpan().SequenceEqual(_pendingHttps.Encoded);
                    httpsTrustChanged = httpsTrust != null && !HttpsTrustList!.Active.Encoded.AsSpan().SequenceEqual(httpsTrust.Encoded);
                }
                temporary = _store?.Prepare(candidate, (trust ?? TrustList.Active).Encoded, (userTrust ?? UserTokenTrustList?.Active)?.Encoded,
                    _pendingHttps ?? _https, (httpsTrust ?? HttpsTrustList?.Active)?.Encoded, token);
                _server.CommitConfiguration(ref _pending, () =>
                {
                    RequireCurrent(context, token);
                    if (temporary != null) { _store!.Commit(temporary); temporary = null; }
                    if (trust != null) TrustList.Publish(trust);
                    if (userTrust != null) UserTokenTrustList!.Publish(userTrust);
                    if (httpsTrust != null) HttpsTrustList!.Publish(httpsTrust);
                    reconfigureHttps = _pendingHttps != null || httpsTrust != null;
                    if (_pendingHttps != null)
                    { var previous = _https; Volatile.Write(ref _https, _pendingHttps); _pendingHttps = null; previous?.Dispose(); }
                }, reconfigureChannels: _pending != null || trust != null);
                _signingKey?.Dispose(); _signingKey = null;
                _httpsSigningKey?.Dispose(); _httpsSigningKey = null;
                _pendingTrust = null; _pendingUserTrust = null; _pendingHttpsTrust = null;
                _transactionOwner = null;
                _transactionDiagnostics = _transactionDiagnostics with { EndTime = attemptTime, Result = UaStatusCodes.Good, IsActive = false, Errors = Array.Empty<TransactionErrorType>() };
                Alarms.Publish(candidate.Certificate, _certificateType, _https?.Certificate, TrustList, HttpsTrustList, UserTokenTrustList);
                ClearRestored();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { if (admitted) RecordTransactionFailure(UaStatusCodes.BadResourceUnavailable, attemptTime); throw new UaException(UaStatusCodes.BadResourceUnavailable, "The application certificate could not be persisted.", error); }
            catch (UaException error) { if (admitted) RecordTransactionFailure(error.StatusCode, attemptTime); throw; }
            catch (OperationCanceledException) { if (admitted) RecordTransactionFailure(UaStatusCodes.BadRequestCancelledByClient, attemptTime); throw; }
            finally
            {
                if (admitted) EndTrustApply(); EndWrite();
                if (temporary != null) File.Delete(temporary);
            }
        }
        Alarms.Refresh();
        if (reconfigureHttps) HttpsChanged?.Invoke();
        if (certificateChanged || trustChanged || userTrustChanged || httpsCertificateChanged || httpsTrustChanged)
        {
            var request = new CallMethodRequest
            {
                ObjectId = UaServerConfigurationIds.InstanceId,
                MethodId = context?.MethodId ?? UaServerConfigurationIds.ApplyChangesInstanceId
            };
            var result = new CallMethodResult();
            if (certificateChanged) ReportAudit(UaNodeIds.CertificateUpdatedAuditEventType, request, result, context?.User, context?.AuditEntryId, "ApplyChanges", Array.Empty<Argument>());
            if (trustChanged) ReportAudit(UaNodeIds.TrustListUpdatedAuditEventType, request, result, context?.User, context?.AuditEntryId, "ApplyChanges", Array.Empty<Argument>());
            if (userTrustChanged) ReportAudit(UaNodeIds.TrustListUpdatedAuditEventType, request, result, context?.User, context?.AuditEntryId, "ApplyChanges", Array.Empty<Argument>(), directory: UserTokenTrustList);
            if (httpsCertificateChanged) ReportAudit(UaNodeIds.CertificateUpdatedAuditEventType, request, result, context?.User, context?.AuditEntryId, "ApplyChanges", Array.Empty<Argument>(), directory: HttpsTrustList);
            if (httpsTrustChanged) ReportAudit(UaNodeIds.TrustListUpdatedAuditEventType, request, result, context?.User, context?.AuditEntryId, "ApplyChanges", Array.Empty<Argument>(), directory: HttpsTrustList);
        }
    }

    /// <summary>远端配置先退出接收管线及会话锁，再执行可能阻塞的密钥或存储操作；原认证仍在提交时复核。</summary>
    private async ValueTask<CallMethodResult> Invoke(UaServerConfigurationMethod method, UaMethodContext context, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        token.ThrowIfCancellationRequested();
        if (context.ObjectId != UaServerConfigurationIds.InstanceId || context.MethodId != method.InstanceId)
            throw new UaException(UaStatusCodes.BadMethodInvalid, "The configuration method requires the standard instance.");
        var args = context.InputArguments.Span; UaVariant[] output;
        switch (method.Name)
        {
            case "UpdateCertificate":
                output = new[] { UaVariant.FromBoolean(Update((UaNodeId)args[0].Value!, (UaNodeId)args[1].Value!, (byte[]?)args[2].Value,
                (byte[][]?)args[3].Value, (string?)args[4].Value, (byte[]?)args[5].Value, context, token)) }; break;
            case "CreateSigningRequest":
                output = new[] { new UaVariant(UaBuiltInType.ByteString, SigningRequest((UaNodeId)args[0].Value!, (UaNodeId)args[1].Value!,
                (string?)args[2].Value, args[3].GetBoolean(), (byte[]?)args[4].Value, context, token)) }; break;
            case "ApplyChanges": Apply(context, token); output = Array.Empty<UaVariant>(); break;
            case "GetRejectedList": lock (_gate) { RequireReadContext(context, token); output = new[] { new UaVariant(UaBuiltInType.ByteString, GetRejectedList(), true) }; } break;
            case "GetCertificates":
                lock (_gate)
                {
                    RequireReadContext(context, token); var certificates = GetCertificates((UaNodeId)args[0].Value!);
                    output = new[] { new UaVariant(UaBuiltInType.NodeId, certificates.CertificateTypeIds, true), new UaVariant(UaBuiltInType.ByteString, certificates.Certificates, true) };
                }
                break;
            case "CancelChanges": Cancel(context, token); output = Array.Empty<UaVariant>(); break;
            case "ResetToServerDefaults": return Reset(context, token);
            case "CreateSelfSignedCertificate":
                output = new[] { new UaVariant(UaBuiltInType.ByteString, SelfSigned((UaNodeId)args[0].Value!, (UaNodeId)args[1].Value!,
                (string?)args[2].Value, (string[]?)args[3].Value, (string[]?)args[4].Value, (ushort)args[5].Value!, (ushort)args[6].Value!, context, token)) }; break;
            case "DeleteCertificate": Delete((UaNodeId)args[0].Value!, (UaNodeId)args[1].Value!, context, token); output = Array.Empty<UaVariant>(); break;
            default: throw new UaException(UaStatusCodes.BadMethodInvalid, "The configuration method is unknown.");
        }
        return new CallMethodResult { OutputArguments = output };
    }

    /// <summary>组方法只读取其真实监听槽的拒绝记录，异步让出后重查当前认证，声明和其它对象不能借用实例闭包。</summary>
    private async ValueTask<CallMethodResult> InvokeGroupRejected(UaServerConfigurationGroupRejectedMethod method, UaMethodContext context, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        lock (_gate)
        {
            RequireReadContext(context, token);
            if (context.ObjectId != method.Owner || context.MethodId != method.MethodId)
                throw new UaException(UaStatusCodes.BadMethodInvalid, "The rejected-list method requires its configured certificate group.");
            RequireOwned();
            var rejected = method.Owner == UaServerConfigurationIds.DefaultHttpsGroup ? _rejectedHttps
                : method.Owner == UaServerConfigurationIds.DefaultUserTokenGroup ? _rejectedUsers : _rejected;
            return new() { OutputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, rejected.ConvertAll(static item => item.AsSpan().ToArray()).ToArray(), true) } };
        }
    }

    /// <summary>配置读取在复制正文前重查取消与原认证；公开读取本身核对完整原图，避免对同一模型重复扫描。</summary>
    private static void RequireReadContext(UaMethodContext? context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (context?.Authorization is { } authorization)
        {
            var status = authorization.Check(context.Value.MethodId, PermissionType.Call);
            if (status != UaStatusCodes.Good) throw new UaException(status, "The server configuration authorization is no longer valid.");
        }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>先复核原模型、认证和事务拥有者，再保留恢复；完整响应未提交时不执行供应商副作用。</summary>
    private CallMethodResult Reset(UaMethodContext? context, CancellationToken token)
    {
        lock (_gate)
        {
            Begin(context, token);
            try
            {
                if (_reset == null) throw new UaException(UaStatusCodes.BadNotSupported, "A server configuration reset provider is not configured.");
                if (_server.ServerStatus.State != ServerState.Running) throw new UaException(UaStatusCodes.BadInvalidState, "The server is not running.");
                RequireCurrent(context, token);
                var complete = _reset.Reserve(() => { lock (_gate) RequireCurrent(context, token); });
                var result = new CallMethodResult { OutputArguments = Array.Empty<UaVariant>() };
                if (context?.DeferredResponse is { } deferred) deferred.Register(result, complete);
                else complete(true);
                return result;
            }
            finally { EndWrite(); }
        }
    }

    /// <summary>取消只释放未提交资源；任何已发布证书、信任代次和持久文件均不回退。</summary>
    private void Cancel(UaMethodContext? context, CancellationToken token)
    {
        lock (_gate)
        {
            Begin(context, token, completing: true);
            try
            {
                if (!_transactionOwner.HasValue) throw new UaException(UaStatusCodes.BadNothingToDo, "There is no active configuration transaction.");
                var completedAt = _server.TimeProvider.GetUtcNow().UtcDateTime;
                RequireCurrent(context, token);
                _transactionDiagnostics = _transactionDiagnostics with { EndTime = completedAt, Result = UaStatusCodes.BadRequestCancelledByClient, IsActive = false, Errors = Array.Empty<TransactionErrorType>() };
                DiscardPending();
            }
            finally { EndWrite(); }
        }
    }

    /// <summary>通过标准事务建立属性、方法和证书组，既有UserManagement共享根保持原对象。</summary>
    private UaAddressSpaceUpdate CreateModel(out UaNode[] owned, out UaModelReference[] required)
    {
        var nodes = new List<UaNode>(); var all = new List<UaNode>(); var references = new List<UaModelReference>();
        if (!_server.AddressSpace.TryGetNode(UaNodeIds.FileSystem, out _))
        {
            var files = UaFileSystem.PrepareStandardModel(_server.AddressSpace);
            nodes.AddRange(files.AddedNodes); all.AddRange(files.AddedNodes); references.AddRange(files.AddedReferences);
        }
        AddRoot(true, nodes, all, references); AddRoot(false, nodes, all, references);
        foreach (var field in UaServerConfigurationDeclarations.Fields)
            foreach (var declaration in new[] { true, false })
            {
                if (!declaration && field.Name == "InApplicationSetup" && _options.InApplicationSetup == null) continue;
                var id = declaration ? field.DeclarationId : field.InstanceId;
                var node = new UaNode(id, NodeClass.Variable, new(0, field.Name), new(field.Name), field.Argument.DataType,
                    valueRank: field.Argument.ValueRank, typeDefinition: UaNodeIds.PropertyType,
                    options: new() { ValueReader = () => new(ReadField(field.Name)) });
                nodes.Add(node); all.Add(node); references.Add(new(declaration ? UaServerConfigurationIds.TypeId : UaServerConfigurationIds.InstanceId, UaNodeIds.HasProperty, id));
                if (declaration) references.Add(new(id, UaNodeIds.HasModellingRule, field.Optional ? UaNodeIds.ModellingRuleOptional : UaNodeIds.ModellingRuleMandatory));
            }
        foreach (var method in UaServerConfigurationDeclarations.Methods)
            foreach (var level in new[] { "Type", "Declaration", "Instance" })
            {
                var declaration = level != "Instance";
                var id = level == "Type" ? method.TypeId : declaration ? method.DeclarationId : method.InstanceId;
                if (id.IsNull) continue;
                var signature = new UaMethod(method.Inputs, method.Outputs, declaration
                    ? static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }) : (context, token) => Invoke(method, context, token))
                { Executable = !declaration };
                var name = level == "Type" ? method.Name + "MethodType" : method.Name;
                var node = new UaNode(id, NodeClass.Method, new(0, name), new(name), method: level == "Type" ? null : signature, options: AdminAccess(method.Encrypted));
                nodes.Add(node); all.Add(node);
                if (level != "Type") references.Add(new(declaration ? UaServerConfigurationIds.TypeId : UaServerConfigurationIds.InstanceId, UaNodeIds.HasComponent, id));
                if (level == "Declaration") references.Add(new(id, UaNodeIds.HasModellingRule, method.Name is "UpdateCertificate" or "CreateSigningRequest" or "ApplyChanges" or "GetRejectedList"
                    ? UaNodeIds.ModellingRuleMandatory : UaNodeIds.ModellingRuleOptional));
                foreach (var input in new[] { true, false })
                {
                    var argumentId = level == "Type" ? input ? method.InputTypeId : method.OutputTypeId
                        : declaration ? input ? method.InputDeclarationId : method.OutputDeclarationId : input ? method.InputInstanceId : method.OutputInstanceId;
                    if (argumentId.IsNull) continue;
                    var argument = signature.CreateArgumentsNode(argumentId, input); nodes.Add(argument); all.Add(argument); references.Add(new(id, UaNodeIds.HasProperty, argumentId));
                }
            }
        var types = new[] {
            (UaServerConfigurationIds.CertificateGroupsType, "CertificateGroupFolderType", UaNodeIds.FolderType),
            (UaServerConfigurationIds.CertificateGroupType, "CertificateGroupType", UaNodeIds.BaseObjectType),
            (UaServerConfigurationIds.CertificateType, "CertificateType", UaNodeIds.BaseObjectType),
            (UaServerConfigurationIds.UserCertificateType, "UserCertificateType", UaServerConfigurationIds.CertificateType),
            (UaServerConfigurationIds.HttpsCertificateType, "HttpsCertificateType", UaServerConfigurationIds.CertificateType),
            (UaServerConfigurationIds.ApplicationCertificateType, "ApplicationCertificateType", UaServerConfigurationIds.CertificateType),
            (UaServerConfigurationIds.EccApplicationCertificateType, "EccApplicationCertificateType", UaServerConfigurationIds.ApplicationCertificateType),
            (UaServerConfigurationIds.RsaSha256ApplicationCertificateType, "RsaSha256ApplicationCertificateType", UaServerConfigurationIds.ApplicationCertificateType),
            (UaServerConfigurationIds.RsaMinApplicationCertificateType, "RsaMinApplicationCertificateType", UaServerConfigurationIds.ApplicationCertificateType),
            (UaServerConfigurationIds.EccNistP256ApplicationCertificateType, "EccNistP256ApplicationCertificateType", UaServerConfigurationIds.EccApplicationCertificateType),
            (UaServerConfigurationIds.EccNistP384ApplicationCertificateType, "EccNistP384ApplicationCertificateType", UaServerConfigurationIds.EccApplicationCertificateType),
            (UaServerConfigurationIds.EccBrainpoolP256r1ApplicationCertificateType, "EccBrainpoolP256r1ApplicationCertificateType", UaServerConfigurationIds.EccApplicationCertificateType),
            (UaServerConfigurationIds.EccBrainpoolP384r1ApplicationCertificateType, "EccBrainpoolP384r1ApplicationCertificateType", UaServerConfigurationIds.EccApplicationCertificateType) };
        foreach (var (id, name, parent) in types)
        {
            var node = new UaNode(id, NodeClass.ObjectType, new(0, name), new(name), options: new()
            {
                IsAbstract = id == UaServerConfigurationIds.CertificateType
                || id == UaServerConfigurationIds.ApplicationCertificateType || id == UaServerConfigurationIds.EccApplicationCertificateType
                || id == UaServerConfigurationIds.UserCertificateType
            }); nodes.Add(node); all.Add(node);
            references.Add(new(parent, UaNodeIds.HasSubtype, id));
        }
        foreach (var declaration in new[] { true, false })
        {
            var folderId = declaration ? UaServerConfigurationIds.CertificateGroupsDeclaration : UaServerConfigurationIds.CertificateGroups;
            var groupId = declaration ? UaServerConfigurationIds.DefaultApplicationGroupDeclaration : UaServerConfigurationIds.DefaultApplicationGroup;
            var typesId = declaration ? UaServerConfigurationIds.CertificateTypesDeclaration : UaServerConfigurationIds.CertificateTypes;
            var folder = new UaNode(folderId, NodeClass.Object, new(0, "CertificateGroups"), new("CertificateGroups"), typeDefinition: UaServerConfigurationIds.CertificateGroupsType);
            var group = new UaNode(groupId, NodeClass.Object, new(0, "DefaultApplicationGroup"), new("DefaultApplicationGroup"), typeDefinition: UaServerConfigurationIds.CertificateGroupType);
            var certificateTypes = CreateCertificateTypes(typesId);
            nodes.Add(folder); all.Add(folder); nodes.Add(group); all.Add(group); nodes.Add(certificateTypes); all.Add(certificateTypes);
            references.Add(new(declaration ? UaServerConfigurationIds.TypeId : UaServerConfigurationIds.InstanceId, UaNodeIds.HasComponent, folderId));
            references.Add(new(folderId, UaNodeIds.HasComponent, groupId)); references.Add(new(groupId, UaNodeIds.HasProperty, typesId));
            if (declaration)
                foreach (var id in new[] { folderId, groupId, typesId }) references.Add(new(id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
        }
        var folderGroup = new UaNode(UaServerConfigurationIds.DefaultApplicationGroupFolderDeclaration, NodeClass.Object,
            new(0, "DefaultApplicationGroup"), new("DefaultApplicationGroup"), typeDefinition: UaServerConfigurationIds.CertificateGroupType);
        nodes.Add(folderGroup); all.Add(folderGroup);
        references.Add(new(UaServerConfigurationIds.CertificateGroupsType, UaNodeIds.HasComponent, folderGroup.NodeId));
        references.Add(new(folderGroup.NodeId, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
        foreach (var (id, owner) in new[] { (UaServerConfigurationIds.CertificateTypesGroupDeclaration, UaServerConfigurationIds.CertificateGroupType),
            (UaServerConfigurationIds.CertificateTypesFolderDeclaration, folderGroup.NodeId) })
        {
            var property = CreateCertificateTypes(id); nodes.Add(property); all.Add(property);
            references.Add(new(owner, UaNodeIds.HasProperty, id)); references.Add(new(id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
        }
        foreach (var (id, owner) in new[] { (UaServerConfigurationIds.PurposeGroupDeclaration, UaServerConfigurationIds.CertificateGroupType),
            (UaServerConfigurationIds.PurposeFolderDeclaration, folderGroup.NodeId),
            (UaServerConfigurationIds.PurposeDeclaration, UaServerConfigurationIds.DefaultApplicationGroupDeclaration),
            (UaServerConfigurationIds.Purpose, UaServerConfigurationIds.DefaultApplicationGroup) })
        {
            var property = new UaNode(id, NodeClass.Variable, new(0, "Purpose"), new("Purpose"), UaNodeIds.NodeId,
                typeDefinition: UaNodeIds.PropertyType, value: new(new UaVariant(UaBuiltInType.NodeId, UaServerConfigurationIds.ApplicationCertificateType)));
            nodes.Add(property); all.Add(property); references.Add(new(owner, UaNodeIds.HasProperty, id));
            if (id != UaServerConfigurationIds.Purpose) references.Add(new(id, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
        }
        foreach (var (id, parent, typesId, purposeId, purposeType) in new[] {
            (UaServerConfigurationIds.DefaultUserTokenGroupFolderDeclaration, UaServerConfigurationIds.CertificateGroupsType,
                UaServerConfigurationIds.UserCertificateTypesFolderDeclaration, UaServerConfigurationIds.UserPurposeFolderDeclaration, UaServerConfigurationIds.UserCertificateType),
            (UaServerConfigurationIds.DefaultUserTokenGroupDeclaration, UaServerConfigurationIds.CertificateGroupsDeclaration,
                UaServerConfigurationIds.UserCertificateTypesDeclaration, UaServerConfigurationIds.UserPurposeDeclaration, UaServerConfigurationIds.UserCertificateType),
            (UaServerConfigurationIds.DefaultUserTokenGroup, UaServerConfigurationIds.CertificateGroups,
                UaServerConfigurationIds.UserCertificateTypes, UaServerConfigurationIds.UserPurpose, UaServerConfigurationIds.UserCertificateType),
            (UaServerConfigurationIds.DefaultHttpsGroupFolderDeclaration, UaServerConfigurationIds.CertificateGroupsType,
                UaServerConfigurationIds.HttpsCertificateTypesFolderDeclaration, UaServerConfigurationIds.HttpsPurposeFolderDeclaration, UaServerConfigurationIds.HttpsCertificateType),
            (UaServerConfigurationIds.DefaultHttpsGroupDeclaration, UaServerConfigurationIds.CertificateGroupsDeclaration,
                UaServerConfigurationIds.HttpsCertificateTypesDeclaration, UaServerConfigurationIds.HttpsPurposeDeclaration, UaServerConfigurationIds.HttpsCertificateType),
            (UaServerConfigurationIds.DefaultHttpsGroup, UaServerConfigurationIds.CertificateGroups,
                UaServerConfigurationIds.HttpsCertificateTypes, UaServerConfigurationIds.HttpsPurpose, UaServerConfigurationIds.HttpsCertificateType) })
        {
            var https = purposeType == UaServerConfigurationIds.HttpsCertificateType;
            var instance = id == UaServerConfigurationIds.DefaultUserTokenGroup || id == UaServerConfigurationIds.DefaultHttpsGroup;
            if (instance && (https ? HttpsTrustList == null : UserTokenTrustList == null)) continue;
            var name = https ? "DefaultHttpsGroup" : "DefaultUserTokenGroup";
            var group = new UaNode(id, NodeClass.Object, new(0, name), new(name), typeDefinition: UaServerConfigurationIds.CertificateGroupType);
            var certificateTypes = CreateCertificateTypes(typesId, userToken: !https, https: https);
            var purpose = new UaNode(purposeId, NodeClass.Variable, new(0, "Purpose"), new("Purpose"), UaNodeIds.NodeId,
                typeDefinition: UaNodeIds.PropertyType, value: new(new UaVariant(UaBuiltInType.NodeId, purposeType)));
            nodes.Add(group); all.Add(group); nodes.Add(certificateTypes); all.Add(certificateTypes); nodes.Add(purpose); all.Add(purpose);
            references.Add(new(parent, UaNodeIds.HasComponent, id)); references.Add(new(id, UaNodeIds.HasProperty, typesId)); references.Add(new(id, UaNodeIds.HasProperty, purposeId));
            if (!instance)
            {
                references.Add(new(id, UaNodeIds.HasModellingRule, id == UaServerConfigurationIds.DefaultUserTokenGroupDeclaration || id == UaServerConfigurationIds.DefaultHttpsGroupDeclaration
                    ? UaNodeIds.ModellingRuleMandatory : UaNodeIds.ModellingRuleOptional));
                references.Add(new(typesId, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
                references.Add(new(purposeId, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
            }
        }
        foreach (var method in UaServerConfigurationDeclarations.GroupRejected)
        {
            if (method.Name == "UserInstance" && UserTokenTrustList == null) continue;
            if (method.Name == "HttpsInstance" && HttpsTrustList == null) continue;
            var instance = method.Name is "Instance" or "UserInstance" or "HttpsInstance";
            var signature = new UaMethod(Array.Empty<Argument>(), method.Outputs, instance ? (context, token) => InvokeGroupRejected(method, context, token)
                : static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
            { Executable = instance };
            var node = new UaNode(method.MethodId, NodeClass.Method, new(0, "GetRejectedList"), new("GetRejectedList"), method: signature, options: AdminAccess(false));
            var arguments = signature.CreateArgumentsNode(method.OutputId, false); nodes.Add(node); all.Add(node); nodes.Add(arguments); all.Add(arguments);
            references.Add(new(method.Owner, UaNodeIds.HasComponent, method.MethodId)); references.Add(new(method.MethodId, UaNodeIds.HasProperty, method.OutputId));
            if (!instance) references.Add(new(method.MethodId, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
        }
        var trustStart = nodes.Count; TrustList.AppendModel(nodes, references);
        UserTokenTrustList?.AppendModel(nodes, references);
        HttpsTrustList?.AppendModel(nodes, references);
        UaConfigurationFile.AppendModel(ConfigurationFile, nodes, references);
        Alarms.AppendModel(nodes, references);
        references.Add(new(UaServerConfigurationIds.InstanceId, UaNodeIds.HasEventSource, UaServerConfigurationIds.DefaultApplicationGroup));
        if (HttpsTrustList != null) references.Add(new(UaServerConfigurationIds.InstanceId, UaNodeIds.HasEventSource, UaServerConfigurationIds.DefaultHttpsGroup));
        if (UserTokenTrustList != null) references.Add(new(UaServerConfigurationIds.InstanceId, UaNodeIds.HasEventSource, UaServerConfigurationIds.DefaultUserTokenGroup));
        all.AddRange(nodes.GetRange(trustStart, nodes.Count - trustStart));
        AppendTransactionDiagnostics(nodes, all, references);
        owned = all.ToArray(); required = references.ToArray();
        var added = new HashSet<UaNodeId>();
        foreach (var node in nodes) added.Add(node.NodeId);
        return new(nodes, addedReferences: references.FindAll(reference => added.Contains(reference.Target) || added.Contains(reference.Source)
            || !ContainsReference(reference)));

    }

    /// <summary>三个诊断布局从生成目录安装，实例字段动态读取真实事务，类型声明保持静态必选字段合同。</summary>
    private void AppendTransactionDiagnostics(List<UaNode> nodes, List<UaNode> all, List<UaModelReference> references)
    {
        foreach (var layout in UaServerConfigurationDeclarations.Diagnostics)
        {
            var type = layout.Name == "Type"; var instance = layout.Name == "Instance";
            var name = type ? "TransactionDiagnosticsType" : "TransactionDiagnostics";
            var root = new UaNode(layout.Id, type ? NodeClass.ObjectType : NodeClass.Object, new(0, name), new(name),
                typeDefinition: type ? default : UaServerConfigurationIds.TransactionDiagnosticsTypeId, options: AdminAccess(false));
            nodes.Add(root); all.Add(root);
            references.Add(new(type ? UaNodeIds.BaseObjectType : instance ? UaServerConfigurationIds.InstanceId : UaServerConfigurationIds.TypeId,
                type ? UaNodeIds.HasSubtype : UaNodeIds.HasComponent, root.NodeId));
            if (!type && !instance) references.Add(new(root.NodeId, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleOptional));
            foreach (var field in layout.Fields)
            {
                var property = new UaNode(field.InstanceId, NodeClass.Variable, new(0, field.Name), new(field.Name), field.Argument.DataType,
                    valueRank: field.Argument.ValueRank, typeDefinition: UaNodeIds.PropertyType,
                    options: AdminAccess(false) with { ValueReader = () => ReadTransactionDiagnostic(field.Name) });
                nodes.Add(property); all.Add(property); references.Add(new(root.NodeId, UaNodeIds.HasProperty, property.NodeId));
                if (!instance) references.Add(new(property.NodeId, UaNodeIds.HasModellingRule, UaNodeIds.ModellingRuleMandatory));
            }
        }
    }

    /// <summary>单字段读取只复制该字段正文，错误数组使用既有源生成结构编码，私钥及异常文本不会进入诊断。</summary>
    private UaDataValue ReadTransactionDiagnostic(string name)
    {
        lock (_gate)
        {
            DiscardClosedTransaction();
            var value = _transactionDiagnostics;
            var status = !value.HasStarted ? UaStatusCodes.BadOutOfService : value.IsActive && name == "Result" ? UaStatusCodes.BadInvalidState : UaStatusCodes.Good;
            var variant = name switch
            {
                "StartTime" => UaVariant.FromDateTime(value.StartTime),
                "EndTime" => UaVariant.FromDateTime(value.EndTime),
                "Result" => UaVariant.FromStatusCode(value.Result),
                "AffectedTrustLists" => new(UaBuiltInType.NodeId, value.AffectedTrustLists.AsSpan().ToArray(), true),
                "AffectedCertificateGroups" => new(UaBuiltInType.NodeId, value.AffectedCertificateGroups.AsSpan().ToArray(), true),
                "Errors" => new(UaBuiltInType.ExtensionObject, Array.ConvertAll(value.Errors, static error => UaMessageEncoding.EncodeExtension(error)), true),
                _ => throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The transaction diagnostic field is unknown.")
            };
            return new(variant, status);
        }
    }

    /// <summary>证书组类型及各级声明共同公布真实可配置类型，不能退回无类型的BaseDataType数组。</summary>
    private UaNode CreateCertificateTypes(UaNodeId id, bool userToken = false, bool https = false) => new(id, NodeClass.Variable, new(0, "CertificateTypes"), new("CertificateTypes"),
        UaNodeIds.NodeId, valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType,
        options: new()
        {
            ValueReader = () => new(new UaVariant(UaBuiltInType.NodeId, userToken ? Array.Empty<UaNodeId>()
            : new[] { https ? UaServerConfigurationIds.HttpsCertificateType : _certificateType }, true))
        });

    /// <summary>只复用原标准配置根，根校验由安装与每次提交执行。</summary>
    private void AddRoot(bool type, List<UaNode> nodes, List<UaNode> all, List<UaModelReference> references)
    {
        var id = type ? UaServerConfigurationIds.TypeId : UaServerConfigurationIds.InstanceId;
        if (_server.AddressSpace.TryGetNode(id, out var existing)) all.Add(existing!);
        else
        {
            var name = type ? "ServerConfigurationType" : "ServerConfiguration";
            var node = new UaNode(id, type ? NodeClass.ObjectType : NodeClass.Object, new(0, name), new(name),
                typeDefinition: type ? default : UaServerConfigurationIds.TypeId);
            nodes.Add(node); all.Add(node);
        }
        references.Add(type ? new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, id) : new(UaNodeIds.Server, UaNodeIds.HasComponent, id));
        if (!type) references.Add(new(UaNodeIds.Server, UaNodeIds.HasEventSource, id));
    }

    /// <summary>配置能力仅公布已经实现的密钥格式，mDNS按当前独立服务器实际状态返回false。</summary>
    private UaVariant ReadField(string name) => name switch
    {
        "ServerCapabilities" => new(UaBuiltInType.String, new[] { "DA" }, true),
        "SupportedPrivateKeyFormats" => new(UaBuiltInType.String, new[] { "PEM", "PFX" }, true),
        "MaxTrustListSize" => UaVariant.FromUInt32((uint)_options.MaximumTrustListBytes),
        "MulticastDnsEnabled" => UaVariant.FromBoolean(false),
        "ApplicationUri" => new(UaBuiltInType.String, _server.ApplicationUri),
        "ProductUri" => new(UaBuiltInType.String, _server.Information.ProductUri),
        "ApplicationType" => new(UaBuiltInType.Int32, (int)ApplicationType.Server),
        "ApplicationNames" => new(UaBuiltInType.LocalizedText, new[] { new UaLocalizedText(_server.Information.ProductName) }, true),
        "HasSecureElement" => UaVariant.FromBoolean(false),
        "SupportsTransactions" => UaVariant.FromBoolean(true),
        "InApplicationSetup" => UaVariant.FromBoolean(_options.InApplicationSetup ?? false),
        _ => throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The configuration property is unknown.")
    };

    private static UaNodeOptions AdminAccess(bool encrypted) => new()
    {
        AccessRestrictions = AccessRestrictionType.SessionRequired
        | (encrypted ? AccessRestrictionType.EncryptionRequired : AccessRestrictionType.SigningRequired),
        RolePermissions = new[] {
            new RolePermissionType { RoleId = UaRoleIds.SecurityAdmin, Permissions = UaRolePermissions.All } }
    };

    /// <summary>准备和提交使用同一套本地证书规则，应用URI、用途、时间、主机和私钥不能被配置接口绕过。</summary>
    private UaApplicationIdentity CreateIdentity(X509Certificate2 certificate, ReadOnlyMemory<byte> chain, string? host)
        => _server.CreateApplicationIdentity(certificate, chain, host);

    /// <summary>默认应用组可由Null指定，不把未知或其它用途的组重定向到应用私钥。</summary>
    private void RequireGroup(UaNodeId group)
    {
        if (!group.IsNull && group != UaServerConfigurationIds.DefaultApplicationGroup
            && !(group == UaServerConfigurationIds.DefaultHttpsGroup && HttpsTrustList != null))
            throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate group is not configured.");
    }
    /// <summary>请求和实际证书类型必须对应，不能用同位数的其它曲线或RSA身份替代。</summary>
    private void RequireType(UaNodeId type, X509Certificate2 certificate, UaNodeId group = default)
    {
        if (group == UaServerConfigurationIds.DefaultHttpsGroup)
        {
            if (type != UaServerConfigurationIds.HttpsCertificateType) throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate type is not configured for the HTTPS group.");
            UaRsaSecurityPolicies.Basic256Sha256.ValidateCertificateKey(certificate); return;
        }
        if (type.IsNull || type != _certificateType) throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate type is not configured for this group.");
        using var rsa = certificate.GetRSAPublicKey();
        if (type == UaServerConfigurationIds.RsaMinApplicationCertificateType && rsa?.KeySize is RsaLegacyKeyBits or RsaMinimumKeyBits) return;
        if (type != CertificateType(certificate)) throw new UaException(UaStatusCodes.BadInvalidArgument, "The certificate does not satisfy the configured type.");
    }
    /// <summary>证书用途身份由真实签名公钥决定，曲线比较复用BCL命名参数而非散写OID数字。</summary>
    private static UaNodeId CertificateType(X509Certificate2 certificate, bool legacyRsa = false)
    {
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa != null)
        {
            if (rsa.KeySize == RsaLegacyKeyBits || legacyRsa && rsa.KeySize == RsaMinimumKeyBits) return UaServerConfigurationIds.RsaMinApplicationCertificateType;
            if (rsa.KeySize is RsaMinimumKeyBits or RsaIntermediateKeyBits or RsaMaximumKeyBits) return UaServerConfigurationIds.RsaSha256ApplicationCertificateType;
            throw new UaException(UaStatusCodes.BadNotSupported, "The application certificate key size has no configured standard type.");
        }
        using var ecc = certificate.GetECDsaPublicKey();
        var curve = ecc?.ExportParameters(false).Curve.Oid.Value;
        if (curve == ECCurve.NamedCurves.nistP256.Oid.Value) return UaServerConfigurationIds.EccNistP256ApplicationCertificateType;
        if (curve == ECCurve.NamedCurves.nistP384.Oid.Value) return UaServerConfigurationIds.EccNistP384ApplicationCertificateType;
        if (curve == ECCurve.NamedCurves.brainpoolP256r1.Oid.Value) return UaServerConfigurationIds.EccBrainpoolP256r1ApplicationCertificateType;
        if (curve == ECCurve.NamedCurves.brainpoolP384r1.Oid.Value) return UaServerConfigurationIds.EccBrainpoolP384r1ApplicationCertificateType;
        throw new UaException(UaStatusCodes.BadNotSupported, "The application certificate type is unsupported.");
    }
    /// <summary>写入准入先核对授权及原图，角色回调重入不会覆盖已有变更。</summary>
    private void Begin(UaMethodContext? context, CancellationToken token, bool completing = false)
    {
        if (_writing) throw new UaException(UaStatusCodes.BadInvalidState, "A server configuration mutation is already in progress.");
        if (_reset?.IsPending == true) throw new UaException(UaStatusCodes.BadInvalidState, "A configuration reset is pending.");
        if (_configurationFileReservation != null) throw new UaException(UaStatusCodes.BadTransactionPending, "A configuration file update is pending.");
        _writing = true;
        try { RequireCurrent(context, token); RequireTransactionOwner(context, completing); RequireCurrent(context, token); }
        catch { _writing = false; throw; }
    }
    /// <summary>会话已关闭的孤立候选在下一次变更前回收；其他会话不能提交、取消或改写原拥有者事务。</summary>
    private void RequireTransactionOwner(UaMethodContext? context, bool completing)
    {
        DiscardClosedTransaction();
        if (context?.User is { } user && _transactionOwner is { } active && active != user.SessionToken)
            throw new UaException(completing ? UaStatusCodes.BadSessionIdInvalid : UaStatusCodes.BadTransactionPending, "The configuration transaction belongs to another session.");
    }
    /// <summary>只在成功准备候选后建立所有权，坏参数不占用空事务；可信宿主可参与原拥有者的事务。</summary>
    private void ClaimTransaction(UaMethodContext? context, CancellationToken token, UaNodeId certificateGroup = default, UaTrustList? trust = null)
    {
        var start = _transactionOwner.HasValue ? _transactionDiagnostics.StartTime : _server.TimeProvider.GetUtcNow().UtcDateTime;
        RequireCurrent(context, token);
        if (!_transactionOwner.HasValue)
            _transactionDiagnostics = new(start, DateTime.MinValue, UaStatusCodes.Good, Array.Empty<UaNodeId>(), Array.Empty<UaNodeId>(), Array.Empty<TransactionErrorType>());
        _transactionOwner ??= context?.User?.SessionToken ?? default(UaNodeId);
        _transactionDiagnostics = _transactionDiagnostics with
        {
            EndTime = DateTime.MinValue,
            Result = UaStatusCodes.Good,
            HasStarted = true,
            IsActive = true,
            Errors = Array.Empty<TransactionErrorType>(),
            AffectedTrustLists = trust == null || Array.IndexOf(_transactionDiagnostics.AffectedTrustLists, trust.NodeId) >= 0 ? _transactionDiagnostics.AffectedTrustLists
                : new List<UaNodeId>(_transactionDiagnostics.AffectedTrustLists) { trust.NodeId }.ToArray(),
            AffectedCertificateGroups = certificateGroup.IsNull || Array.IndexOf(_transactionDiagnostics.AffectedCertificateGroups, certificateGroup) >= 0
                ? _transactionDiagnostics.AffectedCertificateGroups : new List<UaNodeId>(_transactionDiagnostics.AffectedCertificateGroups) { certificateGroup }.ToArray()
        };
    }
    /// <summary>提交失败丢弃整批候选并报告准确状态及标准目标，已生效身份和目录保持原值。</summary>
    private void RecordTransactionFailure(uint status, DateTime attemptedAt)
    {
        if (!_transactionOwner.HasValue) return;
        _transactionDiagnostics = _transactionDiagnostics with
        {
            EndTime = attemptedAt,
            Result = status,
            IsActive = false,
            Errors = new[] {
            new TransactionErrorType { TargetId = UaServerConfigurationIds.InstanceId, Error = status, Message = new("The configuration transaction could not be committed.") } }
        };
        DiscardPending();
    }

    /// <summary>真实会话退场立即回收闲置事务；配置正在变更时由原变更退出边界完成回收。</summary>
    internal void SessionClosed()
    {
        Interlocked.Exchange(ref _sessionCleanupRequested, 1);
        if (Monitor.TryEnter(_gate))
        {
            try
            {
                Interlocked.Exchange(ref _sessionCleanupRequested, 0);
                if (!_writing && !_stopped) DiscardClosedTransaction();
            }
            finally { Monitor.Exit(_gate); }
        }
    }

    /// <summary>只凭服务器真实会话目录识别失效拥有者，物理断线和跨通道恢复不取消仍有效的Session事务。</summary>
    private void DiscardClosedTransaction()
    {
        if (_transactionOwner is not { IsNull: false } owner || _server.HasSession(owner)) return;
        _transactionDiagnostics = _transactionDiagnostics with
        {
            EndTime = _server.TimeProvider.GetUtcNow().UtcDateTime,
            Result = UaStatusCodes.BadRequestCancelledByRequest,
            IsActive = false,
            Errors = Array.Empty<TransactionErrorType>()
        };
        DiscardPending();
    }
    /// <summary>在配置门内归还所有未发布资源，不更改当前身份、信任目录或原子文件。</summary>
    private void DiscardPending()
    {
        _pending?.Dispose(); _pending = null; _signingKey?.Dispose(); _signingKey = null;
        _pendingHttps?.Dispose(); _pendingHttps = null; _httpsSigningKey?.Dispose(); _httpsSigningKey = null;
        _pendingTrust = null; _pendingUserTrust = null; _pendingHttpsTrust = null; _pendingDeletion = false; _pendingHttpsDeletion = false; _transactionOwner = null;
    }
    /// <summary>提交前后复核认证、节点和取消，不能沿用已退役会话或被替代的模型。</summary>
    private void RequireCurrent(UaMethodContext? context, CancellationToken token)
    {
        ThrowIfStopped(); token.ThrowIfCancellationRequested(); RequireOwned();
        if (context?.Authorization is { } authorization)
        {
            var status = authorization.Check(context.Value.MethodId, PermissionType.Call);
            if (status != UaStatusCodes.Good) throw new UaException(status, "The server configuration authorization is no longer valid.");
        }
        ThrowIfStopped(); token.ThrowIfCancellationRequested(); RequireOwned();
    }
    /// <summary>原图身份和关系始终参与副作用判断，同NodeId重建不能接管旧方法闭包。</summary>
    private void RequireOwned()
    {
        foreach (var node in _nodes)
        {
            if (!_server.AddressSpace.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(node, current))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "An owned configuration node was removed or replaced.");
            if (node.NodeId == UaServerConfigurationIds.TypeId || node.NodeId == UaServerConfigurationIds.InstanceId)
            {
                var type = node.NodeId == UaServerConfigurationIds.TypeId;
                if (node.NodeClass != (type ? NodeClass.ObjectType : NodeClass.Object)
                    || node.BrowseName != new UaQualifiedName(0, type ? "ServerConfigurationType" : "ServerConfiguration")
                    || type && node.IsAbstract || !type && node.TypeDefinition != UaServerConfigurationIds.TypeId)
                    throw new UaException(UaStatusCodes.BadNodeIdExists, "An owned configuration root no longer has its standard contract.");
                if (!type) RequireReference(new(node.NodeId, UaNodeIds.HasTypeDefinition, UaServerConfigurationIds.TypeId));
            }
        }
        foreach (var reference in _references) RequireReference(reference);
    }
    /// <summary>共享根父关系或方法关系被删除后，孤立节点不再拥有配置能力。</summary>
    private void RequireReference(UaModelReference reference)
    {
        if (!ContainsReference(reference))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, $"A required configuration reference was removed: {reference.Source} / {reference.ReferenceType} / {reference.Target}.");
    }

    /// <summary>共享根之间的新关系也参与安装与原图复核，已存在的关系不被重复添加或遗漏所有权。</summary>
    private bool ContainsReference(UaModelReference reference)
    {
        foreach (var value in _server.AddressSpace.Browse(new()
        {
            NodeId = reference.Source,
            ReferenceTypeId = reference.ReferenceType,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }))
            if (value.NodeId == new UaExpandedNodeId(reference.Target)) return true;
        return false;
    }
    /// <summary>停止后连可信本地调用也不能重新生成私钥或发布配置。</summary>
    private void ThrowIfStopped() => ObjectDisposedException.ThrowIf(_stopped, this);

    /// <summary>启动失败、安装失败和正常停止均释放未生效密钥及租约，已生效身份仍由服务器拥有。</summary>
    internal void Stop()
    {
        Alarms?.Stop();
        Volatile.Write(ref _stopped, true);
        lock (_gate)
        {
            _trustShutdown ??= Task.WhenAll(TrustList?.StopAsync() ?? Task.CompletedTask, UserTokenTrustList?.StopAsync() ?? Task.CompletedTask,
                HttpsTrustList?.StopAsync() ?? Task.CompletedTask);
            _configurationFileShutdown ??= ConfigurationFile?.StopAsync() ?? Task.CompletedTask;
            _resetShutdown ??= _reset?.StopAsync() ?? Task.CompletedTask;
            if (!_writing) ReleaseResources();
        }
    }
    /// <summary>停机先取消延后恢复，再等待供应商操作退场；该任务不包含恢复本身发起的服务器停机。</summary>
    internal Task StopResetAsync() { lock (_gate) return _resetShutdown ??= _reset?.StopAsync() ?? Task.CompletedTask; }
    /// <summary>重入停止只标记准入，直到原变更退出才释放其正在借用的私钥及文件租约。</summary>
    private void EndWrite() { _writing = false; if (_stopped) ReleaseResources(); else DiscardClosedTransaction(); }
    /// <summary>只释放尚未转交的资源，重复停止不更改已保存配置和当前服务器身份。</summary>
    private void ReleaseResources()
    {
        DiscardPending();
        ClearRestored(); _https?.Dispose(); _https = null;
        _store?.Dispose(); _rejected.Clear(); _rejectedUsers.Clear(); _rejectedHttps.Clear(); HttpsChanged = null;
    }

    /// <summary>本地恢复正文含两份私钥，提交和停止均须清零，不保留已失效的解码缓冲。</summary>
    private void ClearRestored()
    {
        if (_restored == null) return;
        CryptographicOperations.ZeroMemory(_restored.Pfx);
        if (_restored.HttpsPfx != null) CryptographicOperations.ZeroMemory(_restored.HttpsPfx);
        _restored = null;
    }

    /// <summary>只有实际TLS端点才能约束该槽的主机，TCP主机身份仍由应用组处理。</summary>
    private string? HttpsHost() => _server.Endpoint is { Scheme: "https" or "wss" or "opc.wss" } endpoint ? endpoint.Host : null;

    /// <summary>HTTPS自签主体CN必须对应调用方给出的DNS/IP，按标准X.500字段解析，不按逗号切分主体。</summary>
    private static bool SubjectMatchesHost(X500DistinguishedName subject, string[]? dnsNames, string[]? ipAddresses)
    {
        foreach (var relative in subject.EnumerateRelativeDistinguishedNames())
        {
            if (relative.HasMultipleElements || relative.GetSingleElementType().Value != UaCertificateOids.CommonName) continue;
            var commonName = relative.GetSingleElementValue();
            foreach (var name in dnsNames ?? Array.Empty<string>())
                if (!string.IsNullOrEmpty(name) && string.Equals(commonName, name, StringComparison.OrdinalIgnoreCase)) return true;
            if (IPAddress.TryParse(commonName, out var expected))
                foreach (var name in ipAddresses ?? Array.Empty<string>())
                    if (IPAddress.TryParse(name, out var actual) && actual.Equals(expected)) return true;
        }
        return false;
    }
    /// <summary>服务器异步停机等待所有TrustList文件退出，不把已发起退役算作排空完成。</summary>
    internal Task DrainTrustFilesAsync()
    { lock (_gate) return Task.WhenAll(_trustShutdown ?? Task.CompletedTask, _configurationFileShutdown ?? Task.CompletedTask); }
}
