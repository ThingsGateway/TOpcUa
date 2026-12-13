using System;
using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>单一会话的有界诊断状态；快照只取得自己的统计锁，不反向获取逻辑会话锁。</summary>
internal sealed class UaSessionDiagnostics
{
    /// <summary>诊断历史只保留最近的不同成功用户，避免长寿会话持续切换身份造成无界内存。</summary>
    private const int MaximumUserHistory = 64;
    /// <summary>计数、联系时间和认证历史的短锁不参与模型或网络调用。</summary>
    private readonly object _gate = new();
    /// <summary>会话只借用所属服务器的时钟、模型和订阅快照。</summary>
    private readonly UaServer _server;
    /// <summary>私有请求计数直接使用源生成的静态槽位。</summary>
    private readonly uint[] _counts = new uint[UaDiagnosticServices.Count], _errors = new uint[UaDiagnosticServices.Count];
    /// <summary>客户端描述编码为独占不可变正文，读取时解码，不保留调用者可以改写的协议对象。</summary>
    private readonly UaExtensionObject _clientDescription;
    /// <summary>诊断的创建信息不从以后重新激活请求覆写。</summary>
    private readonly string? _name, _serverUri, _endpoint;
    /// <summary>修订会话期限以毫秒记录，最大响应限制保留创建时的固定合同。</summary>
    private readonly double _timeout;
    /// <summary>消息字节上限不泄漏认证令牌和挑战。</summary>
    private readonly uint _maximumResponse;
    /// <summary>安全模式、策略及公共证书属于会话建立时的实际传输合同。</summary>
    private readonly MessageSecurityMode _mode;
    /// <summary>公共证书副本在构造时固定，快照再复制，不能污染后继安全诊断。</summary>
    private readonly byte[]? _certificate;
    /// <summary>会话应用使用的密码策略URI独立于当前用户名。</summary>
    private readonly string _policy;
    /// <summary>成功激活的用户历史按最近使用顺序保留，不收集失败请求提供的身份。</summary>
    private readonly List<string> _users = new();
    /// <summary>全部请求、服务级失败和未授权拒绝分别统计。</summary>
    private uint _total, _totalErrors, _unauthorized;
    /// <summary>UTC创建时刻与最近有效联系时刻不使用可变墙钟推算会话到期。</summary>
    private readonly DateTime _created;
    /// <summary>联系时刻只在真实准入与成功激活后更新。</summary>
    private DateTime _lastContact;
    /// <summary>激活请求的语言列表独占保存，不借用可变数组。</summary>
    private string?[]? _locales;
    /// <summary>最近一次成功验证的主体和机制，不保存用户密码、签名、SessionToken或挑战。</summary>
    private string? _user, _mechanism;

    /// <summary>会话公开身份也是诊断对象身份；私有认证令牌只在内部筛选中使用。</summary>
    internal UaNodeId SessionId { get; }
    /// <summary>内部所有权关联不能出现在诊断正文或BrowseName中。</summary>
    internal UaNodeId Token { get; }
    /// <summary>动态字段身份在逻辑会话存活期间固定，禁用后重建仍使用同一根前缀。</summary>
    internal string NodePrefix { get; }
    /// <summary>由诊断模型维护原节点所有权，外部复用同编号不能被旧句柄误删除。</summary>
    internal List<UaNode> Nodes { get; } = new();

    /// <summary>只在逻辑会话接纳之前构造，所有可变创建信息在此复制。</summary>
    internal UaSessionDiagnostics(UaServer server, UaServerSession session, CreateSessionRequest request)
    {
        _server = server; SessionId = session.SessionId; Token = session.AuthenticationToken;
        NodePrefix = "Diagnostics/Session/" + SessionId.GuidIdentifier.ToString("N");
        _clientDescription = UaMessageEncoding.EncodeExtension(request.ClientDescription ?? new ApplicationDescription());
        _name = request.SessionName; _serverUri = request.ServerUri; _endpoint = request.EndpointUrl;
        _timeout = session.Timeout; _maximumResponse = (uint)session.MaximumResponseLength;
        _mode = session.SecurityMode; _policy = session.SecurityPolicyUri;
        _certificate = session.ClientCertificate?.AsSpan().ToArray();
        _created = _lastContact = server.TimeProvider.GetUtcNow().UtcDateTime;
    }

    /// <summary>已找到真实会话后才增加请求总数，非法或他人的认证令牌不污染该会话计数。</summary>
    internal void Begin(IUaServiceRequest request, bool collect)
    {
        if (!collect) return;
        var index = UaDiagnosticServices.Index(request);
        lock (_gate)
        {
            _total = UaServerDiagnostics.Increment(_total);
            if (index >= 0) _counts[index] = UaServerDiagnostics.Increment(_counts[index]);
        }
    }

    /// <summary>只有服务级失败增加ErrorCount，操作级Bad结果仍属于成功处理的服务。</summary>
    internal void Complete(IUaServiceRequest request, uint status, bool collect)
    {
        if (!collect || (status & UaStatusCodeMasks.BadSeverity) == 0) return;
        var index = UaDiagnosticServices.Index(request);
        lock (_gate)
        {
            _totalErrors = UaServerDiagnostics.Increment(_totalErrors);
            if (index >= 0) _errors[index] = UaServerDiagnostics.Increment(_errors[index]);
            if (UaServerDiagnostics.IsSecurityRejection(status)) _unauthorized = UaServerDiagnostics.Increment(_unauthorized);
        }
    }

    /// <summary>有效服务恢复会话活性时同步记录UTC联系时间，不使用诊断读取本身续命。</summary>
    internal void Contact()
    {
        lock (_gate) _lastContact = _server.TimeProvider.GetUtcNow().UtcDateTime;
    }

    /// <summary>只接受已经成功验证的主体和语言列表，重复激活同一用户不扩张历史。</summary>
    internal void Activated(UaSubscriptionOwner owner, string?[]? locales)
    {
        lock (_gate)
        {
            _locales = locales?.AsSpan().ToArray();
            _user = owner.Key; _mechanism = owner.TokenType.ToString();
            if (_user != null && (_users.Count == 0 || _users[^1] != _user))
            {
                if (_users.Count == MaximumUserHistory) _users.RemoveAt(0);
                _users.Add(_user);
            }
            _lastContact = _server.TimeProvider.GetUtcNow().UtcDateTime;
        }
    }

    /// <summary>同一订阅锁内捕获会话资源数量后，再读取独立统计锁，后台采样不等待会话服务锁。</summary>
    internal SessionDiagnosticsDataType Capture()
    {
        var resources = _server.CaptureSessionSubscriptionSummary(Token);
        lock (_gate)
        {
            var value = new SessionDiagnosticsDataType
            {
                SessionId = SessionId,
                SessionName = _name,
                ClientDescription = (ApplicationDescription)UaMessageEncoding.DecodeExtension(_clientDescription)!,
                ServerUri = _serverUri,
                EndpointUrl = _endpoint,
                LocaleIds = _locales?.AsSpan().ToArray(),
                ActualSessionTimeout = _timeout,
                MaxResponseMessageSize = _maximumResponse,
                ClientConnectionTime = _created,
                ClientLastContactTime = _lastContact,
                CurrentSubscriptionsCount = resources.Subscriptions,
                CurrentMonitoredItemsCount = resources.Items,
                CurrentPublishRequestsInQueue = resources.Publishes,
                TotalRequestCount = new ServiceCounterDataType { TotalCount = _total, ErrorCount = _totalErrors },
                UnauthorizedRequestCount = _unauthorized
            };
            UaDiagnosticServices.Fill(value, _counts, _errors);
            return value;
        }
    }

    /// <summary>只捕获请求字段；资源计数先取订阅锁，其它字段仅持有诊断锁，可变正文独占交付。</summary>
    internal UaVariant Read(string field)
    {
        if (field is nameof(SessionDiagnosticsDataType.CurrentSubscriptionsCount)
            or nameof(SessionDiagnosticsDataType.CurrentMonitoredItemsCount) or nameof(SessionDiagnosticsDataType.CurrentPublishRequestsInQueue))
        {
            var resources = _server.CaptureSessionSubscriptionSummary(Token);
            return UaVariant.FromUInt32(field switch
            {
                nameof(SessionDiagnosticsDataType.CurrentSubscriptionsCount) => resources.Subscriptions,
                nameof(SessionDiagnosticsDataType.CurrentMonitoredItemsCount) => resources.Items,
                _ => resources.Publishes
            });
        }
        lock (_gate)
        {
            return field switch
            {
                nameof(SessionDiagnosticsDataType.SessionId) => new(UaBuiltInType.NodeId, SessionId),
                nameof(SessionDiagnosticsDataType.SessionName) => new(UaBuiltInType.String, _name),
                nameof(SessionDiagnosticsDataType.ClientDescription) => new(UaBuiltInType.ExtensionObject,
                    _clientDescription with { Body = _clientDescription.Body?.AsSpan().ToArray() }),
                nameof(SessionDiagnosticsDataType.ServerUri) => new(UaBuiltInType.String, _serverUri),
                nameof(SessionDiagnosticsDataType.EndpointUrl) => new(UaBuiltInType.String, _endpoint),
                nameof(SessionDiagnosticsDataType.LocaleIds) => new(UaBuiltInType.String, _locales?.AsSpan().ToArray(), true),
                nameof(SessionDiagnosticsDataType.ActualSessionTimeout) => UaVariant.FromDouble(_timeout),
                nameof(SessionDiagnosticsDataType.MaxResponseMessageSize) => UaVariant.FromUInt32(_maximumResponse),
                nameof(SessionDiagnosticsDataType.ClientConnectionTime) => UaVariant.FromDateTime(_created),
                nameof(SessionDiagnosticsDataType.ClientLastContactTime) => UaVariant.FromDateTime(_lastContact),
                nameof(SessionDiagnosticsDataType.TotalRequestCount) => ReadCounter(_total, _totalErrors),
                nameof(SessionDiagnosticsDataType.UnauthorizedRequestCount) => UaVariant.FromUInt32(_unauthorized),
                _ => ReadServiceCounter(field)
            };
        }
    }

    /// <summary>调用方持有统计锁，字段名只能命中源生成的标准服务槽位，未知字段准确拒绝。</summary>
    private UaVariant ReadServiceCounter(string field)
    {
        var index = UaDiagnosticServices.Index(field);
        if (index < 0) throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "Unknown diagnostic field.");
        return ReadCounter(_counts[index], _errors[index]);
    }

    /// <summary>仅编码本次请求的计数对，返回正文不借用活动计数数组。</summary>
    private static UaVariant ReadCounter(uint total, uint errors) => new(UaBuiltInType.ExtensionObject,
        UaMessageEncoding.EncodeExtension(new ServiceCounterDataType { TotalCount = total, ErrorCount = errors }));

    /// <summary>安全快照只包含公共证书和已认证身份；访问控制由数组和实例节点统一执行。</summary>
    internal SessionSecurityDiagnosticsDataType CaptureSecurity()
    {
        lock (_gate)
            return new SessionSecurityDiagnosticsDataType
            {
                SessionId = SessionId,
                ClientUserIdOfSession = _user,
                ClientUserIdHistory = _users.ToArray(),
                AuthenticationMechanism = _mechanism,
                Encoding = "UA Binary",
                TransportProtocol = UaEndpointSelector.TcpBinaryTransportProfile,
                SecurityMode = _mode,
                SecurityPolicyUri = _policy,
                ClientCertificate = _certificate?.AsSpan().ToArray()
            };
    }

    /// <summary>安全子字段只复制自己的可变存储，仍由节点统一检查加密、角色和会话所有权。</summary>
    internal UaVariant ReadSecurity(string field)
    {
        lock (_gate)
            return field switch
            {
                nameof(SessionSecurityDiagnosticsDataType.SessionId) => new(UaBuiltInType.NodeId, SessionId),
                nameof(SessionSecurityDiagnosticsDataType.ClientUserIdOfSession) => new(UaBuiltInType.String, _user),
                nameof(SessionSecurityDiagnosticsDataType.ClientUserIdHistory) => new(UaBuiltInType.String, _users.ToArray(), true),
                nameof(SessionSecurityDiagnosticsDataType.AuthenticationMechanism) => new(UaBuiltInType.String, _mechanism),
                nameof(SessionSecurityDiagnosticsDataType.Encoding) => new(UaBuiltInType.String, "UA Binary"),
                nameof(SessionSecurityDiagnosticsDataType.TransportProtocol) => new(UaBuiltInType.String, UaEndpointSelector.TcpBinaryTransportProfile),
                nameof(SessionSecurityDiagnosticsDataType.SecurityMode) => UaVariant.FromInt32((int)_mode),
                nameof(SessionSecurityDiagnosticsDataType.SecurityPolicyUri) => new(UaBuiltInType.String, _policy),
                nameof(SessionSecurityDiagnosticsDataType.ClientCertificate) => new(UaBuiltInType.ByteString, _certificate?.AsSpan().ToArray()),
                _ => throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "Unknown diagnostic field.")
            };
    }
}
