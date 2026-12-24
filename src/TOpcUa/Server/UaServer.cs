using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TUtility;

namespace TOpcUa;

/// <summary>
/// UA服务器，TCP连接或外部HTTPS宿主共用同一地址空间和逻辑会话运行时。
/// </summary>
public sealed class UaServer : SafetyAsyncDisposableObject, IUaChannelHandler
{
    /// <summary>主 TCP 监听入口，附加监听与全部协议连接由服务器统一管理。</summary>
    public IUaChannel? Channel { get; private set; }

    /// <summary>主监听及反向主动连接的本地接收分块上限。</summary>
    public int MaximumChunkLength
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, UaTcpHeader.MinimumChunkLength);
            field = value;
        }
    } = UaTcpHeader.DefaultMaximumChunkLength;

    /// <summary>服务器消息的编码与解码限额，配置对象不可变。</summary>
    public UaEncodingLimits Limits
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    } = UaEncodingLimits.Default;

    /// <summary>单条消息允许的分块数，包含最后一块，与字节限额分别校验。</summary>
    public int MaximumMessageChunks
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = UaChunkReassembler.DefaultMaximumChunks;

    /// <summary>
    /// 端点描述和发现注册共同使用的产品身份。
    /// </summary>
    internal const string ProductUri = "urn:TOpcUa";

    /// <summary>单个 TCP 监听端点允许同时接入的客户端数。</summary>
    public int MaximumListenerClients { get; init; } = 256;

    /// <summary>持续状态变化或重入授权不能使同步刷新无限重捕获，达到此界限返回资源繁忙并保留原队列。</summary>
    private const int MaximumConditionRefreshAttempts = 8;

    /// <summary>
    /// 明细超出此有界事件预算时报告基础模型变更，客户端必须重新读取模型，不能截断 Changes 冒充完整明细。
    /// </summary>
    private const int MaximumModelChangeDetails = 4096;

    /// <summary>
    /// 模型通知明细按累计正文预算降级，长标识不能将数量有界的变更放大成无界事件副本。
    /// </summary>
    private const int MaximumModelChangeBytes = 1024 * 1024, ModelChangeEnvelopeBytes = 32;

    /// <summary>
    /// 已提交模型无法投递通知时保留可观察的失败计数，不向事务调用者伪报回滚。
    /// </summary>
    private long _modelChangeNotificationFailures;

    /// <summary>
    /// 模型已提交但通知报告失败的累计次数，停止期间不再报告的事件不计为失败。
    /// </summary>
    public long ModelChangeNotificationFailures => Volatile.Read(ref _modelChangeNotificationFailures);

    /// <summary>
    /// 每个真实 TCP 会话独占一个 UA 通道状态。
    /// </summary>
    private readonly ConcurrentDictionary<IClientChannel, UaServerConnection> _connections = new();

    /// <summary>外部HTTPS宿主的逻辑监听入口，网络监听器和TLS配置仍归宿主，停机时先排空此入口。</summary>
    private UaHttpsServerTransport? _httpsTransport;

    /// <summary>服务器停机必须排空外部 WebSocket 入口，包括尚未收到 HEL 的升级连接。</summary>
    private IAsyncDisposable? _webSocket;

    /// <summary>真实传输 profile 贯穿发现、角色端点和会话恢复，不能把 WSS 广告为 TCP。</summary>
    internal string TransportProfileUri => _httpsTransport?.ProfileUri
        ?? (_webSocket != null ? UaWebSocketProfiles.UacpTransport : UaEndpointSelector.TcpBinaryTransportProfile);

    /// <summary>外部监听器的连接接收也服从服务器根生命周期，包括尚未收到 HEL 的升级连接。</summary>
    public CancellationToken ShutdownToken => _shutdown.Token;

    /// <summary>可选TCP无会话调用，缺省仍要求原已激活Session；HTTPS继续由其监听选项独立配置。</summary>
    public UaTcpSessionlessOptions? Sessionless { get; init; }
    /// <summary>仅显式启用时创建的TCP全局/通道预算，连接不拥有此运行时的停止生命周期。</summary>
    internal UaTcpSessionlessRuntime? TcpSessionless { get; private set; }

    /// <summary>
    /// 反向主动通道与普通接受通道共用服务状态，显式句柄由服务器停机统一回收。
    /// </summary>
    private readonly HashSet<UaReverseServerConnection> _reverseConnections = new();

    /// <summary>
    /// 持续目标各自拥有重试与当前连接，服务器停止先排空这些调度再回收普通通道。
    /// </summary>
    private readonly HashSet<UaReverseConnectRegistration> _reverseRegistrations = new();

    /// <summary>挂载包含扫描在途实例，停机取消并排空文件流后才释放所属地址空间。</summary>
    private readonly HashSet<UaFileSystem> _fileSystems = new();

    /// <summary>宿主可登记的文件provider挂载上限，provider本身不转移所有权。</summary>
    public int MaximumFileSystems { get; init; } = 16;

    /// <summary>临时传输对象包含生成在途文件，服务器停止时统一排空。</summary>
    private readonly HashSet<UaTemporaryFileTransfer> _temporaryFileTransfers = new();

    /// <summary>可安装的独立临时传输对象上限，每个对象另有实际文件流配额。</summary>
    public int MaximumTemporaryFileTransfers { get; init; } = 16;

    /// <summary>在指定Object下安装独立标准临时传输，provider及其业务存储仍归宿主拥有。</summary>
    public UaTemporaryFileTransfer CreateTemporaryFileTransfer(IUaTemporaryFileProvider provider, UaTemporaryFileTransferOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        options ??= new UaTemporaryFileTransferOptions();
        options.Validate();
        lock (_lifecycleGate)
        {
            if (_stopping) throw new ObjectDisposedException(nameof(UaServer));
            if (MaximumTemporaryFileTransfers < 1 || _temporaryFileTransfers.Count >= MaximumTemporaryFileTransfers)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The temporary transfer object capacity has been reached.");
            foreach (var current in _temporaryFileTransfers)
                if (current.HasIdentity(options))
                    throw new UaException(UaStatusCodes.BadNodeIdExists, "The temporary transfer identity already exists.");
            if (!AddressSpace.TryGetNode(options.ParentNodeId, out var parent) || parent?.NodeClass != NodeClass.Object)
                throw new UaException(UaStatusCodes.BadParentNodeIdInvalid, "The temporary transfer parent must be an existing object.");
            UaFileSystem.InstallStandardModel(AddressSpace);
            var transfer = new UaTemporaryFileTransfer(this, provider, options);
            _temporaryFileTransfers.Add(transfer);
            return transfer;
        }
    }

    /// <summary>显式卸载与服务器停机在实际文件流和所属模型退出后共同释放登记。</summary>
    internal void RemoveTemporaryFileTransfer(UaTemporaryFileTransfer transfer)
    {
        lock (_lifecycleGate) _temporaryFileTransfers.Remove(transfer);
    }

    /// <summary>
    /// 尚未释放的反向连接句柄上限，包含握手中或已经断开的句柄。
    /// </summary>
    public int MaximumReverseConnections { get; init; } = 256;

    /// <summary>
    /// 在标准Server.FileSystem下安装独立provider；整个初始树通过验证后原子发布，失败回收本次挂载。
    /// </summary>
    public async ValueTask<UaFileSystem> MountFileSystemAsync(IUaFileSystemProvider provider, UaFileSystemOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        options ??= new UaFileSystemOptions();
        options.Validate();
        UaFileSystem mount;
        lock (_lifecycleGate)
        {
            if (_stopping) throw new ObjectDisposedException(nameof(UaServer));
            if (MaximumFileSystems < 1 || _fileSystems.Count >= MaximumFileSystems)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The file-system mount capacity has been reached.");
            foreach (var current in _fileSystems)
                if (current.HasIdentity(options))
                    throw new UaException(UaStatusCodes.BadNodeIdExists, "The file-system mount identity already exists.");
            if (options.ParentNodeId != UaNodeIds.FileSystem
                && (!AddressSpace.TryGetNode(options.ParentNodeId, out var parent) || parent?.NodeClass != NodeClass.Object))
                throw new UaException(UaStatusCodes.BadParentNodeIdInvalid, "The file-system parent must be an existing object.");
            UaFileSystem.InstallStandardModel(AddressSpace);
            mount = new UaFileSystem(this, provider, options);
            _fileSystems.Add(mount);
        }
        try
        {
            await mount.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return mount;
        }
        catch
        {
            await mount.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>完整卸载后移出服务器目录，手动卸载及停机释放使用相同所有权边界。</summary>
    internal void RemoveFileSystem(UaFileSystem mount)
    {
        lock (_lifecycleGate) _fileSystems.Remove(mount);
    }

    /// <summary>
    /// 逻辑会话独立于连接保留，目录只在创建、恢复和清理时访问，普通服务不重复查表。
    /// </summary>
    private readonly ConcurrentDictionary<UaNodeId, UaServerSession> _sessions = new();

    /// <summary>提供本服务器的标准诊断数据，包括会话、订阅和服务请求的计数。</summary>
    public UaServerDiagnostics Diagnostics { get; }

    /// <summary>本实例标准状态、时间和可用程度；单字段读取不构造完整诊断结构。</summary>
    public UaServerStatus ServerStatus { get; }

    /// <summary>启动前固定的不可变产品元数据，与标准构建信息、端点和发现注册共用。</summary>
    public UaServerInformation Information { get; init; } = new();

    /// <summary>
    /// 首次创建会话后启动一个非重入维护任务，空服务器不创建后台定时器。
    /// </summary>
    private TimerX? _sessionTimer;

    /// <summary>
    /// 同时存活的逻辑会话上限，包含尚未到期的离线会话，防止反复断线无限保留挑战。
    /// </summary>
    public int MaximumSessions { get; init; } = 1024;

    /// <summary>本实例所有批量服务请求的操作项上限，能力节点与服务准入使用相同值。</summary>
    public int MaximumServiceOperations { get; init; } = UaServerConnection.MaximumServiceOperations;

    /// <summary>
    /// 空闲会话维护间隔，单位毫秒；每次请求仍独立验证精确到期边界。
    /// </summary>
    private const int SessionSweepInterval = 1000;

    /// <summary>
    /// 仅订阅服务首次使用时创建管理器，无订阅的服务器不注册任何采样定时器。
    /// </summary>
    private readonly Lazy<UaSubscriptionManager> _subscriptions;

    /// <summary>未使用告警时不分配条件目录或搁置调度器，标准可浏览声明仍在构造期间安装。</summary>
    private readonly Lazy<UaConditionManager> _conditions;

    /// <summary>通用状态机仅在宿主实际使用时建立目录，不为普通服务器增加后台工作。</summary>
    private readonly Lazy<UaStateMachineManager> _stateMachines;

    /// <summary>没有程序调用时不创建程序类型注册、结果合同或额外后台工作。</summary>
    private readonly Lazy<UaProgramManager> _programs;

    /// <summary>独立程序类型与调用目录，完整使用本服务器状态机、事件和方法服务。</summary>
    public UaProgramManager Programs
    {
        get
        {
            lock (_lifecycleGate)
            {
                if (_stopping) throw new ObjectDisposedException(nameof(UaServer));
                return _programs.Value;
            }
        }
    }

    /// <summary>独立状态机实例的全服务器容量，零明确关闭创建。</summary>
    public int MaximumStateMachines { get; init; } = 1024;

    /// <summary>从地址空间中的类型声明创建有限状态机，并管理本服务器上的状态机实例。</summary>
    public UaStateMachineManager StateMachines
    {
        get
        {
            lock (_lifecycleGate)
            {
                if (_stopping) throw new ObjectDisposedException(nameof(UaServer));
                return _stateMachines.Value;
            }
        }
    }

    /// <summary>全部业务条件的实例上限，首次创建之前固定，历史分支另受每实例预算限制。</summary>
    public int MaximumConditions { get; init; } = 1024;

    /// <summary>每个指标拥有范围内活动/未确认分支索引，限制安装数量以约束统计常驻内存；零明确禁用。</summary>
    public int MaximumAlarmMetrics { get; init; } = 64;
    /// <summary>独立告警汇总的安装上限，零禁用安装；未使用时不建立额外分支目录。</summary>
    public int MaximumAlarmSummaries { get; init; } = 64;

    /// <summary>当前分支及历史分支的全服务器上限，避免各实例分别合规但总量过大。</summary>
    public int MaximumConditionBranches { get; init; } = 8192;

    /// <summary>全部活跃分支预留的EventId别名总容量，报告前已准入，不在改变状态后失败。</summary>
    public int MaximumConditionEventIds { get; init; } = 1_048_576;

    /// <summary>显式启用条件方法审计，默认不增加审计正文分配或隐藏订阅。</summary>
    private bool _auditing;
    /// <summary>标准Auditing变量与宿主初始化配置一致，线上只读，不自动改变认证和部署策略。</summary>
    public bool Auditing
    {
        get => _auditing;
        init
        {
            _auditing = value;
            if (AddressSpace.TryGetNode(UaNodeIds.ServerAuditing, out var node)) node!.UpdateValue(new UaDataValue(UaVariant.FromBoolean(value)));
        }
    }

    /// <summary>管理本服务器的条件实例、分支和状态变更。</summary>
    public UaConditionManager Conditions
    {
        get
        {
            lock (_lifecycleGate)
            {
                if (_stopping) throw new ObjectDisposedException(nameof(UaServer));
                return _conditions.Value;
            }
        }
    }
    /// <summary>
    /// 首次创建连接或订阅与停止接纳共用同一门，停止后不能懒创建新的后台管理器。
    /// </summary>
    private readonly object _lifecycleGate = new();

    /// <summary>同步状态批次在此门内完成全部事件报告，停止标记只能在批次提交之前或之后发布。</summary>
    internal object EventReportGate => _lifecycleGate;

    /// <summary>调用者持有报告门时核对停止边界，批次期间的后续报告使用同一可重入生命周期锁。</summary>
    internal void RequireEventReports()
    {
        if (_stopping) throw new UaException(UaStatusCodes.BadSessionClosed, "The server has stopped accepting event reports.");
    }
    /// <summary>
    /// 串行拥有监听器的创建、失败回滚与释放，不让异步初始化越过停止边界。
    /// </summary>
    private readonly SemaphoreSlim _listenerGate = new(1, 1);
    /// <summary>
    /// 停止时取消尚未完成的监听启动；资源排空仍由监听门的持有者完成。
    /// </summary>
    private readonly CancellationTokenSource _shutdown = new();
    /// <summary>
    /// 停止标记在取消业务前发布，不允许后继帧或宿主事件重新引入资源。
    /// </summary>
    private bool _stopping;

    /// <summary>全部监听成功后才接纳业务帧，部分启动和失败回滚期间不创建新的连接状态。</summary>
    private bool _acceptingConnections;

    /// <summary>
    /// 当前监听生命周期拥有的发现注册；停止后保留最终结果供宿主读取。
    /// </summary>
    private UaDiscoveryRegistration? _discoveryRegistration;

    /// <summary>
    /// 可选的发现注册配置；默认不向外部发现服务器发送注册。
    /// </summary>
    public UaDiscoveryRegistrationOptions? DiscoveryRegistration { get; init; }

    /// <summary>
    /// 当前或最近一次监听的注册快照；没有启用注册时为空。
    /// </summary>
    public UaDiscoveryRegistrationStatus? DiscoveryRegistrationStatus => Volatile.Read(ref _discoveryRegistration)?.Status;

    /// <summary>
    /// 本服务器的独立订阅配额，必须在服务启动前配置。
    /// </summary>
    public UaSubscriptionOptions SubscriptionOptions { get; init; } = new();

    /// <summary>
    /// 可选持久订阅配置，存储由宿主拥有；未配置时标准方法返回不支持，普通订阅不保存检查点。
    /// </summary>
    public UaDurableSubscriptionOptions? DurableSubscriptions { get; init; }

    /// <summary>
    /// 最近成功提交和后台失败可独立观测，不会为了查询状态创建订阅管理器。
    /// </summary>
    public UaDurableSubscriptionStatus? DurableSubscriptionStatus => _subscriptions.IsValueCreated ? _subscriptions.Value.DurableStatus : null;

    /// <summary>
    /// 等待当前持久订阅状态真正提交到存储，调用成功后可由宿主安全建立恢复点。
    /// </summary>
    public ValueTask SaveSubscriptionCheckpointAsync(CancellationToken cancellationToken = default)
        => Subscriptions.SaveCheckpointAsync(cancellationToken);

    /// <summary>
    /// 独立宿主显式配置的历史 provider，服务器不接管或释放宿主拥有的存储。
    /// </summary>
    public IUaHistoryStore? HistoryStore { get; init; }

    /// <summary>
    /// 本实例的历史页和会话游标预算，在启动前固定。
    /// </summary>
    public UaHistoryOptions HistoryOptions { get; init; } = new();

    /// <summary>
    /// 首次成功安装的能力快照供全部会话共用，避免分页期间借用provider可变配置。
    /// </summary>
    internal UaHistoryCapabilities? HistoryCapabilities { get; private set; }

    /// <summary>
    /// 订阅状态归服务器而不是物理连接，便于保留订阅的生命周期与后继恢复。
    /// </summary>
    internal UaSubscriptionManager Subscriptions
    {
        get
        {
            lock (_lifecycleGate)
            {
                if (_stopping)
                    throw new UaException(UaStatusCodes.BadSessionClosed, "The server has stopped accepting subscription work.");
                return _subscriptions.Value;
            }
        }
    }

    /// <summary>
    /// 仅用于分配当前实例内的通道标识。
    /// </summary>
    private int _channelCounter;

    /// <summary>
    /// 本实例独占的通道配置。
    /// </summary>
    private ChannelOptions? _options;

    /// <summary>
    /// 当前启动尝试创建的真实监听器，失败后由同次尝试统一回收。
    /// </summary>
    private TcpServiceChannel<TcpSessionClientChannel>? _listener;

    /// <summary>首监听之外的 TCP 监听设备，各自拥有物理通道生命周期。</summary>
    private List<UaServerTcpListener>? _additionalListeners;

    /// <summary>当前启动复制的全部逻辑端点，同一绑定地址的多个路径共用物理监听。</summary>
    private Uri[] _endpoints = Array.Empty<Uri>();

    /// <summary>启动时解析的策略顺序，后续调用不再读取宿主可变的附加数组。</summary>
    private UaSecurityPolicy[] _securityPolicies = Array.Empty<UaSecurityPolicy>();

    /// <summary>同一证书代次的全部策略身份，主策略始终位于首项。</summary>
    private UaApplicationIdentity[] _identities = Array.Empty<UaApplicationIdentity>();

    /// <summary>
    /// 启动时固定的独占本地身份，所有连接排空后才释放其私钥句柄。
    /// </summary>
    private UaApplicationIdentity? _applicationIdentity;

    /// <summary>None通道用户名专用接收身份，所有会话退场后释放。</summary>
    private UaApplicationIdentity? _userNameTokenIdentity;

    /// <summary>可选应用发现元数据；未配置时沿用服务器构建信息。</summary>
    public UaServerDiscoveryOptions? Discovery { get; init; }

    /// <summary>可选None通道用户名加密身份，启用时拒绝该通道的明文用户名。</summary>
    public UaServerUserNameTokenSecurityOptions? UserNameTokenSecurity { get; init; }

    /// <summary>在生命周期门内借出独占接收身份，调用方用完后释放。</summary>
    internal UaApplicationIdentity? CopyUserNameTokenIdentity()
    {
        lock (_lifecycleGate) return _userNameTokenIdentity?.Copy();
    }

    /// <summary>在生命周期锁内按本次连接排列发现目录。优先已匹配的监听地址，其他地址保持配置顺序。</summary>
    /// <remarks>仅在需要前移时复制，避免一次发现改变其他连接的首选地址或服务器的主端点。</remarks>
    private Uri[] GetDiscoveryEndpoints(Uri? requestedEndpoint)
    {
        if (Discovery?.UseRequestEndpoint != true || requestedEndpoint == null) return _endpoints;
        var index = Array.IndexOf(_endpoints, requestedEndpoint);
        if (index <= 0) return _endpoints;
        return [_endpoints[index], .. _endpoints.AsSpan(0, index), .. _endpoints.AsSpan(index + 1)];
    }

    /// <summary>FindServers 公布全部监听，首选地址与同一连接的端点发现结果一致。</summary>
    internal string[] GetDiscoveryUrls(Uri? requestedEndpoint)
    {
        lock (_lifecycleGate)
        {
            return Array.ConvertAll(GetDiscoveryEndpoints(requestedEndpoint), static endpoint => endpoint.AbsoluteUri);
        }
    }

    /// <summary>生命周期门内替换身份，HTTPS请求通过发布屏障观察轮换代次；私钥复制仍只在门内执行。</summary>
    internal UaApplicationIdentity? Identity { get => Volatile.Read(ref _applicationIdentity); private set => Volatile.Write(ref _applicationIdentity, value); }

    /// <summary>
    /// 显式安全端点配置；空值继续提供 None，配置失败不会自动降级。
    /// </summary>
    public UaServerSecurityOptions? Security { get; init; }

    /// <summary>
    /// 是否公布并接受 TCP 匿名身份，默认允许；HTTPS 使用其独立的匿名配置。
    /// </summary>
    public bool AllowAnonymous { get; init; } = true;

    /// <summary>
    /// 显式允许 None 通道上的 UTF-8 用户名密码，默认关闭；还须配置凭据验证器或用户目录。
    /// </summary>
    public bool AllowUnsecuredUserName { get; init; }

    /// <summary>
    /// 可选用户名认证；安全端点或显式允许的 None 端点使用该验证器，也可由用户目录提供验证。
    /// </summary>
    public UaUserNameValidator? UserNameValidator { get; init; }

    /// <summary>
    /// 可选用户证书专用信任与账户验证，只有安全端点才公布证书身份策略。
    /// </summary>
    public UaUserCertificateAuthentication? UserCertificateAuthentication { get; init; }

    /// <summary>
    /// 启动前提供角色解析和默认权限，账户认证完成后才向provider公布主体。
    /// </summary>
    public UaAuthorizationOptions? Authorization { get; init; }

    /// <summary>
    /// 实际启动所采用的独占权限快照，配置错误先于监听器创建暴露。
    /// </summary>
    internal UaAuthorizationPolicy? AuthorizationPolicy { get; private set; }

    /// <summary>
    /// 服务器 URI，在会话、端点和命名空间表中保持一致。
    /// </summary>
    public string ApplicationUri { get; }

    /// <summary>
    /// 当前监听的首个 UA 逻辑端点，未启动和已停止时为空。
    /// </summary>
    public Uri? Endpoint { get; private set; }

    /// <summary>
    /// 存放本服务器的节点和引用，供服务请求查询及宿主更新模型。
    /// </summary>
    public UaAddressSpace AddressSpace { get; }

    /// <summary>
    /// 向本实例的事件监控项报告不可变事件，返回实际入队的项数；没有订阅时不启动调度器。
    /// </summary>
    public int ReportEvent(UaEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        UaSubscriptionManager? manager;
        lock (_lifecycleGate)
        {
            RequireEventReports();
            manager = _subscriptions.IsValueCreated ? _subscriptions.Value : null;
        }
        if (manager != null)
            return manager.ReportEvent(value);
        if (!AddressSpace.TryGetNode(value.EventType, out var type) || type!.NodeClass != NodeClass.ObjectType
            || !AddressSpace.IsSubtypeOf(value.EventType, UaNodeIds.BaseEventType))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The reported event type is not a BaseEventType subtype.");
        if (!AddressSpace.TryGetNode(value.SourceNode, out _))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The event source does not exist.");
        return 0;
    }

    /// <summary>
    /// 宿主按父变量身份提交独立注释归档并更新实时AnnotationCount，作者由宿主显式提供。
    /// </summary>
    public ValueTask<HistoryUpdateResult> UpdateAnnotationsAsync(UpdateStructureDataDetails details, string? userName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(details);
        lock (_lifecycleGate)
        {
            if (_stopping)
                throw new UaException(UaStatusCodes.BadSessionClosed, "The server has stopped accepting annotation updates.");
            if (!AddressSpace.TryGetNode(details.NodeId, out var node) || node!.NodeClass != NodeClass.Variable)
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The annotation parent variable does not exist.");
        }
        return Subscriptions.UpdateAnnotationsAsync(details, new UaHistoryUpdateContext(userName, TimeProvider.GetUtcNow().UtcDateTime), cancellationToken);
    }

    /// <summary>
    /// 协议期限与时标使用的时间来源，支持宿主统一管理时间。
    /// </summary>
    public TimeProvider TimeProvider { get; }

    /// <summary>
    /// 管理本服务器的 OPC UA Part 17 别名及分类，供客户端按名称查询目标节点。
    /// </summary>
    public UaAliasManager Aliases { get; }

    /// <summary>
    /// 分类、映射、批次与查询工作采用同一实例预算。
    /// </summary>
    public UaAliasOptions AliasOptions { get; init; } = new();

    /// <summary>管理命名空间元数据及该命名空间的默认访问权限。</summary>
    public UaNamespaceMetadataManager NamespaceMetadata { get; }

    /// <summary>管理标准 RoleSet 中的角色及身份映射。</summary>
    public UaRoleManager Roles { get; }

    /// <summary>标准角色、映射和可信claims的有界配置，监听后不替换该对象。</summary>
    public UaRoleOptions RoleOptions { get; init; } = new();

    /// <summary>账户管理显式启用后固定；外部用户名验证器仍保持独立认证路径。</summary>
    private UaUserManager? _userManagement;
    /// <summary>可选Part18账户管理器，默认不创建账户、不要求首次改密。</summary>
    public UaUserManager? UserManagement => Volatile.Read(ref _userManagement);

    /// <summary>可选标准在线证书配置，显式启用后才安装管理方法和持有本地文件租约。</summary>
    public UaServerConfiguration? Configuration { get; private set; }

    /// <summary>监听前启用应用证书在线配置，与用户管理共享原标准根，不自动创建账户或信任证书。</summary>
    public UaServerConfiguration EnableServerConfiguration(UaServerConfigurationOptions? options = null)
    {
        if (!_listenerGate.Wait(0)) throw new InvalidOperationException("Server configuration must be enabled before listener startup.");
        try
        {
            lock (_lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (_options != null || _httpsTransport != null || _webSocket != null || Configuration != null || Security == null)
                    throw new InvalidOperationException("Server configuration requires an explicit secure endpoint and must be enabled once before listening.");
                var manager = new UaServerConfiguration(this, options ?? new());
                try { AddressSpace.ApplyManagedUpdate(_ => manager.PrepareInstallation(), () => { manager.CommitInstallation(); Configuration = manager; }); }
                catch { if (!ReferenceEquals(Configuration, manager)) manager.Stop(); throw; }
                finally { if (ReferenceEquals(Configuration, manager)) manager.Alarms.Start(); }
                return manager;
            }
        }
        finally { _listenerGate.Release(); }
    }

    /// <summary>连接和管理调用获取独立私钥句柄，复制期间轮换及停止不能释放原句柄。</summary>
    internal UaApplicationIdentity CopyIdentity(string? securityPolicyUri = null)
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (securityPolicyUri == null)
                return Identity?.Copy() ?? throw new UaException(UaStatusCodes.BadInvalidState, "The secure listener has not started.");
            foreach (var identity in _identities)
                if (identity.Policy.Uri == securityPolicyUri) return identity.Copy();
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The requested secure channel policy is not configured.");
        }
    }

    /// <summary>配置暂存使用启动时固定的主策略，所有策略的发布校验由提交入口统一完成。</summary>
    internal UaApplicationIdentity CreateApplicationIdentity(X509Certificate2 certificate,
        ReadOnlyMemory<byte> chain, string? host)
        => new(Security!.SecurityMode, certificate, chain, ApplicationUri, host, TimeProvider,
            _securityPolicies.Length == 0 ? UaSecurityPolicy.Resolve(Security.SecurityPolicyUri) : _securityPolicies[0]);

    /// <summary>在发布前验证全部端点主机和策略能力；失败只释放本次新增句柄，主身份仍归调用方。</summary>
    private UaApplicationIdentity[] PrepareIdentitySet(UaApplicationIdentity primary)
    {
        var identities = new UaApplicationIdentity[_securityPolicies.Length];
        identities[0] = primary;
        try
        {
            for (var index = 1; index < _endpoints.Length; index++)
                UaCertificateValidator.ValidateLocalIdentity(primary.Certificate, ApplicationUri, _endpoints[index].Host, TimeProvider, primary.Policy);
            for (var index = 1; index < identities.Length; index++)
                identities[index] = primary.ForPolicy(_securityPolicies[index], ApplicationUri, _endpoints[0].Host, TimeProvider);
            return identities;
        }
        catch
        {
            for (var index = 1; index < identities.Length; index++) identities[index]?.Dispose();
            throw;
        }
    }

    /// <summary>最后一次授权及文件准备与身份发布位于同一生命周期边界，失败保留原生效身份。</summary>
    internal void CommitConfiguration(ref UaApplicationIdentity? candidate, Action prepare, bool reconfigureChannels)
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            var now = TimeProvider.GetTimestamp();
            ObjectDisposedException.ThrowIf(_stopping, this);
            var identities = candidate == null ? null : PrepareIdentitySet(candidate);
            try
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                prepare();
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (identities != null)
                {
                    var previous = _identities;
                    _identities = identities; Identity = candidate; candidate = null; identities = null;
                    foreach (var identity in previous) identity.Dispose();
                }
                if (reconfigureChannels) ScheduleReconfiguredChannels(now);
            }
            finally
            {
                if (identities != null)
                    for (var index = 1; index < identities.Length; index++) identities[index].Dispose();
            }
        }
    }

    /// <summary>配置提交后至少保留一秒发送宽限，维护使用同一非重入TimerX及实例单调时钟。</summary>
    private const int CertificateChangeGraceMilliseconds = 1000;
    /// <summary>旧连接的首次退场时刻不会因后继轮换不断延后，新连接单独获得完整宽限。</summary>
    private readonly Dictionary<IClientChannel, (UaServerConnection Connection, long Started, bool CheckTrust)> _certificateRetirements = new();
    /// <summary>只有实际旧通道等待关闭时才注册，排空和停止后释放调度。</summary>
    private TimerX? _certificateTimer;

    /// <summary>每次身份提交均登记旧通道，本地调用或响应发送失败也不会遗漏退场。</summary>
    private void ScheduleReconfiguredChannels(long now)
    {
        lock (_lifecycleGate)
        {
            if (_stopping) return;
            foreach (var item in _connections)
                RegisterReconfiguredChannel(item.Key, item.Value, now);
            if (_certificateRetirements.Count != 0)
                _certificateTimer ??= new TimerX(SweepReconfiguredChannels, null, CertificateChangeGraceMilliseconds, CertificateChangeGraceMilliseconds);
        }
    }

    /// <summary>当前显式信任代次；在线目录更新发布新验证器，不改变宿主借用的初始对象。</summary>
    internal UaCertificateValidator CertificateValidator => Configuration?.TrustList.Validator ?? Security!.CertificateValidator;
    /// <summary>用户证书始终使用用户目录的已提交代次，未启用Push用户组时保留宿主原验证器。</summary>
    internal UaCertificateValidator UserCertificateValidator => Configuration?.UserTokenTrustList?.Validator ?? UserCertificateAuthentication!.CertificateValidator;
    /// <summary>首次握手与配置提交交错时也登记旧代次，避免在批量扫描后才取得旧身份的连接漏退场。</summary>
    internal void SecurityEstablished(IClientChannel channel, UaServerConnection connection)
    {
        lock (_lifecycleGate)
        {
            if (_stopping) return;
            RegisterReconfiguredChannel(channel, connection, TimeProvider.GetTimestamp());
            if (_certificateRetirements.Count != 0)
                _certificateTimer ??= new TimerX(SweepReconfiguredChannels, null, CertificateChangeGraceMilliseconds, CertificateChangeGraceMilliseconds);
        }
    }
    /// <summary>身份轮换强制退场，只有信任代次变化时延后重新验证；后继提交不延长首次宽限。</summary>
    private void RegisterReconfiguredChannel(IClientChannel channel, UaServerConnection connection, long now)
    {
        if (connection.IdentityEpoch is not { } epoch) return;
        var identityChanged = !ReferenceEquals(epoch, Identity?.Epoch);
        if (!identityChanged && ReferenceEquals(connection.ValidatedTrust, CertificateValidator)) return;
        if (_certificateRetirements.TryGetValue(channel, out var prior))
        {
            if (identityChanged && prior.CheckTrust) _certificateRetirements[channel] = (connection, prior.Started, false);
        }
        else _certificateRetirements.Add(channel, (connection, now, !identityChanged));
    }

    /// <summary>在实际宽限到期后关闭所登记的原连接，已退出或停止的实例不再发起新的网络动作。</summary>
    private async ValueTask SweepReconfiguredChannels(object? state)
    {
        var ready = new List<KeyValuePair<IClientChannel, (UaServerConnection Connection, long Started, bool CheckTrust)>>();
        lock (_lifecycleGate)
        {
            if (_stopping) return;
            var now = TimeProvider.GetTimestamp();
            foreach (var item in _certificateRetirements)
                if (TimeProvider.GetElapsedTime(item.Value.Started, now).TotalMilliseconds >= CertificateChangeGraceMilliseconds) ready.Add(item);
            foreach (var item in ready) _certificateRetirements.Remove(item.Key);
            if (_certificateRetirements.Count == 0) { _certificateTimer?.Dispose(); _certificateTimer = null; }
        }
        foreach (var item in ready)
        {
            if (item.Value.CheckTrust && item.Value.Connection.IsTrusted(CertificateValidator)) continue;
            lock (_lifecycleGate)
                if (_stopping || !_connections.TryGetValue(item.Key, out var connection) || !ReferenceEquals(connection, item.Value.Connection)) continue;
            await item.Key.CloseTransportAsync("The application certificate configuration changed.").ConfigureAwait(false);
        }
    }

    /// <summary>监听前原子安装用户管理模型；与外部用户名验证器互斥，服务器拥有凭据文件租约。</summary>
    public UaUserManager EnableUserManagement(UaUserManagementOptions? options = null)
    {
        if (!_listenerGate.Wait(0)) throw new InvalidOperationException("User management must be enabled before listener startup.");
        try
        {
            lock (_lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (_options != null || _httpsTransport != null || _webSocket != null || _userManagement != null || UserNameValidator != null)
                    throw new InvalidOperationException("User management must be enabled once before listening and cannot share an external user name validator.");
                var manager = new UaUserManager(this, options ?? new());
                try { AddressSpace.ApplyManagedUpdate(_ => manager.PrepareInstallation(), () => Volatile.Write(ref _userManagement, manager)); }
                catch { if (!ReferenceEquals(UserManagement, manager)) manager.Stop(); throw; }
                return manager;
            }
        }
        finally { _listenerGate.Release(); }
    }

    /// <summary>包括namespace0在内的元数据对象容量，URI目录本身仍由地址空间独立管理。</summary>
    public int MaximumNamespaceMetadata { get; init; } = 1024;

    /// <summary>
    /// 固定应用身份并建立基础地址空间。
    /// </summary>
    public UaServer(string applicationUri = "urn:TOpcUa:Server", TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationUri);
        ApplicationUri = applicationUri;
        TimeProvider = timeProvider ?? TimeProvider.System;
        AddressSpace = new UaAddressSpace(applicationUri);
        _subscriptions = new Lazy<UaSubscriptionManager>(() => new UaSubscriptionManager(AddressSpace, TimeProvider, SubscriptionOptions,
            HistoryStore, HistoryOptions, HistoryCapabilities, DurableSubscriptions, Diagnostics, MaximumServiceOperations));
        _conditions = new Lazy<UaConditionManager>(() => new UaConditionManager(this));
        _stateMachines = new Lazy<UaStateMachineManager>(() => new UaStateMachineManager(this));
        _programs = new Lazy<UaProgramManager>(() => new UaProgramManager(this));
        InstallServerMethods();
        UaConditionModel.Install(AddressSpace, InvokeConditionMethod);
        Roles = new UaRoleManager(this);
        AddressSpace.RoleManager = Roles;
        Aliases = new UaAliasManager(this);
        NamespaceMetadata = new UaNamespaceMetadataManager(this);
        AddressSpace.NamespaceMetadata = NamespaceMetadata;
        ServerStatus = new UaServerStatus(this);
        Diagnostics = new UaServerDiagnostics(this);
        AddressSpace.AddNode(new UaNode(UaNodeIds.ServerAuditing, NodeClass.Variable, new UaQualifiedName(0, "Auditing"), new UaLocalizedText("Auditing"),
            UaNodeIds.Boolean, new UaDataValue(UaVariant.FromBoolean(false)), typeDefinition: UaNodeIds.PropertyType));
        AddressSpace.AddReference(UaNodeIds.Server, UaNodeIds.HasProperty, UaNodeIds.ServerAuditing);
        AddressSpace.ModelChanged += OnModelChanged;
    }

    /// <summary>
    /// 监听前安装源生成的类型声明和实例实现，初始化不消费模型代次，也不创建订阅调度器。
    /// </summary>
    private void InstallServerMethods()
    {
        foreach (var descriptor in UaServerMethods.Bind(HandleSubscriptionMethod, HandleSubscriptionMethod, HandleSubscriptionMethod))
        {
            var declaration = new UaMethod(descriptor.Inputs, descriptor.Outputs,
                static (_, _) => ValueTask.FromResult(new CallMethodResult { StatusCode = UaStatusCodes.BadNotExecutable }))
            { Executable = false };
            AddressSpace.AddMethod(UaNodeIds.ServerType,
                new UaNode(descriptor.TypeId, NodeClass.Method, new UaQualifiedName(0, descriptor.Name), new UaLocalizedText(descriptor.Name), method: declaration),
                descriptor.TypeInputId, descriptor.TypeOutputId);
            AddressSpace.AddMethod(UaNodeIds.Server,
                new UaNode(descriptor.Id, NodeClass.Method, new UaQualifiedName(0, descriptor.Name), new UaLocalizedText(descriptor.Name),
                    method: new UaMethod(descriptor.Inputs, descriptor.Outputs, descriptor.Handler)),
                descriptor.InputId, descriptor.OutputId);
        }
    }

    /// <summary>
    /// 标准订阅方法只作用于真实Server实例及已激活的逻辑会话，在会话锁内提交管理器操作。
    /// </summary>
    private ValueTask<CallMethodResult> HandleSubscriptionMethod(UaMethodContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.ObjectId != UaNodeIds.Server)
            throw new UaException(UaStatusCodes.BadMethodInvalid, "The subscription method requires the standard Server instance.");
        if (context.User is not { } user || user.SessionToken.IsNull)
            throw new UaException(UaStatusCodes.BadSessionIdInvalid, "Subscription methods require an authenticated logical session.");
        var session = FindSession(user.SessionToken);
        lock (session.Gate)
        {
            if (session.Retired || !session.Activated || session.IsExpired(TimeProvider))
                throw new UaException(UaStatusCodes.BadSessionClosed, "The subscription owner session has expired or closed.");
            UaSubscriptionManager manager;
            lock (_lifecycleGate)
            {
                if (_stopping)
                    throw new UaException(UaStatusCodes.BadSessionClosed, "The server has stopped accepting subscription work.");
                if (!_subscriptions.IsValueCreated)
                    throw new UaException(UaStatusCodes.BadSubscriptionIdInvalid, "The subscription does not belong to this session.");
                manager = _subscriptions.Value;
            }
            var subscription = context.InputArguments.Span[0].GetUInt32();
            if (context.MethodId == UaNodeIds.ServerGetMonitoredItems)
            {
                var handles = manager.GetMonitoredItems(session.AuthenticationToken, subscription);
                return ValueTask.FromResult(new CallMethodResult
                {
                    OutputArguments = new[]
                {
                    new UaVariant(UaBuiltInType.UInt32, handles.ServerHandles, true),
                    new UaVariant(UaBuiltInType.UInt32, handles.ClientHandles, true)
                }
                });
            }
            if (context.MethodId == UaNodeIds.ServerSetSubscriptionDurable)
            {
                var hours = manager.SetDurable(session.AuthenticationToken, subscription, context.InputArguments.Span[1].GetUInt32());
                return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt32(hours) } });
            }
            if (context.MethodId != UaNodeIds.ServerResendData)
                throw new UaException(UaStatusCodes.BadMethodInvalid, "The subscription method binding is unknown.");
            manager.ResendData(session.AuthenticationToken, subscription);
            return ValueTask.FromResult(new CallMethodResult());
        }
    }

    /// <summary>条件类型方法静态绑定目录，运行时不根据方法名称或CLR反射分派。</summary>
    private ValueTask<CallMethodResult> InvokeConditionMethod(UaMethodContext context, CancellationToken cancellationToken)
        => Conditions.Invoke(context, cancellationToken);

    /// <summary>真实Call完成后记录角色和条件的实际成功、参数错误及授权拒绝，未启用审计时不创建事件。</summary>
    internal void AuditMethod(CallMethodRequest request, CallMethodResult result, UaAuthenticatedUser? user, string? auditEntryId)
    {
        if (!Auditing) return;
        Roles.Audit(request, result, user, auditEntryId);
        UserManagement?.Audit(request, result, user, auditEntryId);
        Configuration?.Audit(request, result, user, auditEntryId);
        if (_conditions.IsValueCreated) _conditions.Value.Audit(request, result, user, auditEntryId);
    }

    /// <summary>程序DeleteNodes生命周期优先于普通单节点删除，未使用程序时保持零目录分配。</summary>
    internal uint? DeleteProgramFromClient(UaNodeId nodeId) => _programs.IsValueCreated ? _programs.Value.DeleteFromClient(nodeId) : null;

    /// <summary>只有真实程序类型需要专属行为，普通机器保持程序目录未创建；未注册类型不能伪装成完整程序实例。</summary>
    internal UaStateMachineOptions PrepareMachineOptions(UaStateMachineOptions options, bool stateOwned = false)
    {
        if (options.Behavior != null || !AddressSpace.IsSubtypeOf(options.TypeDefinition, UaNodeIds.ProgramStateMachineType)) return options;
        if (!_programs.IsValueCreated)
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "A component program requires a registered program type.");
        return _programs.Value.PrepareComponent(options, stateOwned);
    }

    /// <summary>先验证目标，再独立捕获条件并检查版本；只提交一致快照，重试不同时持有条件与订阅锁。</summary>
    internal ValueTask<CallMethodResult> RefreshConditions(UaMethodContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.ObjectId != UaNodeIds.ConditionType)
            throw new UaException(UaStatusCodes.BadMethodInvalid, "Condition refresh requires the standard ConditionType object.");
        if (context.User is not { } user || user.SessionToken.IsNull)
            throw new UaException(UaStatusCodes.BadSessionIdInvalid, "Condition refresh requires an authenticated logical session.");
        var session = FindSession(user.SessionToken);
        UaSubscriptionManager manager;
        var arguments = context.InputArguments.Span;
        var subscriptionId = arguments[0].GetUInt32();
        uint? itemId = context.MethodId == UaNodeIds.ConditionTypeConditionRefresh2 ? arguments[1].GetUInt32() : null;
        lock (session.Gate)
        {
            if (session.Retired || !session.Activated || session.IsExpired(TimeProvider))
                throw new UaException(UaStatusCodes.BadSessionClosed, "The condition refresh session has expired or closed.");
            lock (_lifecycleGate)
            {
                if (_stopping) throw new UaException(UaStatusCodes.BadSessionClosed, "The server has stopped accepting condition refresh work.");
                if (!_subscriptions.IsValueCreated) throw new UaException(UaStatusCodes.BadSubscriptionIdInvalid, "The subscription does not exist.");
                manager = _subscriptions.Value;
            }
            manager.ValidateConditionRefresh(session.AuthenticationToken, subscriptionId, itemId);
        }
        var conditions = Conditions;
        for (var attempt = 0; attempt < MaximumConditionRefreshAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var retained = conditions.CaptureRetained();
            lock (session.Gate)
            {
                if (session.Retired || !session.Activated || session.IsExpired(TimeProvider))
                    throw new UaException(UaStatusCodes.BadSessionClosed, "The condition refresh session has expired or closed.");
                if (manager.RefreshConditions(session.AuthenticationToken, subscriptionId, itemId, retained.Events, conditions, retained.Revision, cancellationToken))
                    return ValueTask.FromResult(new CallMethodResult());
            }
        }
        throw new UaException(UaStatusCodes.BadResourceUnavailable, "Condition states changed too frequently to commit a consistent refresh.");
    }

    /// <summary>
    /// 模型事务只在提交后生成一次事件；没有订阅时不编码正文，也不为模型维护启动后台调度器。
    /// </summary>
    private void OnModelChanged(UaModelChangeSet changes)
    {
        if (_conditions.IsValueCreated) _conditions.Value.UpdateMetricsModel();
        if (_stateMachines.IsValueCreated) _stateMachines.Value.ModelChanged();
        if (_programs.IsValueCreated) _programs.Value.ModelChanged();
        UaSubscriptionManager? manager;
        lock (_lifecycleGate)
        {
            manager = !_stopping && _subscriptions.IsValueCreated ? _subscriptions.Value : null;
        }
        if (manager == null)
        {
            return;
        }
        try
        {
            manager.ReportEvent((Server: this, Changes: changes), static state => state.Server.CreateModelChangeEvent(state.Changes));
        }
        catch (ObjectDisposedException)
        {
        }
        catch (UaException)
        {
            try
            {
                manager.ReportEvent(this, static server => server.CreateModelChangeEvent(null));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (UaException)
            {
                Interlocked.Increment(ref _modelChangeNotificationFailures);
            }
        }
    }

    /// <summary>
    /// 明细的标识正文先按保守字节上界检查，超限或编码失败时由报告路径改用基础刷新事件。
    /// </summary>
    private UaEvent CreateModelChangeEvent(UaModelChangeSet? changes)
    {
        var detailed = changes != null && changes.Changes.Count is > 0 and <= MaximumModelChangeDetails;
        var bytes = 0L;
        if (detailed)
            foreach (var change in changes!.Changes)
            {
                bytes += ModelChangeEnvelopeBytes + ModelNodeIdBytes(change.Affected) + ModelNodeIdBytes(change.AffectedType);
                if (bytes > MaximumModelChangeBytes) { detailed = false; break; }
            }
        var values = new UaExtensionObject[detailed ? changes!.Changes.Count : 0];
        for (var index = 0; index < values.Length; index++)
        {
            var change = changes!.Changes[index];
            values[index] = UaMessageEncoding.EncodeExtension(new ModelChangeStructureDataType
            {
                Affected = change.Affected,
                AffectedType = change.AffectedType,
                Verb = (byte)change.Verb
            });
        }
        var fields = detailed ? new[] { new UaEventField(new[] { new UaQualifiedName(0, "Changes") },
            new UaVariant(UaBuiltInType.ExtensionObject, values, true)) } : Array.Empty<UaEventField>();
        return new UaEvent(detailed ? UaNodeIds.GeneralModelChangeEventType : UaNodeIds.BaseModelChangeEventType,
            UaNodeIds.Server, "Server", TimeProvider.GetUtcNow().UtcDateTime,
            new UaLocalizedText("Address space model changed."), UaEvent.MinimumSeverity, fields);
    }

    /// <summary>
    /// 固定形式取最宽 NodeId 头，字符串用 UTF-8 最坏长度而不分配编码副本。
    /// </summary>
    private static long ModelNodeIdBytes(UaNodeId value) => value.Kind switch
    {
        1 => 7L + (long)(value.StringIdentifier?.Length ?? 0) * 3,
        2 => 19,
        3 => 7L + value.OpaqueIdentifier.Length,
        _ => 7
    };

    /// <summary>
    /// 在配置与适配器登记完成后启动监听；已准入的启动被停止时返回取消，停止后的排队请求返回已释放。
    /// </summary>
    public async ValueTask StartAsync(string endpointUrl, CancellationToken cancellationToken = default)
        => await StartRuntimeAsync(endpointUrl, null, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// 一次启动多个 TCP 地址并共享同一服务运行时；输入先复制，重复 URL 去重，同一绑定地址的多个路径共享监听。
    /// </summary>
    public ValueTask StartAsync(IReadOnlyList<string> endpointUrls, CancellationToken cancellationToken = default)
        => StartRuntimeAsync(endpointUrls, null, cancellationToken);

    /// <summary>
    /// 初始化供外部HTTPS监听器调用的Binary入口；本方法不创建HTTP监听器或安装TLS证书。
    /// 宿主在返回后将实际HTTPS请求交给传输处理，停止时可先释放宿主再释放服务器。
    /// </summary>
    public async ValueTask<UaHttpsServerTransport> CreateHttpsTransportAsync(string endpointUrl,
        UaHttpsServerTransportOptions? options = null, CancellationToken cancellationToken = default)
    {
        var transport = new UaHttpsServerTransport(this, endpointUrl, options ?? new());
        try
        {
            await StartRuntimeAsync(endpointUrl, transport, cancellationToken).ConfigureAwait(false);
            return transport;
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>初始化由外部 TouchSocket WSS 宿主承载的 UACP 核心，不创建第二个监听器。</summary>
    public ValueTask StartWebSocketAsync(string endpointUrl, IAsyncDisposable listener, CancellationToken cancellationToken)
        => StartRuntimeAsync(UaWebSocketProfiles.ParseEndpoint(endpointUrl).AbsoluteUri, null, cancellationToken, listener);

    /// <summary>为 WSS JSON 宿主创建消息传输，服务发现、身份验证和会话由当前服务器处理。</summary>
    public async ValueTask<UaHttpsServerTransport> CreateWebSocketJsonTransportAsync(string endpointUrl, string profile,
        UaHttpsServerTransportOptions options, IAsyncDisposable listener, CancellationToken cancellationToken)
    {
        var transport = new UaHttpsServerTransport(this, endpointUrl, options, profile);
        try
        {
            await StartRuntimeAsync(endpointUrl, transport, cancellationToken, listener).ConfigureAwait(false);
            return transport;
        }
        catch { await transport.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>绑定必须使用具体本机地址；DNS只在启动时解析，广告和证书主机校验仍使用原端点身份。</summary>
    private static async ValueTask<string> ResolveListenAddressAsync(Uri endpoint, CancellationToken token)
    {
        if (!IPAddress.TryParse(endpoint.DnsSafeHost, out var address))
        {
            foreach (var candidate in await Dns.GetHostAddressesAsync(endpoint.DnsSafeHost, token).ConfigureAwait(false))
            {
                if (candidate.AddressFamily == AddressFamily.InterNetwork && Socket.OSSupportsIPv4) { address = candidate; break; }
                if (address == null && candidate.AddressFamily == AddressFamily.InterNetworkV6 && Socket.OSSupportsIPv6) address = candidate;
            }
        }
        if (address == null) throw new SocketException((int)SocketError.HostNotFound);
        return $"tcp://{new IPEndPoint(address, endpoint.Port)}";
    }

    /// <summary>各传输共用标准模型、授权、持久订阅及生命周期初始化，只有真实网络监听步骤按传输执行。</summary>
    private ValueTask StartRuntimeAsync(string endpointUrl, UaHttpsServerTransport? https, CancellationToken cancellationToken, IAsyncDisposable? webSocket = null)
        => StartRuntimeAsync(new[] { endpointUrl }, https, cancellationToken, webSocket);

    /// <summary>先固定完整地址输入，再在一个启动门内创建全部监听及共享运行时。</summary>
    private async ValueTask StartRuntimeAsync(IReadOnlyList<string> endpointUrls, UaHttpsServerTransport? https, CancellationToken cancellationToken,
        IAsyncDisposable? webSocket = null)
    {
        var endpoints = ParseEndpoints(endpointUrls, https != null, webSocket != null);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumSessions, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumListenerClients, 1);
        if (MaximumServiceOperations is < 1 or > UaServerConnection.MaximumServiceOperations)
            throw new ArgumentOutOfRangeException(nameof(MaximumServiceOperations));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumReverseConnections, 1);
        ArgumentNullException.ThrowIfNull(Information);
        Information.Validate();
        ArgumentNullException.ThrowIfNull(AliasOptions);
        AliasOptions.Validate();
        await _listenerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_lifecycleGate)
                if (_stopping)
                    throw new ObjectDisposedException(nameof(UaServer));
            if (_options != null || _httpsTransport != null || _webSocket != null)
                throw new InvalidOperationException("This server already owns a listener.");
            ArgumentNullException.ThrowIfNull(SubscriptionOptions);
            SubscriptionOptions.Validate();
            DurableSubscriptions?.Validate();
            ArgumentNullException.ThrowIfNull(HistoryOptions);
            HistoryOptions.Validate();
            Sessionless?.Validate();
            TcpSessionless = https == null && Sessionless != null ? new(Sessionless) : null;
            AuthorizationPolicy = Authorization == null ? null : new UaAuthorizationPolicy(Authorization);
            var endpoint = endpoints[0];
            if (UserCertificateAuthentication != null)
            {
                ArgumentNullException.ThrowIfNull(UserCertificateAuthentication.CertificateValidator);
                ArgumentNullException.ThrowIfNull(UserCertificateAuthentication.Validator);
            }
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            try
            {
                _endpoints = endpoints;
                _discoveryRegistration = DiscoveryRegistration == null ? null
                    : new UaDiscoveryRegistration(DiscoveryRegistration, ApplicationUri, endpoints, TimeProvider, Information);
                if (Security != null)
                {
                    ArgumentNullException.ThrowIfNull(Security.CertificateValidator);
                    _securityPolicies = ResolveSecurityPolicies(Security);
                    var identity = Configuration?.CreateInitialIdentity(endpoint.Host)
                        ?? CreateApplicationIdentity(Security.ApplicationCertificate, Security.ApplicationCertificateChain, endpoint.Host);
                    try
                    {
                        var identities = PrepareIdentitySet(identity);
                        lock (_lifecycleGate) { _identities = identities; Identity = identity; }
                    }
                    catch { identity.Dispose(); throw; }
                }
                if (UserNameTokenSecurity is { } userToken)
                {
                    if (Security != null || https != null)
                        throw new ArgumentException("Independent username token security requires a None UA TCP endpoint.");
                    var policy = UaSecurityPolicy.Resolve(userToken.SecurityPolicyUri);
                    if (policy is not UaRsaSecurityPolicy)
                        throw new ArgumentException("Independent username token security requires an RSA policy.");
                    _userNameTokenIdentity = new(MessageSecurityMode.SignAndEncrypt, userToken.ApplicationCertificate,
                        userToken.ApplicationCertificateChain, ApplicationUri, endpoint.Host, TimeProvider, policy);
                }
                Configuration?.ValidateHttpsEndpoint(endpoint);
                startup.Token.ThrowIfCancellationRequested();
                if (Configuration != null) await Configuration.RecoverConfigurationFileAsync(startup.Token).ConfigureAwait(false);
                HistoryCapabilities ??= UaServerCapabilitiesModel.Install(AddressSpace, SubscriptionOptions, HistoryOptions, HistoryStore,
                    MaximumSessions, MaximumServiceOperations);
                Roles.Options();
                Roles.AttachCapabilities();
                NamespaceMetadata.PublishRegisteredNamespaces(startup.Token);
                if (DurableSubscriptions != null)
                {
                    await Subscriptions.RestoreAsync(startup.Token).ConfigureAwait(false);
                    Diagnostics.SynchronizeSubscriptions();
                }
                Endpoint = endpoint;
                _webSocket = webSocket;
                if (https == null && webSocket == null)
                {
                    _options = new ChannelOptions
                    {
                        MaximumChunkLength = MaximumChunkLength,
                        BindUrl = await ResolveListenAddressAsync(endpoint, startup.Token).ConfigureAwait(false),
                        MaxClientCount = MaximumListenerClients
                    };
                    _listener = _options.CreateListener(this);
                    Channel = _listener;
                    await _listener.SetupAsync(_options.Config).ConfigureAwait(false);
                    startup.Token.ThrowIfCancellationRequested();
                    await _listener.StartAsync(startup.Token).ConfigureAwait(false);
                    var addresses = new HashSet<string>(StringComparer.Ordinal) { _options.BindUrl! };
                    for (var index = 1; index < endpoints.Length; index++)
                    {
                        var address = await ResolveListenAddressAsync(endpoints[index], startup.Token).ConfigureAwait(false);
                        if (!addresses.Add(address)) continue;
                        var listener = new UaServerTcpListener(this);
                        (_additionalListeners ??= new()).Add(listener);
                        await listener.StartAsync(address, startup.Token).ConfigureAwait(false);
                    }
                }
                else _httpsTransport = https;
                var startTime = TimeProvider.GetUtcNow().UtcDateTime;
                startup.Token.ThrowIfCancellationRequested();
                lock (_lifecycleGate)
                {
                    if (_stopping) throw new OperationCanceledException("The server stopped before listener startup completed.", startup.Token);
                    ServerStatus.Started(startTime);
                    _acceptingConnections = true;
                }
                _discoveryRegistration?.Start();
            }
            catch
            {
                await ReleaseListenerAsync(true).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _listenerGate.Release();
        }
    }

    /// <summary>校验所有逻辑地址并按首次出现的顺序复制，不保留宿主的可变列表。</summary>
    private static Uri[] ParseEndpoints(IReadOnlyList<string> endpointUrls, bool https, bool webSocket)
    {
        ArgumentNullException.ThrowIfNull(endpointUrls);
        if (endpointUrls.Count == 0) throw new ArgumentException("At least one endpoint is required.", nameof(endpointUrls));
        var endpoints = new List<Uri>(endpointUrls.Count);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < endpointUrls.Count; index++)
        {
            var endpoint = new Uri(endpointUrls[index], UriKind.Absolute);
            if ((webSocket ? endpoint.Scheme is not ("wss" or "opc.wss") : endpoint.Scheme != (https ? Uri.UriSchemeHttps : "opc.tcp"))
                || endpoint.Port < 1)
                throw new ArgumentException("The endpoint scheme does not match the selected transport.", nameof(endpointUrls));
            if (unique.Add(endpoint.AbsoluteUri)) endpoints.Add(endpoint);
        }
        return endpoints.ToArray();
    }

    /// <summary>主策略优先解析附加配置，相同 URI 只验证及公布一次。</summary>
    private static UaSecurityPolicy[] ResolveSecurityPolicies(UaServerSecurityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options.AdditionalSecurityPolicyUris);
        var unique = new HashSet<string>(StringComparer.Ordinal) { options.SecurityPolicyUri };
        var policies = new List<UaSecurityPolicy> { UaSecurityPolicy.Resolve(options.SecurityPolicyUri) };
        foreach (var uri in options.AdditionalSecurityPolicyUris)
            if (unique.Add(uri)) policies.Add(UaSecurityPolicy.Resolve(uri));
        return policies.ToArray();
    }

    /// <summary>
    /// 将已分帧的稳定消息交给对应连接的 UASC 状态。
    /// </summary>
    ValueTask IUaChannelHandler.OnFrameAsync(IClientChannel client, UaTcpMessage message)
        => ReceiveConnectionFrameAsync(client, message);

    /// <summary>
    /// 普通监听和反向主动通道进入同一个连接目录，不复制服务实现或绕过生命周期门。
    /// </summary>
    public ValueTask ReceiveConnectionFrameAsync(IClientChannel client, UaTcpMessage message)
    {
        if (message.Exception != null) throw message.Exception;
        UaServerConnection connection;
        lock (_lifecycleGate)
        {
            if (_stopping || !_acceptingConnections)
                return client.CloseTransportAsync("The server is not accepting connections.");
            connection = _connections.GetOrAdd(client, static (channel, server) => new UaServerConnection(server, channel), this);
        }
        return connection.ProcessFrameAsync(message);
    }

    /// <summary>
    /// 主动连接客户端监听器，公布本服务器端点并等待首次OPN；调用方拥有成功返回的句柄。
    /// </summary>
    public ValueTask<UaReverseServerConnection> ConnectReverseAsync(string listenerUrl, int operationTimeout = 10000,
        CancellationToken cancellationToken = default)
        => ConnectReverseAsync(listenerUrl, null, operationTimeout, cancellationToken);

    /// <summary>外部WSS与原TCP共用反向句柄容量、根取消、首次OPN和释放登记，核心不引用具体网络库。</summary>
    public async ValueTask<UaReverseServerConnection> ConnectReverseAsync(string listenerUrl,
        Func<UaReverseServerConnection, IClientChannel>? createChannel, int operationTimeout, CancellationToken cancellationToken)
    {
        UaReverseServerConnection connection;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (Endpoint == null || (createChannel == null ? _listener?.Online != true : _webSocket == null || _httpsTransport != null))
                throw new InvalidOperationException("The server must be started before opening a reverse connection.");
            if (_reverseConnections.Count >= MaximumReverseConnections)
                throw new UaException(UaStatusCodes.BadTcpServerTooBusy, "The server reverse connection capacity has been reached.");
            connection = new UaReverseServerConnection(this, Endpoint, new Uri(listenerUrl, UriKind.Absolute), operationTimeout, createChannel);
            _reverseConnections.Add(connection);
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            await connection.OpenAsync(linked.Token).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 已释放句柄撤销冷路径登记，不在服务请求路径扫描反向通道。
    /// </summary>
    internal void ReleaseReverseConnection(UaReverseServerConnection connection)
    {
        lock (_lifecycleGate) _reverseConnections.Remove(connection);
    }

    /// <summary>
    /// 启动一个持续反向目标；成功通道保持在线，失败按有界退避重试，返回句柄可单独停止。
    /// </summary>
    public UaReverseConnectRegistration AddReverseConnection(UaReverseConnectOptions options)
        => AddReverseConnection(options, null);

    /// <summary>持续外部目标借用相同非重入调度和根登记，仅替换实际建连函数。</summary>
    public UaReverseConnectRegistration AddReverseConnection(UaReverseConnectOptions options,
        Func<string, int, CancellationToken, ValueTask<UaReverseServerConnection>>? connect)
    {
        var registration = new UaReverseConnectRegistration(this, options, connect);
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (Endpoint == null || (connect == null ? _listener?.Online != true : _webSocket == null || _httpsTransport != null))
                throw new InvalidOperationException("The server must be started before registering a reverse target.");
            if (_reverseRegistrations.Count >= MaximumReverseConnections)
                throw new UaException(UaStatusCodes.BadTcpServerTooBusy, "The server reverse target capacity has been reached.");
            _reverseRegistrations.Add(registration);
            try { registration.Start(); }
            catch { _reverseRegistrations.Remove(registration); throw; }
        }
        return registration;
    }

    /// <summary>
    /// 持续目标排空后撤销登记，不影响其它同地址目标及调用方持有的独立连接。
    /// </summary>
    internal void ReleaseReverseRegistration(UaReverseConnectRegistration registration)
    {
        lock (_lifecycleGate) _reverseRegistrations.Remove(registration);
    }

    /// <summary>
    /// 通道标识保持非零，线上的无符号值独立于内部等待签名。
    /// </summary>
    internal uint NextChannelId()
    {
        uint value;
        do
        {
            value = unchecked((uint)Interlocked.Increment(ref _channelCounter));
        } while (value == 0);
        return value;
    }

    /// <summary>
    /// 连接处理器共用完整 UA 分块发送入口。
    /// </summary>
    internal ValueTask SendOwnedFrameAsync(IClientChannel client, ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        return client.SendFrameAsync(frame, cancellationToken);
    }

    /// <summary>
    /// 生成当前显式可用的端点，不公布尚未实现的安全策略。
    /// </summary>
    internal EndpointDescription DescribeEndpoint(UaApplicationIdentity? channelIdentity = null, Uri? endpoint = null)
    {
        lock (_lifecycleGate)
        {
            if (_httpsTransport != null) return _httpsTransport.DescribeEndpoint();
            return CreateEndpointDescription(endpoint ?? Endpoint!, channelIdentity ?? Identity);
        }
    }

    /// <summary>在同一证书发布边界下构建完整地址与策略组合，每个响应拥有自己的协议数组。</summary>
    internal EndpointDescription[] DescribeEndpoints(UaApplicationIdentity? channelIdentity = null, Uri? requestedEndpoint = null)
    {
        lock (_lifecycleGate)
        {
            if (_httpsTransport != null) return new[] { _httpsTransport.DescribeEndpoint(channelIdentity) };
            var policyCount = Math.Max(1, _identities.Length);
            var result = new EndpointDescription[checked(_endpoints.Length * policyCount)];
            var index = 0;
            foreach (var endpoint in GetDiscoveryEndpoints(requestedEndpoint))
            {
                if (_identities.Length == 0) result[index++] = CreateEndpointDescription(endpoint, null, discoveryEndpoint: requestedEndpoint);
                else foreach (var identity in _identities)
                    result[index++] = CreateEndpointDescription(endpoint, identity, channelIdentity, requestedEndpoint);
            }
            return result;
        }
    }

    /// <summary>描述指定逻辑地址，端点应用信息按宿主配置，FindServers另取完整监听目录。</summary>
    private EndpointDescription CreateEndpointDescription(Uri endpoint, UaApplicationIdentity? identity,
        UaApplicationIdentity? channelIdentity = null, Uri? discoveryEndpoint = null)
    {
        return new EndpointDescription
        {
            EndpointUrl = endpoint.AbsoluteUri,
            Server = new ApplicationDescription
            {
                ApplicationUri = ApplicationUri,
                ProductUri = Discovery == null ? Information.ProductUri : Discovery.ProductUri,
                ApplicationName = Discovery?.ApplicationName ?? new UaLocalizedText(Information.ProductName),
                ApplicationType = ApplicationType.Server,
                DiscoveryUrls = Discovery?.UseRequestEndpoint == true
                    ? new[] { (discoveryEndpoint ?? endpoint).AbsoluteUri }
                    : Array.ConvertAll(_endpoints, static address => address.AbsoluteUri)
            },
            ServerCertificate = (channelIdentity ?? identity ?? _userNameTokenIdentity)?.Encoded.AsSpan().ToArray(),
            SecurityMode = Security?.SecurityMode ?? MessageSecurityMode.None,
            SecurityPolicyUri = identity?.Policy.Uri ?? UaSecureConversation.NonePolicy,
            UserIdentityTokens = DescribeUserTokens(identity),
            TransportProfileUri = TransportProfileUri,
            SecurityLevel = identity == null ? (byte)0 : (byte)((Security?.SecurityMode == MessageSecurityMode.SignAndEncrypt ? 100 : 0) + (identity.Policy.Uri switch
            {
                UaSecurityPolicies.Aes128_Sha256_RsaOaep => 6,
                UaSecurityPolicies.Basic256Sha256 => 8,
                UaSecurityPolicies.Aes256_Sha256_RsaPss => 10,
                _ => 0
            }))
        };
    }

    /// <summary>HEL 中已公布的地址保留独立角色身份，其他地址沿用主端点响应且不扩大发现目录。</summary>
    internal Uri SelectEndpoint(Uri requested)
    {
        lock (_lifecycleGate)
        {
            foreach (var endpoint in _endpoints)
                if (endpoint.Equals(requested)) return endpoint;
            return Endpoint!;
        }
    }

    /// <summary>
    /// 按实际端点身份公布可执行的用户策略，匿名及 None 用户名分别受显式配置控制。
    /// </summary>
    private UserTokenPolicy[] DescribeUserTokens(UaApplicationIdentity? identity)
    {
        var hasUserName = (identity != null || _userNameTokenIdentity != null || AllowUnsecuredUserName) && (UserNameValidator != null || UserManagement != null);
        var hasCertificate = identity != null && UserCertificateAuthentication != null;
        var tokens = new UserTokenPolicy[(AllowAnonymous ? 1 : 0) + (hasUserName ? 1 : 0) + (hasCertificate ? 1 : 0)];
        var index = 0;
        if (AllowAnonymous)
        {
            tokens[index++] = new UserTokenPolicy
            {
                PolicyId = "anonymous",
                TokenType = UserTokenType.Anonymous,
                SecurityPolicyUri = UaSecureConversation.NonePolicy
            };
        }
        if (hasUserName)
        {
            tokens[index++] = new UserTokenPolicy
            {
                PolicyId = "username",
                TokenType = UserTokenType.UserName,
                SecurityPolicyUri = (identity ?? _userNameTokenIdentity)?.Policy.Uri ?? UaSecurityPolicies.None
            };
        }
        if (hasCertificate)
        {
            tokens[index] = new UserTokenPolicy
            {
                PolicyId = "certificate",
                TokenType = UserTokenType.Certificate,
                SecurityPolicyUri = identity!.Policy.Uri
            };
        }
        return tokens;
    }

    /// <summary>
    /// 连接停止后取消其全部请求，并释放重组及会话状态。
    /// </summary>
    async ValueTask IUaChannelHandler.ChannelStoppedAsync(IClientChannel channel)
    {
        await ConnectionStoppedAsync(channel).ConfigureAwait(false);
        channel.WaitHandlePool.CancelAll();
    }

    /// <summary>
    /// 主动及接受通道的幂等退场共用此入口，逻辑会话按自身期限保留。
    /// </summary>
    public async ValueTask ConnectionStoppedAsync(IClientChannel channel)
    {
        if (_connections.TryRemove(channel, out var connection))
            await connection.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 先取消业务，再关闭 TCP 监听；最后回收本实例独占资源。
    /// </summary>
    protected override async Task SafetyDisposeAsync(bool disposing)
    {
        UaSubscriptionManager? manager;
        UaConditionManager? conditions;
        UaStateMachineManager? stateMachines;
        UaProgramManager? programs;
        UaReverseServerConnection[] reverseConnections;
        UaReverseConnectRegistration[] reverseRegistrations;
        UaFileSystem[] fileSystems;
        UaTemporaryFileTransfer[] temporaryFileTransfers;
        lock (_lifecycleGate)
        {
            _stopping = true;
            TcpSessionless?.Stop();
            ServerStatus.Stopped();
            _sessionTimer?.Dispose();
            _sessionTimer = null;
            _certificateTimer?.Dispose();
            _certificateTimer = null;
            _certificateRetirements.Clear();
            manager = _subscriptions.IsValueCreated ? _subscriptions.Value : null;
            conditions = _conditions.IsValueCreated ? _conditions.Value : null;
            stateMachines = _stateMachines.IsValueCreated ? _stateMachines.Value : null;
            programs = _programs.IsValueCreated ? _programs.Value : null;
            reverseConnections = new UaReverseServerConnection[_reverseConnections.Count];
            _reverseConnections.CopyTo(reverseConnections);
            reverseRegistrations = new UaReverseConnectRegistration[_reverseRegistrations.Count];
            _reverseRegistrations.CopyTo(reverseRegistrations);
            fileSystems = new UaFileSystem[_fileSystems.Count];
            _fileSystems.CopyTo(fileSystems);
            temporaryFileTransfers = new UaTemporaryFileTransfer[_temporaryFileTransfers.Count];
            _temporaryFileTransfers.CopyTo(temporaryFileTransfers);
        }
        conditions?.Stop();
        var aliasShutdown = Aliases.Stores.StopAsync();
        Aliases.Stop();
        NamespaceMetadata.Stop();
        Roles.Stop();
        UserManagement?.Stop();
        Configuration?.Stop();
        var resetShutdown = Configuration?.StopResetAsync() ?? Task.CompletedTask;
        programs?.Stop();
        stateMachines?.Stop();
        _httpsTransport?.Stop();
        foreach (var connection in _connections.Values)
            connection.Cancel();
        ExceptionDispatchInfo? checkpointFailure = null;
        try
        {
            if (manager != null) await manager.StopAsync().ConfigureAwait(false);
        }
        catch (Exception error) { checkpointFailure = ExceptionDispatchInfo.Capture(error); }
        try { await aliasShutdown.ConfigureAwait(false); }
        catch (Exception error)
        {
            checkpointFailure = ExceptionDispatchInfo.Capture(checkpointFailure == null ? error
            : new AggregateException(checkpointFailure.SourceException, error));
        }
        if (Configuration != null) await Configuration.DrainTrustFilesAsync().ConfigureAwait(false);
        try { await resetShutdown.ConfigureAwait(false); }
        catch (Exception error)
        {
            checkpointFailure = ExceptionDispatchInfo.Capture(checkpointFailure == null ? error
            : new AggregateException(checkpointFailure.SourceException, error));
        }
        _shutdown.Cancel();
        foreach (var registration in reverseRegistrations) await registration.DisposeAsync().ConfigureAwait(false);
        foreach (var connection in reverseConnections) await connection.DisposeAsync().ConfigureAwait(false);
        try
        {
            var fileShutdown = new Task[fileSystems.Length + temporaryFileTransfers.Length];
            for (var index = 0; index < fileSystems.Length; index++) fileShutdown[index] = fileSystems[index].DisposeAsync().AsTask();
            for (var index = 0; index < temporaryFileTransfers.Length; index++) fileShutdown[fileSystems.Length + index] = temporaryFileTransfers[index].DisposeAsync().AsTask();
            await Task.WhenAll(fileShutdown).ConfigureAwait(false);
        }
        finally
        {
            await _listenerGate.WaitAsync().ConfigureAwait(false);
            try { await ReleaseListenerAsync(disposing).ConfigureAwait(false); }
            finally
            {
                _shutdown.Dispose();
                _listenerGate.Release();
            }
        }
        checkpointFailure?.Throw();
    }

    /// <summary>
    /// 仅在监听门内关闭当前监听及连接，失败回滚和最终释放共用同一所有权收尾。
    /// </summary>
    private async Task ReleaseListenerAsync(bool disposing)
    {
        lock (_lifecycleGate) { _acceptingConnections = false; ServerStatus.Stopped(); }
        ExceptionDispatchInfo? failure = null;
        try
        {
            if (_discoveryRegistration != null)
                try { await _discoveryRegistration.StopAsync().ConfigureAwait(false); }
                catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
            if (_httpsTransport != null)
                try { await _httpsTransport.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
            if (_webSocket != null)
                try { await _webSocket.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
            foreach (var connection in _connections.Values)
                connection.Cancel();
            if (_additionalListeners != null)
                foreach (var listener in _additionalListeners)
                    try { await listener.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
            if (_listener != null)
                try { if (disposing) await _listener.CloseAsync("The UA device is stopping.", CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
            foreach (var connection in _connections.Values)
                try { await connection.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
        }
        finally
        {
            _connections.Clear();
            foreach (var session in _sessions.Values)
                lock (session.Gate) RetireSession(session, true, aborted: true);
            try
            {
                _listener?.Dispose();
            }
            finally
            {
                _options?.Dispose();
                _options = null;
                _listener = null;
                _additionalListeners = null;
                _httpsTransport = null;
                _webSocket = null;
                lock (_lifecycleGate)
                {
                    foreach (var identity in _identities) identity.Dispose();
                    _identities = Array.Empty<UaApplicationIdentity>();
                    _securityPolicies = Array.Empty<UaSecurityPolicy>();
                    Identity = null;
                    _userNameTokenIdentity?.Dispose();
                    _userNameTokenIdentity = null;
                    Endpoint = null;
                    _endpoints = Array.Empty<Uri>();
                }
            }
        }
        failure?.Throw();
    }

    /// <summary>
    /// 普通会话关闭不创建闲置的管理器，已创建的订阅等待请求则立即结束。
    /// </summary>
    internal void ClearSubscriptionSession(UaNodeId session, bool deleteSubscriptions)
    {
        if (!session.IsNull && _subscriptions.IsValueCreated)
        {
            _subscriptions.Value.RemoveSession(session, deleteSubscriptions);
            Diagnostics.SynchronizeSubscriptions();
        }
    }

    /// <summary>
    /// 成功重新认证只更新已存在的订阅目录，无订阅的普通会话不为此启动管理器。
    /// </summary>
    internal void UpdateSubscriptionIdentity(UaNodeId session, UaSubscriptionOwner owner, UaAuthorizationContext? authorization)
    {
        if (_subscriptions.IsValueCreated)
            _subscriptions.Value.UpdateSessionIdentity(session, owner, authorization);
    }

    /// <summary>
    /// 在监听生命周期门内接纳完整会话，停止或容量不足时不发布半初始化状态。
    /// </summary>
    internal void RegisterSession(UaServerSession session)
    {
        if (_sessions.Count >= MaximumSessions) SweepSessions(null);
        lock (_lifecycleGate)
        {
            if (_stopping) throw new UaException(UaStatusCodes.BadServerHalted, "The server is stopping.");
            if (_sessions.Count >= MaximumSessions)
                throw new UaException(UaStatusCodes.BadTooManySessions, "The server session capacity has been reached.");
            if (!_sessions.TryAdd(session.AuthenticationToken, session))
                throw new UaException(UaStatusCodes.BadInternalError, "The session identity is already registered.");
            try { _sessionTimer ??= new TimerX(SweepSessions, null, SessionSweepInterval, SessionSweepInterval) { Async = true }; }
            catch { _sessions.TryRemove(session.AuthenticationToken, out _); throw; }
            Diagnostics.SessionCreated();
        }
        try { if (session.Diagnostics != null) Diagnostics.AddSession(session.Diagnostics); }
        catch { RetireSession(session, true, aborted: true); throw; }
    }

    /// <summary>
    /// 查询逻辑会话候选；服务仍须复核实际通道绑定，认证标识本身不授予目标连接访问权。
    /// </summary>
    internal UaServerSession FindSession(UaNodeId token)
        => _sessions.TryGetValue(token, out var session) ? session
            : throw new UaException(UaStatusCodes.BadSessionIdInvalid, "The session authentication token is not registered.");

    /// <summary>HTTPS入口排空后只退休仍归该入口的Session，不保留指向已停止宿主的逻辑绑定。</summary>
    internal void RetireHttpsSessions(UaHttpsServerTransport transport)
    {
        foreach (var session in _sessions.Values)
            lock (session.Gate)
                if (ReferenceEquals(session.HttpsTransport, transport)) RetireSession(session, true, aborted: true);
    }

    /// <summary>诊断安装只确认当前目录仍有原会话，不取得生命周期锁或恢复已经退役的认证。</summary>
    internal bool HasSession(UaNodeId token) => _sessions.ContainsKey(token);

    /// <summary>账户已撤销后只取得目标账户会话锁，无关会话不能阻塞撤销或形成交叉锁等待。</summary>
    internal void RetireManagedUser(object account)
    {
        foreach (var session in _sessions.Values)
            if (ReferenceEquals(session.Authorization?.ManagedUser?.Record?.Account, account))
                lock (session.Gate)
                    if (ReferenceEquals(session.Authorization?.ManagedUser?.Record?.Account, account)) RetireSession(session, true);
        if (_subscriptions.IsValueCreated) _subscriptions.Value.RemoveManagedUser(account);
    }

    /// <summary>
    /// 调用者持有会话锁，先撤销目录身份再清理认证和资源，重复退役保持幂等。
    /// </summary>
    internal void RetireSession(UaServerSession session, bool deleteSubscriptions, bool timeout = false, bool aborted = false)
    {
        if (_sessions.TryRemove(session.AuthenticationToken, out _))
        {
            Diagnostics.SessionRetired(timeout, aborted);
            Diagnostics.RemoveSession(session.AuthenticationToken);
        }
        session.Retire(this, deleteSubscriptions);
        Configuration?.SessionClosed();
        StopIdleSessionTimer();
    }

    /// <summary>最后一个Session退出后仍先完成被配置锁暂缓的清理；排空后释放同一个维护计时器。</summary>
    private void StopIdleSessionTimer()
    {
        if (_sessions.IsEmpty && Configuration?.NeedsSessionCleanup != true)
            lock (_lifecycleGate)
                if (_sessions.IsEmpty && Configuration?.NeedsSessionCleanup != true)
                {
                    _sessionTimer?.Dispose();
                    _sessionTimer = null;
                }
    }

    /// <summary>
    /// 单一维护任务按单调期限回收在线和离线会话，不持有连接请求锁或执行网络操作。
    /// </summary>
    private void SweepSessions(object? state)
    {
        lock (_lifecycleGate)
            if (_stopping) return;
        foreach (var session in _sessions.Values)
            lock (session.Gate)
                if (!session.Retired && session.IsExpired(TimeProvider)) RetireSession(session, true, timeout: true);
        if (Configuration?.NeedsSessionCleanup == true) Configuration.SessionClosed();
        StopIdleSessionTimer();
    }

    /// <summary>尚无订阅时不触发Lazy初始化；诊断读取不启动采样计时器。</summary>
    internal (uint Current, uint Cumulated, uint Intervals) CaptureSubscriptionSummary()
        => _subscriptions.IsValueCreated ? _subscriptions.Value.CaptureSummary() : default;

    /// <summary>
    /// 诊断模型只借用已经存在的管理器，普通会话和静态数组读取不会隐式创建计时器或持久存储。
    /// </summary>
    internal UaSubscriptionManager? ExistingSubscriptions => _subscriptions.IsValueCreated ? _subscriptions.Value : null;

    /// <summary>会话诊断读取不触发订阅管理器初始化，也不获取任何逻辑会话锁。</summary>
    internal (uint Subscriptions, uint Items, uint Publishes) CaptureSessionSubscriptionSummary(UaNodeId token)
        => _subscriptions.IsValueCreated ? _subscriptions.Value.CaptureSessionSummary(token) : default;
}
